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
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneShaderUploadQueue : IAsyncDisposable
{
    private readonly Scene3DShaderViewSessionState _state;
    private readonly Action<string, string, string> _logWarning;
    private readonly int _generation;
    private readonly Scene3DShaderViewWorker _worker;
    private readonly Scene3DPreviewSnapshot _snapshot;
    private readonly bool _retainCpuOccluders;
    private readonly SceneShaderWaveResults _acc;
    private readonly CancellationToken _prepToken;

    private readonly object _uploadTasksLock = new();
    private readonly List<Task> _uploadTasks = new();
    private readonly object _matBatchLock = new();
    private readonly List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> _pendingMaterialUploads = new(Scene3DShaderViewSessionState.MaterialUploadBatchSize);
    private readonly object _meshBatchLock = new();
    private readonly List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)> _pendingMeshUploads = new(Scene3DShaderViewSessionState.MeshUploadBatchSize);
    private readonly SemaphoreSlim _materialUploadBackpressure = new(
        Scene3DShaderViewSessionState.MaxInFlightMaterialBatches,
        Scene3DShaderViewSessionState.MaxInFlightMaterialBatches);
    private int _stagedMaterialCount;
    private const int FastFirstFrameMaterialFlushCount = 4;
    private static readonly WorkloadDescriptor ShaderPrewarmWorkload = new(
        WorkloadKind.GpuBound,
        WorkloadPriority.Normal,
        Source: "SceneShaderUploadQueue.Prewarm");

    public SceneShaderUploadQueue(
        Scene3DShaderViewSessionState state,
        Action<string, string, string> logWarning,
        int generation,
        Scene3DShaderViewWorker worker,
        Scene3DPreviewSnapshot snapshot,
        bool retainCpuOccluders,
        SceneShaderWaveResults acc,
        CancellationToken prepToken)
    {
        _state = state;
        _logWarning = logWarning;
        _generation = generation;
        _worker = worker;
        _snapshot = snapshot;
        _retainCpuOccluders = retainCpuOccluders;
        _acc = acc;
        _prepToken = prepToken;
    }

    public void StagePreparedMaterial(Scene3DShaderMaterialPrepWork work, PreparedScene3DShaderMaterial prepared)
    {
        using (GlobalWorkloadCoordinator.Default.AcquireLease(ShaderPrewarmWorkload, _prepToken))
        {
            PrewarmMaterialShaderArtifacts(prepared.Scene, _worker, _prepToken);
        }

        int stagedIndex = Interlocked.Increment(ref _stagedMaterialCount);
        int flushThreshold = stagedIndex <= FastFirstFrameMaterialFlushCount
            ? 1
            : Scene3DShaderViewSessionState.MaterialUploadBatchSize;

        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? toFlush = null;
        lock (_matBatchLock)
        {
            _pendingMaterialUploads.Add((work, prepared));
            if (_pendingMaterialUploads.Count >= flushThreshold)
            {
                toFlush = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(_pendingMaterialUploads);
                _pendingMaterialUploads.Clear();
            }
        }

        if (toFlush != null)
        {
            FlushMaterialBatchWithBackpressure(toFlush);
        }
    }

    private static void PrewarmMaterialShaderArtifacts(
        ShaderPreviewScene scene,
        Scene3DShaderViewWorker worker,
        CancellationToken prepToken)
    {
        prepToken.ThrowIfCancellationRequested();
        if (scene == null)
        {
            return;
        }

        var backend = worker.ActiveBackendKind;
        var vkProfile = backend == ShaderPreviewBackendKind.Vulkan ? worker.VulkanTargetProfile : null;
        var glProfile = backend == ShaderPreviewBackendKind.OpenGL ? worker.OpenGlTargetProfile : null;
        bool prewarmedAny = false;

        try
        {
            if (scene.Operations != null)
            {
                for (int i = 0; i < scene.Operations.Count; i++)
                {
                    prepToken.ThrowIfCancellationRequested();
                    if (scene.Operations[i] is ShaderPreviewDraw draw)
                    {
                        prewarmedAny |= PrewarmDrawArtifacts(draw, vkProfile, glProfile);
                    }
                }
            }

            if (scene.ShadowCasterDraw is { } shadowDraw)
            {
                prepToken.ThrowIfCancellationRequested();
                prewarmedAny |= PrewarmDrawArtifacts(shadowDraw, vkProfile, glProfile);
            }
            if (scene.ForwardAddDraw is { } addDraw)
            {
                prepToken.ThrowIfCancellationRequested();
                prewarmedAny |= PrewarmDrawArtifacts(addDraw, vkProfile, glProfile);
            }
            if (scene.HdrpDepthDraw is { } hdrpDepth)
            {
                prepToken.ThrowIfCancellationRequested();
                prewarmedAny |= PrewarmDrawArtifacts(hdrpDepth, vkProfile, glProfile);
            }
            if (scene.HdrpDistortionDraw is { } hdrpDist)
            {
                prepToken.ThrowIfCancellationRequested();
                prewarmedAny |= PrewarmDrawArtifacts(hdrpDist, vkProfile, glProfile);
            }
            if (scene.UrpDepthNormalsDraw is { } urpDn)
            {
                prepToken.ThrowIfCancellationRequested();
                prewarmedAny |= PrewarmDrawArtifacts(urpDn, vkProfile, glProfile);
            }

            D3D11ShaderPreviewRenderer.SceneRenderer.PrewarmMaterialBindingPlans(scene, prepToken);
            if (prewarmedAny)
            {
                ShaderArtifactShareHub.Default.Telemetry.RecordAsyncCompile();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = ex;
        }
    }

    private static bool PrewarmDrawArtifacts(
        ShaderPreviewDraw draw,
        VulkanShaderTargetProfile? vkProfile,
        GlslTargetProfile? glProfile)
    {
        bool any = false;
        any |= PrewarmPassArtifacts(draw.Pass, vkProfile, glProfile, isInstanced: false);
        if (draw.InstancedPass is { } instPass)
        {
            any |= PrewarmPassArtifacts(instPass, vkProfile, glProfile, isInstanced: true);
        }
        return any;
    }

    private static bool PrewarmPassArtifacts(
        LegacyShaderPreviewPass pass,
        VulkanShaderTargetProfile? vkProfile,
        GlslTargetProfile? glProfile,
        bool isInstanced)
    {
        var vertexStage = isInstanced
            ? D3D11ShaderPreviewRenderer.SceneRenderer.TryExpandInstancedStageBytecodeCore(pass.Vertex)
            : pass.Vertex;
        var fragmentStage = isInstanced
            ? D3D11ShaderPreviewRenderer.SceneRenderer.TryExpandInstancedStageBytecodeCore(pass.Fragment)
            : pass.Fragment;
        var geometryStage = pass.Geometry != null
            ? (isInstanced
                ? D3D11ShaderPreviewRenderer.SceneRenderer.TryExpandInstancedStageBytecodeCore(pass.Geometry)
                : pass.Geometry)
            : null;

        bool any = false;
        any |= PrewarmStageArtifacts(vertexStage, ShaderPreviewProgramKind.Vertex, vkProfile);
        any |= PrewarmStageArtifacts(fragmentStage, ShaderPreviewProgramKind.Pixel, vkProfile);
        if (geometryStage != null)
        {
            any |= PrewarmStageArtifacts(geometryStage, ShaderPreviewProgramKind.Geometry, vkProfile);
        }
        if (pass.Hull != null)
        {
            any |= PrewarmStageArtifacts(pass.Hull, ShaderPreviewProgramKind.Hull, vkProfile);
        }
        if (pass.Domain != null)
        {
            any |= PrewarmStageArtifacts(pass.Domain, ShaderPreviewProgramKind.Domain, vkProfile);
        }

        if (glProfile != null)
        {
            try
            {
                if (vertexStage.Bytecode.Length > 0 && VulkanShaderFormatDetector.Detect(vertexStage.Bytecode) == PreviewShaderIrFormat.Dxbc)
                {
                    _ = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                        vertexStage.Bytecode,
                        fragmentStage.Bytecode.Length > 0 ? fragmentStage.Bytecode : null,
                        glProfile,
                        geometryStage?.Bytecode,
                        pass.Hull?.Bytecode,
                        pass.Domain?.Bytecode,
                        SharedFragmentTextures: fragmentStage.SharedTextures));
                    any = true;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _ = ex;
            }
        }

        return any;
    }

    private static bool PrewarmStageArtifacts(
        ShaderPreviewStage stage,
        ShaderPreviewProgramKind stageKind,
        VulkanShaderTargetProfile? vkProfile)
    {
        var bytecode = stage.Bytecode;
        if (bytecode == null || bytecode.Length == 0)
        {
            return false;
        }

        var format = VulkanShaderFormatDetector.Detect(bytecode);
        var hub = ShaderArtifactShareHub.Default;
        var digest = ShaderContentDigest.Compute(bytecode);
        try
        {
            if (format == PreviewShaderIrFormat.Dxbc)
            {
                var program = DxbcProgramCache.GetOrParse(hub, bytecode, digest);
                if (vkProfile is { } profile)
                {
                    _ = VulkanDxbcToSpirVTranslator.Translate(program, profile);
                }
                return true;
            }
            if (format == PreviewShaderIrFormat.Dxil)
            {
                _ = VulkanShaderArtifactCache.GetOrParseDxil(hub, bytecode, allowNonRasterStages: stageKind == ShaderPreviewProgramKind.Compute, digest);
                return true;
            }
            if (format == PreviewShaderIrFormat.SpirV)
            {
                _ = VulkanShaderArtifactCache.GetOrValidateSpirV(hub, bytecode, digest);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = ex;
        }

        return false;
    }

    public void StagePreparedMesh(Scene3DShaderMeshPrepWork work, PreparedScene3DShaderMesh preparedMesh)
    {
        List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? toFlush = null;
        lock (_meshBatchLock)
        {
            _pendingMeshUploads.Add((work, preparedMesh));
            if (_pendingMeshUploads.Count >= Scene3DShaderViewSessionState.MeshUploadBatchSize)
            {
                toFlush = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(_pendingMeshUploads);
                _pendingMeshUploads.Clear();
            }
        }

        if (toFlush != null)
        {
            RegisterUploadTask(EnqueueMeshBatchAsync(toFlush));
        }
    }

    public void RegisterSharedMeshGroup(PreparedSharedScene3DShaderMeshGroup sharedGroup)
    {
        RegisterUploadTask(EnqueueSharedMeshGroupAsync(sharedGroup));
    }

    public async Task FlushAndAwaitAllAsync()
    {
        if (Volatile.Read(ref _acc.FatalDeviceError) == null)
        {
            List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? finalMatBatch = null;
            lock (_matBatchLock)
            {
                if (_pendingMaterialUploads.Count > 0)
                {
                    finalMatBatch = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(_pendingMaterialUploads);
                    _pendingMaterialUploads.Clear();
                }
            }
            if (finalMatBatch != null)
            {
                await FlushMaterialBatchWithBackpressureAsync(finalMatBatch).ConfigureAwait(false);
            }

            List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? finalMeshBatch = null;
            lock (_meshBatchLock)
            {
                if (_pendingMeshUploads.Count > 0)
                {
                    finalMeshBatch = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(_pendingMeshUploads);
                    _pendingMeshUploads.Clear();
                }
            }
            if (finalMeshBatch != null)
            {
                RegisterUploadTask(EnqueueMeshBatchAsync(finalMeshBatch));
            }
        }
        else
        {
            lock (_matBatchLock) { _pendingMaterialUploads.Clear(); }
            lock (_meshBatchLock) { _pendingMeshUploads.Clear(); }
        }

        Task[] uploadsToAwait;
        lock (_uploadTasksLock)
        {
            uploadsToAwait = _uploadTasks.Count > 0 ? _uploadTasks.ToArray() : Array.Empty<Task>();
        }
        if (uploadsToAwait.Length > 0)
        {
            try { await Task.WhenAll(uploadsToAwait).ConfigureAwait(false); }
            finally
            {
                lock (_uploadTasksLock)
                {
                    for (int i = 0; i < uploadsToAwait.Length; i++)
                    {
                        _uploadTasks.Remove(uploadsToAwait[i]);
                    }
                }
            }
        }

        _ = ShaderArtifactShareHub.Default.FlushDiskCacheAsync();
        _worker?.RequestDeferredCacheFlush();
    }

    private void RegisterUploadTask(Task uploadTask)
    {
        lock (_uploadTasksLock)
        {
            _uploadTasks.Add(uploadTask);
        }
    }

    private void FlushMaterialBatchWithBackpressure(
        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
    {
        if (Volatile.Read(ref _acc.FatalDeviceError) != null)
        {
            batch.Clear();
            return;
        }

        try
        {
            _materialUploadBackpressure.Wait(_prepToken);
        }
        catch
        {
            batch.Clear();
            throw;
        }

        if (Volatile.Read(ref _acc.FatalDeviceError) != null)
        {
            batch.Clear();
            try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
            return;
        }

        RegisterUploadTask(EnqueueMaterialBatchAsync(batch));
    }

    private async Task FlushMaterialBatchWithBackpressureAsync(
        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
    {
        if (Volatile.Read(ref _acc.FatalDeviceError) != null)
        {
            batch.Clear();
            return;
        }

        try
        {
            await _materialUploadBackpressure.WaitAsync(_prepToken).ConfigureAwait(false);
        }
        catch
        {
            batch.Clear();
            throw;
        }

        if (Volatile.Read(ref _acc.FatalDeviceError) != null)
        {
            batch.Clear();
            try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
            return;
        }

        RegisterUploadTask(EnqueueMaterialBatchAsync(batch));
    }

    private Task EnqueueMaterialBatchAsync(
        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
    {
        if (batch.Count == 0)
        {
            try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
            return Task.CompletedTask;
        }

        int remaining = batch.Count;
        void ReleasePermitWhenBatchDone()
        {
            if (Interlocked.Decrement(ref remaining) == 0)
            {
                batch.Clear();
                try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
            }
        }

        var itemTasks = new List<Task>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            var entry = batch[i];
            int itemDone = 0;
            void MarkItemDone()
            {
                if (Interlocked.Exchange(ref itemDone, 1) == 0)
                {
                    ReleasePermitWhenBatchDone();
                }
            }

            Task singleTask;
            try
            {
                singleTask = _worker.EnqueueUploadAsync(renderer =>
                {
                    try
                    {
                        UploadMaterialOnWorker(renderer, entry.Work, entry.Prepared);
                    }
                    finally
                    {
                        MarkItemDone();
                    }
                }, _prepToken);
            }
            catch
            {
                MarkItemDone();
                for (int j = i + 1; j < batch.Count; j++)
                {
                    ReleasePermitWhenBatchDone();
                }
                if (itemTasks.Count > 0)
                {
                    _ = Task.WhenAll(itemTasks);
                }
                throw;
            }

            if (singleTask.IsCompleted)
            {
                MarkItemDone();
            }
            else
            {
                _ = singleTask.ContinueWith(
                    static (_, state) => ((Action)state!)(),
                    (Action)MarkItemDone,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            itemTasks.Add(singleTask);
        }

        return itemTasks.Count == 1 ? itemTasks[0] : Task.WhenAll(itemTasks);
    }

    private void UploadMaterialOnWorker(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderMaterialPrepWork work,
        PreparedScene3DShaderMaterial prepared)
    {
        EnsureCurrent();
        if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

        try
        {
            renderer.AddMaterial(work.MaterialKey, prepared.Scene);
            _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(
                work.MaterialKey, Scene3DShaderAssetState.Ready, prepared.IsAnimated, prepared.RequiresFullMeshAttributes));
            if (prepared.RequiresFullMeshAttributes)
            {
                Volatile.Write(ref _acc.HasMoreAfterWave, 1);
            }

            int matKey = work.MaterialKey;
            _worker.EnqueuePreemptibleBackgroundCompile(
                (r, startStep, shouldYield) => r.PrecompileMaterialAuxiliaryPipelines(matKey, startStep, shouldYield),
                _prepToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
        {
            Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
            _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
        }
        catch (Exception ex)
        {
            _logWarning($"mat:{work.MaterialKey}", ex.Message,
                $"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
            var state = ex is Scene3DMaterialTextureException
                ? Scene3DShaderAssetState.InvalidTexture
                : Scene3DShaderAssetState.Unsupported;
            _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
        }
    }

    private Task EnqueueMeshBatchAsync(
        List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)> batch)
    {
        return _worker.EnqueueUploadAsync(renderer =>
        {
            try
            {
                for (int b = 0; b < batch.Count; b++)
                {
                    EnsureCurrent();
                    if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

                    var (work, preparedMesh) = batch[b];
                    try
                    {
                        SceneMeshPacking.UploadPreparedMesh(renderer, work.MeshIndex, preparedMesh);
                        if (_retainCpuOccluders && preparedMesh.Occluder is { IsValid: true } occluder)
                        {
                            _acc.Occluders.Add((work.MeshIndex, occluder));
                        }
                        var tier = preparedMesh.HasFullVertexData
                            ? Scene3DShaderMeshTier.FullReady
                            : Scene3DShaderMeshTier.CompactOnly;
                        _acc.MeshOutcomes.Add((work.MeshIndex, tier));
                        _state.RemovePendingFastMesh(_snapshot, work.MeshIndex);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
                    {
                        Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                        _acc.UnavailableMeshes.Add(work.MeshIndex);
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logWarning($"mesh:{work.MeshIndex}", ex.Message,
                            $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                        _acc.UnavailableMeshes.Add(work.MeshIndex);
                    }
                }
            }
            finally
            {
                batch.Clear();
            }
        }, _prepToken);
    }

    private async Task EnqueueSharedMeshGroupAsync(PreparedSharedScene3DShaderMeshGroup sharedGroup)
    {
        // The callback may never run if the worker is retired before dequeuing it.
        using (sharedGroup)
        {
            await _worker.EnqueueUploadAsync(renderer =>
            {
                EnsureCurrent();
                if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

                var slices = sharedGroup.Slices;
                try
                {
                    renderer.AddSharedVertexMeshSlices(
                        sharedGroup.Stream0Span,
                        sharedGroup.Stream1Span,
                        sharedGroup.Stream2Span,
                        sharedGroup.CombinedIndicesSpan,
                        slices);
                    for (int s = 0; s < slices.Length; s++)
                    {
                        int meshIdx = slices[s].MeshKey;
                        _acc.MeshOutcomes.Add((meshIdx, Scene3DShaderMeshTier.FullReady));
                        _state.RemovePendingFastMesh(_snapshot, meshIdx);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
                {
                    Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                    for (int s = 0; s < slices.Length; s++) _acc.UnavailableMeshes.Add(slices[s].MeshKey);
                }
                catch (Exception ex)
                {
                    _logWarning($"mesh-shared:{slices[0].MeshKey}", ex.Message,
                        $"Shared static-batch shader mesh upload unavailable: {ex.Message}");
                    for (int s = 0; s < slices.Length; s++) _acc.UnavailableMeshes.Add(slices[s].MeshKey);
                }
            }, _prepToken).ConfigureAwait(false);
        }
    }

    private void EnsureCurrent()
    {
        if (!_state.AcceptsWave(_generation, _snapshot, _prepToken))
            throw new OperationCanceledException(_prepToken);
    }

    public async ValueTask DisposeAsync()
    {
        // Producers have exited. Drain already submitted work even if preparation failed
        // before the last batch, so completion callbacks cannot race semaphore disposal.
        try
        {
            while (true)
            {
                Task[] pending;
                lock (_uploadTasksLock)
                {
                    if (_uploadTasks.Count == 0)
                        break;
                    pending = _uploadTasks.ToArray();
                    _uploadTasks.Clear();
                }

                await Task.WhenAll(pending).ConfigureAwait(false);
            }
        }
        finally
        {
            _materialUploadBackpressure.Dispose();
        }
    }
}
