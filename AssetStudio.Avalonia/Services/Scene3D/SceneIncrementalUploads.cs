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

    private readonly record struct EditTextureUpload(
        int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha,
        ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex);

    private void DispatchFallbackTextureGpuUploads<T>(
        Scene3DShaderViewWorker worker,
        Scene3DStreamTextureUsageMap usage,
        IReadOnlyList<T> batch,
        Func<Scene3DStreamTextureUsageMap, int, T, EditTextureUpload> prepare,
        int generation,
        CancellationToken prepToken,
        ExecutionContextToken executionToken)
    {
        var snapshot = usage.Snapshot;
        int snapshotHash = RuntimeHelpers.GetHashCode(snapshot);
        for (int i = 0; i < batch.Count; i++)
        {
            if (!_state.AcceptsWave(generation, snapshot, prepToken) || !IsTokenCurrent(executionToken)) return;
            try
            {
                var item = prepare(usage, snapshotHash, batch[i]);
                // The synchronous decoder runs on a background producer. Keep ownership of the
                // source pixels here until the render worker consumes them before decoding more.
                worker.EnqueueUploadAsync(renderer =>
                {
                    if (!_state.AcceptsWave(generation, snapshot, prepToken) || !IsTokenCurrent(executionToken))
                        throw new OperationCanceledException(prepToken);
                    if (item.SrgbTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.SrgbTex, srgb: true);
                    if (item.LinearTex != null) renderer.UploadFallbackSceneTexture(item.TextureIndex, item.LinearTex, srgb: false);
                }, prepToken).GetAwaiter().GetResult();

                var meta = new Scene3DFallbackTextureMetadata(item.Width, item.Height, item.HasTransparentPixels,
                    item.PreserveAlpha, item.SrgbTex != null, item.LinearTex != null,
                    Interlocked.Increment(ref _state.FallbackTextureSeq));
                PublishEditTextureMetadata(snapshot, item.TextureIndex, meta, generation, prepToken, executionToken);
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
                logWarning("fallback-tex-upload", ex.Message, $"Scene texture upload failed: {ex.Message}");
            }
        }
    }

    private void PublishEditTextureMetadata(Scene3DPreviewSnapshot snapshot, int index,
        Scene3DFallbackTextureMetadata meta, int generation, CancellationToken prepToken, ExecutionContextToken executionToken)
    {
        _host.PostToUi(() =>
        {
            if (!_state.AcceptsWave(generation, snapshot, prepToken) || _host.IsClosingOrClosed || !IsTokenCurrent(executionToken)) return;
            _state.FallbackTextureMeta[index] = meta;
            _state.AssetsChanged = true;
            tick();
        }, Scene3DUiDispatchPriority.Normal);
    }

    private static EditTextureUpload PrepareHighPrecisionEditTexture(Scene3DStreamTextureUsageMap usage, int snapshotHash,
        (int TextureIndex, ShaderPreviewTexture Texture) entry)
    {
        var (index, texture) = entry;
        if (!PreviewTextureFormatInfo.IsUncompressedHighPrecisionFormat(texture.Format))
            throw new InvalidOperationException($"Texture {index} did not retain its source precision.");
        bool preserveAlpha = usage.PreserveAlphaIndices.Contains(index);
        bool transparent = (preserveAlpha || usage.BaseMapIndices.Contains(index))
            && ScenePbrMaterials.HasTransparentHighPrecisionPixels(texture);
        var linear = texture with { AssetCacheKey = $"scene-fb-tex:{snapshotHash}:{index}:hp" };
        return new EditTextureUpload(index, linear.Width, linear.Height, transparent, preserveAlpha, null, linear);
    }

    private static EditTextureUpload PrepareRgbaEditTexture(Scene3DStreamTextureUsageMap usage, int snapshotHash,
        (int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha) entry)
    {
        var (index, rgba, width, height, preserveAlpha) = entry;
        if (usage.Snapshot.DirectTexturesByIndex is { } direct && direct.TryGetValue(index, out var source)
            && SceneTextureStreamer.RequiresHighPrecisionDecode(source.m_TextureFormat))
            throw new InvalidOperationException($"Texture {index} requires a high-precision upload.");

        bool needSrgb = usage.SrgbIndices.Contains(index);
        bool needLinear = usage.LinearIndices.Contains(index);
        if (!needLinear && !needSrgb)
            throw new InvalidOperationException($"Texture {index} has no material binding.");

        bool transparent = (preserveAlpha || usage.BaseMapIndices.Contains(index))
            && ScenePbrMaterials.HasTransparentPixels(rgba);
        string baseKey = $"scene-fb-tex:{snapshotHash}:{index}";
        ScenePbrMaterials.FlipOwnedRgbaRowsVertically(rgba, width, height);
        var srgb = needSrgb
            ? ScenePbrMaterials.CreateShaderPreviewTextureFromBottomUpRgba(rgba, width, height, srgb: true, $"{baseKey}:srgb")
            : null;
        var linear = needLinear
            ? ScenePbrMaterials.CreateShaderPreviewTextureFromBottomUpRgba(rgba, width, height, srgb: false, $"{baseKey}:lin")
            : null;
        return new EditTextureUpload(index, width, height, transparent, preserveAlpha, srgb, linear);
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
            batch => DispatchFallbackTextureGpuUploads(worker, usage, batch, PrepareRgbaEditTexture, generation, prepToken, executionToken),
            batch => DispatchFallbackTextureGpuUploads(worker, usage, batch, PrepareHighPrecisionEditTexture, generation, prepToken, executionToken),
            prepToken), prepToken);
        TrackTask(task);
        AsyncTaskObserver.Observe(task, nameof(StreamNeededTextures));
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
            RequestTexture(item.DetailAlbedoTextureIndex);
            RequestTexture(item.DetailNormalTextureIndex);
            RequestTexture(item.HeightTextureIndex);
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
        Include(item.DetailAlbedoTextureIndex);
        Include(item.DetailNormalTextureIndex);
        Include(item.HeightTextureIndex);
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
