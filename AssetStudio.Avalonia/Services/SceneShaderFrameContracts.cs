#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

public static class Scene3DDiagnosticIdCodec
{
    public const int MaxRawId = 0x00FF_FFFF;
    public const int NegativeMaterialIdFlag = 0x0080_0000;
    public const int MaxNonNegativeMaterialKey = 0x007F_FFFE;
    public const int MinNegativeMaterialKey = -0x007F_FFFF;

    public static uint EncodeObjectId(int itemIndex) =>
        itemIndex >= 0 && itemIndex < MaxRawId ? (uint)(itemIndex + 1) : 0u;

    public static bool TryDecodeObjectItemIndex(int objectId, out int itemIndex)
    {
        if (objectId > 0 && objectId <= MaxRawId)
        {
            itemIndex = objectId - 1;
            return true;
        }
        itemIndex = -1;
        return false;
    }

    public static uint EncodeMaterialId(int materialKey)
    {
        if (materialKey >= 0 && materialKey <= MaxNonNegativeMaterialKey)
        {
            return (uint)(materialKey + 1);
        }
        if (materialKey < 0 && materialKey >= MinNegativeMaterialKey)
        {
            return (uint)(NegativeMaterialIdFlag | (-materialKey));
        }
        return 0u;
    }

    public static bool TryDecodeMaterialKey(int materialId, out int materialKey)
    {
        if (materialId <= 0 || materialId > MaxRawId)
        {
            materialKey = 0;
            return false;
        }
        if ((materialId & NegativeMaterialIdFlag) != 0)
        {
            int magnitude = materialId & 0x007F_FFFF;
            if (magnitude == 0)
            {
                materialKey = 0;
                return false;
            }
            materialKey = -magnitude;
            return true;
        }
        materialKey = materialId - 1;
        return true;
    }
}

internal enum UnifiedDrawListCacheMode : byte
{
    FullRebuild = 0,
    ExactCacheHit = 1,
    IncrementalUpdate = 2
}

internal readonly record struct SceneFrameTimingBreakdown(
    double PreparationMilliseconds,
    double CullAndPackMilliseconds,
    double BufferUploadMilliseconds,
    double CommandRecordMilliseconds,
    double SubmitMilliseconds,
    double WaitMilliseconds,
    double ReadbackCopyMilliseconds,
    double PresentMilliseconds)
{
    public double AdditiveTotalMilliseconds =>
        PreparationMilliseconds
        + CullAndPackMilliseconds
        + BufferUploadMilliseconds
        + CommandRecordMilliseconds
        + SubmitMilliseconds
        + WaitMilliseconds
        + ReadbackCopyMilliseconds
        + PresentMilliseconds;
}

public sealed record Scene3DShaderFrame(
    int Width,
    int Height,
    byte[] RgbaPixels,
    float[] Depth,
    IReadOnlySet<int> RenderedItemIndices,
    byte[]? TransparentRgbaPixels = null,
    float[]? TransparentDepth = null,
    nint SharedPresentHandle = 0,
    int PresentSlotIndex = -1,
    bool IsUnifiedSceneFrame = false,
    Half[]? HdrRgbaPixels = null,
    int[]? ObjectIdBuffer = null,
    int[]? MaterialIdBuffer = null,
    Half[]? PrePostProcessingHdrRgba = null,
    Scene3DDiagnosticBufferMode ActiveDiagnosticMode = Scene3DDiagnosticBufferMode.None,
    bool IsPreExposedHdr = false)
{
    internal VulkanZeroCopyFramePacket? VulkanPresentPacket { get; init; }
    internal D3D12PreviewDevice.CompositionPacket? D3D12Composition { get; set; }
    internal OpenGlPreviewDevice.PresentPacket? OpenGlPresentPacket { get; init; }
    internal bool IsGpuOcclusionActive { get; init; }
    internal SceneFrameReadback.ViewportBuffer? ViewportBuffer
    {
        get;
        init
        {
            field = value;
            value?.Publish(this);
        }
    }
    private Action<bool>? _viewportDrawn;
    private SceneViewportTransfers? _transfers;
    internal void TrackViewportTransfer(SceneViewportTransfers counters) => _transfers = counters;
    internal void ObserveViewportDraw(Action<bool> completed) => _viewportDrawn = completed;
    internal void CompleteViewportDraw(bool drawn)
    {
        if (drawn && _transfers != null)
            System.Threading.Interlocked.Exchange(ref _transfers, null)?.RecordDraw(this);
        if (_viewportDrawn != null)
            System.Threading.Interlocked.Exchange(ref _viewportDrawn, null)?.Invoke(drawn);
    }
}

