#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneShaderWaveExecution(
    Scene3DShaderViewSessionState _state,
    Action<string, string, string> logWarning,
    Func<ShaderPreviewSceneCache?>? shaderSceneCacheProvider = null)
{
    public async Task ExecuteAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        SceneShaderWaveInput input,
        SceneShaderWaveResults acc,
        CancellationToken prepToken)
    {
        if (!_state.AcceptsWave(input.Generation, input.Snapshot, prepToken)) throw new OperationCanceledException(prepToken);

        var (orderedMaterials, meshWorkByIndex, meshBatchRequests) = await Task.Run(() =>
        {
            var selection = SelectWaveForExecution(input, acc, prepToken);
            if (selection.WaveMaterials.Count == 0 && selection.WaveMeshes.Count == 0)
            {
                return (
                    Array.Empty<Scene3DShaderMaterialPrepWork>(),
                    new Dictionary<int, Scene3DShaderMeshPrepWork>(),
                    new List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)>());
            }

            var mats = OrderWaveMaterialsByBundle(session, selection.WaveMaterials);
            var meshes = OrderWaveMeshesByBundle(session, selection.WaveMeshes);
            var (workByIndex, batchRequests) = FilterWaveMeshRequests(meshes);
            return (mats, workByIndex, batchRequests);
        }, prepToken).ConfigureAwait(false);

        if (orderedMaterials.Length == 0 && meshBatchRequests.Count == 0)
        {
            return;
        }

        int plannedConcurrency = Scene3DShaderWavePlanner.ResolvePrepConcurrency(input.AssetStreamingActive, Environment.ProcessorCount);
        int prepConcurrency = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            input.AssetStreamingActive ? WorkloadKind.Background : WorkloadKind.CpuBound,
            input.AssetStreamingActive ? WorkloadPriority.Background : WorkloadPriority.Normal,
            plannedConcurrency);
        var cache = (shaderSceneCacheProvider?.Invoke() ?? ShaderPreviewSceneCache.Shared).CreateScopedView(worker.TryGetUploadedTextureStub);

        var (matConcurrency, meshConcurrency) = ResolveStageConcurrencies(
            prepConcurrency,
            orderedMaterials.Length,
            meshBatchRequests.Count);
        bool hasMaterials = orderedMaterials.Length > 0;
        bool hasMeshes = meshBatchRequests.Count > 0;

        await using var uploadHub = new SceneShaderUploadQueue(_state, logWarning, input.Generation, worker, input.Snapshot, input.RetainCpuOccluders, acc, prepToken);
        var stageTasks = new List<Task>(2);

        if (hasMaterials)
        {
            stageTasks.Add(Task.Run(
                () => RunMaterialPrepStage(session, input.Snapshot, orderedMaterials, cache, matConcurrency, uploadHub, acc, input.ActiveCamera, prepToken),
                prepToken));
        }

        if (hasMeshes)
        {
            stageTasks.Add(Task.Run(
                () => RunMeshPrepStage(session, input.Snapshot, meshWorkByIndex, meshBatchRequests, meshConcurrency, uploadHub, acc, prepToken),
                prepToken));
        }

        if (stageTasks.Count > 0)
        {
            await Task.WhenAll(stageTasks).ConfigureAwait(false);
        }

        await uploadHub.FlushAndAwaitAllAsync().ConfigureAwait(false);
        session.TryTrimToCapacityNonBlocking();
        SceneRenderingCoordinator.TryReclaimStreamingWaveLohGarbage(ref _state.LastWaveLohTrimAllocatedBytes);
    }

    internal static (int MaterialConcurrency, int MeshConcurrency) ResolveStageConcurrencies(
        int prepConcurrency,
        int materialCount,
        int meshCount)
    {
        int total = Math.Max(1, prepConcurrency);
        bool hasMaterials = materialCount > 0;
        bool hasMeshes = meshCount > 0;
        if (!hasMaterials)
        {
            return (0, hasMeshes ? total : 0);
        }

        if (!hasMeshes)
        {
            return (total, 0);
        }

        int matConcurrency = Math.Min(
            materialCount,
            Math.Max(Math.Min(2, total), (total * 2 + 1) / 3));
        int meshConcurrency = Math.Max(1, total - matConcurrency);
        return (matConcurrency, meshConcurrency);
    }

    private Scene3DShaderWaveSelectionResult SelectWaveForExecution(
        SceneShaderWaveInput input,
        SceneShaderWaveResults acc,
        CancellationToken prepToken)
    {
        var items = input.PreparationOrder.Value;
        var (variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind) =
            SceneMaterialVariants.ResolveVariantKeyOptions(input.Snapshot, input.EffectiveFogMode, _state.WorkerBackendKind);
        var pipelineOptions = input.PipelineOptions.Equals(default)
            ? SceneMaterialVariants.ResolveEffectivePipelineOptions(input.Snapshot, input.ActiveCamera)
            : input.PipelineOptions;
        acc.BuiltMaterialMeshIndex ??= Scene3DShaderWavePlanner.BuildMaterialMeshIndex(
            items,
            input.Snapshot.UniqueMeshes.Count,
            item =>
            {
                bool ok = input.Variants.TryGetRealMaterialKey(
                    item, input.DeclaredLightmaps, input.Uses2DRenderer,
                    variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind,
                    pipelineOptions,
                    out int key, out _, out _, out _);
                return (ok, key);
            },
            input.Snapshot);

        var selection = Scene3DShaderWavePlanner.SelectPrepWave(
            input.Snapshot,
            items,
            input.StartIndex,
            includeInactive: input.ShowInactiveObjects,
            input.MeshStreamingActive,
            input.KnownMaterialKeys,
            input.ReadyMaterialKeys,
            input.MaterialsRequiringFullMesh,
            input.MeshTiersSnapshot,
            input.UrgentFullMeshUpgrades,
            item =>
            {
                bool ok = input.Variants.TryGetRealMaterialKey(
                    item, input.DeclaredLightmaps, input.Uses2DRenderer,
                    variantFogMode, variantEnableShadows, variantEnableAdditionalLights, variantBackendKind,
                    pipelineOptions,
                    out int key, out bool isLm, out bool hasDir, out bool hasMask);
                return (ok, key, isLm, hasDir, hasMask);
            },
            meshIndex => _state.TryGetPendingFastMesh(input.Snapshot, meshIndex, out var cachedFast) ? cachedFast : null,
            input.EffectiveFogMode,
            input.Uses2DRenderer,
            prepToken: prepToken,
            materialMeshIndex: acc.BuiltMaterialMeshIndex,
            activatedItems: input.ActivatedItems);

        acc.NextIndex = selection.NextIndex;
        acc.ConsumedUrgentUpgrades = selection.ConsumedUrgentMeshUpgrades;
        if (selection.HasMore)
        {
            Volatile.Write(ref acc.HasMoreAfterWave, 1);
        }

        return selection;
    }

    private static Scene3DShaderMaterialPrepWork[] OrderWaveMaterialsByBundle(
        Scene3DShaderAssetSession session,
        List<Scene3DShaderMaterialPrepWork> waveMaterials)
    {
        if (waveMaterials.Count == 0) return Array.Empty<Scene3DShaderMaterialPrepWork>();
        return Scene3DShaderWavePlanner.FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
            waveMaterials,
            work => $"{Scene3DShaderWavePlanner.ResolveMaterialWaveBundleKey(session, work.Item)}|{work.Item.ShaderName ?? string.Empty}"));
    }

    private static Scene3DShaderMeshPrepWork[] OrderWaveMeshesByBundle(
        Scene3DShaderAssetSession session,
        List<Scene3DShaderMeshPrepWork> waveMeshes)
    {
        if (waveMeshes.Count == 0) return Array.Empty<Scene3DShaderMeshPrepWork>();
        return Scene3DShaderWavePlanner.FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
            waveMeshes,
            work => Scene3DShaderWavePlanner.ResolveMeshWaveBundleKey(session, work.MeshSourceFileName)));
    }

    private (Dictionary<int, Scene3DShaderMeshPrepWork> WorkByIndex, List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> BatchRequests)
        FilterWaveMeshRequests(Scene3DShaderMeshPrepWork[] orderedMeshes)
    {
        var meshWorkByIndex = new Dictionary<int, Scene3DShaderMeshPrepWork>(orderedMeshes.Length);
        var meshBatchRequests = new List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)>(orderedMeshes.Length);
        for (int i = 0; i < orderedMeshes.Length; i++)
        {
            var work = orderedMeshes[i];
            if (!work.RequiresFullAttributes && _state.FastUploadedMeshIndices.ContainsKey(work.MeshIndex))
            {
                continue;
            }

            if (meshWorkByIndex.TryAdd(work.MeshIndex, work))
            {
                meshBatchRequests.Add((work.MeshIndex, work.FallbackPayload));
            }
        }
        return (meshWorkByIndex, meshBatchRequests);
    }

    private void RunMaterialPrepStage(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderMaterialPrepWork[] orderedMaterials,
        ShaderPreviewSceneCache cache,
        int matConcurrency,
        SceneShaderUploadQueue uploadHub,
        SceneShaderWaveResults acc,
        Scene3DCameraInfo? activeCamera,
        CancellationToken prepToken)
    {
        var batchRequests = new Scene3DShaderMaterialBatchRequest[orderedMaterials.Length];
        for (int mIdx = 0; mIdx < orderedMaterials.Length; mIdx++)
        {
            var work = orderedMaterials[mIdx];
            batchRequests[mIdx] = new Scene3DShaderMaterialBatchRequest(mIdx, work.Item, work.PrepareOptions);
        }

        session.TryPrepareMaterialBatch(
            snapshot,
            batchRequests,
            cache,
            onMaterialCompleted: (reqIdx, prepared, error) =>
            {
                var work = orderedMaterials[reqIdx];
                if (error != null)
                {
                    if (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(error))
                    {
                        Volatile.Write(ref acc.FatalDeviceError, error.Message);
                        acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                        return;
                    }

                    logWarning(
                        $"mat:{work.MaterialKey}",
                        error.Message,
                        $"Real shader unavailable for material '{work.Item.MaterialName}': {error.Message}");
                    var state = error is Scene3DMaterialTextureException
                        ? Scene3DShaderAssetState.InvalidTexture
                        : Scene3DShaderAssetState.Unsupported;
                    acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                    return;
                }

                if (prepared == null)
                {
                    if (ShouldLogPreparedNullWarning(session, work.Item, work.MaterialKey))
                    {
                        logWarning(
                            $"mat:{work.MaterialKey}",
                            "prepared-null",
                            $"Real shader preparation returned no executable scene for material '{work.Item.MaterialName}' (shader '{work.Item.ShaderName}').");
                    }
                    acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                    return;
                }

                uploadHub.StagePreparedMaterial(work, prepared);
            },
            cancellationToken: prepToken,
            maxDegreeOfParallelism: matConcurrency,
            shouldStop: () => Volatile.Read(ref acc.FatalDeviceError) != null,
            activeCamera: activeCamera);
    }

    private void RunMeshPrepStage(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<int, Scene3DShaderMeshPrepWork> meshWorkByIndex,
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        int meshConcurrency,
        SceneShaderUploadQueue uploadHub,
        SceneShaderWaveResults acc,
        CancellationToken prepToken)
    {
        using var terrainCacheScope = session.BeginTerrainDataCacheScope();
        var stagedMeshIndices = new ConcurrentDictionary<int, byte>();
        try
        {
            _ = session.PrepareSplitMeshesBatch(
                snapshot,
                meshBatchRequests,
                prepToken,
                maxDegreeOfParallelism: meshConcurrency,
                onMeshPrepared: (meshIndex, preparedMesh) =>
                {
                    if (Volatile.Read(ref acc.FatalDeviceError) != null) return;
                    if (stagedMeshIndices.TryAdd(meshIndex, 0) && meshWorkByIndex.TryGetValue(meshIndex, out var work))
                    {
                        uploadHub.StagePreparedMesh(work, preparedMesh);
                    }
                },
                onSharedGroupPrepared: sharedGroup =>
                {
                    if (Volatile.Read(ref acc.FatalDeviceError) != null)
                    {
                        sharedGroup.Dispose();
                        return;
                    }
                    for (int s = 0; s < sharedGroup.Slices.Length; s++)
                    {
                        stagedMeshIndices.TryAdd(sharedGroup.Slices[s].MeshKey, 0);
                    }
                    uploadHub.RegisterSharedMeshGroup(sharedGroup);
                },
                retainResultMap: false);

            if (Volatile.Read(ref acc.FatalDeviceError) == null)
            {
                MarkUnstagedMeshesUnavailable(meshBatchRequests, stagedMeshIndices, acc);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
        {
            Volatile.Write(ref acc.FatalDeviceError, ex.Message);
            MarkUnstagedMeshesUnavailable(meshBatchRequests, stagedMeshIndices, acc);
        }
        catch (Exception batchEx)
        {
            logWarning("mesh-batch-fallback", batchEx.Message,
                $"Split mesh batch prep fell back to per-mesh recovery: {batchEx.Message}");
            RecoverSplitMeshesIndividually(session, snapshot, meshWorkByIndex, meshBatchRequests, stagedMeshIndices, uploadHub, acc, prepToken);
        }
    }

    private static void MarkUnstagedMeshesUnavailable(
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        ConcurrentDictionary<int, byte> stagedMeshIndices,
        SceneShaderWaveResults acc)
    {
        for (int i = 0; i < meshBatchRequests.Count; i++)
        {
            int meshIndex = meshBatchRequests[i].MeshIndex;
            if (!stagedMeshIndices.ContainsKey(meshIndex))
            {
                acc.UnavailableMeshes.Add(meshIndex);
            }
        }
    }

    private void RecoverSplitMeshesIndividually(
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Dictionary<int, Scene3DShaderMeshPrepWork> meshWorkByIndex,
        List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> meshBatchRequests,
        ConcurrentDictionary<int, byte> stagedMeshIndices,
        SceneShaderUploadQueue uploadHub,
        SceneShaderWaveResults acc,
        CancellationToken prepToken)
    {
        for (int i = 0; i < meshBatchRequests.Count; i++)
        {
            prepToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref acc.FatalDeviceError) != null) return;

            var req = meshBatchRequests[i];
            if (stagedMeshIndices.ContainsKey(req.MeshIndex)) continue;

            var work = meshWorkByIndex[req.MeshIndex];
            try
            {
                var preparedMesh = session.TryPrepareSplitMesh(snapshot, req.MeshIndex, req.FallbackPayload, prepToken);
                if (preparedMesh == null)
                {
                    acc.UnavailableMeshes.Add(req.MeshIndex);
                    continue;
                }

                if (stagedMeshIndices.TryAdd(req.MeshIndex, 0))
                {
                    uploadHub.StagePreparedMesh(work, preparedMesh);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                Volatile.Write(ref acc.FatalDeviceError, ex.Message);
                acc.UnavailableMeshes.Add(req.MeshIndex);
                return;
            }
            catch (Exception ex)
            {
                logWarning($"mesh:{req.MeshIndex}", ex.Message,
                    $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                acc.UnavailableMeshes.Add(req.MeshIndex);
            }
        }
    }

    private static bool ShouldLogPreparedNullWarning(Scene3DShaderAssetSession session, Scene3DRenderItem item, int materialKey)
    {
        if ((item.MaterialPathId == 0 && item.TerrainDataId.Length == 0) || session.IsDisposed)
        {
            return false;
        }

        string failureKey = Scene3DLoading.Scene3DShaderOutcomeTracker.BuildMaterialFailureKey(item);
        string materialSlotKey = $"mat:{materialKey}";
        string? materialPrefix = item.MaterialPathId != 0
            ? $"{item.MaterialSourceFileName}#{item.MaterialPathId}"
            : null;
        string? materialWarningPrefix = materialPrefix != null ? $"{materialPrefix}:" : null;
        string? materialWarningKey = materialPrefix != null && !string.IsNullOrEmpty(item.MaterialName)
            ? $"{materialPrefix}:{item.MaterialName}"
            : null;

        var diagnostics = session.GetSessionDiagnostics();
        for (int i = 0; i < diagnostics.Count; i++)
        {
            var diag = diagnostics[i];
            if (diag.Category == "missing-material"
                && (string.Equals(diag.Key, failureKey, StringComparison.Ordinal)
                    || string.Equals(diag.Key, materialSlotKey, StringComparison.Ordinal)))
            {
                return false;
            }
            if (diag.Category == "missing-shader"
                && (string.Equals(diag.Key, failureKey, StringComparison.Ordinal)
                    || string.Equals(diag.Key, materialSlotKey, StringComparison.Ordinal)
                    || (materialPrefix != null && string.Equals(diag.Key, materialPrefix, StringComparison.Ordinal))
                    || (materialWarningKey != null && string.Equals(diag.Key, materialWarningKey, StringComparison.Ordinal))
                    || (materialWarningPrefix != null && diag.Key.StartsWith(materialWarningPrefix, StringComparison.Ordinal))))
            {
                return false;
            }
            if (diag.Category == "unsupported-unity-version")
            {
                if (string.Equals(diag.Key, failureKey, StringComparison.Ordinal)
                    || string.Equals(diag.Key, materialSlotKey, StringComparison.Ordinal)
                    || (materialPrefix != null && string.Equals(diag.Key, materialPrefix, StringComparison.Ordinal))
                    || (materialWarningKey != null && string.Equals(diag.Key, materialWarningKey, StringComparison.Ordinal))
                    || (materialWarningPrefix != null && diag.Key.StartsWith(materialWarningPrefix, StringComparison.Ordinal)))
                {
                    return false;
                }
                continue;
            }
            if (!string.IsNullOrEmpty(item.ShaderName)
                && !string.IsNullOrEmpty(item.MaterialName)
                && diag.Category != "missing-material"
                && diag.Category != "missing-shader"
                && string.Equals(diag.Key, item.ShaderName, StringComparison.Ordinal)
                && diag.Message.Contains($" on '{item.MaterialName}':", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

}
