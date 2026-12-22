#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly record struct SceneBatchKey(
    int MeshIndex,
    int TexIndex,
    int NormalTexIndex,
    int MaskTexIndex,
    int MaskPackingKind,
    int EmissionTexIndex,
    int AlphaMode,
    bool IsDoubleSided,
    bool IsToon,
    int NormalScaleQuantized,
    int ShadingMode);

internal readonly struct SceneDrawSpan
{
    public SceneDrawSpan(SceneBatchKey key, int baseInstance, int count, float minDistSq)
    {
        Key = key;
        BaseInstance = baseInstance;
        Count = count;
        MinDistSq = minDistSq;
    }

    public SceneBatchKey Key { get; }
    public int BaseInstance { get; }
    public int Count { get; }
    public float MinDistSq { get; }
}

internal sealed class SessionMaterialSlot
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

/// <summary>CPU material keys and packed instance data, owned by a single viewport.
/// Slots and resident mesh handles are borrowed for Build/Pack only. No GL context is needed.</summary>
internal sealed class SceneDrawPlanner
{
    private const int InstanceFloatStride = 32; // 16 mat4 + 4 tint + 4 uvScaleOffset + 4 pbrParams + 4 emissionAndMode
    internal const int LiveOverrideBaseTexSentinel = -2;
    internal const int LiveOverrideNormalTexSentinel = -3;
    internal const int LiveOverrideMaskTexSentinel = -4;
    internal const int LiveOverrideEmissionTexSentinel = -5;
    internal const int SessionOverrideSentinelBase = -100;
    private const int SessionOverrideChannelCount = 4;
    private const int SessionChannelBase = 0;
    private const int SessionChannelNormal = 1;
    private const int SessionChannelMask = 2;
    private const int SessionChannelEmission = 3;

    private static readonly Comparison<SceneDrawSpan> CompareSpanFrontToBack =
        static (a, b) => a.MinDistSq.CompareTo(b.MinDistSq);

    private static readonly Comparison<SceneDrawSpan> CompareSpanBackToFront =
        static (a, b) => b.MinDistSq.CompareTo(a.MinDistSq);
    private float[] _instances = Array.Empty<float>();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _cullable = new();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _doubleSided = new();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _overlays = new();
    internal readonly List<SceneDrawSpan> Cullable = new();
    internal readonly List<SceneDrawSpan> DoubleSided = new();
    internal readonly List<SceneDrawSpan> Overlays = new();

    private readonly List<SceneBatchKey> _staleBucketKeys = new();

    internal float[] InstanceData => _instances;

    internal void Clear(bool releaseBuffer)
    {
        _cullable.Clear();
        _doubleSided.Clear();
        _overlays.Clear();
        Cullable.Clear();
        DoubleSided.Clear();
        Overlays.Clear();
        _staleBucketKeys.Clear();
        if (releaseBuffer)
        {
            _instances = Array.Empty<float>();
            _cullable.TrimExcess();
            _doubleSided.TrimExcess();
            _overlays.TrimExcess();
            Cullable.TrimExcess();
            DoubleSided.TrimExcess();
            Overlays.TrimExcess();
            _staleBucketKeys.TrimExcess();
        }
    }