internal readonly record struct Scene3DShaderDraw(
    int ItemIndex,
    int MaterialKey,
    int MeshKey,
    NumericsMatrix4x4 WorldUnity,
    float ViewDepth,
    bool IsFallbackPbr = false,
    byte CastShadows = 1,
    byte ReceiveShadows = 1,
    int LightmapIndex = -1,
    NumericsVector4 LightmapScaleOffset = default,
    int ReflectionProbeIndex = -1,
    NumericsVector3 WorldCenterUnity = default,
    NumericsVector3 WorldBoundsExtentUnity = default,
    bool ShadowPassOnly = false,
    uint RenderingLayerMask = 1,
    Scene3DHeightFog? HeightFog = null,
    int SecondaryReflectionProbeIndex = -1,
    float ReflectionProbeBlendWeight = 1f,
    bool UseHdrpProbeVolumes = false,
    int Layer = 0,
    bool StaticShadowCaster = false,
    bool HasProbeAnchor = false,
    NumericsVector3 ProbeAnchorWorldUnity = default,
    long LightProbeVolumeOverridePathId = 0,
    byte LightProbeUsage = 1,
    int DynamicLightmapIndex = -1,
    NumericsVector4 DynamicLightmapScaleOffset = default,
    int SortingLayerOrder = 0,
    int SortingOrder = 0,
    int RendererPriority = 0,
    float SortingFudge = 0f)
{
    internal string? LightProbeVolumeOverrideSourceFileName { get; init; }
    internal bool PlanarPassOnly { get; init; }
    internal byte ReflectionProbeUsage { get; init; } = 1;
    internal ulong StableInstanceKey { get; init; }
}

internal readonly record struct Scene3DHdrpDecalProjectorDraw(
    int MaterialKey,
    Scene3DHdrpDecalProjectorInfo Projector);

internal readonly record struct Scene3DShaderRenderOptions(
    bool EnableShadows = true,
    bool EnableSkybox = true,
    bool EnableFog = true,
    bool UseSharedPresent = false,
    bool RequireCpuReadback = true,
    bool UnifiedMode = false,
    bool ReuseReadbackBuffer = false,
    bool EnableGpuOcclusionCulling = false,
    bool MeasureGpuTime = false,
    bool CaptureHdrPixels = false,
    Scene3DDiagnosticBufferMode DiagnosticMode = Scene3DDiagnosticBufferMode.None,
    bool CaptureIdBuffers = false,
    bool CaptureDepthBuffer = false,
    bool CapturePrePostProcessingHdr = false,
    bool PreserveOutputAlpha = false)
{
    internal bool PreserveColorTarget { get; init; }
    internal bool EnableVolumetricFog { get; init; }
    internal bool SkipPostProcessing { get; init; }
    internal bool IsOverlayPass { get; init; }
    internal bool HasFollowingOverlay { get; init; }
    internal bool OverlayClearDepth { get; init; }
    internal bool PreviewAllEffects { get; init; }
    internal bool RetainViewportPixels { get; init; }
    internal bool EnableAdaptiveOcclusionGating { get; init; }
    internal IReadOnlyDictionary<int, Scene3DHighlightEffectInfo>? Highlights { get; init; }

    internal static Scene3DShaderRenderOptions LegacyDefault => new(
        EnableShadows: false,
        EnableSkybox: false,
        EnableFog: false,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: false,
        ReuseReadbackBuffer: false,
        EnableGpuOcclusionCulling: false);

    internal static Scene3DShaderRenderOptions UnifiedDefault => new(
        EnableShadows: true,
        EnableSkybox: true,
        EnableFog: true,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: true,
        ReuseReadbackBuffer: false,
        EnableGpuOcclusionCulling: false);
}

internal sealed record Scene3DLightmapGpuEntry(
    int Index,
    ShaderPreviewTexture? ColorLightmap,
    TextureFormat ColorFormat = TextureFormat.RGBAHalf,
    ShaderPreviewTexture? DirLightmap = null,
    ShaderPreviewTexture? ShadowMask = null,
    int LightmapFormat = 0);

internal sealed record Scene3DReflectionProbeGpuEntry(
    NumericsVector3 WorldPositionUnity,
    NumericsVector3 BoxMinUnity,
    NumericsVector3 BoxMaxUnity,
    float Intensity,
    float BlendDistance,
    bool BoxProjection,
    int Importance,
    bool IsHdr,
    ShaderPreviewTexture Cubemap,
    TextureFormat SourceFormat = TextureFormat.BC6H)
{
    public NumericsVector4 WorldToProbeRotationUnity { get; init; } = NumericsVector4.UnitW;
    public uint LightLayerMask { get; init; } = uint.MaxValue;
    public float ProbeWeight { get; init; } = 1f;
    public bool IsSphereInfluence { get; init; }
    public float SphereRadius { get; init; }
    public bool IsHdrpProbe { get; init; }
    public Scene3DReflectionProbeInfo? SourceProbeInfo { get; init; }
}

internal readonly record struct HdrpLitTexture(int Slot, bool Srgb, ShaderPreviewTexture? Texture, int TextureIndex);

