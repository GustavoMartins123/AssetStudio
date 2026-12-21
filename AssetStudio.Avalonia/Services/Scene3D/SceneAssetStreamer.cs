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
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneAssetStreamer(SceneStreamState _state, ISceneStreamHost _host, SceneTextureStreamer textures)
{
    public async Task StreamScenePreviewAssetsAsync(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        bool streamMeshes,
        CancellationToken token,
        CancellationTokenSource ownedCts)
    {
        var activity = _state.Current;
        if (token.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref activity.Source), ownedCts))
        {
            _state.ReleasePreviewCtsIfCurrent(ownedCts);
            return;
        }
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
                    StreamSceneUniqueMeshesStage(snapshot, title, cacheSuffix, activity, token);
                }

                if (totalTextures == 0 || deferred.Textures)
                {
                    return;
                }

                loadedTexCount = textures.StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => !_state.IsCurrent(generation, token),
                    cancellationToken: token,
                    onProgress: (done, total) =>
                    {
                        loadedTexCount = done;
                        _host.PostToUi(() =>
                        {
                            if (_state.IsCurrent(generation, token) && !_host.IsClosingOrClosed && _host.IsSceneModeActive && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                            {
                                _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), {snapshot.UniqueMeshCount:N0} mesh(es), textures {done:N0}/{total:N0}...");
                            }
                        }, Scene3DUiDispatchPriority.Background);
                    });
            }, token);

            if (_state.IsCurrent(generation, token) && !_host.IsClosingOrClosed && _host.IsSceneModeActive && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
            {
                _host.PostToUi(() =>
                {
                    if (_state.IsCurrent(generation, token) && !_host.IsClosingOrClosed && _host.IsSceneModeActive && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                    {
                        string textures = deferred.Textures ? "" : $", {loadedTexCount:N0}/{totalTextures:N0} texture(s)";
                        _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s) ({snapshot.UniqueMeshCount:N0} unique mesh(es){textures}), {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).");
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

    private void StreamSceneUniqueMeshesStage(
        Scene3DPreviewSnapshot snapshot,
        string title,
        string cacheSuffix,
        SceneStreamState.Activity activity,
        CancellationToken token)
    {
        var generation = activity.Generation;
        if (!_state.IsCurrent(generation, token)) return;
        Interlocked.Increment(ref activity.Meshes);
        try
        {
            Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                mainAssetsManager: _host.AssetsManager,
                snapshot: snapshot,
                resolveDiskPathByFileName: _host.ResolveDiskPath,
                onMeshBatch: batch =>
                {
                    if (_state.IsCurrent(generation, token)) _host.ApplyScene3DMeshBatch(snapshot, batch);
                },
                getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                onProgress: (done, total) =>
                {
                    _host.PostToUi(() =>
                    {
                        if (_state.IsCurrent(generation, token) && !_host.IsClosingOrClosed && _host.IsSceneModeActive && ReferenceEquals(snapshot, _host.Scene3DPreview.CurrentSnapshot))
                        {
                            _host.StatusStripUpdate($"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s), meshes {done:N0}/{total:N0}...");
                        }
                    }, Scene3DUiDispatchPriority.Background);
                },
                cancellationToken: token);
        }
        finally
        {
            Interlocked.Decrement(ref activity.Meshes);
            if (_state.IsCurrent(generation, token)) _host.OnScene3DMeshStreamingCompleted(snapshot);
        }
    }

    public void RequestGlFallbackSync(Scene3DPreviewSnapshot snapshot, bool needMeshes, bool needTextures)
    {
        if (snapshot == null || (!needMeshes && !needTextures)) return;
        if (_host.IsClosingOrClosed || !_host.IsViewportAvailable)
        {
            _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, needMeshes, needTextures, false);
            return;
        }

        if (needMeshes) StartGlSync(snapshot, meshes: true);
        if (needTextures) StartGlSync(snapshot, meshes: false);
    }

    private void StartGlSync(Scene3DPreviewSnapshot snapshot, bool meshes)
    {
        var slot = meshes ? _state.MeshSync : _state.TextureSync;
        var request = slot.Begin(snapshot, success =>
            _host.NotifyDeferredGlFallbackSyncCompleted(snapshot, meshes, !meshes, success));
        var token = request.Token;
        _ = Task.Run(() =>
        {
            bool completed = false;
            try
            {
                token.ThrowIfCancellationRequested();
                if (meshes && snapshot.UniqueMeshCount > 0)
                {
                    Scene3DStreamingSceneAssembler.StreamUniqueMeshesToGpu(
                        mainAssetsManager: _host.AssetsManager,
                        snapshot: snapshot,
                        resolveDiskPathByFileName: _host.ResolveDiskPath,
                        onMeshBatch: batch =>
                        {
                            if (!token.IsCancellationRequested) _host.ApplyScene3DMeshBatch(snapshot, batch, forceGlUpload: true);
                        },
                        getPendingUploadBytes: _host.GetPendingScene3DMeshUploadBytes,
                        cancellationToken: token);
                }
                else if (!meshes && snapshot.UniqueTextureCount > 0)
                {
                    textures.StreamSnapshotTexturesToGpu(snapshot, () => token.IsCancellationRequested,
                        forceGlUpload: true, cancellationToken: token);
                }
                completed = !token.IsCancellationRequested;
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
            }
        }, token);
    }
}
