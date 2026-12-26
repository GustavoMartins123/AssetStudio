#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly record struct SceneSamplerBatchKey(
    int WrapU,
    int WrapV,
    int WrapW,
    int FilterMode,
    int AnisoLevel,
    int MipBiasBits,
    bool HasExplicit)
{
    public static SceneSamplerBatchKey From(MaterialSamplerSettings? sampler)
    {
        if (sampler == null || !sampler.HasExplicitSettings)
        {
            return default;
        }
        return new SceneSamplerBatchKey(
            sampler.WrapU,
            sampler.WrapV,
            sampler.WrapW,
            sampler.FilterMode,
            sampler.AnisoLevel,
            BitConverter.SingleToInt32Bits(float.IsFinite(sampler.MipBias) ? sampler.MipBias : 0f),
            true);
    }

    public MaterialSamplerSettings? ToSettings()
        => HasExplicit
            ? new MaterialSamplerSettings(
                WrapU,
                WrapV,
                WrapW,
                FilterMode,
                AnisoLevel,
                BitConverter.Int32BitsToSingle(MipBiasBits),
                true)
            : null;
}

internal readonly record struct SceneMaterialBatchParams(
    int NormalEncoding,
    int DetailNormalEncoding,
    float OcclusionStrength,
    System.Numerics.Vector2 MetallicRemap,
    System.Numerics.Vector2 AoRemap,
    System.Numerics.Vector2 SmoothnessRemap,
    System.Numerics.Vector3 SpecularColorLinear,
    System.Numerics.Vector4 NormalUvScaleOffset,
    System.Numerics.Vector4 MaskUvScaleOffset,
    System.Numerics.Vector4 EmissionUvScaleOffset,
    System.Numerics.Vector4 DetailUvScaleOffset,
    System.Numerics.Vector4 HeightUvScaleOffset,
    float DetailAlbedoScale,
    float DetailNormalScale,
    float HeightScale,
    float ParallaxScale,
    float ClearCoat,
    float ClearCoatRoughness,
    float Anisotropy,
    float Transmission,
    float Ior,
    float SubsurfaceMask,
    System.Numerics.Vector3 SubsurfaceColorLinear,
    SceneSamplerBatchKey BaseSampler,
    SceneSamplerBatchKey NormalSampler,
    SceneSamplerBatchKey MaskSampler,
    SceneSamplerBatchKey EmissionSampler,
    SceneSamplerBatchKey DetailAlbedoSampler,
    SceneSamplerBatchKey DetailNormalSampler,
    SceneSamplerBatchKey HeightSampler);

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
    int ShadingMode,
    int DetailAlbedoTexIndex = -1,
    int DetailNormalTexIndex = -1,
    int HeightTexIndex = -1,
    int MaterialFlags = 0,
    SceneMaterialBatchParams Extended = default);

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
    public MaterialSamplerSettings? UploadedBaseSampler;
    public MaterialSamplerSettings? UploadedNormalSampler;
    public MaterialSamplerSettings? UploadedMaskSampler;
    public MaterialSamplerSettings? UploadedEmissionSampler;
    public bool UploadedBaseHasMipmaps;
    public bool UploadedNormalHasMipmaps;
    public bool UploadedMaskHasMipmaps;
    public bool UploadedEmissionHasMipmaps;
    public bool BaseHasAlpha;
}

/// <summary>CPU material keys and packed instance data, owned by a single viewport.
/// Slots and resident mesh handles are borrowed for Build/Pack only. No GL context is needed.</summary>
internal sealed class SceneDrawPlanner
{
    internal const int BatchFlagNormalFlipGreen = 1 << 0;
    internal const int BatchFlagDetailNormalFlipGreen = 1 << 1;
    internal const int BatchFlagSmoothnessFromAlbedoAlpha = 1 << 2;
    internal const int BatchFlagIsSpecularWorkflow = 1 << 3;
    internal const int BatchFlagBaseUsesUv1 = 1 << 4;
    internal const int BatchFlagDetailUsesUv1 = 1 << 5;
    internal const int BatchFlagHasDetailAlbedo = 1 << 6;
    internal const int BatchFlagHasDetailNormal = 1 << 7;
    internal const int BatchFlagHasHeight = 1 << 8;
    internal const int BatchFlagHasClearCoat = 1 << 9;
    internal const int BatchFlagHasAnisotropy = 1 << 10;
    internal const int BatchFlagHasTransmission = 1 << 11;
    internal const int BatchFlagHasSubsurface = 1 << 12;

    private static readonly System.Numerics.Vector2 IdentityRemap = new(0f, 1f);

    private const int InstanceFloatStride = 32; // 16 mat4 + 4 tint + 4 uvScaleOffset + 4 pbrParams + 4 emissionAndMode
    internal const int LiveOverrideBaseTexSentinel = -2;
    internal const int LiveOverrideNormalTexSentinel = -3;
    internal const int LiveOverrideMaskTexSentinel = -4;
    internal const int LiveOverrideEmissionTexSentinel = -5;
    internal const int LiveOverrideDetailAlbedoTexSentinel = -6;
    internal const int LiveOverrideDetailNormalTexSentinel = -7;
    internal const int LiveOverrideHeightTexSentinel = -8;
    internal const int SessionOverrideSentinelBase = -100;
    private const int SessionOverrideChannelCount = 4;
    private const int SessionChannelBase = 0;
    private const int SessionChannelNormal = 1;
    private const int SessionChannelMask = 2;
    private const int SessionChannelEmission = 3;

    private static readonly Comparison<SceneDrawSpan> CompareSpanFrontToBack =
        static (a, b) => a.MinDistSq.CompareTo(b.MinDistSq);

    private static readonly Comparison<OverlaySortItem> CompareOverlayBackToFront = static (a, b) =>
    {
        int cmp = b.DistSq.CompareTo(a.DistSq);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = a.ItemIndex.CompareTo(b.ItemIndex);
        return cmp != 0 ? cmp : a.Ordinal.CompareTo(b.Ordinal);
    };

    private readonly struct ResolvedDrawMeta
    {
        public ResolvedDrawMeta(
            Scene3DRenderItem item,
            Scene3DLiveTransformOverride? transformOverride,
            MaterialLivePreviewOverride? materialOverride)
        {
            Item = item;
            TransformOverride = transformOverride;
            MaterialOverride = materialOverride;
        }

        public Scene3DRenderItem Item { get; }
        public Scene3DLiveTransformOverride? TransformOverride { get; }
        public MaterialLivePreviewOverride? MaterialOverride { get; }
    }

    private readonly struct OverlayDrawEntry
    {
        public OverlayDrawEntry(SceneBatchKey key, int metaIndex, int itemIndex, int ordinal)
        {
            Key = key;
            MetaIndex = metaIndex;
            ItemIndex = itemIndex;
            Ordinal = ordinal;
        }

        public SceneBatchKey Key { get; }
        public int MetaIndex { get; }
        public int ItemIndex { get; }
        public int Ordinal { get; }
    }

    private readonly struct OverlaySortItem
    {
        public OverlaySortItem(SceneBatchKey key, int metaIndex, float distSq, int itemIndex, int ordinal)
        {
            Key = key;
            MetaIndex = metaIndex;
            DistSq = distSq;
            ItemIndex = itemIndex;
            Ordinal = ordinal;
        }

        public SceneBatchKey Key { get; }
        public int MetaIndex { get; }
        public float DistSq { get; }
        public int ItemIndex { get; }
        public int Ordinal { get; }
    }

    private readonly struct CachedItemState
    {
        public CachedItemState(
            Scene3DRenderItem item,
            int effectiveMeshIdx,
            SceneUniqueGpuMesh? gpuMesh,
            int texId0,
            int texId1,
            int texId2,
            int texId3,
            int texId4,
            int texId5,
            int texId6,
            bool tex0HasAlpha)
        {
            Item = item;
            EffectiveMeshIdx = effectiveMeshIdx;
            GpuMesh = gpuMesh;
            TexId0 = texId0;
            TexId1 = texId1;
            TexId2 = texId2;
            TexId3 = texId3;
            TexId4 = texId4;
            TexId5 = texId5;
            TexId6 = texId6;
            Tex0HasAlpha = tex0HasAlpha;
        }

        public Scene3DRenderItem Item { get; }
        public int EffectiveMeshIdx { get; }
        public SceneUniqueGpuMesh? GpuMesh { get; }
        public int TexId0 { get; }
        public int TexId1 { get; }
        public int TexId2 { get; }
        public int TexId3 { get; }
        public int TexId4 { get; }
        public int TexId5 { get; }
        public int TexId6 { get; }
        public bool Tex0HasAlpha { get; }
    }

