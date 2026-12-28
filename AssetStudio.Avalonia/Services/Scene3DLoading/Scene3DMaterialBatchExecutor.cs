#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DMaterialBatchExecutor
{
    private readonly record struct MaterialDedupKey(
        string SourceFileName,
        long MaterialPathId,
        long GameObjectPathId,
        int Slot,
        string TerrainDataId,
        bool EnableLightmap,
        bool EnableDirLightmap,
        bool EnableShadowmask,
        Scene3DShaderPrepareOptions? EffectiveOptions);

    private sealed class MaterialBatchWorkItem
    {
        public required Scene3DRenderItem RepresentativeItem { get; init; }
        public Scene3DShaderPrepareOptions? EffectiveOptions { get; init; }
        public List<int> RequestIndices { get; } = new(1);
    }

    private readonly record struct MaterialGroupKey(string GroupKey, string ShaderKey);

    private sealed class MaterialGroupKeyComparer : IEqualityComparer<MaterialGroupKey>
    {
        public static readonly MaterialGroupKeyComparer Instance = new();

        public bool Equals(MaterialGroupKey x, MaterialGroupKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.GroupKey, y.GroupKey)
            && StringComparer.OrdinalIgnoreCase.Equals(x.ShaderKey, y.ShaderKey);

        public int GetHashCode(MaterialGroupKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.GroupKey),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ShaderKey));
    }

    private sealed class MaterialShaderGroup
    {
        public required string GroupKey { get; init; }
        public required string ShaderKey { get; init; }
        public List<MaterialBatchWorkItem> Items { get; } = new(4);
    }

    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly Scene3DMaterialPreparer _materialPreparer;

    public Scene3DMaterialBatchExecutor(
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        Scene3DMaterialPreparer materialPreparer)
    {
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _materialPreparer = materialPreparer;
    }

    /// <summary>
    /// Prepares a batch of scene materials with minimal lock contention and high shader-cache locality:
    /// deduplicates identical material+option requests, precomputes scene-level HDRP lightmap options
    /// once per batch, groups by physical source file and shader name, and processes the largest
    /// shader groups sequentially so concurrent workers share active shader readers.
    /// </summary>
    public void Execute(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderMaterialBatchRequest> requests,
        ShaderPreviewSceneCache cache,
        Action<int, PreparedScene3DShaderMaterial?, Exception?> onMaterialCompleted,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism = 0,
        Func<bool>? shouldStop = null,
        Scene3DCameraInfo? activeCamera = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(onMaterialCompleted);
        cancellationToken.ThrowIfCancellationRequested();

        if (_bundleStore.IsDisposed || requests.Count == 0)
        {
            return;
        }

        // Precompute scene-level HDRP lightmap lookup once for the entire batch.
        var lightmapByIndex = Scene3DMaterialPreparer.BuildSceneLightmapLookup(snapshot, out bool sceneHasShadowmask);

        // Deduplicate identical material+options requests (preserving reference sharing on Scene3DShaderPrepareOptions)
        // and group by physical source bundle/file.
        var dedupMap = new Dictionary<MaterialDedupKey, MaterialBatchWorkItem>(requests.Count);
        var groupMap = new Dictionary<MaterialGroupKey, MaterialShaderGroup>(MaterialGroupKeyComparer.Instance);
        var groups = new List<MaterialShaderGroup>(Math.Min(requests.Count, 32));
        int totalUniqueItems = 0;

        for (int i = 0; i < requests.Count; i++)
        {
            var req = requests[i];
            var item = req.Item;
            if (item == null)
            {
                continue;
            }

            var effectiveOptions = Scene3DMaterialPreparer.ResolveEffectiveOptions(
                snapshot,
                item,
                req.PrepareOptions,
                sceneHasShadowmask,
                lightmapByIndex,
                activeCamera);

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
                effectiveOptions?.EnableLightmap ?? false,
                effectiveOptions?.EnableDirLightmap ?? false,
                effectiveOptions?.EnableShadowmask ?? false,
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
                ? _diskPathResolver.ResolveDiskPathForSerializedFileName(sourceFile)
                : null;
            string groupKey = !string.IsNullOrWhiteSpace(diskPath)
                ? _diskPathResolver.GetFullPathCached(diskPath!)
                : (sourceFile ?? string.Empty);
            string shaderKey = item.ShaderName ?? string.Empty;
            var groupLookupKey = new MaterialGroupKey(groupKey, shaderKey);

            if (!groupMap.TryGetValue(groupLookupKey, out var group))
            {
                group = new MaterialShaderGroup
                {
                    GroupKey = groupKey,
                    ShaderKey = shaderKey
                };
                groupMap[groupLookupKey] = group;
                groups.Add(group);
            }

            group.Items.Add(workItem);
        }

        if (groups.Count == 0)
        {
            return;
        }

        // Process largest shader groups first (keeping equal-sized groups with the same shader adjacent)
        // so concurrent workers share active shader readers and release them once the batch finishes.
        if (groups.Count > 1)
        {
            groups.Sort(static (a, b) =>
            {
                int countCmp = b.Items.Count.CompareTo(a.Items.Count);
                if (countCmp != 0)
                {
                    return countCmp;
                }

                int shaderCmp = StringComparer.OrdinalIgnoreCase.Compare(a.ShaderKey, b.ShaderKey);
                return shaderCmp != 0
                    ? shaderCmp
                    : StringComparer.OrdinalIgnoreCase.Compare(a.GroupKey, b.GroupKey);
            });
        }

        int requestedParallelism = maxDegreeOfParallelism > 0
            ? maxDegreeOfParallelism
            : Math.Max(1, Environment.ProcessorCount);
        requestedParallelism = Math.Min(requestedParallelism, Math.Max(1, totalUniqueItems));
        int effectiveParallelism = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.Normal,
            requestedParallelism);

        var parentMaterialCache = new ConcurrentDictionary<(string FileKey, long PathId), Material>();
        var preparedMaterialCache = new SingleFlightCache<ShaderContentDigest, PreparedScene3DShaderMaterial?>();
        var batchReaderCache = new ConcurrentDictionary<ShaderPreviewSceneCache.ReaderCacheKey, Lazy<ShaderPreviewReader>>();

        var orderedItems = new List<MaterialBatchWorkItem>(totalUniqueItems);
        for (int g = 0; g < groups.Count; g++)
        {
            orderedItems.AddRange(groups[g].Items);
        }

        int itemCount = orderedItems.Count;
        effectiveParallelism = Math.Min(effectiveParallelism, Math.Max(1, itemCount));

        void ExecuteWorkItem(int itemIdx)
        {
            if (shouldStop != null && shouldStop())
            {
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();

            var workItem = orderedItems[itemIdx];
            PreparedScene3DShaderMaterial? prepared = null;
            Exception? error = null;
            bool executed = false;

            _bundleStore.ExecuteUnderReadLock(() =>
            {
                executed = true;
                try
                {
                    prepared = _materialPreparer.PrepareMaterialAlreadyLocked(
                        snapshot,
                        workItem.RepresentativeItem,
                        cache,
                        cancellationToken,
                        workItem.EffectiveOptions,
                        parentMaterialCache,
                        preparedMaterialCache,
                        batchReaderCache);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });

            if (!executed)
            {
                return;
            }

            // Invoke completion outside the bundle-store eviction read lock so shader translation
            // and GPU upload backpressure waits cannot stall bundle eviction writers.
            var indices = workItem.RequestIndices;
            for (int k = 0; k < indices.Count; k++)
            {
                onMaterialCompleted(indices[k], prepared, error);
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
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = effectiveParallelism,
                CancellationToken = cancellationToken
            };

            try
            {
                Parallel.For(0, effectiveParallelism, parallelOptions, _ =>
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
                });
            }
            catch (AggregateException agg)
            {
                var flattened = agg.Flatten();
                if (flattened.InnerExceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(flattened.InnerExceptions[0]).Throw();
                }

                bool allCanceled = flattened.InnerExceptions.Count > 0;
                for (int i = 0; i < flattened.InnerExceptions.Count; i++)
                {
                    if (flattened.InnerExceptions[i] is not OperationCanceledException)
                    {
                        allCanceled = false;
                        break;
                    }
                }

                if (allCanceled)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Capture(flattened.InnerExceptions[0]).Throw();
                }

                throw;
            }
        }
    }
}
