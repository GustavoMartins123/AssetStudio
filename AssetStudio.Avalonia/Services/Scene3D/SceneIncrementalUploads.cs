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
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

internal sealed class SceneIncrementalUploads(
    Scene3DShaderViewSessionState _state,
    ISceneRenderingHost _host,
    Action<int, string> fatalDeviceFailure,
    Action<string, string, string> logWarning,
    Action tick,
    Func<ExecutionContextToken>? captureExecutionToken = null,
    Func<ExecutionContextToken, bool>? isExecutionTokenCurrent = null)
{
    private readonly object _activeTasksLock = new();
    private readonly HashSet<Task> _activeTasks = new();

    internal Task DrainAsync()
    {
        Task[] pending;
        lock (_activeTasksLock)
        {
            if (_activeTasks.Count == 0)
            {
                return Task.CompletedTask;
            }
            pending = new Task[_activeTasks.Count];
            _activeTasks.CopyTo(pending);
        }
        return Task.WhenAll(pending);
    }

    private void TrackTask(Task task)
    {
        lock (_activeTasksLock)
        {
            _activeTasks.Add(task);
        }
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                var owner = (SceneIncrementalUploads)state!;
                lock (owner._activeTasksLock)
                {
                    owner._activeTasks.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private ExecutionContextToken CaptureToken() => captureExecutionToken?.Invoke() ?? ExecutionContextToken.Empty;
    private bool IsTokenCurrent(ExecutionContextToken token) => isExecutionTokenCurrent?.Invoke(token) ?? true;

    private void DispatchFallbackTextureGpuUploads(
        Scene3DShaderViewWorker worker,
        Scene3DPreviewSnapshot snapshot,
        Scene3DStreamTextureUsageMap usageMap,
        IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken)
    {
        if (batch == null || batch.Count == 0 || _state.IsSuspendedForHiddenTab || !IsTokenCurrent(executionToken))
        {
            return;
        }

        int snapshotHash = RuntimeHelpers.GetHashCode(snapshot);
        var uploadTask = Task.Run(async () =>
        {
            List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)> prepared;
            try
            {
                prepared = PrepareFallbackTextureUploads(snapshot, batch, usageMap, snapshotHash, prepToken);
                if (prepared.Count == 0)
                {
                    return;
                }

                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        if (!_state.AcceptsWave(generation, snapshot, prepToken) || !IsTokenCurrent(executionToken)) throw new OperationCanceledException(prepToken);
                        var item = prepared[i];
                        if (item.SrgbTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.SrgbTex, srgb: true);
                        if (item.LinearTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.LinearTex, srgb: false);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (Scene3DEnvironmentCoordinator.IsFatalShaderDeviceException(ex))
            {
                _host.PostToUi(() =>
                {
                    if (!_state.IsSuspendedForHiddenTab && IsTokenCurrent(executionToken))
                        fatalDeviceFailure(generation, ex.Message);
                }, Scene3DUiDispatchPriority.Normal);
                return;
            }
            catch (Exception ex)
            {
                logWarning("fallback-tex-upload", ex.Message, $"Fallback PBR texture upload skipped: {ex.Message}");
                return;
            }

            var uploadedMeta = BuildUploadedFallbackTextureMetadata(prepared);
            _host.PostToUi(() =>
            {
                if (!_state.AcceptsWave(generation, snapshot, prepToken) || _host.IsClosingOrClosed || !IsTokenCurrent(executionToken)) return;
                for (int i = 0; i < uploadedMeta.Length; i++)
                {
                    _state.FallbackTextureMeta[uploadedMeta[i].TextureIndex] = uploadedMeta[i].Meta;
                }
                _state.AssetsChanged = true;
                tick();
            }, Scene3DUiDispatchPriority.Normal);
        }, prepToken);
        TrackTask(uploadTask);
        AsyncTaskObserver.Observe(uploadTask, "DispatchFallbackTextureGpuUploads");
    }

    private List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)>
        PrepareFallbackTextureUploads(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
            Scene3DStreamTextureUsageMap usageMap,
            int snapshotHash,
            CancellationToken prepToken)
    {
        var directTextures = snapshot.DirectTexturesByIndex;
        var prepared = new List<(int, int, int, bool, bool, ShaderPreviewTexture?, ShaderPreviewTexture?)>(batch.Count);
        for (int i = 0; i < batch.Count; i++)
        {
            if (prepToken.IsCancellationRequested)
            {
                prepared.Clear();
                return prepared;
            }

            var entry = batch[i];
            bool isBaseMap = usageMap.BaseMapIndices.Contains(entry.TextureIndex);
            bool needSrgb = usageMap.SrgbIndices.Contains(entry.TextureIndex);
            bool needLinear = usageMap.LinearIndices.Contains(entry.TextureIndex);

            Texture2D? directTex = null;
            if (directTextures != null)
            {
                directTextures.TryGetValue(entry.TextureIndex, out directTex);
            }
            bool isLinearAuthored = directTex != null && directTex.m_ColorSpace == 0;
            if (needSrgb && isLinearAuthored)
            {
                needSrgb = false;
                needLinear = true;
            }
            if (!needSrgb && !needLinear)
            {
                needLinear = true;
            }

            bool hasTransparent = (entry.PreserveAlpha || isBaseMap)
                && ScenePbrMaterials.HasTransparentPixels(entry.Rgba);

            string baseKey = $"scene-fb-tex:{snapshotHash}:{entry.TextureIndex}";
            if (directTex != null && SceneTextureStreamer.RequiresHighPrecisionDecode(directTex.m_TextureFormat))
            {
                try
                {
                    var hpTex = Shaders.Textures.ShaderTextureDecoder.ReadTexture(
                        directTex, ShaderPreviewTextureDimension.Texture2D, linearColorSpace: false);
                    var keyedHp = hpTex with { AssetCacheKey = $"{baseKey}:hp" };
                    prepared.Add((entry.TextureIndex, keyedHp.Width, keyedHp.Height, hasTransparent, entry.PreserveAlpha, null, keyedHp));
                    continue;
                }
                catch
                {
                    // Fall back to standard RGBA8 upload if high-precision decode is unsupported for this asset.
                }
            }

            byte[] bottomUp = ScenePbrMaterials.FlipRgbaRowsVertically(entry.Rgba, entry.Width, entry.Height);
            var srgbTex = needSrgb
                ? ScenePbrMaterials.CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: true, $"{baseKey}:srgb")
                : null;
            var linTex = needLinear
                ? ScenePbrMaterials.CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: false, $"{baseKey}:lin")
                : null;
            prepared.Add((entry.TextureIndex, entry.Width, entry.Height, hasTransparent, entry.PreserveAlpha, srgbTex, linTex));
        }

        return prepared;
    }

    private (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[] BuildUploadedFallbackTextureMetadata(
        List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)> prepared)
    {
        var uploadedMeta = new (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[prepared.Count];
        for (int i = 0; i < prepared.Count; i++)
        {
            var item = prepared[i];
            int version = Interlocked.Increment(ref _state.FallbackTextureSeq);
            uploadedMeta[i] = (
                item.TextureIndex,
                new Scene3DFallbackTextureMetadata(
                    item.Width, item.Height, item.HasTransparentPixels, item.PreserveAlpha,
                    item.SrgbTex != null, item.LinearTex != null, version));
        }
        return uploadedMeta;
    }

    public void DispatchFastFallbackMeshUploads(
        Scene3DShaderViewWorker worker,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
        int generation,
        CancellationToken prepToken)
    {
        if (_state.Snapshot is not { } activeSnap) return;
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>? eligible = null;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if ((!_state.MeshTiers.TryGetValue(item.MeshIndex, out var tier) || tier == Scene3DShaderMeshTier.None)
                && _state.DispatchedFastMeshIndices.Add(item.MeshIndex))
            {
                eligible ??= new List<(int, Scene3DMeshGeometryPayload)>(batch.Count);
                eligible.Add(item);
            }
        }

        if (eligible == null || eligible.Count == 0)
        {
            _state.RemovePendingFastMeshes(activeSnap, batch);
            return;
        }

        var executionToken = CaptureToken();
        var fastUploadTask = Task.Run(async () =>
        {
            List<int>? uploadedIndices = null;
            try
            {
                prepToken.ThrowIfCancellationRequested();
                var builtBatch = await BuildFastMeshBatchAsync(eligible, prepToken).ConfigureAwait(false);
                if (builtBatch.Count == 0) return;

                uploadedIndices = await worker.EnqueueUploadAsync(renderer =>
                {
                    var applied = new List<int>(builtBatch.Count);
                    for (int i = 0; i < builtBatch.Count; i++)
                    {
                        if (!_state.AcceptsWave(generation, activeSnap, prepToken) || !IsTokenCurrent(executionToken)) throw new OperationCanceledException(prepToken);
                        var (meshIndex, built) = builtBatch[i];
                        if (!renderer.HasMesh(meshIndex))
                        {
                            SceneMeshPacking.UploadPreparedMesh(renderer, meshIndex, built);
                            applied.Add(meshIndex);
                        }
                    }
                    return applied;
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not ObjectDisposedException)
            {
                logWarning("fast-mesh-upload", ex.Message, $"Fast fallback mesh upload skipped: {ex.Message}");
            }
            finally
            {
                _state.RemovePendingFastMeshes(activeSnap, eligible);
                var capturedUploaded = uploadedIndices;
                _host.PostToUi(
                    () => CompleteFastFallbackMeshUploadOnUi(activeSnap, eligible, capturedUploaded, generation, executionToken),
                    Scene3DUiDispatchPriority.Render);
            }
        });
        TrackTask(fastUploadTask);
        AsyncTaskObserver.Observe(fastUploadTask, "DispatchFastFallbackMeshUploads");
    }

    private async Task<List<(int MeshIndex, PreparedScene3DShaderMesh Built)>> BuildFastMeshBatchAsync(
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> eligible,
        CancellationToken prepToken)
    {
        var builtBatch = new List<(int MeshIndex, PreparedScene3DShaderMesh Built)>(eligible.Count);
        await _state.FastMeshConvertGate.WaitAsync(prepToken).ConfigureAwait(false);
        try
        {
            for (int i = 0; i < eligible.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    builtBatch.Clear();
                    return builtBatch;
                }

                var (meshIndex, payload) = eligible[i];
                try
                {
                    builtBatch.Add((meshIndex, SceneMeshPacking.BuildPrepackedFromPayload(payload)));
                }
                catch (OperationCanceledException)
                {
                    builtBatch.Clear();
                    return builtBatch;
                }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    logWarning($"fast-mesh-build:{meshIndex}", ex.Message, $"Fast fallback mesh build skipped for mesh {meshIndex}: {ex.Message}");
                }
            }
        }
        finally
        {
            _state.FastMeshConvertGate.Release();
        }
        return builtBatch;
    }

    private void CompleteFastFallbackMeshUploadOnUi(
        Scene3DPreviewSnapshot activeSnap,
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> eligible,
        List<int>? capturedUploaded,
        int generation,
        ExecutionContextToken executionToken)
    {
        if (generation != _state.Generation
            || _state.IsSuspendedForHiddenTab
            || !ReferenceEquals(activeSnap, _state.Snapshot)
            || _host.IsClosingOrClosed
            || !IsTokenCurrent(executionToken))
        {
            return;
        }

        for (int i = 0; i < eligible.Count; i++)
        {
            _state.DispatchedFastMeshIndices.Remove(eligible[i].MeshIndex);
        }

        if (capturedUploaded == null || capturedUploaded.Count == 0)
        {
            return;
        }

        bool anyAdded = false;
        bool showInactive = _host.ShowInactiveObjects;
        var matMeshIndex = _state.MaterialMeshIndex;
        for (int i = 0; i < capturedUploaded.Count; i++)
        {
            int idx = capturedUploaded[i];
            _state.FastUploadedMeshIndices[idx] = 0;
            if (!_state.MeshTiers.TryGetValue(idx, out var tier) || tier == Scene3DShaderMeshTier.None)
            {
                var assignedTier = activeSnap.UniqueMeshes[idx].TerrainPatch.HasValue
                    ? Scene3DShaderMeshTier.FullReady : Scene3DShaderMeshTier.FastUploaded;
                _state.MeshTiers[idx] = assignedTier;
                anyAdded = true;

                if (assignedTier == Scene3DShaderMeshTier.FastUploaded
                    && matMeshIndex != null
                    && (showInactive || matMeshIndex.ActiveMeshIndices.Contains(idx))
                    && matMeshIndex.MaterialsByMeshIndex.TryGetValue(idx, out var matKeys))
                {
                    for (int m = 0; m < matKeys.Length; m++)
                    {
                        if (_state.MaterialsRequiringFullMesh.Contains(matKeys[m]))
                        {
                            _state.UrgentFullMeshUpgrades.Add(idx);
                            _state.HasMoreToPrepare = true;
                            break;
                        }
                    }
                }
            }
        }

        if (anyAdded)
        {
            _state.DrawStateDirty = true;
            _state.AssetsChanged = true;
            tick();
        }
    }

    private readonly HashSet<int> _activeLiveKeys = new();

    public void SyncLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var liveIndices = request.LiveEditedItemIndices;
        var items = request.Items;
        if (!HasAnyFallbackMaterialTarget(liveIndices, items))
        {
            ClearAllLiveOverrideFallbackMaterials(worker, prepToken);
            return;
        }

        _activeLiveKeys.Clear();
        var (updates, neededTextures) = CollectLiveOverrideMaterialUpdates(request, liveIndices, items);
        if (neededTextures != null)
            StreamNeededTextures(worker, request.Snapshot, neededTextures, generation, prepToken);

        RemoveStaleLiveOverrideFallbackMaterials(worker, _activeLiveKeys, prepToken);
        if (updates is { Count: > 0 })
        {
            UploadLiveOverrideFallbackMaterialsAsync(worker, request, updates, generation, prepToken);
        }
    }

    private void StreamNeededTextures(Scene3DShaderViewWorker worker, Scene3DPreviewSnapshot snapshot,
        HashSet<int> neededTextures, int generation, CancellationToken prepToken)
    {
        var executionToken = CaptureToken();
        var usage = _state.EnsureStreamCacheBoundToSnapshot(snapshot);
        var task = Task.Run(() => _host.StreamTexturesForFallbackEdits(
            snapshot,
            () => !_state.AcceptsWave(generation, snapshot, prepToken) || !IsTokenCurrent(executionToken),
            neededTextures.Contains,
            batch => DispatchFallbackTextureGpuUploads(worker, snapshot, usage, batch, generation, prepToken, executionToken),
            prepToken), prepToken);
        TrackTask(task);
    }

    private static bool HasAnyFallbackMaterialTarget(
        IReadOnlySet<int>? liveIndices,
        IReadOnlyList<Scene3DShaderViewItem> items)
    {
        if (liveIndices != null && liveIndices.Count > 0) return true;
        for (int i = 0; i < items.Count; i++)
        {
            if (SceneMaterialVariants.IsSpriteFallbackRenderItem(items[i].Item)) return true;
        }
        return false;
    }

    private void ClearAllLiveOverrideFallbackMaterials(Scene3DShaderViewWorker worker, CancellationToken prepToken)
    {
        if (_state.LiveMaterials.IsEmpty) return;

        var keysToRemove = _state.LiveMaterials.SnapshotKeys();
        _state.LiveMaterials.Clear();
        _state.ReadyLiveOverrideMaterials.Clear();
        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        _ = worker.EnqueueUploadAsync(renderer =>
        {
            for (int i = 0; i < keysToRemove.Length; i++)
            {
                if (!prepToken.IsCancellationRequested && !_state.LiveMaterials.ContainsKey(keysToRemove[i]))
                    renderer.RemoveFallbackMaterial(keysToRemove[i]);
            }
        }, prepToken);
    }

    private readonly record struct LiveMaterialUpdate(
        int Key, Scene3DRenderItem Item, MaterialLivePreviewOverride? Override, long Revision);

    private (List<LiveMaterialUpdate>? Updates, HashSet<int>? NeededTextures)
        CollectLiveOverrideMaterialUpdates(
            Scene3DShaderViewRequest request,
            IReadOnlySet<int>? liveIndices,
            IReadOnlyList<Scene3DShaderViewItem> items)
    {
        List<LiveMaterialUpdate>? updates = null;
        HashSet<int>? neededTextures = null;

        void RequestTexture(int index)
        {
            if (index >= 0 && _state.EditTextureRequests.Add(index))
            {
                (neededTextures ??= []).Add(index);
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            bool isLiveItem = liveIndices != null && liveIndices.Contains(item.Index);
            bool isSpriteItem = SceneMaterialVariants.IsSpriteFallbackRenderItem(item);
            if (!isLiveItem && !isSpriteItem) continue;

            RequestTexture(item.TextureIndex);
            RequestTexture(item.NormalTextureIndex);
            RequestTexture(item.MaskTextureIndex);
            RequestTexture(item.EmissionTextureIndex);
            if (item.HdrpLit is { } lit)
            {
                foreach (var map in lit.Maps) RequestTexture(map.TextureIndex);
            }

            int liveKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(item.Index);
            _activeLiveKeys.Add(liveKey);
            var texSig = ScenePbrMaterials.ComputeFallbackMaterialTextureSignature(item, _state.FallbackTextureMeta);
            var matOverride = isLiveItem
                ? ResolveLiveMaterialOverrideForItem(item, request.LiveMaterialOverride, request.SessionMaterialOverrides)
                : null;
            // OverrideVersion also changes on every skinned frame. Only the material
            // and textures used by this item can supersede its in-flight upload.
            int sessionTextures = SessionTextureSignature(item, request.SessionTextureOverrides);
            if (!_state.LiveMaterials.TrySchedule(liveKey, sessionTextures, out long revision, matOverride, texSig, _state.Generation))
                continue;
            updates ??= new List<LiveMaterialUpdate>(liveIndices?.Count ?? 16);
            updates.Add(new LiveMaterialUpdate(liveKey, item, matOverride, revision));
        }

        return (updates, neededTextures);
    }

    private static int SessionTextureSignature(Scene3DRenderItem item,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? textures)
    {
        if (textures is not { Count: > 0 }) return 0;
        int signature = 0;
        void Include(int index)
        {
            if (index >= 0 && textures.TryGetValue(index, out var payload))
                signature = HashCode.Combine(signature, index, RuntimeHelpers.GetHashCode(payload));
        }
        Include(item.TextureIndex);
        Include(item.NormalTextureIndex);
        Include(item.MaskTextureIndex);
        Include(item.EmissionTextureIndex);
        if (item.HdrpLit is { } lit)
            foreach (var map in lit.Maps) Include(map.TextureIndex);
        return signature;
    }

    private void RemoveStaleLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        HashSet<int> activeKeys,
        CancellationToken prepToken)
    {
        List<int>? removals = null;
        foreach (int existingKey in _state.LiveMaterials)
        {
            if (!activeKeys.Contains(existingKey))
            {
                _state.ReadyLiveOverrideMaterials.Remove(existingKey);
                removals ??= new List<int>();
                removals.Add(existingKey);
            }
        }

        if (removals == null || removals.Count == 0) return;
        foreach (int key in removals) _state.LiveMaterials.Remove(key);

        _state.DrawStateDirty = true;
        _state.AssetsChanged = true;
        var removedCopy = removals;
        _ = worker.EnqueueUploadAsync(renderer =>
        {
            for (int i = 0; i < removedCopy.Count; i++)
            {
                if (!prepToken.IsCancellationRequested && !_state.LiveMaterials.ContainsKey(removedCopy[i]))
                    renderer.RemoveFallbackMaterial(removedCopy[i]);
            }
        }, prepToken);
    }

    private void UploadLiveOverrideFallbackMaterialsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        List<LiveMaterialUpdate> updatesCopy,
        int generation,
        CancellationToken prepToken)
    {
        var executionToken = CaptureToken();
        var metaSnapshot = _state.FallbackTextureMeta;
        var sessionTexOverrides = request.SessionTextureOverrides;
        var task = Task.Run(async () =>
        {
            var prepared = new List<(int Key, long Revision, FallbackPbrMaterialData Data)>(updatesCopy.Count);
            for (int i = 0; i < updatesCopy.Count; i++)
            {
                if (!_state.AcceptsWave(generation, request.Snapshot, prepToken) || !IsTokenCurrent(executionToken)) return;
                var (liveKey, item, matOverride, revision) = updatesCopy[i];
                if (!_state.LiveMaterials.IsCurrent(liveKey, revision)) continue;
                var data = ScenePbrMaterials.BuildFallbackPbrMaterialData(item, matOverride, metaSnapshot, sessionTexOverrides);
                prepared.Add((liveKey, revision, data));
            }

            if (prepared.Count == 0) return;
            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        if (!_state.AcceptsWave(generation, request.Snapshot, prepToken) || !IsTokenCurrent(executionToken)) throw new OperationCanceledException(prepToken);
                        if (_state.LiveMaterials.IsCurrent(prepared[i].Key, prepared[i].Revision))
                            renderer.SetFallbackMaterial(prepared[i].Key, prepared[i].Data);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not ObjectDisposedException)
            {
                logWarning("live-override-mat-upload", ex.Message, $"Live override fallback material upload skipped: {ex.Message}");
                return;
            }

            _host.PostToUi(() =>
            {
                if (!_state.AcceptsWave(generation, request.Snapshot, prepToken) || _host.IsClosingOrClosed || !IsTokenCurrent(executionToken)) return;
                bool anyApplied = false;
                for (int i = 0; i < prepared.Count; i++)
                {
                    if (_state.LiveMaterials.TryConfirm(prepared[i].Key, prepared[i].Revision))
                    {
                        _state.DrawStateDirty |= _state.ReadyLiveOverrideMaterials.Add(prepared[i].Key);
                        anyApplied = true;
                    }
                }
                if (!anyApplied) return;
                _state.AssetsChanged = true;
                tick();
            }, Scene3DUiDispatchPriority.Render);
        }, prepToken);
        TrackTask(task);
    }

    private static MaterialLivePreviewOverride? ResolveLiveMaterialOverrideForItem(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? activeLive,
        IReadOnlyDictionary<Scene3DEditKey, MaterialLivePreviewOverride>? sessionOverrides)
    {
        if (activeLive != null && MaterialLivePreviewService.MatchesSceneItem(item, activeLive))
        {
            return activeLive;
        }

        if (sessionOverrides != null && item.MaterialPathId != 0)
        {
            var key = Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId);
            if (sessionOverrides.TryGetValue(key, out var found))
            {
                return found;
            }
        }

        return null;
    }
}
