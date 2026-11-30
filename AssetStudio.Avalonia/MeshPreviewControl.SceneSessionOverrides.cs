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
            }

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
                }
            }

            if (removed)
            {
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
            }

            if (changed)
            {
                RequestNextFrameRendering();
            }
        }

        private void ResetSessionOverridesLocked()
        {
            activeSceneLiveTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
            desiredSessionMaterialOverrides.Clear();
            pendingSessionMaterialGpuSync = true;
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