    internal (int Opaque, int Overlay) Build(
        List<Scene3DRenderItem> sceneFrustumVisibleScratch,
        SceneUniqueGpuMesh[]? gpuMeshes, Dictionary<int, int>? animatedItemMeshIndices,
        int[]? gpuTextures, bool[]? gpuTexAlpha, bool enableSceneTextures, bool usePbrShader, bool isUnifiedSingle,
        MaterialLivePreviewOverride? liveOverride, Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots, OpenTK.Mathematics.Vector4[]? singleAssetTints,
        int liveOverrideBaseTexId, int liveOverrideNormalTexId, int liveOverrideMaskTexId, int liveOverrideEmissionTexId,
        bool liveOverrideBaseHasAlpha)
    {
        foreach (var list in _cullable.Values) list.Clear();
        foreach (var list in _doubleSided.Values) list.Clear();
        foreach (var list in _overlays.Values) list.Clear();
        int meshCount = gpuMeshes?.Length ?? 0;
        int visibleOpaque = 0;
        int visibleOverlay = 0;
        static int ResolveUploadedTexIndex(int[]? textures, int idx)
            => (textures != null && (uint)idx < (uint)textures.Length && textures[idx] != 0) ? idx : -1;

        static int ResolveLiveChannelTexIndex(LiveTextureOverrideMode mode, int sentinel, int liveGlTexId, int fallbackOriginalIdx)
            => mode switch
            {
                LiveTextureOverrideMode.Clear => -1,
                LiveTextureOverrideMode.Replace => liveGlTexId != 0 ? sentinel : fallbackOriginalIdx,
                _ => fallbackOriginalIdx
            };

        for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
        {
            var item = sceneFrustumVisibleScratch[i];
            var transformOverride = transformOverrides.Length > 0 ? SceneItemOverrides.FindTransformOverrideForItem(item, transformOverrides) : null;
            bool hasTransformOverride = transformOverride != null;
            int effectiveMeshIdx = animatedItemMeshIndices != null && animatedItemMeshIndices.TryGetValue(item.Index, out int animMeshIdx)
                ? animMeshIdx
                : item.MeshIndex;
            if (gpuMeshes == null || (uint)effectiveMeshIdx >= (uint)meshCount || gpuMeshes[effectiveMeshIdx] == null)
            {
                continue;
            }

            var effectiveWorldMatrix = hasTransformOverride ? transformOverride!.WorldMatrix : item.WorldMatrix;
            bool effectiveIsActive = hasTransformOverride ? transformOverride!.IsActive : item.IsActive;

            var itemOverride = ResolveItemMaterialOverride(item, liveOverride, sessionSlots, out int sessionSlotIndex);
            bool isLiveOverridden = itemOverride != null;
            int baseSentinel = LiveOverrideBaseTexSentinel;
            int normalSentinel = LiveOverrideNormalTexSentinel;
            int maskSentinel = LiveOverrideMaskTexSentinel;
            int emissionSentinel = LiveOverrideEmissionTexSentinel;
            int overrideBaseTexId = liveOverrideBaseTexId;
            int overrideNormalTexId = liveOverrideNormalTexId;
            int overrideMaskTexId = liveOverrideMaskTexId;
            int overrideEmissionTexId = liveOverrideEmissionTexId;
            if (sessionSlotIndex >= 0)
            {
                var slot = sessionSlots[sessionSlotIndex];
                baseSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelBase);
                normalSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelNormal);
                maskSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelMask);
                emissionSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelEmission);
                overrideBaseTexId = slot.BaseTexId;
                overrideNormalTexId = slot.NormalTexId;
                overrideMaskTexId = slot.MaskTexId;
                overrideEmissionTexId = slot.EmissionTexId;
            }

            int origTexIdx = ResolveUploadedTexIndex(gpuTextures, item.TextureIndex);
            int origNormalIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.NormalTextureIndex) : -1;
            int origMaskIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.MaskTextureIndex) : -1;
            int origEmissionIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.EmissionTextureIndex) : -1;

            int effectiveTexIdx = isLiveOverridden
                ? ResolveLiveChannelTexIndex(itemOverride!.BaseColorTextureMode, baseSentinel, overrideBaseTexId, origTexIdx)
                : origTexIdx;
            int effectiveNormalIdx = (usePbrShader && isLiveOverridden)
                ? ResolveLiveChannelTexIndex(itemOverride!.NormalTextureMode, normalSentinel, overrideNormalTexId, origNormalIdx)
                : origNormalIdx;
            int effectiveMaskIdx = (usePbrShader && isLiveOverridden)
                ? ResolveLiveChannelTexIndex(itemOverride!.MaskTextureMode, maskSentinel, overrideMaskTexId, origMaskIdx)
                : origMaskIdx;
            int effectiveEmissionIdx = (usePbrShader && isLiveOverridden)
                ? ResolveLiveChannelTexIndex(itemOverride!.EmissionTextureMode, emissionSentinel, overrideEmissionTexId, origEmissionIdx)
                : origEmissionIdx;

            float effectiveNormalScale = isLiveOverridden ? itemOverride!.NormalScale : item.NormalScale;
            int normalScaleQuantized = effectiveNormalIdx != -1
                ? Math.Clamp((int)MathF.Round(effectiveNormalScale * 100f), 0, 400)
                : 100;

            int effectiveMaskPackingKind = 0;
            if (effectiveMaskIdx != -1)
            {
                if (isLiveOverridden)
                {
                    effectiveMaskPackingKind = itemOverride!.MaskPackingKind > 0
                        ? itemOverride.MaskPackingKind
                        : (itemOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                            ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                            : item.MaskPackingKind);
                }
                else
                {
                    effectiveMaskPackingKind = item.MaskPackingKind;
                }
            }

            int effectiveAlphaMode = isLiveOverridden ? itemOverride!.AlphaMode : item.AlphaMode;
            bool effectiveIsDoubleSided = isLiveOverridden ? itemOverride!.IsDoubleSided : item.IsDoubleSided;
            bool effectiveIsToon = isLiveOverridden ? itemOverride!.IsToon : item.IsToon;
            int effectiveShadingMode = isLiveOverridden ? (int)itemOverride!.ShadingMode : (int)item.ShadingMode;
            float effectiveTintW = isLiveOverridden ? itemOverride!.Tint.W : item.Tint.W;
            if (!isLiveOverridden && singleAssetTints != null && (uint)item.Index < (uint)singleAssetTints.Length)
            {
                effectiveTintW *= singleAssetTints[item.Index].W;
            }

            var bucketKey = new SceneBatchKey(
                MeshIndex: effectiveMeshIdx,
                TexIndex: effectiveTexIdx,
                NormalTexIndex: effectiveNormalIdx,
                MaskTexIndex: effectiveMaskIdx,
                MaskPackingKind: effectiveMaskPackingKind,
                EmissionTexIndex: effectiveEmissionIdx,
                AlphaMode: effectiveAlphaMode,
                IsDoubleSided: effectiveIsDoubleSided,
                IsToon: effectiveIsToon,
                NormalScaleQuantized: normalScaleQuantized,
                ShadingMode: effectiveShadingMode);

            bool texHasAlpha = enableSceneTextures
                && (effectiveTexIdx == LiveOverrideBaseTexSentinel
                    ? liveOverrideBaseHasAlpha
                    : sessionSlotIndex >= 0 && effectiveTexIdx == baseSentinel
                    ? sessionSlots[sessionSlotIndex].BaseHasAlpha
                    : (effectiveTexIdx >= 0
                        && gpuTexAlpha != null
                        && effectiveTexIdx < gpuTexAlpha.Length
                        && gpuTexAlpha[effectiveTexIdx]));
            bool isOverlay = item.IsCollider || !effectiveIsActive || effectiveAlphaMode == 2 || effectiveTintW < 0.95f;

            Dictionary<SceneBatchKey, List<Scene3DRenderItem>> targetMap;
            if (isOverlay)
            {
                targetMap = _overlays;
                visibleOverlay++;
            }
            else
            {
                bool preserveAlpha = isLiveOverridden ? effectiveAlphaMode != 0 : item.PreserveAlpha;
                // Keep backface culling enabled only for full multi-object Scene 3D navigation.
                // Standalone Asset List Mesh/ModelGroup previews keep CullFace disabled (matching Blender
                // solid view and the original mesh previewer) so open shells, mirrored prefab meshes, and
                // custom Cull-Off VFX materials never render inside-out when previewed standalone.
                bool canBackfaceCull = !isUnifiedSingle
                    && !effectiveIsDoubleSided
                    && effectiveAlphaMode == 0
                    && !preserveAlpha
                    && !texHasAlpha
                    && Scene3DOcclusionCuller.ComputeUpper3x3Determinant(effectiveWorldMatrix) >= 0f;
                targetMap = canBackfaceCull ? _cullable : _doubleSided;
                visibleOpaque++;
            }

            if (!targetMap.TryGetValue(bucketKey, out var bucket))
            {
                bucket = new List<Scene3DRenderItem>(4);
                targetMap[bucketKey] = bucket;
            }
            bucket.Add(item);
        }
        return (visibleOpaque, visibleOverlay);
    }

    internal int Pack(int visibleTotal, Scene3DPreviewSnapshot? snapshot,
        System.Numerics.Vector3 activeCamPos, MaterialLivePreviewOverride? liveOverride,
        Scene3DLiveTransformOverride[] transformOverrides, SessionMaterialSlot[] sessionSlots,
        OpenTK.Mathematics.Vector4[]? singleAssetTints)
    {
        // Pack ALL visible instance matrices + tints + UV scale/offset into a single contiguous buffer -> 1 GPU upload!
        int requiredFloats = visibleTotal * InstanceFloatStride;
        if (_instances.Length < requiredFloats)
        {
            _instances = new float[Math.Max(requiredFloats, _instances.Length * 2)];
        }

        int writeCursor = 0;
        PackBucketsToSpans(_cullable, Cullable, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);
        PackBucketsToSpans(_doubleSided, DoubleSided, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);
        PackBucketsToSpans(_overlays, Overlays, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);

        // Sort opaque spans front-to-back to maximize GPU Early-Z rejection, overlays back-to-front for blending
        if (Cullable.Count > 1)
        {
            Cullable.Sort(CompareSpanFrontToBack);
        }
        if (DoubleSided.Count > 1)
        {
            DoubleSided.Sort(CompareSpanFrontToBack);
        }
        if (Overlays.Count > 1)
        {
            Overlays.Sort(CompareSpanBackToFront);
        }
        PruneEmptyBuckets(_cullable);
        PruneEmptyBuckets(_doubleSided);
        PruneEmptyBuckets(_overlays);
        return writeCursor;
    }

    private void PruneEmptyBuckets(Dictionary<SceneBatchKey, List<Scene3DRenderItem>> buckets)
    {
        if (buckets.Count == 0) return;
        _staleBucketKeys.Clear();
        foreach (var kvp in buckets)
        {
            if (kvp.Value.Count == 0)
            {
                _staleBucketKeys.Add(kvp.Key);
            }
        }
        for (int i = 0; i < _staleBucketKeys.Count; i++)
        {
            buckets.Remove(_staleBucketKeys[i]);
        }
        _staleBucketKeys.Clear();
    }

    private void PackBucketsToSpans(
        Dictionary<SceneBatchKey, List<Scene3DRenderItem>> buckets,
        List<SceneDrawSpan> dstSpans,
        Scene3DPreviewSnapshot? snapshot,
        System.Numerics.Vector3 cameraPos,
        MaterialLivePreviewOverride? liveOverride,
        Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        ref int writeCursor)
    {
        dstSpans.Clear();
        foreach (var kvp in buckets)
        {
            var bucket = kvp.Value;
            if (bucket.Count == 0) continue;
            int baseInst = writeCursor;
            float minDistSq = float.PositiveInfinity;
            for (int k = 0; k < bucket.Count; k++)
            {
                var item = bucket[k];
                var transformOverride = transformOverrides.Length > 0 ? SceneItemOverrides.FindTransformOverrideForItem(item, transformOverrides) : null;
                SceneItemOverrides.ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out var effectiveWorld, out var effectiveMin, out var effectiveMax, out var effectiveIsActive);
                var itemOverride = ResolveItemMaterialOverride(item, liveOverride, sessionSlots, out _);
                WriteInstanceToBuffer(item, effectiveWorld, effectiveIsActive, itemOverride, singleAssetTints, _instances, writeCursor * InstanceFloatStride);
                writeCursor++;

                var closest = System.Numerics.Vector3.Clamp(cameraPos, effectiveMin, effectiveMax);
                float dSq = System.Numerics.Vector3.DistanceSquared(cameraPos, closest);
                if (dSq < minDistSq) minDistSq = dSq;
            }
            dstSpans.Add(new SceneDrawSpan(kvp.Key, baseInst, bucket.Count, minDistSq));
        }
    }

    private static void WriteInstanceToBuffer(
        Scene3DRenderItem item,
        System.Numerics.Matrix4x4 effectiveWorldMatrix,
        bool effectiveIsActive,
        MaterialLivePreviewOverride? liveOverride,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        float[] dst,
        int offset)
    {
        var m = effectiveWorldMatrix;
        // Row-vector System.Numerics.Matrix4x4 memory layout matches GLSL column-major mat4 directly
        dst[offset + 0] = m.M11; dst[offset + 1] = m.M12; dst[offset + 2] = m.M13; dst[offset + 3] = m.M14;
        dst[offset + 4] = m.M21; dst[offset + 5] = m.M22; dst[offset + 6] = m.M23; dst[offset + 7] = m.M24;
        dst[offset + 8] = m.M31; dst[offset + 9] = m.M32; dst[offset + 10] = m.M33; dst[offset + 11] = m.M34;
        dst[offset + 12] = m.M41; dst[offset + 13] = m.M42; dst[offset + 14] = m.M43; dst[offset + 15] = m.M44;

        bool useOverride = !item.IsCollider && liveOverride != null;

        var t = useOverride ? liveOverride!.Tint : item.Tint;
        if (!useOverride && singleAssetTints != null && (uint)item.Index < (uint)singleAssetTints.Length)
        {
            var tintOverride = singleAssetTints[item.Index];
            t = new System.Numerics.Vector4(
                t.X * tintOverride.X,
                t.Y * tintOverride.Y,
                t.Z * tintOverride.Z,
                t.W * tintOverride.W);
        }
        if (!effectiveIsActive && item.IsActive)
        {
            t = new System.Numerics.Vector4(t.X, t.Y, t.Z, MathF.Min(t.W, 0.38f));
        }
        dst[offset + 16] = t.X;
        dst[offset + 17] = t.Y;
        dst[offset + 18] = t.Z;
        dst[offset + 19] = t.W;

        var uv = useOverride ? liveOverride!.UvScaleOffset : item.UvScaleOffset;
        dst[offset + 20] = uv.X;
        dst[offset + 21] = uv.Y;
        dst[offset + 22] = uv.Z;
        dst[offset + 23] = uv.W;

        dst[offset + 24] = useOverride ? liveOverride!.Metallic : item.Metallic;
        dst[offset + 25] = useOverride ? liveOverride!.Roughness : item.Roughness;
        dst[offset + 26] = useOverride ? liveOverride!.AlphaCutoff : item.AlphaCutoff;
        dst[offset + 27] = (useOverride ? liveOverride!.IsUnlit : item.IsUnlit) ? 1f : 0f;

        var em = useOverride ? liveOverride!.EmissionColor : item.EmissionColor;
        dst[offset + 28] = em.X;
        dst[offset + 29] = em.Y;
        dst[offset + 30] = em.Z;
        dst[offset + 31] = useOverride ? liveOverride!.AlphaMode : item.AlphaMode;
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

    internal static bool TryDecodeSessionSentinel(int texIndex, out int slotIndex, out int channel)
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

    internal static int ResolveSessionSentinelTexId(SessionMaterialSlot[] sessionSlots, int texIndex)
    {
        if (!TryDecodeSessionSentinel(texIndex, out int slotIndex, out int channel)
            || (uint)slotIndex >= (uint)sessionSlots.Length)
        {
            return 0;
        }

        return GetSessionSlotTexId(sessionSlots[slotIndex], channel);
    }
}
