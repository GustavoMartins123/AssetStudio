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
        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? toFlush = null;
        lock (_matBatchLock)
        {
            _pendingMaterialUploads.Add((work, prepared));
            if (_pendingMaterialUploads.Count >= Scene3DShaderViewSessionState.MaterialUploadBatchSize)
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
        int permitReleased = 0;
        void ReleasePermitOnce(bool clearBatch)
        {
            if (Interlocked.Exchange(ref permitReleased, 1) == 0)
            {
                if (clearBatch) batch.Clear();
                try { _materialUploadBackpressure.Release(); } catch (ObjectDisposedException) { }
            }
        }

        Task uploadTask;
        try
        {
            uploadTask = _worker.EnqueueUploadAsync(renderer =>
            {
                try
                {
                    UploadMaterialBatchOnWorker(renderer, batch);
                }
                finally
                {
                    batch.Clear();
                    ReleasePermitOnce(clearBatch: false);
                }
            }, _prepToken);
        }
        catch
        {
            ReleasePermitOnce(clearBatch: true);
            throw;
        }

        if (uploadTask.IsCompleted)
        {
            ReleasePermitOnce(clearBatch: true);
        }
        else
        {
            _ = uploadTask.ContinueWith(
                static (_, state) => ((Action<bool>)state!)(true),
                (Action<bool>)ReleasePermitOnce,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return uploadTask;
    }

    private void UploadMaterialBatchOnWorker(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
    {
        for (int b = 0; b < batch.Count; b++)
        {
            EnsureCurrent();
            if (Volatile.Read(ref _acc.FatalDeviceError) != null) return;

            var (work, prepared) = batch[b];
            try
            {
                renderer.AddMaterial(work.MaterialKey, prepared.Scene);
                _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(
                    work.MaterialKey, Scene3DShaderAssetState.Ready, prepared.IsAnimated, prepared.RequiresFullMeshAttributes));
                if (prepared.RequiresFullMeshAttributes)
                {
                    Volatile.Write(ref _acc.HasMoreAfterWave, 1);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                Volatile.Write(ref _acc.FatalDeviceError, ex.Message);
                _acc.MaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                return;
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
