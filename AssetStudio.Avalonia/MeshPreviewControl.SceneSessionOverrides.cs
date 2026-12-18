#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    public partial class MeshPreviewControl
    {
        private const int SessionOverrideSentinelBase = -100;
        private const int SessionOverrideChannelCount = 4;
        private const int SessionChannelBase = 0;
        private const int SessionChannelNormal = 1;
        private const int SessionChannelMask = 2;
        private const int SessionChannelEmission = 3;

        private Scene3DLiveTransformOverride[] activeSceneLiveTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
        private readonly Dictionary<Scene3DEditKey, MaterialLivePreviewOverride> desiredSessionMaterialOverrides = new();
        private bool pendingSessionMaterialGpuSync;
        private int sessionOverridesVersion;
        private readonly List<SessionMaterialSlot> sessionMaterialSlots = new();
        private SessionMaterialSlot[] sessionMaterialSlotsFrame = Array.Empty<SessionMaterialSlot>();

        private sealed class SessionMaterialSlot
        {
            public SessionMaterialSlot(Scene3DEditKey key, MaterialLivePreviewOverride liveOverride)
            {
                Key = key;
                Override = liveOverride;
            }

            public Scene3DEditKey Key { get; }
            public MaterialLivePreviewOverride Override { get; set; }
            public int BaseTexId;
            public int NormalTexId;
            public int MaskTexId;
            public int EmissionTexId;
            public MaterialLiveTexturePayload? UploadedBase;
            public MaterialLiveTexturePayload? UploadedNormal;
            public MaterialLiveTexturePayload? UploadedMask;
            public MaterialLiveTexturePayload? UploadedEmission;
            public bool BaseHasAlpha;
        }

        public static Scene3DEditKey CreateSessionMaterialKey(MaterialLivePreviewOverride liveOverride)
            => Scene3DEditKey.Create(liveOverride.MaterialSourceFileName, liveOverride.MaterialPathId);

        public void RemoveScene3DLiveTransformOverride(string sourceFileName, long gameObjectPathId)
        {
            bool removed = false;
            lock (scene3DUploadLock)
            {
                var current = activeSceneLiveTransformOverrides;
                var key = Scene3DEditKey.Create(sourceFileName, gameObjectPathId);
                for (int i = 0; i < current.Length; i++)
                {
                    if (Scene3DEditKey.Create(current[i].SourceFileName, current[i].GameObjectPathId) == key)
                    {
                        var next = new Scene3DLiveTransformOverride[current.Length - 1];
                        Array.Copy(current, 0, next, 0, i);
                        Array.Copy(current, i + 1, next, i, current.Length - i - 1);
                        activeSceneLiveTransformOverrides = next;
                        removed = true;
                        break;
                    }
                }
            }

            if (removed)
            {
                NotifySceneShaderLiveEditChanged(immediate: true);
                RequestNextFrameRendering();
            }
        }

        private void UpsertSceneLiveTransformOverrideLocked(Scene3DLiveTransformOverride transformOverride)
        {
            var current = activeSceneLiveTransformOverrides;
            var key = Scene3DEditKey.Create(transformOverride.SourceFileName, transformOverride.GameObjectPathId);
            for (int i = 0; i < current.Length; i++)
            {
                if (Scene3DEditKey.Create(current[i].SourceFileName, current[i].GameObjectPathId) == key)
                {
                    var replaced = (Scene3DLiveTransformOverride[])current.Clone();
                    replaced[i] = transformOverride;
                    activeSceneLiveTransformOverrides = replaced;
                    return;
                }
            }

            var grown = new Scene3DLiveTransformOverride[current.Length + 1];
            Array.Copy(current, grown, current.Length);
            grown[^1] = transformOverride;
            activeSceneLiveTransformOverrides = grown;
        }

        internal static Scene3DLiveTransformOverride? FindTransformOverrideForItem(
            Scene3DRenderItem item,
            Scene3DLiveTransformOverride[] overrides)
        {
            for (int i = 0; i < overrides.Length; i++)
            {
                if (MatchesSceneItemTransformOverride(item, overrides[i]))
                {
                    return overrides[i];
                }
            }

            return null;
        }

        public void SetScene3DSessionMaterialOverride(MaterialLivePreviewOverride liveOverride)
        {
            ArgumentNullException.ThrowIfNull(liveOverride);
            lock (scene3DUploadLock)
            {
                desiredSessionMaterialOverrides[CreateSessionMaterialKey(liveOverride)] = liveOverride;
                pendingSessionMaterialGpuSync = true;
                sessionOverridesVersion++;
            }

            NotifySceneShaderLiveEditChanged();
            RequestNextFrameRendering();
        }

        public void RemoveScene3DSessionMaterialOverride(string? materialSourceFileName, long materialPathId)
        {
            bool removed;
            lock (scene3DUploadLock)
            {
                removed = desiredSessionMaterialOverrides.Remove(Scene3DEditKey.Create(materialSourceFileName, materialPathId));
                if (removed)
                {
                    pendingSessionMaterialGpuSync = true;
                    sessionOverridesVersion++;
                }
            }

            if (removed)
            {
                NotifySceneShaderLiveEditChanged(immediate: true);
                RequestNextFrameRendering();
            }
        }

        public void ClearScene3DSessionMaterialOverrides()
        {
            bool changed;
            lock (scene3DUploadLock)
            {
                changed = desiredSessionMaterialOverrides.Count > 0;
                desiredSessionMaterialOverrides.Clear();
                pendingSessionMaterialGpuSync = true;
                if (changed)
                {
                    sessionOverridesVersion++;
                }
            }

            if (changed)
            {
                NotifySceneShaderLiveEditChanged(immediate: true);
                RequestNextFrameRendering();
            }
        }

        private void ResetSessionOverridesLocked()
        {
            activeSceneLiveTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
            desiredSessionMaterialOverrides.Clear();
            pendingSessionMaterialGpuSync = true;
            desiredSessionTextureOverrides.Clear();
            pendingSessionTextureGpuSync = true;
            desiredSessionMeshOverrides.Clear();
            pendingSessionMeshGpuSync = true;
            sessionOverridesVersion++;
            ResetSceneAnimationLocked();
            ClearPendingScene3DShaderFrameLocked();
        }

        private readonly Dictionary<Scene3DEditKey, SessionTextureRequest> desiredSessionTextureOverrides = new();
        private bool pendingSessionTextureGpuSync;
        private readonly Dictionary<Scene3DEditKey, SessionTextureSlot> sessionTextureSlots = new();
        private SessionTextureFrameEntry[] sessionTextureFrame = Array.Empty<SessionTextureFrameEntry>();

        private readonly Dictionary<Scene3DEditKey, IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>> desiredSessionMeshOverrides = new();
        private bool pendingSessionMeshGpuSync;
        private readonly Dictionary<Scene3DEditKey, SessionMeshSlot> sessionMeshSlots = new();
        private SessionMeshFrameEntry[] sessionMeshFrame = Array.Empty<SessionMeshFrameEntry>();

        private sealed record SessionTextureRequest(int[] TextureIndices, MaterialLiveTexturePayload Payload);

        private sealed class SessionTextureSlot
        {
            public SessionTextureSlot(SessionTextureRequest request)
            {
                Request = request;
            }

            public SessionTextureRequest Request { get; set; }
            public int GlTexId;
            public MaterialLiveTexturePayload? Uploaded;
        }

        private readonly record struct SessionTextureFrameEntry(int TextureIndex, int GlTexId, bool HasAlpha);

        private sealed class SessionMeshSlot
        {
            public SessionMeshSlot(IReadOnlyDictionary<int, Scene3DMeshGeometryPayload> payloads)
            {
                Payloads = payloads;
            }

            public IReadOnlyDictionary<int, Scene3DMeshGeometryPayload> Payloads { get; set; }
            public Dictionary<int, SceneUniqueGpuMesh?> GpuMeshes { get; } = new();
            public bool Uploaded;
        }

        private readonly record struct SessionMeshFrameEntry(int MeshIndex, SceneUniqueGpuMesh? Mesh);

        public void SetScene3DSessionTextureOverride(Scene3DEditKey key, int[] textureIndices, MaterialLiveTexturePayload payload)
        {
            ArgumentNullException.ThrowIfNull(textureIndices);
            ArgumentNullException.ThrowIfNull(payload);
            lock (scene3DUploadLock)
            {
                desiredSessionTextureOverrides[key] = new SessionTextureRequest(textureIndices, payload);
                pendingSessionTextureGpuSync = true;
                sessionOverridesVersion++;
            }

            NotifySceneShaderLiveEditChanged(immediate: true);
            RequestNextFrameRendering();
        }

        public void RemoveScene3DSessionTextureOverride(Scene3DEditKey key)
        {
            bool removed;
            lock (scene3DUploadLock)
            {
                removed = desiredSessionTextureOverrides.Remove(key);
                pendingSessionTextureGpuSync |= removed;
                if (removed)
                {
                    sessionOverridesVersion++;
                }
            }

            if (removed)
            {
                NotifySceneShaderLiveEditChanged(immediate: true);
                RequestNextFrameRendering();
            }
        }

        public void SetScene3DSessionMeshOverride(Scene3DEditKey key, IReadOnlyDictionary<int, Scene3DMeshGeometryPayload> payloadsByMeshIndex)
        {
            ArgumentNullException.ThrowIfNull(payloadsByMeshIndex);
            lock (scene3DUploadLock)
            {
                desiredSessionMeshOverrides[key] = payloadsByMeshIndex;
                pendingSessionMeshGpuSync = true;
                sessionOverridesVersion++;
            }

            NotifySceneShaderLiveEditChanged(immediate: true);
            RequestNextFrameRendering();
        }

        public void RemoveScene3DSessionMeshOverride(Scene3DEditKey key)
        {
            bool removed;
            lock (scene3DUploadLock)
            {
                removed = desiredSessionMeshOverrides.Remove(key);
                pendingSessionMeshGpuSync |= removed;
                if (removed)
                {
                    sessionOverridesVersion++;
                }
            }

            if (removed)
            {
                NotifySceneShaderLiveEditChanged(immediate: true);
                RequestNextFrameRendering();
            }
        }

        public void ClearScene3DSessionAssetOverrides()
        {
            lock (scene3DUploadLock)
            {
                if (desiredSessionTextureOverrides.Count > 0 || desiredSessionMeshOverrides.Count > 0)
                {
                    sessionOverridesVersion++;
                }
                desiredSessionTextureOverrides.Clear();
                pendingSessionTextureGpuSync = true;
                desiredSessionMeshOverrides.Clear();
                pendingSessionMeshGpuSync = true;
            }

            NotifySceneShaderLiveEditChanged(immediate: true);
            RequestNextFrameRendering();
        }

        private void SnapshotSceneShaderSessionOverridesLocked(
            out int version,
            out MaterialLivePreviewOverride? liveMaterial,
            out HashSet<Scene3DEditKey>? materialKeys,
            out HashSet<int>? textureIndices,
            out Dictionary<int, Scene3DMeshGeometryPayload>? meshOverrides)
        {
            version = sessionOverridesVersion;
            liveMaterial = activeSceneLiveMaterialOverride;
            materialKeys = desiredSessionMaterialOverrides.Count > 0
                ? new HashSet<Scene3DEditKey>(desiredSessionMaterialOverrides.Keys)
                : null;
            if (desiredSessionTextureOverrides.Count > 0)
            {
                textureIndices = new HashSet<int>();
                foreach (var req in desiredSessionTextureOverrides.Values)
                {
                    foreach (int idx in req.TextureIndices)
                    {
                        textureIndices.Add(idx);
                    }
                }
            }
            else
            {
                textureIndices = null;
            }

            if (desiredSessionMeshOverrides.Count > 0)
            {
                meshOverrides = new Dictionary<int, Scene3DMeshGeometryPayload>();
                foreach (var map in desiredSessionMeshOverrides.Values)
                {
                    foreach (var (meshIdx, payload) in map)
                    {
                        if (payload != null && payload.IsValid)
                        {
                            meshOverrides[meshIdx] = payload;
                        }
                    }
                }
            }
            else
            {
                meshOverrides = null;
            }
        }

        private void SyncSessionTextureGpuOverrides()
        {
            Dictionary<Scene3DEditKey, SessionTextureRequest>? desired = null;
            lock (scene3DUploadLock)
            {
                if (pendingSessionTextureGpuSync)
                {
                    desired = new Dictionary<Scene3DEditKey, SessionTextureRequest>(desiredSessionTextureOverrides);
                    pendingSessionTextureGpuSync = false;
                }
            }

            if (desired == null)
            {
                return;
            }

            foreach (var key in new List<Scene3DEditKey>(sessionTextureSlots.Keys))
            {
                if (!desired.ContainsKey(key))
                {
                    DeleteTextureIfCreated(ref sessionTextureSlots[key].GlTexId);
                    sessionTextureSlots.Remove(key);
                }
            }

            bool anyBound = false;
            var frame = new List<SessionTextureFrameEntry>();
            foreach (var kvp in desired)
            {
                if (!sessionTextureSlots.TryGetValue(kvp.Key, out var slot))
                {
                    slot = new SessionTextureSlot(kvp.Value);
                    sessionTextureSlots[kvp.Key] = slot;
                }

                slot.Request = kvp.Value;
                anyBound |= SyncSingleLiveOverrideTexture(kvp.Value.Payload, ref slot.Uploaded, ref slot.GlTexId);
                if (slot.GlTexId == 0)
                {
                    continue;
                }

                bool hasAlpha = slot.Uploaded is { HasAlpha: true };
                foreach (int index in kvp.Value.TextureIndices)
                {
                    if (index >= 0)
                    {
                        frame.Add(new SessionTextureFrameEntry(index, slot.GlTexId, hasAlpha));
                    }
                }
            }

            sessionTextureFrame = frame.ToArray();
            if (anyBound)
            {
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private void ApplySessionTextureOverrides(ref int[]? gpuTextures, ref bool[]? gpuTexAlpha)
        {
            var frame = sessionTextureFrame;
            if (frame.Length == 0)
            {
                return;
            }

            int required = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                required = Math.Max(required, frame[i].TextureIndex + 1);
            }

            int length = Math.Max(required, gpuTextures?.Length ?? 0);
            var textures = new int[length];
            var alpha = new bool[length];
            if (gpuTextures != null)
            {
                Array.Copy(gpuTextures, textures, gpuTextures.Length);
            }
            if (gpuTexAlpha != null)
            {
                Array.Copy(gpuTexAlpha, alpha, Math.Min(gpuTexAlpha.Length, length));
            }

            for (int i = 0; i < frame.Length; i++)
            {
                textures[frame[i].TextureIndex] = frame[i].GlTexId;
                alpha[frame[i].TextureIndex] = frame[i].HasAlpha;
            }

            gpuTextures = textures;
            gpuTexAlpha = alpha;
        }

        private void CleanupScene3DSessionTextureOverrides()
        {
            foreach (var slot in sessionTextureSlots.Values)
            {
                DeleteTextureIfCreated(ref slot.GlTexId);
                slot.Uploaded = null;
            }

            sessionTextureSlots.Clear();
            sessionTextureFrame = Array.Empty<SessionTextureFrameEntry>();
            lock (scene3DUploadLock)
            {
                pendingSessionTextureGpuSync = desiredSessionTextureOverrides.Count > 0;
            }
        }

        private void SyncSessionMeshGpuOverrides()
        {
            if (sceneInstanceVbo == 0)
            {
                return;
            }

            Dictionary<Scene3DEditKey, IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>>? desired = null;
            lock (scene3DUploadLock)
            {
                if (pendingSessionMeshGpuSync)
                {
                    desired = new Dictionary<Scene3DEditKey, IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>>(desiredSessionMeshOverrides);
                    pendingSessionMeshGpuSync = false;
                }
            }

            if (desired == null)
            {
                return;
            }

            foreach (var key in new List<Scene3DEditKey>(sessionMeshSlots.Keys))
            {
                if (!desired.TryGetValue(key, out var payloads) || !ReferenceEquals(payloads, sessionMeshSlots[key].Payloads))
                {
                    DeleteSessionMeshSlot(sessionMeshSlots[key]);
                    sessionMeshSlots.Remove(key);
                }
            }

            var frame = new List<SessionMeshFrameEntry>();
            foreach (var kvp in desired)
            {
                if (!sessionMeshSlots.TryGetValue(kvp.Key, out var slot))
                {
                    slot = new SessionMeshSlot(kvp.Value);
                    sessionMeshSlots[kvp.Key] = slot;
                }

                if (!slot.Uploaded)
                {
                    foreach (var payload in kvp.Value)
                    {
                        slot.GpuMeshes[payload.Key] = payload.Value.IsValid
                            ? CreateSceneGpuMesh(payload.Value.InterleavedPosNormUv, payload.Value.Indices)
                            : null;
                    }
                    slot.Uploaded = true;
                }

                foreach (var gpu in slot.GpuMeshes)
                {
                    frame.Add(new SessionMeshFrameEntry(gpu.Key, gpu.Value));
                }
            }

            sessionMeshFrame = frame.ToArray();
            GL.BindVertexArray(0);
        }

        private SceneUniqueGpuMesh[]? ApplySessionMeshOverrides(SceneUniqueGpuMesh[]? gpuMeshes)
        {
            var frame = sessionMeshFrame;
            if (frame.Length == 0 || gpuMeshes == null)
            {
                return gpuMeshes;
            }

            var effective = (SceneUniqueGpuMesh[])gpuMeshes.Clone();
            for (int i = 0; i < frame.Length; i++)
            {
                if ((uint)frame[i].MeshIndex < (uint)effective.Length && effective[frame[i].MeshIndex] != null)
                {
                    effective[frame[i].MeshIndex] = frame[i].Mesh!;
                }
            }

            return effective;
        }

        private static void DeleteSessionMeshSlot(SessionMeshSlot slot)
        {
            foreach (var mesh in slot.GpuMeshes.Values)
            {
                if (mesh != null)
                {
                    DeleteSceneGpuMesh(mesh);
                }
            }

            slot.GpuMeshes.Clear();
            slot.Uploaded = false;
        }

        private void CleanupScene3DSessionMeshOverrides()
        {
            foreach (var slot in sessionMeshSlots.Values)
            {
                DeleteSessionMeshSlot(slot);
            }

            sessionMeshSlots.Clear();
            sessionMeshFrame = Array.Empty<SessionMeshFrameEntry>();
            lock (scene3DUploadLock)
            {
                pendingSessionMeshGpuSync = desiredSessionMeshOverrides.Count > 0;
            }
        }

        private void SyncSessionMaterialGpuTextures()
        {
            Dictionary<Scene3DEditKey, MaterialLivePreviewOverride>? desired = null;
            lock (scene3DUploadLock)
            {
                if (pendingSessionMaterialGpuSync)
                {
                    desired = new Dictionary<Scene3DEditKey, MaterialLivePreviewOverride>(desiredSessionMaterialOverrides);
                    pendingSessionMaterialGpuSync = false;
                }
            }

            if (desired == null)
            {
                return;
            }

            bool anyBound = false;
            for (int i = sessionMaterialSlots.Count - 1; i >= 0; i--)
            {
                var slot = sessionMaterialSlots[i];
                if (!desired.ContainsKey(slot.Key))
                {
                    DeleteSessionSlotTextures(slot);
                    sessionMaterialSlots.RemoveAt(i);
                }
            }

            foreach (var kvp in desired)
            {
                SessionMaterialSlot? slot = null;
                for (int i = 0; i < sessionMaterialSlots.Count; i++)
                {
                    if (sessionMaterialSlots[i].Key == kvp.Key)
                    {
                        slot = sessionMaterialSlots[i];
                        break;
                    }
                }

                if (slot == null)
                {
                    slot = new SessionMaterialSlot(kvp.Key, kvp.Value);
                    sessionMaterialSlots.Add(slot);
                }
                else
                {
                    slot.Override = kvp.Value;
                }

                var ov = kvp.Value;
                anyBound |= SyncSingleLiveOverrideTexture(
                    ov.BaseColorTextureMode == LiveTextureOverrideMode.Replace ? ov.BaseColorTexture : null,
                    ref slot.UploadedBase,
                    ref slot.BaseTexId);
                slot.BaseHasAlpha = slot.BaseTexId != 0 && slot.UploadedBase is { HasAlpha: true };
                anyBound |= SyncSingleLiveOverrideTexture(
                    ov.NormalTextureMode == LiveTextureOverrideMode.Replace ? ov.NormalTexture : null,
                    ref slot.UploadedNormal,
                    ref slot.NormalTexId);
                anyBound |= SyncSingleLiveOverrideTexture(
                    ov.MaskTextureMode == LiveTextureOverrideMode.Replace ? ov.MaskTexture : null,
                    ref slot.UploadedMask,
                    ref slot.MaskTexId);
                anyBound |= SyncSingleLiveOverrideTexture(
                    ov.EmissionTextureMode == LiveTextureOverrideMode.Replace ? ov.EmissionTexture : null,
                    ref slot.UploadedEmission,
                    ref slot.EmissionTexId);
            }

            sessionMaterialSlotsFrame = sessionMaterialSlots.ToArray();
            if (anyBound)
            {
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private void CleanupScene3DSessionMaterialTextures()
        {
            for (int i = 0; i < sessionMaterialSlots.Count; i++)
            {
                DeleteSessionSlotTextures(sessionMaterialSlots[i]);
            }

            sessionMaterialSlots.Clear();
            sessionMaterialSlotsFrame = Array.Empty<SessionMaterialSlot>();
            lock (scene3DUploadLock)
            {
                pendingSessionMaterialGpuSync = desiredSessionMaterialOverrides.Count > 0;
            }
        }

        private static void DeleteSessionSlotTextures(SessionMaterialSlot slot)
        {
            DeleteTextureIfCreated(ref slot.BaseTexId);
            DeleteTextureIfCreated(ref slot.NormalTexId);
            DeleteTextureIfCreated(ref slot.MaskTexId);
            DeleteTextureIfCreated(ref slot.EmissionTexId);
            slot.UploadedBase = null;
            slot.UploadedNormal = null;
            slot.UploadedMask = null;
            slot.UploadedEmission = null;
            slot.BaseHasAlpha = false;
        }

        private static MaterialLivePreviewOverride? ResolveItemMaterialOverride(
            Scene3DRenderItem item,
            MaterialLivePreviewOverride? editorOverride,
            SessionMaterialSlot[] sessionSlots,
            out int sessionSlotIndex)
        {
            sessionSlotIndex = -1;
            if (item.IsCollider)
            {
                return null;
            }

            if (editorOverride != null && MaterialLivePreviewService.MatchesSceneItem(item, editorOverride))
            {
                return editorOverride;
            }

            for (int i = 0; i < sessionSlots.Length; i++)
            {
                if (MaterialLivePreviewService.MatchesSceneItem(item, sessionSlots[i].Override))
                {
                    sessionSlotIndex = i;
                    return sessionSlots[i].Override;
                }
            }

            return null;
        }

        private static int EncodeSessionSentinel(int slotIndex, int channel)
            => SessionOverrideSentinelBase - (slotIndex * SessionOverrideChannelCount + channel);

        private static bool TryDecodeSessionSentinel(int texIndex, out int slotIndex, out int channel)
        {
            if (texIndex > SessionOverrideSentinelBase)
            {
                slotIndex = -1;
                channel = -1;
                return false;
            }

            int v = SessionOverrideSentinelBase - texIndex;
            slotIndex = v / SessionOverrideChannelCount;
            channel = v % SessionOverrideChannelCount;
            return true;
        }

        private static int GetSessionSlotTexId(SessionMaterialSlot slot, int channel) => channel switch
        {
            SessionChannelBase => slot.BaseTexId,
            SessionChannelNormal => slot.NormalTexId,
            SessionChannelMask => slot.MaskTexId,
            SessionChannelEmission => slot.EmissionTexId,
            _ => 0
        };

        private static int ResolveSessionSentinelTexId(SessionMaterialSlot[] sessionSlots, int texIndex)
        {
            if (!TryDecodeSessionSentinel(texIndex, out int slotIndex, out int channel)
                || (uint)slotIndex >= (uint)sessionSlots.Length)
            {
                return 0;
            }

            return GetSessionSlotTexId(sessionSlots[slotIndex], channel);
        }
    }
}