    private readonly struct TransformOverrideSnapshot : IEquatable<TransformOverrideSnapshot>
    {
        public TransformOverrideSnapshot(Scene3DLiveTransformOverride? ov)
        {
            if (ov == null)
            {
                IsNull = true;
                GameObjectPathId = 0;
                SourceFileName = string.Empty;
                WorldMatrix = default;
                IsActive = false;
                return;
            }

            IsNull = false;
            GameObjectPathId = ov.GameObjectPathId;
            SourceFileName = ov.SourceFileName;
            WorldMatrix = ov.WorldMatrix;
            IsActive = ov.IsActive;
        }

        public bool IsNull { get; }
        public long GameObjectPathId { get; }
        public string SourceFileName { get; }
        public System.Numerics.Matrix4x4 WorldMatrix { get; }
        public bool IsActive { get; }

        public bool Matches(Scene3DLiveTransformOverride? ov)
        {
            if (ov == null)
            {
                return IsNull;
            }
            return !IsNull
                && GameObjectPathId == ov.GameObjectPathId
                && IsActive == ov.IsActive
                && WorldMatrix == ov.WorldMatrix
                && string.Equals(SourceFileName, ov.SourceFileName, StringComparison.Ordinal);
        }

        public bool Equals(TransformOverrideSnapshot other)
            => IsNull == other.IsNull
                && GameObjectPathId == other.GameObjectPathId
                && IsActive == other.IsActive
                && WorldMatrix == other.WorldMatrix
                && string.Equals(SourceFileName, other.SourceFileName, StringComparison.Ordinal);
    }

    private readonly struct MaterialOverrideSnapshot
    {
        public MaterialOverrideSnapshot(MaterialLivePreviewOverride? ov)
        {
            if (ov == null)
            {
                HasValue = false;
                MaterialSourceFileName = null;
                MaterialPathId = 0;
                MaterialName = null;
                Tint = default;
                UvScaleOffset = default;
                Metallic = 0f;
                Roughness = 0f;
                AlphaCutoff = 0f;
                AlphaMode = 0;
                IsUnlit = false;
                IsDoubleSided = false;
                IsToon = false;
                NormalScale = 0f;
                MaskPackingKind = 0;
                ShadingMode = default;
                EmissionColor = default;
                BaseColorTextureMode = default;
                NormalTextureMode = default;
                MaskTextureMode = default;
                EmissionTextureMode = default;
                BaseColorTexture = null;
                NormalTexture = null;
                MaskTexture = null;
                EmissionTexture = null;
                ShaderTextureOverrides = null;
                Surface = null;
                return;
            }

            HasValue = true;
            MaterialSourceFileName = ov.MaterialSourceFileName;
            MaterialPathId = ov.MaterialPathId;
            MaterialName = ov.MaterialName;
            Tint = ov.Tint;
            UvScaleOffset = ov.UvScaleOffset;
            Metallic = ov.Metallic;
            Roughness = ov.Roughness;
            AlphaCutoff = ov.AlphaCutoff;
            AlphaMode = ov.AlphaMode;
            IsUnlit = ov.IsUnlit;
            IsDoubleSided = ov.IsDoubleSided;
            IsToon = ov.IsToon;
            NormalScale = ov.NormalScale;
            MaskPackingKind = ov.MaskPackingKind;
            ShadingMode = ov.ShadingMode;
            EmissionColor = ov.EmissionColor;
            BaseColorTextureMode = ov.BaseColorTextureMode;
            NormalTextureMode = ov.NormalTextureMode;
            MaskTextureMode = ov.MaskTextureMode;
            EmissionTextureMode = ov.EmissionTextureMode;
            BaseColorTexture = ov.BaseColorTexture;
            NormalTexture = ov.NormalTexture;
            MaskTexture = ov.MaskTexture;
            EmissionTexture = ov.EmissionTexture;
            ShaderTextureOverrides = ov.ShaderTextureOverrides;
            Surface = ov.Surface;
        }

        public bool HasValue { get; }
        public string? MaterialSourceFileName { get; }
        public long MaterialPathId { get; }
        public string? MaterialName { get; }
        public System.Numerics.Vector4 Tint { get; }
        public System.Numerics.Vector4 UvScaleOffset { get; }
        public float Metallic { get; }
        public float Roughness { get; }
        public float AlphaCutoff { get; }
        public int AlphaMode { get; }
        public bool IsUnlit { get; }
        public bool IsDoubleSided { get; }
        public bool IsToon { get; }
        public float NormalScale { get; }
        public int MaskPackingKind { get; }
        public Scene3DShadingMode ShadingMode { get; }
        public System.Numerics.Vector3 EmissionColor { get; }
        public LiveTextureOverrideMode BaseColorTextureMode { get; }
        public LiveTextureOverrideMode NormalTextureMode { get; }
        public LiveTextureOverrideMode MaskTextureMode { get; }
        public LiveTextureOverrideMode EmissionTextureMode { get; }
        public MaterialLiveTexturePayload? BaseColorTexture { get; }
        public MaterialLiveTexturePayload? NormalTexture { get; }
        public MaterialLiveTexturePayload? MaskTexture { get; }
        public MaterialLiveTexturePayload? EmissionTexture { get; }
        public IReadOnlyDictionary<string, MaterialLiveTexturePayload?>? ShaderTextureOverrides { get; }
        public MaterialPbrSurface? Surface { get; }

        public bool Matches(MaterialLivePreviewOverride? ov)
        {
            if (ov == null)
            {
                return !HasValue;
            }

            return HasValue
                && MaterialPathId == ov.MaterialPathId
                && AlphaMode == ov.AlphaMode
                && IsUnlit == ov.IsUnlit
                && IsDoubleSided == ov.IsDoubleSided
                && IsToon == ov.IsToon
                && MaskPackingKind == ov.MaskPackingKind
                && ShadingMode == ov.ShadingMode
                && BaseColorTextureMode == ov.BaseColorTextureMode
                && NormalTextureMode == ov.NormalTextureMode
                && MaskTextureMode == ov.MaskTextureMode
                && EmissionTextureMode == ov.EmissionTextureMode
                && Metallic == ov.Metallic
                && Roughness == ov.Roughness
                && AlphaCutoff == ov.AlphaCutoff
                && NormalScale == ov.NormalScale
                && Tint == ov.Tint
                && UvScaleOffset == ov.UvScaleOffset
                && EmissionColor == ov.EmissionColor
                && ReferenceEquals(BaseColorTexture, ov.BaseColorTexture)
                && ReferenceEquals(NormalTexture, ov.NormalTexture)
                && ReferenceEquals(MaskTexture, ov.MaskTexture)
                && ReferenceEquals(EmissionTexture, ov.EmissionTexture)
                && ShaderTextureOverridesMatch(ShaderTextureOverrides, ov.ShaderTextureOverrides)
                && ReferenceEquals(Surface, ov.Surface)
                && string.Equals(MaterialSourceFileName, ov.MaterialSourceFileName, StringComparison.Ordinal)
                && string.Equals(MaterialName, ov.MaterialName, StringComparison.Ordinal);
        }

        private static bool ShaderTextureOverridesMatch(
            IReadOnlyDictionary<string, MaterialLiveTexturePayload?>? a,
            IReadOnlyDictionary<string, MaterialLiveTexturePayload?>? b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            int countA = a?.Count ?? 0;
            int countB = b?.Count ?? 0;
            if (countA != countB)
            {
                return false;
            }
            if (countA == 0)
            {
                return true;
            }
            foreach (var kvp in a!)
            {
                if (!b!.TryGetValue(kvp.Key, out var otherVal) || !ReferenceEquals(kvp.Value, otherVal))
                {
                    return false;
                }
            }
            return true;
        }
    }

    private readonly struct SessionSlotSnapshot
    {
        public SessionSlotSnapshot(SessionMaterialSlot slot)
        {
            Key = slot.Key;
            Override = new MaterialOverrideSnapshot(slot.Override);
            BaseTexId = slot.BaseTexId;
            NormalTexId = slot.NormalTexId;
            MaskTexId = slot.MaskTexId;
            EmissionTexId = slot.EmissionTexId;
            BaseHasAlpha = slot.BaseHasAlpha;
        }

        public Scene3DEditKey Key { get; }
        public MaterialOverrideSnapshot Override { get; }
        public int BaseTexId { get; }
        public int NormalTexId { get; }
        public int MaskTexId { get; }
        public int EmissionTexId { get; }
        public bool BaseHasAlpha { get; }

        public bool Matches(SessionMaterialSlot slot)
            => Key.Equals(slot.Key)
                && Override.Matches(slot.Override)
                && BaseTexId == slot.BaseTexId
                && NormalTexId == slot.NormalTexId
                && MaskTexId == slot.MaskTexId
                && EmissionTexId == slot.EmissionTexId
                && BaseHasAlpha == slot.BaseHasAlpha;
    }