internal sealed record FallbackPbrMaterialData(
    NumericsVector4 BaseColorLinear,
    NumericsVector4 EmissionColorLinear,
    NumericsVector4 UvScaleOffset,
    float Metallic = 0f,
    float Smoothness = 0.35f,
    float NormalScale = 1f,
    float OcclusionStrength = 1f,
    float AlphaCutoff = 0.5f,
    int AlphaMode = 0,
    FallbackMaskPackingMode MaskMode = FallbackMaskPackingMode.None,
    bool IsDoubleSided = false,
    bool IsUnlit = false,
    bool IsToon = false,
    bool IsWater = false,
    int RenderQueue = 2000,
    ShaderPreviewTexture? BaseMap = null,
    ShaderPreviewTexture? NormalMap = null,
    ShaderPreviewTexture? MaskMap = null,
    ShaderPreviewTexture? EmissionMap = null,
    bool UseVertexColor = false,
    bool AutoAlphaClip = false,
    int WrapU = -1,
    int WrapV = -1,
    int BaseMapTextureIndex = -1,
    int NormalMapTextureIndex = -1,
    int MaskMapTextureIndex = -1,
    int EmissionMapTextureIndex = -1)
{
    public bool IsUnityStandard { get; init; }
    public HdrpLitMaterial? HdrpLit { get; init; }
    public HdrpLitTexture[] HdrpMaps { get; init; } = [];
    public ReconstructedMaterial? ReconstructedMaterial { get; init; }
    public MaterialSamplerSettings? BaseSampler { get; init; }
    public MaterialSamplerSettings? NormalSampler { get; init; }
    public MaterialSamplerSettings? MaskSampler { get; init; }
    public MaterialSamplerSettings? EmissionSampler { get; init; }
    public MaterialSamplerSettings? DetailAlbedoSampler { get; init; }
    public MaterialSamplerSettings? DetailNormalSampler { get; init; }
    public MaterialSamplerSettings? HeightSampler { get; init; }
    public NormalMapDescriptor? NormalMapDescriptor { get; init; }
    public NormalMapDescriptor? DetailNormalMapDescriptor { get; init; }
    public PackedChannelLayout? MaskPackedLayout { get; init; }
    public ShaderPreviewTexture? DetailAlbedoMap { get; init; }
    public ShaderPreviewTexture? DetailNormalMap { get; init; }
    public ShaderPreviewTexture? HeightMap { get; init; }
    public int DetailAlbedoMapTextureIndex { get; init; } = -1;
    public int DetailNormalMapTextureIndex { get; init; } = -1;
    public int HeightMapTextureIndex { get; init; } = -1;
    public NumericsVector4 NormalUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public NumericsVector4 MaskUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public NumericsVector4 EmissionUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public NumericsVector4 DetailUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public NumericsVector4 HeightUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public int BaseUvChannel { get; init; }
    public int DetailUvChannel { get; init; }
    public bool SmoothnessFromAlbedoAlpha { get; init; }
    public System.Numerics.Vector2 MetallicRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 AoRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 SmoothnessRemap { get; init; } = new(0f, 1f);
    public bool IsSpecularWorkflow { get; init; }
    public NumericsVector3 SpecularColorLinear { get; init; } = new(0.04f, 0.04f, 0.04f);
    public float DetailAlbedoScale { get; init; } = 1f;
    public float DetailNormalScale { get; init; } = 1f;
    public float HeightScale { get; init; }
    public float ParallaxScale { get; init; }
    public float ClearCoat { get; init; }
    public float ClearCoatRoughness { get; init; } = 0.15f;
    public float Anisotropy { get; init; }
    public float Transmission { get; init; }
    public float Ior { get; init; } = 1.5f;
    public float SubsurfaceMask { get; init; }
    public NumericsVector3 SubsurfaceColorLinear { get; init; } = NumericsVector3.One;
    public float EmissiveExposureWeight { get; init; } = 1f;
    public MaterialInstanceOverrides? InstanceOverrides { get; init; }
    public ShaderPreviewCull? CullMode { get; init; }
    public bool? ZWrite { get; init; }
    public ShaderPreviewDepth? ZTest { get; init; }
    public ShaderPreviewBlend? SrcBlend { get; init; }
    public ShaderPreviewBlend? DstBlend { get; init; }
    public ShaderPreviewBlend? SrcBlendAlpha { get; init; }
    public ShaderPreviewBlend? DstBlendAlpha { get; init; }
    public ShaderPreviewBlendOp? BlendOp { get; init; }
    public ShaderPreviewBlendOp? BlendOpAlpha { get; init; }
    public ShaderPreviewStencil? Stencil { get; init; }
    public byte? ColorMask { get; init; }
    public bool AlphaToMask { get; init; }
    public bool IsPremultipliedAlpha { get; init; }
    public bool IsAdditiveBlend { get; init; }
    public bool IsMultiplyBlend { get; init; }

    public float ResolveMetallic(bool builtIn)
    {
        // Standard marks only the scalar _Metallic as [Gamma]. Texture samples are already linear.
        float value = Math.Clamp(Metallic, 0f, 1f);
        return builtIn && IsUnityStandard ? ShaderPreviewRenderer.SrgbToLinearChannel(value) : value;
    }
}
