#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneAssetStreamer(SceneStreamState _state, ISceneStreamHost _host, SceneTextureStreamer textures)
{
    private readonly object _activeSyncTasksLock = new();
    private readonly HashSet<Task> _activeSyncTasks = new();
    private readonly object _evictionLock = new();
    private readonly HashSet<int> _pendingEvictedTextures = new();
    private bool _pendingInvalidateAllTextures;

    internal void InvalidateCompletedTextures(IReadOnlyCollection<int>? textureIndices = null)
    {
        lock (_evictionLock)
        {
            if (textureIndices == null || textureIndices.Count == 0)
            {
                _pendingInvalidateAllTextures = true;
                _pendingEvictedTextures.Clear();
                return;
            }

            if (_pendingInvalidateAllTextures)
            {
                return;
            }

            foreach (int idx in textureIndices)
            {
                if (idx >= 0)
                {
                    _pendingEvictedTextures.Add(idx);
                }
            }
        }
    }

    private bool DrainPendingEvictions(
        HashSet<int> completedPreview,
        HashSet<int> completedFullRes,
        HashSet<int> deferredPreviewOnly)
    {
        lock (_evictionLock)
        {
            if (_pendingInvalidateAllTextures)
            {
                _pendingInvalidateAllTextures = false;
                _pendingEvictedTextures.Clear();
                completedPreview.Clear();
                completedFullRes.Clear();
                deferredPreviewOnly.Clear();
                return true;
            }

            if (_pendingEvictedTextures.Count == 0)
            {
                return false;
            }

            foreach (int idx in _pendingEvictedTextures)
            {
                completedPreview.Remove(idx);
                completedFullRes.Remove(idx);
                deferredPreviewOnly.Remove(idx);
            }
            _pendingEvictedTextures.Clear();
            return true;
        }
    }

    internal Task DrainAsync()
    {
        Task[] pending;
        lock (_activeSyncTasksLock)
        {
            if (_activeSyncTasks.Count == 0)
            {
                return Task.CompletedTask;
            }
            pending = new Task[_activeSyncTasks.Count];
            _activeSyncTasks.CopyTo(pending);
        }
        return Task.WhenAll(pending);
    }

    private void TrackSyncTask(Task task)
    {
        lock (_activeSyncTasksLock)
        {
            _activeSyncTasks.Add(task);
        }
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var owner = (SceneAssetStreamer)state!;
                lock (owner._activeSyncTasksLock)
                {
                    owner._activeSyncTasks.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private bool IsExecutionTokenCurrent(ExecutionContextToken captured)
    {
        if (captured.IsEmpty)
        {
            return true;
        }

        var current = _host.CaptureExecutionContextToken();
        if (current.IsEmpty)
        {
            return false;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, current)
            : ExecutionContextValidator.IsSessionCurrent(captured, current);
    }

    public async Task StreamScenePreviewAssetsAsync(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        bool streamMeshes,
        CancellationToken token,
        CancellationTokenSource ownedCts)
    {
        var activity = _state.Current;
        if (_state.IsSuspendedForHiddenTab
            || token.IsCancellationRequested
            || !ReferenceEquals(Volatile.Read(ref activity.Source), ownedCts))
        {
            _state.ReleasePreviewCtsIfCurrent(ownedCts);
            return;
        }

        var capturedToken = _host.CaptureExecutionContextToken();
        var generation = activity.Generation;
        Interlocked.Increment(ref activity.Assets);
        try
        {
            int totalMeshes = snapshot.UniqueMeshCount;
            int totalTextures = snapshot.UniqueTextures.Count;
            int loadedTexCount = 0;
            var deferred = _host.DeferScene3DInspectionAssets(snapshot, streamMeshes);

            await Task.Run(() =>
            {
                if (streamMeshes && totalMeshes > 0 && !deferred.Meshes)
                {
                    StreamSceneUniqueMeshesStage(snapshot, title, cacheSuffix, activity, token, capturedToken);
                }

                if (totalTextures == 0
                    || deferred.Textures
                    || !_state.IsCurrent(generation, token)
                    || !IsExecutionTokenCurrent(capturedToken))
                {
                    return;
                }

                loadedTexCount = StreamSnapshotTexturesWithReprioritization(
                    snapshot,
                    title,
                    cacheSuffix,
                    generation,
                    token,
                    capturedToken);
            }, token);

            if (_state.IsCurrent(generation, token)
                && !_host.IsClosingOrClosed
                && IsExecutionTokenCurrent(capturedToken)
                && _host.IsSceneModeActive
                && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
            {
                _host.PostToUi(() =>
                {
                    if (_state.IsCurrent(generation, token)
                        && !_host.IsClosingOrClosed
                        && IsExecutionTokenCurrent(capturedToken)
                        && _host.IsSceneModeActive
                        && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                    {
                        string texturesSummary = deferred.Textures ? "" : $", {loadedTexCount:N0}/{totalTextures:N0} texture(s)";
                        _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s) ({snapshot.UniqueMeshCount:N0} unique mesh(es){texturesSummary}), {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scene 3D preview streaming error for '{title}': {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref activity.Assets);
            _state.ReleasePreviewCtsIfCurrent(ownedCts);
        }
    }

    private int StreamSnapshotTexturesWithReprioritization(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        long generation,
        CancellationToken sessionToken,
        ExecutionContextToken capturedToken)
    {
        int totalTextures = snapshot.UniqueTextures.Count;
        var completedPreview = new HashSet<int>();
        var completedFullRes = new HashSet<int>();
        var deferredPreviewOnly = new HashSet<int>();
        var terminalFailed = new HashSet<int>();
        int lastLoaded = 0;

        while (!sessionToken.IsCancellationRequested
            && _state.IsCurrent(generation, sessionToken)
            && !_state.IsSuspendedForHiddenTab
            && IsExecutionTokenCurrent(capturedToken))
        {
            DrainPendingEvictions(completedPreview, completedFullRes, deferredPreviewOnly);
            using var batchCts = _state.CreateLinkedBatchCts(sessionToken);
            var batchToken = batchCts.Token;
            var residencySelector = _state.CreateTextureResidencySelector(snapshot);
            var upgradeFilter = _state.CreateFullResTextureUpgradeFilter(snapshot);
            int beforeProgress = completedPreview.Count + completedFullRes.Count + deferredPreviewOnly.Count + terminalFailed.Count;

            try
            {
                int count = textures.StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => !_state.IsCurrent(generation, sessionToken)
                        || _state.IsSuspendedForHiddenTab
                        || sessionToken.IsCancellationRequested
                        || !IsExecutionTokenCurrent(capturedToken),
                    shouldReprioritize: () => batchToken.IsCancellationRequested && !sessionToken.IsCancellationRequested,
                    cancellationToken: sessionToken,
                    textureIndexFilter: (completedFullRes.Count > 0 || deferredPreviewOnly.Count > 0 || terminalFailed.Count > 0)
                        ? idx => !completedFullRes.Contains(idx) && !deferredPreviewOnly.Contains(idx) && !terminalFailed.Contains(idx)
                        : null,
                    residencySignalSelector: residencySelector,
                    enableProgressiveFullResUpgrade: true,
                    fullResUpgradeFilter: upgradeFilter,
                    onTextureCompleted: idx => completedPreview.Add(idx),
                    onTextureFullResCompleted: idx => completedFullRes.Add(idx),
                    onTextureTerminalFailed: idx => terminalFailed.Add(idx),
                    onTextureFullResDeferred: idx => deferredPreviewOnly.Add(idx),
                    onProgress: (_, _) =>
                    {
                        int cumulative = completedPreview.Count;
                        lastLoaded = cumulative;
                        _host.PostToUi(() =>
                        {
                            if (_state.IsCurrent(generation, sessionToken)
                                && !_host.IsClosingOrClosed
                                && IsExecutionTokenCurrent(capturedToken)
                                && _host.IsSceneModeActive
                                && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                            {
                                _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), {snapshot.UniqueMeshCount:N0} mesh(es), textures {cumulative:N0}/{totalTextures:N0}...");
                            }
                        }, Scene3DUiDispatchPriority.Background);
                    });

                lastLoaded = Math.Max(completedPreview.Count, count);
                bool hadNewEvictions = DrainPendingEvictions(completedPreview, completedFullRes, deferredPreviewOnly);
                int doneOrFailed = completedFullRes.Count + deferredPreviewOnly.Count + terminalFailed.Count;
                int afterProgress = completedPreview.Count + doneOrFailed;
                if ((!hadNewEvictions && !batchToken.IsCancellationRequested)
                    || sessionToken.IsCancellationRequested
                    || _state.IsSuspendedForHiddenTab
                    || doneOrFailed >= totalTextures)
                {
                    break;
                }
                if (!hadNewEvictions && afterProgress == beforeProgress)
                {
                    sessionToken.WaitHandle.WaitOne(16);
                    continue;
                }
            }
            catch (OperationCanceledException) when (!sessionToken.IsCancellationRequested && !_state.IsSuspendedForHiddenTab && _state.IsCurrent(generation, sessionToken))
            {
                bool hadNewEvictions = DrainPendingEvictions(completedPreview, completedFullRes, deferredPreviewOnly);
                int doneOrFailed = completedFullRes.Count + deferredPreviewOnly.Count + terminalFailed.Count;
                int afterProgress = completedPreview.Count + doneOrFailed;
                if (doneOrFailed >= totalTextures)
                {
                    break;
                }
                if (!hadNewEvictions && afterProgress == beforeProgress)
                {
                    sessionToken.WaitHandle.WaitOne(16);
                    continue;
                }
            }
        }

        return lastLoaded;
    }

    private void StreamSceneUniqueMeshesStage(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        SceneStreamState.Activity activity,
        CancellationToken token,
        ExecutionContextToken capturedToken)
    {
        var generation = activity.Generation;
        if (!_state.IsCurrent(generation, token) || !IsExecutionTokenCurrent(capturedToken)) return;
        Interlocked.Increment(ref activity.Meshes);
        try
        {
            var streamedMeshIndices = new HashSet<int>();
            var attemptedOrFailedMeshIndices = new HashSet<int>();
            int totalMeshes = snapshot.UniqueMeshCount;

            while (!token.IsCancellationRequested
                && _state.IsCurrent(generation, token)
                && !_state.IsSuspendedForHiddenTab
                && IsExecutionTokenCurrent(capturedToken))
            {
                using var batchCts = _state.CreateLinkedBatchCts(token);
                var batchToken = batchCts.Token;
                var residencySelector = _state.CreateMeshResidencySelector(snapshot);
                int beforeCount = streamedMeshIndices.Count + attemptedOrFailedMeshIndices.Count;
                try
                {
                    Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                        mainAssetsManager: _host.AssetsManager,
                        snapshot: snapshot,
                        resolveDiskPathByFileName: _host.ResolveDiskPath,
                        onMeshBatch: batch =>
                        {
                            for (int i = 0; i < batch.Count; i++)
                            {
                                streamedMeshIndices.Add(batch[i].MeshIndex);
                            }
                            if (_state.IsCurrent(generation, token) && IsExecutionTokenCurrent(capturedToken))
                            {
                                _host.ApplyScene3DMeshBatch(snapshot, batch);
                            }
                        },
                        getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                        onProgress: (_, total) =>
                        {
                            int done = streamedMeshIndices.Count;
                            int effectiveTotal = Math.Max(total, done);
                            _host.PostToUi(() =>
                            {
                                if (_state.IsCurrent(generation, token)
                                    && !_host.IsClosingOrClosed
                                    && IsExecutionTokenCurrent(capturedToken)
                                    && _host.IsSceneModeActive
                                    && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                                {
                                    _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), meshes {done:N0}/{effectiveTotal:N0}...");
                                }
                            }, Scene3DUiDispatchPriority.Background);
                        },
                        cancellationToken: token,
                        meshIndexFilter: (streamedMeshIndices.Count > 0 || attemptedOrFailedMeshIndices.Count > 0)
                            ? idx => !streamedMeshIndices.Contains(idx) && !attemptedOrFailedMeshIndices.Contains(idx)
                            : null,
                        residencySignalSelector: residencySelector,
                        shouldCancel: () => !_state.IsCurrent(generation, token)
                            || _state.IsSuspendedForHiddenTab
                            || !IsExecutionTokenCurrent(capturedToken),
                        shouldReprioritize: () => batchToken.IsCancellationRequested && !token.IsCancellationRequested,
                        onMeshAttempted: idx => attemptedOrFailedMeshIndices.Add(idx));

                    int afterCount = streamedMeshIndices.Count + attemptedOrFailedMeshIndices.Count;
                    if (!batchToken.IsCancellationRequested
                        || token.IsCancellationRequested
                        || _state.IsSuspendedForHiddenTab
                        || afterCount >= totalMeshes)
                    {
                        break;
                    }
                    if (afterCount == beforeCount)
                    {
                        token.WaitHandle.WaitOne(16);
                        continue;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && !_state.IsSuspendedForHiddenTab && _state.IsCurrent(generation, token))
                {
                    int afterCount = streamedMeshIndices.Count + attemptedOrFailedMeshIndices.Count;
                    if (afterCount >= totalMeshes)
                    {
                        break;
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref activity.Meshes);
            if (!_host.IsClosingOrClosed && _state.IsCurrent(generation, token) && IsExecutionTokenCurrent(capturedToken))
            {
                _host.OnScene3DMeshStreamingCompleted(snapshot);
            }
        }
    }

    public void RequestGlFallbackSync(Scene3DPreviewSnapshot snapshot, bool needMeshes, bool needTextures)
    {
        if (snapshot == null || (!needMeshes && !needTextures)) return;
        if (_host.IsClosingOrClosed || !_host.IsViewportAvailable || _state.IsSuspendedForHiddenTab)
        {
            _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, needMeshes, needTextures, false);
            return;
        }

        if (needMeshes) StartGlSync(snapshot, meshes: true);
        if (needTextures) StartGlSync(snapshot, meshes: false);
    }

    private void StartGlSync(Scene3DPreviewSnapshot snapshot, bool meshes)
    {
        var capturedToken = _host.CaptureExecutionContextToken();
        var slot = meshes ? _state.MeshSync : _state.TextureSync;
        var request = slot.Begin(snapshot, success =>
        {
            if (!_host.IsClosingOrClosed && IsExecutionTokenCurrent(capturedToken))
            {
                _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, meshes, !meshes, success);
            }
        });
        if (!request.TryAddWorkerRef())
        {
            return;
        }
        var token = request.Token;
        var task = Task.Run(() =>
        {
            bool completed = false;
            try
            {
                token.ThrowIfCancellationRequested();
                if (meshes && snapshot.UniqueMeshCount > 0 && !_state.IsSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken))
                {
                    Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                        mainAssetsManager: _host.AssetsManager,
                        snapshot: snapshot,
                        resolveDiskPathByFileName: _host.ResolveDiskPath,
                        onMeshBatch: batch =>
                        {
                            if (!token.IsCancellationRequested && !_state.IsSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken))
                            {
                                _host.ApplyScene3DMeshBatch(snapshot, batch, forceGlUpload: true);
                            }
                        },
                        getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                        cancellationToken: token,
                        residencySignalSelector: _state.CreateMeshResidencySelector(snapshot));
                }
                else if (!meshes && snapshot.UniqueTextureCount > 0 && !_state.IsSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken))
                {
                    textures.StreamSnapshotTexturesToGpu(
                        snapshot,
                        () => token.IsCancellationRequested || _state.IsSuspendedForHiddenTab || !IsExecutionTokenCurrent(capturedToken),
                        forceGlUpload: true,
                        cancellationToken: token,
                        residencySignalSelector: _state.CreateTextureResidencySelector(snapshot));
                }
                completed = !token.IsCancellationRequested && !_state.IsSuspendedForHiddenTab && IsExecutionTokenCurrent(capturedToken);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Scene 3D OpenGL {(meshes ? "mesh" : "texture")} sync error: {ex.Message}");
            }
            finally
            {
                slot.Complete(request, completed);
                request.ReleaseWorkerRef();
            }
        });
        TrackSyncTask(task);
    }
}