    private float[] _instances = Array.Empty<float>();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _cullable = new();
    private readonly Dictionary<SceneBatchKey, List<int>> _cullableMeta = new();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _mirroredCullable = new();
    private readonly Dictionary<SceneBatchKey, List<int>> _mirroredCullableMeta = new();
    private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> _doubleSided = new();
    private readonly Dictionary<SceneBatchKey, List<int>> _doubleSidedMeta = new();
    private readonly List<OverlayDrawEntry> _overlayEntries = new();
    private readonly List<OverlaySortItem> _overlaySortItems = new();
    private readonly List<ResolvedDrawMeta> _resolvedMeta = new();
    internal readonly List<SceneDrawSpan> Cullable = new();
    internal readonly List<SceneDrawSpan> MirroredCullable = new();
    internal readonly List<SceneDrawSpan> DoubleSided = new();
    internal readonly List<SceneDrawSpan> Overlays = new();

    private readonly List<SceneBatchKey> _staleBucketKeys = new();

    // Per-build O(1) override lookup tables and pooled list storage.
    private Dictionary<long, List<Scene3DLiveTransformOverride>>? _transformByGoId;
    private readonly List<List<Scene3DLiveTransformOverride>> _transformListPool = new();
    private Dictionary<long, List<int>>? _sessionByPathId;
    private Dictionary<string, List<int>>? _sessionByName;
    private readonly List<List<int>> _intListPool = new();

    // Static-frame draw-plan cache state.
    private bool _buildCacheValid;
    private bool _cachedEnableSceneTextures;
    private bool _cachedUsePbrShader;
    private bool _cachedIsUnifiedSingle;
    private IReadOnlyList<Scene3DTextureRef>? _cachedUniqueTextures;
    private int _cachedUniqueTexturesCount;
    private MaterialOverrideSnapshot _cachedLiveOverride;
    private int _cachedLiveBaseTexId;
    private int _cachedLiveNormalTexId;
    private int _cachedLiveMaskTexId;
    private int _cachedLiveEmissionTexId;
    private int _cachedLiveDetailAlbedoTexId;
    private int _cachedLiveDetailNormalTexId;
    private int _cachedLiveHeightTexId;
    private bool _cachedLiveBaseHasAlpha;
    private int _cachedVisibleOpaque;
    private int _cachedVisibleOverlay;
    private readonly List<CachedItemState> _cachedItemStates = new();
    private readonly List<TransformOverrideSnapshot> _cachedTransformOverrides = new();
    private readonly List<SessionSlotSnapshot> _cachedSessionSlots = new();
    private OpenTK.Mathematics.Vector4[] _cachedSingleAssetTints = Array.Empty<OpenTK.Mathematics.Vector4>();
    private int _cachedSingleAssetTintCount = -1;

    private bool _packCacheValid;
    private Scene3DPreviewSnapshot? _packedSnapshot;
    private int _packedVisibleTotal;
    private System.Numerics.Vector3 _packedCameraPos;
    private MaterialOverrideSnapshot _packedLiveOverride;
    private int _packedWriteCursor;

    internal float[] InstanceData => _instances;

    internal void Clear(bool releaseBuffer)
    {
        _cullable.Clear();
        _cullableMeta.Clear();
        _mirroredCullable.Clear();
        _mirroredCullableMeta.Clear();
        _doubleSided.Clear();
        _doubleSidedMeta.Clear();
        _overlayEntries.Clear();
        _overlaySortItems.Clear();
        _resolvedMeta.Clear();
        Cullable.Clear();
        MirroredCullable.Clear();
        DoubleSided.Clear();
        Overlays.Clear();
        _staleBucketKeys.Clear();
        InvalidateCaches();
        ClearOverrideLookups(releaseBuffer);
        if (releaseBuffer)
        {
            _instances = Array.Empty<float>();
            _cullable.TrimExcess();
            _cullableMeta.TrimExcess();
            _mirroredCullable.TrimExcess();
            _mirroredCullableMeta.TrimExcess();
            _doubleSided.TrimExcess();
            _doubleSidedMeta.TrimExcess();
            _overlayEntries.TrimExcess();
            _overlaySortItems.TrimExcess();
            _resolvedMeta.TrimExcess();
            Cullable.TrimExcess();
            MirroredCullable.TrimExcess();
            DoubleSided.TrimExcess();
            Overlays.TrimExcess();
            _staleBucketKeys.TrimExcess();
            _cachedItemStates.Clear();
            _cachedItemStates.TrimExcess();
            _cachedTransformOverrides.Clear();
            _cachedTransformOverrides.TrimExcess();
            _cachedSessionSlots.Clear();
            _cachedSessionSlots.TrimExcess();
            _cachedSingleAssetTints = Array.Empty<OpenTK.Mathematics.Vector4>();
        }
    }

    private void InvalidateCaches()
    {
        _buildCacheValid = false;
        _packCacheValid = false;
        _packedSnapshot = null;
        _packedLiveOverride = default;
        _cachedLiveOverride = default;
    }

    private void ClearOverrideLookups(bool release)
    {
        if (_transformByGoId != null)
        {
            foreach (var kvp in _transformByGoId)
            {
                kvp.Value.Clear();
                _transformListPool.Add(kvp.Value);
            }
            _transformByGoId.Clear();
        }
        if (_sessionByPathId != null)
        {
            foreach (var kvp in _sessionByPathId)
            {
                kvp.Value.Clear();
                _intListPool.Add(kvp.Value);
            }
            _sessionByPathId.Clear();
        }
        if (_sessionByName != null)
        {
            foreach (var kvp in _sessionByName)
            {
                kvp.Value.Clear();
                _intListPool.Add(kvp.Value);
            }
            _sessionByName.Clear();
        }

        if (release)
        {
            _transformByGoId = null;
            _transformListPool.Clear();
            _transformListPool.TrimExcess();
            _sessionByPathId = null;
            _sessionByName = null;
            _intListPool.Clear();
            _intListPool.TrimExcess();
        }
    }

