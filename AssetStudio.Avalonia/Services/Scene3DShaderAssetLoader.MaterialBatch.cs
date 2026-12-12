#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct Scene3DShaderMaterialBatchRequest(
    int RequestIndex,
    Scene3DRenderItem Item,
    Scene3DShaderPrepareOptions? PrepareOptions);

internal sealed partial class Scene3DShaderAssetSession
{
    private readonly record struct MaterialDedupKey(
        string SourceFileName,
        long MaterialPathId,
        long GameObjectPathId,
        int Slot,
        string TerrainDataId,
        int LightmapIndex,
        Scene3DShaderPrepareOptions? EffectiveOptions);

    private sealed class MaterialBatchWorkItem
    {
        public required Scene3DRenderItem RepresentativeItem { get; init; }
        public Scene3DShaderPrepareOptions? EffectiveOptions { get; init; }
        public List<int> RequestIndices { get; } = new(1);
    }

    private sealed class MaterialFileGroup
    {
        public required string GroupKey { get; init; }
        public List<MaterialBatchWorkItem> Items { get; } = new(4);
    }

    /// <summary>
    /// Prepares a batch of scene materials with minimal lock contention and full multi-core scaling:
    /// deduplicates identical material+option requests, precomputes scene-level HDRP lightmap options
    /// once per batch, groups by physical source file, and interleaves round-robin across groups so
    /// distinct files and shaders decode in parallel across all workers.
    /// </summary>
    public void TryPrepareMaterialBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderMaterialBatchRequest> requests,
        ShaderPreviewSceneCache cache,
        Action<int, PreparedScene3DShaderMaterial?, Exception?> onMaterialCompleted,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism = 0,
        Func<bool>? shouldStop = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(onMaterialCompleted);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed || requests.Count == 0)
        {
            return;
        }

        // Precompute scene-level HDRP lightmap lookup once for the entire batch.
        bool sceneHasShadowmask = false;
        Dictionary<int, Scene3DLightmapEntry>? lightmapByIndex = null;
        var envBaseOptions = Scene3DShaderPrepareOptions.ForEnvironment(null, snapshot.Environment);
        if (envBaseOptions?.ScenePipeline == Pipelines.RenderPipelineKind.Hdrp && snapshot.Lightmaps.Count > 0)
        {
            lightmapByIndex = new Dictionary<int, Scene3DLightmapEntry>(snapshot.Lightmaps.Count);
            for (int i = 0; i < snapshot.Lightmaps.Count; i++)
            {
                var lm = snapshot.Lightmaps[i];
                if (lm.ShadowMask.IsValid)
                {
                    sceneHasShadowmask = true;
                }
                lightmapByIndex.TryAdd(lm.Index, lm);
            }
        }

        // 1) Deduplicate identical material+options requests and group by physical source bundle/file.
        var dedupMap = new Dictionary<MaterialDedupKey, MaterialBatchWorkItem>(requests.Count);
        var groupMap = new Dictionary<string, MaterialFileGroup>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<MaterialFileGroup>(Math.Min(requests.Count, 32));
        int totalUniqueItems = 0;

        for (int i = 0; i < requests.Count; i++)
        {
            var req = requests[i];
            var item = req.Item;
            if (item == null)
            {
                continue;
            }

            var effectiveOptions = ResolveBatchEffectiveOptions(
                snapshot,
                item,
                req.PrepareOptions,
                sceneHasShadowmask,
                lightmapByIndex);

            int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
                ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh)
                : 0;
            string sourceFile = item.MaterialPathId != 0
                ? (string.IsNullOrEmpty(item.MaterialSourceFileName) ? item.SourceFileName : item.MaterialSourceFileName)
                : item.SourceFileName;

            var dedupKey = new MaterialDedupKey(
                sourceFile ?? string.Empty,
                item.MaterialPathId,
                item.MaterialPathId == 0 ? item.GameObjectPathId : 0L,
                item.MaterialPathId == 0 ? slot : 0,
                item.TerrainDataId ?? string.Empty,
                item.LightmapIndex,
                effectiveOptions);

            if (dedupMap.TryGetValue(dedupKey, out var existingWork))
            {
                existingWork.RequestIndices.Add(req.RequestIndex);
                continue;
            }

            var workItem = new MaterialBatchWorkItem
            {
                RepresentativeItem = item,
                EffectiveOptions = effectiveOptions
            };
            workItem.RequestIndices.Add(req.RequestIndex);
            dedupMap[dedupKey] = workItem;
            totalUniqueItems++;

            string? diskPath = !string.IsNullOrWhiteSpace(sourceFile)
                ? ResolveDiskPathCached(sourceFile)
                : null;
            string groupKey = !string.IsNullOrWhiteSpace(diskPath)
                ? _fullPathCache.GetOrAdd(diskPath!, static p => System.IO.Path.GetFullPath(p))
                : (sourceFile ?? string.Empty);

            if (!groupMap.TryGetValue(groupKey, out var group))
            {
                group = new MaterialFileGroup
                {
                    GroupKey = groupKey
                };
                groupMap[groupKey] = group;
                groups.Add(group);
            }

            group.Items.Add(workItem);
        }

        if (groups.Count == 0)
        {
            return;
        }

        // Order largest groups first to prevent long-tail stragglers.
        if (groups.Count > 1)
        {
            groups.Sort(static (a, b) => b.Items.Count.CompareTo(a.Items.Count));
        }

        int effectiveParallelism = maxDegreeOfParallelism > 0
            ? maxDegreeOfParallelism
            : Math.Clamp(Environment.ProcessorCount, 1, 8);
        effectiveParallelism = Math.Min(effectiveParallelism, Math.Max(1, totalUniqueItems));

        // 2) Interleave work items across file groups (round-robin) with chunkSize = 1 so:
        //    - distinct standalone .assets files open in parallel on startup (via single-flight _inFlightOpens),
        //    - distinct shaders decode/compile concurrently across all worker cores without tail stragglers,
        //    - deduplicated requests fan out their prepared result to all duplicate request indices.
        var interleavedItems = new List<MaterialBatchWorkItem>(totalUniqueItems);
        int maxGroupLen = 0;
        for (int g = 0; g < groups.Count; g++)
        {
            if (groups[g].Items.Count > maxGroupLen) maxGroupLen = groups[g].Items.Count;
        }
        for (int pos = 0; pos < maxGroupLen; pos++)
        {
            for (int g = 0; g < groups.Count; g++)
            {
                var grp = groups[g];
                if (pos < grp.Items.Count)
                {
                    interleavedItems.Add(grp.Items[pos]);
                }
            }
        }

        int itemCount = interleavedItems.Count;
        effectiveParallelism = Math.Min(effectiveParallelism, Math.Max(1, itemCount));

        void ExecuteWorkItem(int itemIdx)
        {
            if (shouldStop != null && shouldStop())
            {
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();

            _evictionLock.EnterReadLock();
            try
            {
                if (_disposed)
                {
                    return;
                }

                var workItem = interleavedItems[itemIdx];
                PreparedScene3DShaderMaterial? prepared = null;
                Exception? error = null;
                try
                {
                    prepared = PrepareMaterialAlreadyLocked(
                        snapshot,
                        workItem.RepresentativeItem,
                        cache,
                        cancellationToken,
                        workItem.EffectiveOptions);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                var indices = workItem.RequestIndices;
                for (int k = 0; k < indices.Count; k++)
                {
                    onMaterialCompleted(indices[k], prepared, error);
                }
            }
            finally
            {
                _evictionLock.ExitReadLock();
                if (!_disposed && NeedsLruTrim())
                {
                    TryTrimLruToCapacity(blocking: false);
                }
            }
        }

        if (effectiveParallelism <= 1)
        {
            for (int c = 0; c < itemCount; c++)
            {
                ExecuteWorkItem(c);
            }
        }
        else
        {
            int nextItem = -1;
            var workers = new Task[effectiveParallelism];
            for (int w = 0; w < effectiveParallelism; w++)
            {
                workers[w] = Task.Run(() =>
                {
                    while (true)
                    {
                        if (shouldStop != null && shouldStop())
                        {
                            return;
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        int itemIdx = Interlocked.Increment(ref nextItem);
                        if (itemIdx >= itemCount)
                        {
                            return;
                        }

                        ExecuteWorkItem(itemIdx);
                    }
                }, cancellationToken);
            }

            try
            {
                Task.WaitAll(workers);
            }
            catch (AggregateException agg) when (agg.InnerExceptions.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(agg.InnerExceptions[0]).Throw();
            }
        }
    }

    private static Scene3DShaderPrepareOptions? ResolveBatchEffectiveOptions(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        Scene3DShaderPrepareOptions? options,
        bool sceneHasShadowmask,
        Dictionary<int, Scene3DLightmapEntry>? lightmapByIndex)
    {
        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment);
        if (options?.ScenePipeline == Pipelines.RenderPipelineKind.Hdrp && lightmapByIndex != null)
        {
            if (inferHdrpLightmap && item.LightmapIndex >= 0 && lightmapByIndex.TryGetValue(item.LightmapIndex, out var matchedLm))
            {
                options = options with
                {
                    EnableLightmap = matchedLm.ColorLightmap.IsValid,
                    EnableDirLightmap = matchedLm.DirLightmap.IsValid,
                    EnableShadowmask = matchedLm.ShadowMask.IsValid,
                    HasSceneShadowmask = sceneHasShadowmask
                };
            }
            else if (sceneHasShadowmask)
            {
                options = options with { HasSceneShadowmask = true };
            }
        }

        if (item.TerrainDataId.Length != 0 && (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count)
        {
            options = (options ?? Scene3DShaderPrepareOptions.Default) with { TerrainMesh = snapshot.UniqueMeshes[item.MeshIndex] };
        }

        return options;
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialAlreadyLocked(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        bool materialLocated = false;
        int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
            ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh)
            : 0;

        if (item.MaterialPathId != 0)
        {
            var prepared = TryPrepareMaterialByRef(
                string.IsNullOrEmpty(item.MaterialSourceFileName) ? item.SourceFileName : item.MaterialSourceFileName,
                item.MaterialPathId,
                cache,
                cancellationToken,
                options,
                out materialLocated,
                item.MaterialAssetId);
            if (materialLocated)
            {
                return prepared;
            }
        }
        else if (item.GameObjectPathId != 0)
        {
            var prepared = TryPrepareMaterialFromGameObject(
                item.SourceFileName,
                item.GameObjectPathId,
                slot,
                cache,
                cancellationToken,
                options,
                out materialLocated);
            if (materialLocated)
            {
                return prepared;
            }
        }

        Interlocked.Increment(ref _missingMaterialCount);
        if (item.MaterialPathId == 0 && item.TerrainDataId.Length == 0)
        {
            return null;
        }
        string warnKey = BuildMaterialFailureKey(item);
        string diagnostic = item.TerrainDataId.Length != 0 && item.MaterialPathId == 0
            ? "the Terrain component has no material template"
            : BuildMissingMaterialDiagnostic(item, slot);
        LogWarningOnce(
            warnKey,
            "missing-material",
            $"Real shader view: material of '{item.Name}' could not be loaded ({diagnostic}).");
        return null;
    }
}