    internal (int Opaque, int Overlay) Build(
        List<Scene3DRenderItem> sceneFrustumVisibleScratch,
        SceneUniqueGpuMesh[]? gpuMeshes, Dictionary<int, int>? animatedItemMeshIndices,
        int[]? gpuTextures, bool[]? gpuTexAlpha, bool enableSceneTextures, bool usePbrShader, bool isUnifiedSingle,
        MaterialLivePreviewOverride? liveOverride, Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots, OpenTK.Mathematics.Vector4[]? singleAssetTints,
        int liveOverrideBaseTexId, int liveOverrideNormalTexId, int liveOverrideMaskTexId, int liveOverrideEmissionTexId,
        bool liveOverrideBaseHasAlpha,
        IReadOnlyList<Scene3DTextureRef>? uniqueTextures = null,
        int liveOverrideDetailAlbedoTexId = 0,
        int liveOverrideDetailNormalTexId = 0,
        int liveOverrideHeightTexId = 0)
    {
        if (MatchesCachedBuild(
            sceneFrustumVisibleScratch, gpuMeshes, animatedItemMeshIndices, gpuTextures, gpuTexAlpha,
            enableSceneTextures, usePbrShader, isUnifiedSingle, liveOverride, transformOverrides,
            sessionSlots, singleAssetTints, liveOverrideBaseTexId, liveOverrideNormalTexId,
            liveOverrideMaskTexId, liveOverrideEmissionTexId, liveOverrideBaseHasAlpha, uniqueTextures,
            liveOverrideDetailAlbedoTexId, liveOverrideDetailNormalTexId, liveOverrideHeightTexId))
        {
            return (_cachedVisibleOpaque, _cachedVisibleOverlay);
        }

        _packCacheValid = false;
        foreach (var list in _cullable.Values) list.Clear();
        foreach (var list in _cullableMeta.Values) list.Clear();
        foreach (var list in _mirroredCullable.Values) list.Clear();
        foreach (var list in _mirroredCullableMeta.Values) list.Clear();
        foreach (var list in _doubleSided.Values) list.Clear();
        foreach (var list in _doubleSidedMeta.Values) list.Clear();
        _overlayEntries.Clear();
        _resolvedMeta.Clear();
        _cachedItemStates.Clear();

        BuildOverrideLookups(transformOverrides, sessionSlots);

        int meshCount = gpuMeshes?.Length ?? 0;
        int visibleOpaque = 0;
        int visibleOverlay = 0;
        bool hasAnimMeshes = animatedItemMeshIndices != null && animatedItemMeshIndices.Count > 0;
        bool hasTransformOverrides = transformOverrides.Length > 0;
        bool hasSessionSlots = sessionSlots.Length > 0;

        for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
        {
            var item = sceneFrustumVisibleScratch[i];
            int effectiveMeshIdx = hasAnimMeshes && animatedItemMeshIndices!.TryGetValue(item.Index, out int animMeshIdx)
                ? animMeshIdx
                : item.MeshIndex;
            SceneUniqueGpuMesh? gpuMesh = (gpuMeshes != null && (uint)effectiveMeshIdx < (uint)meshCount)
                ? gpuMeshes[effectiveMeshIdx]
                : null;

            int texId0 = ResolveUploadedTexId(gpuTextures, item.TextureIndex);
            int texId1 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.NormalTextureIndex) : 0;
            int texId2 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.MaskTextureIndex) : 0;
            int texId3 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.EmissionTextureIndex) : 0;
            int texId4 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.DetailAlbedoTextureIndex) : 0;
            int texId5 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.DetailNormalTextureIndex) : 0;
            int texId6 = usePbrShader ? ResolveUploadedTexId(gpuTextures, item.HeightTextureIndex) : 0;
            bool tex0HasAlpha = enableSceneTextures
                && texId0 != 0
                && gpuTexAlpha != null
                && (uint)item.TextureIndex < (uint)gpuTexAlpha.Length
                && gpuTexAlpha[item.TextureIndex];
            _cachedItemStates.Add(new CachedItemState(item, effectiveMeshIdx, gpuMesh, texId0, texId1, texId2, texId3, texId4, texId5, texId6, tex0HasAlpha));

            if (gpuMesh == null)
            {
                continue;
            }

            Scene3DLiveTransformOverride? transformOverride = hasTransformOverrides
                ? LookupTransformOverride(item, transformOverrides)
                : null;
            bool hasTransformOverride = transformOverride != null;
            var effectiveWorldMatrix = hasTransformOverride ? transformOverride!.WorldMatrix : item.WorldMatrix;
            bool effectiveIsActive = hasTransformOverride ? transformOverride!.IsActive : item.IsActive;

            var itemOverride = ResolveItemMaterialOverrideIndexed(item, liveOverride, sessionSlots, hasSessionSlots, out int sessionSlotIndex);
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

            int origTexIdx = texId0 != 0 ? item.TextureIndex : -1;
            int origNormalIdx = texId1 != 0 ? item.NormalTextureIndex : -1;
            int origMaskIdx = texId2 != 0 ? item.MaskTextureIndex : -1;
            int origEmissionIdx = texId3 != 0 ? item.EmissionTextureIndex : -1;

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
                ? QuantizeSignedNormalScale(effectiveNormalScale)
                : 100;

            int origDetailAlbedoIdx = usePbrShader && texId4 != 0 ? item.DetailAlbedoTextureIndex : -1;
            int origDetailNormalIdx = usePbrShader && texId5 != 0 ? item.DetailNormalTextureIndex : -1;
            int origHeightIdx = usePbrShader && texId6 != 0 ? item.HeightTextureIndex : -1;
            var effectiveRecon = (isLiveOverridden ? itemOverride!.Surface.Reconstructed : null) ?? item.ReconstructedMaterial;
            int effectiveDetailAlbedoIdx = (usePbrShader && isLiveOverridden)
                ? ResolveSecondaryLiveChannelTexIndex(
                    itemOverride!,
                    effectiveRecon?.GetTextureBinding("DetailAlbedo")?.PropertyName,
                    Services.Scene3D.SceneMaterialResolver.DetailAlbedoTextureSlotOrder,
                    LiveOverrideDetailAlbedoTexSentinel,
                    liveOverrideDetailAlbedoTexId,
                    origDetailAlbedoIdx)
                : origDetailAlbedoIdx;
            int effectiveDetailNormalIdx = (usePbrShader && isLiveOverridden)
                ? ResolveSecondaryLiveChannelTexIndex(
                    itemOverride!,
                    effectiveRecon?.GetTextureBinding("DetailNormal")?.PropertyName,
                    Services.Scene3D.SceneMaterialResolver.DetailNormalTextureSlotOrder,
                    LiveOverrideDetailNormalTexSentinel,
                    liveOverrideDetailNormalTexId,
                    origDetailNormalIdx)
                : origDetailNormalIdx;
            int effectiveHeightIdx = (usePbrShader && isLiveOverridden)
                ? ResolveSecondaryLiveChannelTexIndex(
                    itemOverride!,
                    effectiveRecon?.GetTextureBinding("Height")?.PropertyName,
                    Services.Scene3D.SceneMaterialResolver.HeightTextureSlotOrder,
                    LiveOverrideHeightTexSentinel,
                    liveOverrideHeightTexId,
                    origHeightIdx)
                : origHeightIdx;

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

            BuildExtendedBatchState(
                item,
                isLiveOverridden ? itemOverride : null,
                effectiveTexIdx,
                effectiveNormalIdx,
                effectiveMaskIdx,
                effectiveEmissionIdx,
                effectiveDetailAlbedoIdx,
                effectiveDetailNormalIdx,
                effectiveHeightIdx,
                uniqueTextures,
                out int materialFlags,
                out SceneMaterialBatchParams extendedParams);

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
                ShadingMode: effectiveShadingMode,
                DetailAlbedoTexIndex: effectiveDetailAlbedoIdx,
                DetailNormalTexIndex: effectiveDetailNormalIdx,
                HeightTexIndex: effectiveHeightIdx,
                MaterialFlags: materialFlags,
                Extended: extendedParams);

            bool texHasAlpha = enableSceneTextures
                && (effectiveTexIdx == LiveOverrideBaseTexSentinel
                    ? liveOverrideBaseHasAlpha
                    : sessionSlotIndex >= 0 && effectiveTexIdx == baseSentinel
                    ? sessionSlots[sessionSlotIndex].BaseHasAlpha
                    : (effectiveTexIdx == origTexIdx && tex0HasAlpha));
            bool isOverlay = item.IsCollider || !effectiveIsActive || effectiveAlphaMode == 2 || effectiveTintW < 0.95f;

            int metaIdx = _resolvedMeta.Count;
            _resolvedMeta.Add(new ResolvedDrawMeta(item, transformOverride, itemOverride));

            if (isOverlay)
            {
                _overlayEntries.Add(new OverlayDrawEntry(bucketKey, metaIdx, item.Index, i));
                visibleOverlay++;
                continue;
            }

            bool preserveAlpha = isLiveOverridden ? effectiveAlphaMode != 0 : item.PreserveAlpha;
            // Keep backface culling enabled only for full multi-object Scene 3D navigation.
            // Standalone Asset List Mesh/ModelGroup previews keep CullFace disabled (matching Blender
            // solid view and the original mesh previewer) so open shells, mirrored prefab meshes, and
            // custom Cull-Off VFX materials never render inside-out when previewed standalone.
            bool canBackfaceCull = !isUnifiedSingle
                && !effectiveIsDoubleSided
                && effectiveAlphaMode == 0
                && !preserveAlpha
                && !texHasAlpha;
            bool isMirrored = canBackfaceCull
                && Scene3DOcclusionCuller.ComputeUpper3x3Determinant(effectiveWorldMatrix) < 0f;

            Dictionary<SceneBatchKey, List<Scene3DRenderItem>> targetMap = !canBackfaceCull
                ? _doubleSided
                : isMirrored ? _mirroredCullable : _cullable;
            Dictionary<SceneBatchKey, List<int>> targetMeta = !canBackfaceCull
                ? _doubleSidedMeta
                : isMirrored ? _mirroredCullableMeta : _cullableMeta;
            visibleOpaque++;

            if (!targetMap.TryGetValue(bucketKey, out var bucket))
            {
                bucket = new List<Scene3DRenderItem>(4);
                targetMap[bucketKey] = bucket;
                var metaBucket = new List<int>(4);
                targetMeta[bucketKey] = metaBucket;
                bucket.Add(item);
                metaBucket.Add(metaIdx);
            }
            else
            {
                bucket.Add(item);
                targetMeta[bucketKey].Add(metaIdx);
            }
        }

        SnapshotBuildInputs(
            enableSceneTextures, usePbrShader, isUnifiedSingle, liveOverride,
            liveOverrideBaseTexId, liveOverrideNormalTexId, liveOverrideMaskTexId,
            liveOverrideEmissionTexId, liveOverrideBaseHasAlpha,
            transformOverrides, sessionSlots, singleAssetTints,
            visibleOpaque, visibleOverlay, uniqueTextures,
            liveOverrideDetailAlbedoTexId, liveOverrideDetailNormalTexId, liveOverrideHeightTexId);

        return (visibleOpaque, visibleOverlay);
    }

    internal int Pack(int visibleTotal, Scene3DPreviewSnapshot? snapshot,
        System.Numerics.Vector3 activeCamPos, MaterialLivePreviewOverride? liveOverride,
        Scene3DLiveTransformOverride[] transformOverrides, SessionMaterialSlot[] sessionSlots,
        OpenTK.Mathematics.Vector4[]? singleAssetTints)
    {
        if (_buildCacheValid
            && _packCacheValid
            && ReferenceEquals(_packedSnapshot, snapshot)
            && _packedVisibleTotal == visibleTotal
            && _packedCameraPos == activeCamPos
            && _packedLiveOverride.Matches(liveOverride)
            && SingleAssetTintsMatch(singleAssetTints)
            && TransformOverridesMatch(transformOverrides)
            && SessionSlotsMatch(sessionSlots))
        {
            return _packedWriteCursor;
        }

        // Pack ALL visible instance matrices + tints + UV scale/offset into a single contiguous buffer -> 1 GPU upload!
        int requiredFloats = Math.Max(visibleTotal, _resolvedMeta.Count) * InstanceFloatStride;
        if (_instances.Length < requiredFloats)
        {
            _instances = new float[Math.Max(requiredFloats, _instances.Length * 2)];
        }

        int writeCursor = 0;
        PackBucketsToSpans(_cullable, _cullableMeta, Cullable, snapshot, activeCamPos, singleAssetTints, ref writeCursor);
        PackBucketsToSpans(_mirroredCullable, _mirroredCullableMeta, MirroredCullable, snapshot, activeCamPos, singleAssetTints, ref writeCursor);
        PackBucketsToSpans(_doubleSided, _doubleSidedMeta, DoubleSided, snapshot, activeCamPos, singleAssetTints, ref writeCursor);
        PackOverlaysSortedIndividually(snapshot, activeCamPos, singleAssetTints, ref writeCursor);

        // Sort opaque spans front-to-back to maximize GPU Early-Z rejection.
        if (Cullable.Count > 1)
        {
            Cullable.Sort(CompareSpanFrontToBack);
        }
        if (MirroredCullable.Count > 1)
        {
            MirroredCullable.Sort(CompareSpanFrontToBack);
        }
        if (DoubleSided.Count > 1)
        {
            DoubleSided.Sort(CompareSpanFrontToBack);
        }
        PruneEmptyBuckets(_cullable, _cullableMeta);
        PruneEmptyBuckets(_mirroredCullable, _mirroredCullableMeta);
        PruneEmptyBuckets(_doubleSided, _doubleSidedMeta);

        _packedSnapshot = snapshot;
        _packedVisibleTotal = visibleTotal;
        _packedCameraPos = activeCamPos;
        _packedLiveOverride = new MaterialOverrideSnapshot(liveOverride);
        _packedWriteCursor = writeCursor;
        _packCacheValid = _buildCacheValid;
        return writeCursor;
    }

    private void PruneEmptyBuckets(
        Dictionary<SceneBatchKey, List<Scene3DRenderItem>> buckets,
        Dictionary<SceneBatchKey, List<int>> metaBuckets)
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
            var key = _staleBucketKeys[i];
            buckets.Remove(key);
            metaBuckets.Remove(key);
        }
        _staleBucketKeys.Clear();
    }

    private void PackBucketsToSpans(
        Dictionary<SceneBatchKey, List<Scene3DRenderItem>> buckets,
        Dictionary<SceneBatchKey, List<int>> metaBuckets,
        List<SceneDrawSpan> dstSpans,
        Scene3DPreviewSnapshot? snapshot,
        System.Numerics.Vector3 cameraPos,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        ref int writeCursor)
    {
        dstSpans.Clear();
        foreach (var kvp in buckets)
        {
            var bucket = kvp.Value;
            if (bucket.Count == 0) continue;
            var metaList = metaBuckets[kvp.Key];
            int baseInst = writeCursor;
            float minDistSq = float.PositiveInfinity;
            for (int k = 0; k < bucket.Count; k++)
            {
                var meta = _resolvedMeta[metaList[k]];
                var item = meta.Item;
                ResolveEffectiveTransform(item, snapshot, meta.TransformOverride,
                    out var effectiveWorld, out var effectiveMin, out var effectiveMax, out var effectiveIsActive);
                WriteInstanceToBuffer(item, effectiveWorld, effectiveIsActive, meta.MaterialOverride, singleAssetTints, _instances, writeCursor * InstanceFloatStride);
                writeCursor++;

                var closest = System.Numerics.Vector3.Clamp(cameraPos, effectiveMin, effectiveMax);
                float dSq = System.Numerics.Vector3.DistanceSquared(cameraPos, closest);
                if (dSq < minDistSq) minDistSq = dSq;
            }
            dstSpans.Add(new SceneDrawSpan(kvp.Key, baseInst, bucket.Count, minDistSq));
        }
    }

    private void PackOverlaysSortedIndividually(
        Scene3DPreviewSnapshot? snapshot,
        System.Numerics.Vector3 cameraPos,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        ref int writeCursor)
    {
        Overlays.Clear();
        int count = _overlayEntries.Count;
        if (count == 0)
        {
            return;
        }

        _overlaySortItems.Clear();
        if (_overlaySortItems.Capacity < count)
        {
            _overlaySortItems.Capacity = count;
        }

        for (int i = 0; i < count; i++)
        {
            var entry = _overlayEntries[i];
            var meta = _resolvedMeta[entry.MetaIndex];
            ResolveEffectiveTransform(meta.Item, snapshot, meta.TransformOverride,
                out _, out var effectiveMin, out var effectiveMax, out _);
            var closest = System.Numerics.Vector3.Clamp(cameraPos, effectiveMin, effectiveMax);
            float dSq = System.Numerics.Vector3.DistanceSquared(cameraPos, closest);
            _overlaySortItems.Add(new OverlaySortItem(entry.Key, entry.MetaIndex, dSq, entry.ItemIndex, entry.Ordinal));
        }

        if (count > 1)
        {
            _overlaySortItems.Sort(CompareOverlayBackToFront);
        }

        // Batch only contiguous sorted items sharing the exact same SceneBatchKey so
        // interleaved transparent/overlay objects always draw strictly back-to-front.
        var first = _overlaySortItems[0];
        var runKey = first.Key;
        int runBase = writeCursor;
        int runCount = 0;
        float runMinDistSq = float.PositiveInfinity;

        for (int i = 0; i < count; i++)
        {
            var sorted = _overlaySortItems[i];
            if (i > 0 && !sorted.Key.Equals(runKey))
            {
                Overlays.Add(new SceneDrawSpan(runKey, runBase, runCount, runMinDistSq));
                runKey = sorted.Key;
                runBase = writeCursor;
                runCount = 0;
                runMinDistSq = float.PositiveInfinity;
            }

            var meta = _resolvedMeta[sorted.MetaIndex];
            ResolveEffectiveTransform(meta.Item, snapshot, meta.TransformOverride,
                out var effectiveWorld, out _, out _, out var effectiveIsActive);
            WriteInstanceToBuffer(meta.Item, effectiveWorld, effectiveIsActive, meta.MaterialOverride, singleAssetTints, _instances, writeCursor * InstanceFloatStride);
            writeCursor++;
            runCount++;
            if (sorted.DistSq < runMinDistSq)
            {
                runMinDistSq = sorted.DistSq;
            }
        }

        if (runCount > 0)
        {
            Overlays.Add(new SceneDrawSpan(runKey, runBase, runCount, runMinDistSq));
        }
    }

    private static void ResolveEffectiveTransform(
        Scene3DRenderItem item,
        Scene3DPreviewSnapshot? snapshot,
        Scene3DLiveTransformOverride? transformOverride,
        out System.Numerics.Matrix4x4 effectiveWorld,
        out System.Numerics.Vector3 effectiveMin,
        out System.Numerics.Vector3 effectiveMax,
        out bool effectiveIsActive)
    {
        if (transformOverride == null)
        {
            effectiveWorld = item.WorldMatrix;
            effectiveMin = item.WorldMin;
            effectiveMax = item.WorldMax;
            effectiveIsActive = item.IsActive;
            return;
        }

        SceneItemOverrides.ComputeEffectiveWorldBounds(
            item, snapshot, transformOverride,
            out effectiveWorld, out effectiveMin, out effectiveMax, out effectiveIsActive);
    }

    private static int ResolveUploadedTexId(int[]? textures, int idx)
        => (textures != null && (uint)idx < (uint)textures.Length) ? textures[idx] : 0;

    private static int ResolveLiveChannelTexIndex(LiveTextureOverrideMode mode, int sentinel, int liveGlTexId, int fallbackOriginalIdx)
        => mode switch
        {
            LiveTextureOverrideMode.Clear => -1,
            LiveTextureOverrideMode.Replace => liveGlTexId != 0 ? sentinel : fallbackOriginalIdx,
            _ => fallbackOriginalIdx
        };

    internal static bool TryResolveSecondaryTextureOverride(
        MaterialLivePreviewOverride? liveOverride,
        string? bindingPropertyName,
        ReadOnlySpan<string> slotOrder,
        out MaterialLiveTexturePayload? payload)
    {
        payload = null;
        if (liveOverride == null || liveOverride.ShaderTextureOverrides.Count == 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(bindingPropertyName)
            && liveOverride.ShaderTextureOverrides.TryGetValue(bindingPropertyName, out payload))
        {
            return true;
        }

        for (int i = 0; i < slotOrder.Length; i++)
        {
            if (liveOverride.ShaderTextureOverrides.TryGetValue(slotOrder[i], out payload))
            {
                return true;
            }
        }

        return false;
    }

    private static int ResolveSecondaryLiveChannelTexIndex(
        MaterialLivePreviewOverride liveOverride,
        string? bindingPropertyName,
        ReadOnlySpan<string> slotOrder,
        int sentinel,
        int liveGlTexId,
        int fallbackOriginalIdx)
    {
        if (!TryResolveSecondaryTextureOverride(liveOverride, bindingPropertyName, slotOrder, out var payload))
        {
            return fallbackOriginalIdx;
        }

        if (payload == null)
        {
            return -1;
        }

        return liveGlTexId != 0 ? sentinel : fallbackOriginalIdx;
    }

    private static int QuantizeSignedNormalScale(float scale)
    {
        if (!float.IsFinite(scale))
        {
            return 100;
        }

        double scaled = Math.Round((double)scale * 100.0);
        if (scaled >= int.MaxValue) return int.MaxValue;
        if (scaled <= int.MinValue) return int.MinValue;
        return (int)scaled;
    }

    private void BuildOverrideLookups(
        Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots)
    {
        ClearOverrideLookups(release: false);

        if (transformOverrides.Length > 1)
        {
            var map = _transformByGoId ??= new Dictionary<long, List<Scene3DLiveTransformOverride>>(transformOverrides.Length);
            for (int i = 0; i < transformOverrides.Length; i++)
            {
                var ov = transformOverrides[i];
                if (ov == null || ov.GameObjectPathId == 0)
                {
                    continue;
                }
                if (!map.TryGetValue(ov.GameObjectPathId, out var list))
                {
                    list = _transformListPool.Count > 0
                        ? _transformListPool[^1]
                        : new List<Scene3DLiveTransformOverride>(2);
                    if (_transformListPool.Count > 0)
                    {
                        _transformListPool.RemoveAt(_transformListPool.Count - 1);
                    }
                    map[ov.GameObjectPathId] = list;
                }
                list.Add(ov);
            }
        }

        if (sessionSlots.Length > 0)
        {
            for (int i = 0; i < sessionSlots.Length; i++)
            {
                var ov = sessionSlots[i].Override;
                if (ov == null)
                {
                    continue;
                }

                if (ov.MaterialPathId != 0)
                {
                    var pathMap = _sessionByPathId ??= new Dictionary<long, List<int>>(sessionSlots.Length);
                    AddIntLookupEntry(pathMap, ov.MaterialPathId, i);
                }
                else if (!string.IsNullOrWhiteSpace(ov.MaterialName))
                {
                    var nameMap = _sessionByName ??= new Dictionary<string, List<int>>(sessionSlots.Length, StringComparer.OrdinalIgnoreCase);
                    AddStringLookupEntry(nameMap, ov.MaterialName, i);
                }
            }
        }
    }

    private void AddIntLookupEntry(Dictionary<long, List<int>> map, long key, int value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = RentIntList();
            map[key] = list;
        }
        list.Add(value);
    }

    private void AddStringLookupEntry(Dictionary<string, List<int>> map, string key, int value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = RentIntList();
            map[key] = list;
        }
        list.Add(value);
    }

    private List<int> RentIntList()
    {
        if (_intListPool.Count > 0)
        {
            var reused = _intListPool[^1];
            _intListPool.RemoveAt(_intListPool.Count - 1);
            return reused;
        }
        return new List<int>(2);
    }

    private Scene3DLiveTransformOverride? LookupTransformOverride(
        Scene3DRenderItem item,
        Scene3DLiveTransformOverride[] overrides)
    {
        if (overrides.Length == 1)
        {
            return SceneItemOverrides.MatchesSceneItemTransformOverride(item, overrides[0]) ? overrides[0] : null;
        }

        if (item.GameObjectPathId == 0
            || _transformByGoId == null
            || !_transformByGoId.TryGetValue(item.GameObjectPathId, out var list))
        {
            return null;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if (SceneItemOverrides.MatchesSceneItemTransformOverride(item, list[i]))
            {
                return list[i];
            }
        }
        return null;
    }

    private MaterialLivePreviewOverride? ResolveItemMaterialOverrideIndexed(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? editorOverride,
        SessionMaterialSlot[] sessionSlots,
        bool hasSessionSlots,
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

        if (!hasSessionSlots)
        {
            return null;
        }

        // Check both path-ID and name-based session slot indexes and select the smallest slot index
        // to preserve exact first-match precedence across sessionSlots.
        int bestSlot = int.MaxValue;
        if (item.MaterialPathId != 0
            && _sessionByPathId != null
            && _sessionByPathId.TryGetValue(item.MaterialPathId, out var pathCandidates))
        {
            for (int i = 0; i < pathCandidates.Count; i++)
            {
                int slotIdx = pathCandidates[i];
                if (slotIdx >= bestSlot)
                {
                    break;
                }
                if (MaterialLivePreviewService.MatchesSceneItem(item, sessionSlots[slotIdx].Override))
                {
                    bestSlot = slotIdx;
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(item.MaterialName)
            && _sessionByName != null
            && _sessionByName.TryGetValue(item.MaterialName, out var nameCandidates))
        {
            for (int i = 0; i < nameCandidates.Count; i++)
            {
                int slotIdx = nameCandidates[i];
                if (slotIdx >= bestSlot)
                {
                    break;
                }
                if (MaterialLivePreviewService.MatchesSceneItem(item, sessionSlots[slotIdx].Override))
                {
                    bestSlot = slotIdx;
                    break;
                }
            }
        }

        if (bestSlot == int.MaxValue)
        {
            return null;
        }

        sessionSlotIndex = bestSlot;
        return sessionSlots[bestSlot].Override;
    }

    private bool MatchesCachedBuild(
        List<Scene3DRenderItem> visibleItems,
        SceneUniqueGpuMesh[]? gpuMeshes,
        Dictionary<int, int>? animatedItemMeshIndices,
        int[]? gpuTextures,
        bool[]? gpuTexAlpha,
        bool enableSceneTextures,
        bool usePbrShader,
        bool isUnifiedSingle,
        MaterialLivePreviewOverride? liveOverride,
        Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        int liveBaseTexId,
        int liveNormalTexId,
        int liveMaskTexId,
        int liveEmissionTexId,
        bool liveBaseHasAlpha,
        IReadOnlyList<Scene3DTextureRef>? uniqueTextures,
        int liveDetailAlbedoTexId,
        int liveDetailNormalTexId,
        int liveHeightTexId)
    {
        if (!_buildCacheValid
            || visibleItems.Count != _cachedItemStates.Count
            || _cachedEnableSceneTextures != enableSceneTextures
            || _cachedUsePbrShader != usePbrShader
            || _cachedIsUnifiedSingle != isUnifiedSingle
            || !ReferenceEquals(_cachedUniqueTextures, uniqueTextures)
            || _cachedUniqueTexturesCount != (uniqueTextures?.Count ?? 0)
            || !_cachedLiveOverride.Matches(liveOverride)
            || _cachedLiveBaseTexId != liveBaseTexId
            || _cachedLiveNormalTexId != liveNormalTexId
            || _cachedLiveMaskTexId != liveMaskTexId
            || _cachedLiveEmissionTexId != liveEmissionTexId
            || _cachedLiveDetailAlbedoTexId != liveDetailAlbedoTexId
            || _cachedLiveDetailNormalTexId != liveDetailNormalTexId
            || _cachedLiveHeightTexId != liveHeightTexId
            || _cachedLiveBaseHasAlpha != liveBaseHasAlpha
            || !TransformOverridesMatch(transformOverrides)
            || !SessionSlotsMatch(sessionSlots)
            || !SingleAssetTintsMatch(singleAssetTints))
        {
            return false;
        }

        int meshCount = gpuMeshes?.Length ?? 0;
        bool hasAnimMeshes = animatedItemMeshIndices != null && animatedItemMeshIndices.Count > 0;
        for (int i = 0; i < visibleItems.Count; i++)
        {
            var item = visibleItems[i];
            var cached = _cachedItemStates[i];
            if (!ReferenceEquals(item, cached.Item))
            {
                return false;
            }

            int effectiveMeshIdx = hasAnimMeshes && animatedItemMeshIndices!.TryGetValue(item.Index, out int animMeshIdx)
                ? animMeshIdx
                : item.MeshIndex;
            if (effectiveMeshIdx != cached.EffectiveMeshIdx)
            {
                return false;
            }

            SceneUniqueGpuMesh? gpuMesh = (gpuMeshes != null && (uint)effectiveMeshIdx < (uint)meshCount)
                ? gpuMeshes[effectiveMeshIdx]
                : null;
            if (!ReferenceEquals(gpuMesh, cached.GpuMesh))
            {
                return false;
            }

            int texId0 = ResolveUploadedTexId(gpuTextures, item.TextureIndex);
            if (texId0 != cached.TexId0)
            {
                return false;
            }

            if (usePbrShader)
            {
                if (ResolveUploadedTexId(gpuTextures, item.NormalTextureIndex) != cached.TexId1
                    || ResolveUploadedTexId(gpuTextures, item.MaskTextureIndex) != cached.TexId2
                    || ResolveUploadedTexId(gpuTextures, item.EmissionTextureIndex) != cached.TexId3
                    || ResolveUploadedTexId(gpuTextures, item.DetailAlbedoTextureIndex) != cached.TexId4
                    || ResolveUploadedTexId(gpuTextures, item.DetailNormalTextureIndex) != cached.TexId5
                    || ResolveUploadedTexId(gpuTextures, item.HeightTextureIndex) != cached.TexId6)
                {
                    return false;
                }
            }

            bool tex0HasAlpha = enableSceneTextures
                && texId0 != 0
                && gpuTexAlpha != null
                && (uint)item.TextureIndex < (uint)gpuTexAlpha.Length
                && gpuTexAlpha[item.TextureIndex];
            if (tex0HasAlpha != cached.Tex0HasAlpha)
            {
                return false;
            }
        }

        return true;
    }

    private bool TransformOverridesMatch(Scene3DLiveTransformOverride[] overrides)
    {
        if (overrides.Length != _cachedTransformOverrides.Count)
        {
            return false;
        }
        for (int i = 0; i < overrides.Length; i++)
        {
            if (!_cachedTransformOverrides[i].Matches(overrides[i]))
            {
                return false;
            }
        }
        return true;
    }

    private bool SessionSlotsMatch(SessionMaterialSlot[] slots)
    {
        if (slots.Length != _cachedSessionSlots.Count)
        {
            return false;
        }
        for (int i = 0; i < slots.Length; i++)
        {
            if (!_cachedSessionSlots[i].Matches(slots[i]))
            {
                return false;
            }
        }
        return true;
    }

    private bool SingleAssetTintsMatch(OpenTK.Mathematics.Vector4[]? tints)
    {
        int len = tints?.Length ?? -1;
        if (len != _cachedSingleAssetTintCount)
        {
            return false;
        }
        if (len <= 0)
        {
            return true;
        }
        return tints.AsSpan().SequenceEqual(_cachedSingleAssetTints.AsSpan(0, len));
    }

    private void SnapshotBuildInputs(
        bool enableSceneTextures,
        bool usePbrShader,
        bool isUnifiedSingle,
        MaterialLivePreviewOverride? liveOverride,
        int liveBaseTexId,
        int liveNormalTexId,
        int liveMaskTexId,
        int liveEmissionTexId,
        bool liveBaseHasAlpha,
        Scene3DLiveTransformOverride[] transformOverrides,
        SessionMaterialSlot[] sessionSlots,
        OpenTK.Mathematics.Vector4[]? singleAssetTints,
        int visibleOpaque,
        int visibleOverlay,
        IReadOnlyList<Scene3DTextureRef>? uniqueTextures,
        int liveDetailAlbedoTexId,
        int liveDetailNormalTexId,
        int liveHeightTexId)
    {
        _cachedEnableSceneTextures = enableSceneTextures;
        _cachedUsePbrShader = usePbrShader;
        _cachedIsUnifiedSingle = isUnifiedSingle;
        _cachedUniqueTextures = uniqueTextures;
        _cachedUniqueTexturesCount = uniqueTextures?.Count ?? 0;
        _cachedLiveOverride = new MaterialOverrideSnapshot(liveOverride);
        _cachedLiveBaseTexId = liveBaseTexId;
        _cachedLiveNormalTexId = liveNormalTexId;
        _cachedLiveMaskTexId = liveMaskTexId;
        _cachedLiveEmissionTexId = liveEmissionTexId;
        _cachedLiveDetailAlbedoTexId = liveDetailAlbedoTexId;
        _cachedLiveDetailNormalTexId = liveDetailNormalTexId;
        _cachedLiveHeightTexId = liveHeightTexId;
        _cachedLiveBaseHasAlpha = liveBaseHasAlpha;
        _cachedVisibleOpaque = visibleOpaque;
        _cachedVisibleOverlay = visibleOverlay;

        _cachedTransformOverrides.Clear();
        for (int i = 0; i < transformOverrides.Length; i++)
        {
            _cachedTransformOverrides.Add(new TransformOverrideSnapshot(transformOverrides[i]));
        }

        _cachedSessionSlots.Clear();
        for (int i = 0; i < sessionSlots.Length; i++)
        {
            _cachedSessionSlots.Add(new SessionSlotSnapshot(sessionSlots[i]));
        }

        if (singleAssetTints == null)
        {
            _cachedSingleAssetTintCount = -1;
        }
        else
        {
            _cachedSingleAssetTintCount = singleAssetTints.Length;
            if (_cachedSingleAssetTints.Length < singleAssetTints.Length)
            {
                _cachedSingleAssetTints = new OpenTK.Mathematics.Vector4[singleAssetTints.Length];
            }
            if (singleAssetTints.Length > 0)
            {
                Array.Copy(singleAssetTints, _cachedSingleAssetTints, singleAssetTints.Length);
            }
        }

        _buildCacheValid = true;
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

    private static void BuildExtendedBatchState(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        int effectiveTexIdx,
        int effectiveNormalIdx,
        int effectiveMaskIdx,
        int effectiveEmissionIdx,
        int effectiveDetailAlbedoIdx,
        int effectiveDetailNormalIdx,
        int effectiveHeightIdx,
        IReadOnlyList<Scene3DTextureRef>? uniqueTextures,
        out int flags,
        out SceneMaterialBatchParams extended)
    {
        var recon = liveOverride?.Surface.Reconstructed ?? item.ReconstructedMaterial;
        var liveSurface = liveOverride != null
            && (liveOverride.Surface.Reconstructed != null || !string.IsNullOrEmpty(liveOverride.Surface.ShaderName))
            ? liveOverride.Surface
            : null;

        static MaterialSamplerSettings? LookupRefSampler(IReadOnlyList<Scene3DTextureRef>? refs, int idx)
            => refs != null && idx >= 0 && idx < refs.Count ? refs[idx].Sampler : null;

        static NormalMapDescriptor? LookupRefNormal(IReadOnlyList<Scene3DTextureRef>? refs, int idx)
            => refs != null && idx >= 0 && idx < refs.Count ? refs[idx].NormalDescriptor : null;

        static int EncodeNormal(NormalMapDescriptor? descriptor) => descriptor == null
            ? 0
            : descriptor.Space == NormalMapSpace.ObjectSpace || descriptor.Encoding == NormalMapEncoding.ObjectSpaceRgb
                ? 2
                : 0;

        static bool ShouldFlipGreen(NormalMapDescriptor? descriptor)
            => descriptor != null
                && descriptor.Space != NormalMapSpace.ObjectSpace
                && descriptor.Encoding != NormalMapEncoding.ObjectSpaceRgb
                && descriptor.VerticalOrientation == NormalMapVerticalOrientation.DirectXNegativeY;

        static System.Numerics.Vector4 SafeSt(System.Numerics.Vector4 st)
            => MathF.Abs(st.X) <= 1e-6f && MathF.Abs(st.Y) <= 1e-6f
                ? new System.Numerics.Vector4(
                    1f,
                    1f,
                    float.IsFinite(st.Z) ? st.Z : 0f,
                    float.IsFinite(st.W) ? st.W : 0f)
                : st;

        static System.Numerics.Vector2 SafeRemap(System.Numerics.Vector2 r)
            => r.X == 0f && r.Y == 0f ? IdentityRemap : r;

        static System.Numerics.Vector4 BindingSt(MaterialTextureBinding? b, System.Numerics.Vector4 fallback)
            => b != null ? SafeSt(new System.Numerics.Vector4(b.Scale.X, b.Scale.Y, b.Offset.X, b.Offset.Y)) : SafeSt(fallback);

        static float SrgbToLinearChannel(float c)
        {
            float x = MathF.Max(c, 0f);
            return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
        }

        static System.Numerics.Vector3 SrgbToLinear(System.Numerics.Vector3 c)
            => new(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z));

        var baseBinding = recon?.GetTextureBinding("BaseColor");
        var normalBinding = recon?.GetTextureBinding("Normal");
        var maskBinding = recon?.GetTextureBinding("MetallicRoughness")
            ?? recon?.GetTextureBinding("MaskMap")
            ?? recon?.GetTextureBinding("Occlusion")
            ?? recon?.GetTextureBinding("Specular");
        var emissionBinding = recon?.GetTextureBinding("Emission");
        var detailAlbedoBinding = recon?.GetTextureBinding("DetailAlbedo");
        var detailNormalBinding = recon?.GetTextureBinding("DetailNormal");
        var heightBinding = recon?.GetTextureBinding("Height");

        var normalDesc = normalBinding?.NormalMap ?? item.NormalMapDescriptor ?? LookupRefNormal(uniqueTextures, effectiveNormalIdx);
        var detailNormalDesc = detailNormalBinding?.NormalMap ?? item.DetailNormalMapDescriptor ?? LookupRefNormal(uniqueTextures, effectiveDetailNormalIdx);

        int normalEncoding = EncodeNormal(normalDesc);
        int detailNormalEncoding = EncodeNormal(detailNormalDesc);

        int baseUvChannel = baseBinding?.UvChannel ?? item.BaseUvChannel;
        int detailUvChannel = detailAlbedoBinding?.UvChannel ?? detailNormalBinding?.UvChannel ?? item.DetailUvChannel;
        int effectiveMaskKindForSmoothness = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0 ? liveOverride.MaskPackingKind : item.MaskPackingKind)
            : item.MaskPackingKind;
        bool smoothnessFromAlbedoAlpha = (recon != null && recon.SmoothnessTextureChannel == 1)
            || item.SmoothnessFromAlbedoAlpha
            || effectiveMaskKindForSmoothness == 9;
        bool isSpecularWorkflow = liveSurface != null
            ? (liveSurface.Workflow == MaterialPbrWorkflow.SpecularGlossiness || (recon?.Workflow == MaterialPbrWorkflow.SpecularGlossiness))
            : item.IsSpecularWorkflow;

        float occlusionStrength = liveSurface != null ? liveSurface.OcclusionStrength : item.OcclusionStrength;
        var metallicRemap = liveSurface != null
            ? SafeRemap(new System.Numerics.Vector2(liveSurface.MetallicRemapMin, liveSurface.MetallicRemapMax))
            : SafeRemap(item.MetallicRemap);
        var aoRemap = liveSurface != null
            ? SafeRemap(new System.Numerics.Vector2(liveSurface.AoRemapMin, liveSurface.AoRemapMax))
            : SafeRemap(item.AoRemap);
        var smoothnessRemap = liveSurface != null
            ? SafeRemap(new System.Numerics.Vector2(liveSurface.SmoothnessRemapMin, liveSurface.SmoothnessRemapMax))
            : SafeRemap(item.SmoothnessRemap);

        var specSrgb = liveSurface != null ? liveSurface.SpecularColor : item.SpecularColor;
        var specLinear = SrgbToLinear(specSrgb);
        var sssLinear = SrgbToLinear(item.SubsurfaceColor);

        float detailAlbedoScale = recon != null
            ? Services.Scene3D.SceneMaterialResolver.ResolveDetailAlbedoScale(recon, floatMap: null, item.DetailAlbedoScale)
            : item.DetailAlbedoScale;
        float detailNormalScale = recon != null ? recon.DetailNormal : item.DetailNormalScale;
        float heightScale = recon != null ? recon.Height : item.HeightScale;
        float parallaxScale = recon != null ? recon.Parallax : item.ParallaxScale;
        float clearCoat = liveSurface != null ? liveSurface.ClearCoat : item.ClearCoat;
        float clearCoatRoughness = liveSurface != null ? liveSurface.ClearCoatRoughness : item.ClearCoatRoughness;
        float anisotropy = recon != null ? recon.Anisotropy : item.Anisotropy;
        float transmission = liveSurface != null ? liveSurface.Transmission : item.Transmission;
        float ior = liveSurface != null ? liveSurface.Ior : item.Ior;
        float sssMask = recon != null ? recon.SubsurfaceScattering : item.SubsurfaceMask;

        flags = 0;
        if (ShouldFlipGreen(normalDesc)) flags |= BatchFlagNormalFlipGreen;
        if (ShouldFlipGreen(detailNormalDesc)) flags |= BatchFlagDetailNormalFlipGreen;
        if (smoothnessFromAlbedoAlpha) flags |= BatchFlagSmoothnessFromAlbedoAlpha;
        if (isSpecularWorkflow) flags |= BatchFlagIsSpecularWorkflow;
        if (baseUvChannel == 1) flags |= BatchFlagBaseUsesUv1;
        if (detailUvChannel == 1) flags |= BatchFlagDetailUsesUv1;
        if (effectiveDetailAlbedoIdx != -1) flags |= BatchFlagHasDetailAlbedo;
        if (effectiveDetailNormalIdx != -1) flags |= BatchFlagHasDetailNormal;
        if (effectiveHeightIdx != -1) flags |= BatchFlagHasHeight;
        if (clearCoat > 1e-4f) flags |= BatchFlagHasClearCoat;
        if (MathF.Abs(anisotropy) > 1e-4f) flags |= BatchFlagHasAnisotropy;
        if (transmission > 1e-4f) flags |= BatchFlagHasTransmission;
        if (sssMask > 1e-4f) flags |= BatchFlagHasSubsurface;

        extended = new SceneMaterialBatchParams(
            NormalEncoding: normalEncoding,
            DetailNormalEncoding: detailNormalEncoding,
            OcclusionStrength: Math.Clamp(occlusionStrength, 0f, 1f),
            MetallicRemap: metallicRemap,
            AoRemap: aoRemap,
            SmoothnessRemap: smoothnessRemap,
            SpecularColorLinear: specLinear,
            NormalUvScaleOffset: BindingSt(normalBinding, item.NormalUvScaleOffset),
            MaskUvScaleOffset: BindingSt(maskBinding, item.MaskUvScaleOffset),
            EmissionUvScaleOffset: BindingSt(emissionBinding, item.EmissionUvScaleOffset),
            DetailUvScaleOffset: BindingSt(detailAlbedoBinding ?? detailNormalBinding, item.DetailUvScaleOffset),
            HeightUvScaleOffset: BindingSt(heightBinding, item.HeightUvScaleOffset),
            DetailAlbedoScale: detailAlbedoScale,
            DetailNormalScale: detailNormalScale,
            HeightScale: heightScale,
            ParallaxScale: parallaxScale,
            ClearCoat: Math.Clamp(clearCoat, 0f, 1f),
            ClearCoatRoughness: Math.Clamp(clearCoatRoughness, 0.04f, 1f),
            Anisotropy: Math.Clamp(anisotropy, -1f, 1f),
            Transmission: Math.Clamp(transmission, 0f, 1f),
            Ior: MathF.Max(ior, 1.001f),
            SubsurfaceMask: Math.Clamp(sssMask, 0f, 1f),
            SubsurfaceColorLinear: sssLinear,
            BaseSampler: SceneSamplerBatchKey.From(baseBinding?.Sampler ?? item.BaseSampler ?? LookupRefSampler(uniqueTextures, effectiveTexIdx)),
            NormalSampler: SceneSamplerBatchKey.From(normalBinding?.Sampler ?? item.NormalSampler ?? LookupRefSampler(uniqueTextures, effectiveNormalIdx)),
            MaskSampler: SceneSamplerBatchKey.From(maskBinding?.Sampler ?? item.MaskSampler ?? LookupRefSampler(uniqueTextures, effectiveMaskIdx)),
            EmissionSampler: SceneSamplerBatchKey.From(emissionBinding?.Sampler ?? item.EmissionSampler ?? LookupRefSampler(uniqueTextures, effectiveEmissionIdx)),
            DetailAlbedoSampler: SceneSamplerBatchKey.From(detailAlbedoBinding?.Sampler ?? item.DetailAlbedoSampler ?? LookupRefSampler(uniqueTextures, effectiveDetailAlbedoIdx)),
            DetailNormalSampler: SceneSamplerBatchKey.From(detailNormalBinding?.Sampler ?? item.DetailNormalSampler ?? LookupRefSampler(uniqueTextures, effectiveDetailNormalIdx)),
            HeightSampler: SceneSamplerBatchKey.From(heightBinding?.Sampler ?? item.HeightSampler ?? LookupRefSampler(uniqueTextures, effectiveHeightIdx)));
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
