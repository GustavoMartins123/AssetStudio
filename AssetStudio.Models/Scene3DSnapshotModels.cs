#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Models;

using Matrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

public enum Scene3DRepresentationKind
{
    FullQuality = 0,
    CoarseLod = 1,
    SimplifiedProxy = 2,
    BoundsPlaceholder = 3,
    ReducedMipTexture = 4
}

public static class Scene3DRepresentationGuard
{
    public static bool IsTemporary(Scene3DRepresentationKind kind) => kind != Scene3DRepresentationKind.FullQuality;

    public static void EnsureExportable(Scene3DRepresentationKind kind, string context)
    {
        if (IsTemporary(kind))
            throw new InvalidOperationException($"Temporary preview representation '{kind}' cannot be exported ({context}).");
    }
}

public readonly record struct WalkCollisionEnvelope(
    NumericsVector3 Origin,
    NumericsVector3 Velocity,
    float CoreRadius,
    float LookAheadSeconds,
    NumericsVector3 BoundsMin,
    NumericsVector3 BoundsMax,
    bool IsActive);

public sealed record Scene3DTerrainColliderInfo(
    string Name,
    string HierarchyPath,
    string SourceFileName,
    long GameObjectPathId,
    int Layer,
    bool IsActive,
    bool IsEnabled,
    bool IsTrigger,
    bool EnableTreeColliders,
    Matrix4x4 WorldMatrix,
    NumericsVector3 WorldMin,
    NumericsVector3 WorldMax,
    string TerrainDataSourceFileName,
    string? TerrainDataOriginalPath,
    long TerrainDataPathId,
    string TerrainDataId);

/// <summary>
/// Compact right-handed GPU-ready vertex/index payload and position-only occluder mesh.
/// Holds zero references to <see cref="Mesh"/>, <see cref="SerializedFile"/>, or bundle streams,
/// and is immediately discarded after OpenGL VBO/EBO upload.
/// </summary>
public sealed class Scene3DMeshGeometryPayload
{
    public const int VertexFloatStride = 8;

    public static readonly Scene3DMeshGeometryPayload Empty = new();

    public float[] InterleavedPosNormUv { get; init; } = Array.Empty<float>(); // [px,py,pz, nx,ny,nz, u,v] * vCount
    public float[]? Uv1 { get; init; } // optional lightmap UVs [u1, v1] * vCount
    public int[] Indices { get; init; } = Array.Empty<int>();
    public Scene3DOccluderMesh? OccluderMesh { get; init; }
    public Mesh? SourceMesh { get; set; }
    public int FirstSubMesh { get; init; }
    public int SubMeshCount { get; init; }
    public Scene3DRepresentationKind RepresentationKind { get; init; } = Scene3DRepresentationKind.FullQuality;
    public bool IsTemporaryRepresentation => Scene3DRepresentationGuard.IsTemporary(RepresentationKind);
    public bool IsValid => InterleavedPosNormUv.Length >= VertexFloatStride && Indices.Length >= 3;
    public long EstimatedCpuBytes =>
        (long)InterleavedPosNormUv.Length * sizeof(float)
        + (Uv1 != null ? (long)Uv1.Length * sizeof(float) : 0L)
        + (long)Indices.Length * sizeof(int);
}

/// <summary>
/// Deduplicated GPU-ready mesh geometry shared by 1..N <see cref="Scene3DRenderItem"/> instances
/// (matching SceneGlbExporter's unique-mesh instancing model so 2,000+ renderers upload only ~100-300 meshes).
/// </summary>
public sealed class Scene3DUniqueMesh
{
    private string? _terrainDataId;

    public int MeshIndex { get; init; }
    public string Name { get; init; } = string.Empty;
    public Mesh? SourceMesh { get; set; }
    public TerrainPatch? TerrainPatch { get; init; }
    public TerrainData? SourceTerrain { get; init; }
    public string TerrainDataId => TerrainPatch.HasValue
        ? (_terrainDataId ??= AssetHandle.BuildUniqueID(MeshSourceFileName, MeshOriginalPath, MeshPathId))
        : string.Empty;
    public Scene3DMeshGeometryPayload? PreparedGeometry { get; set; }
    public ColliderMeshGeometry? ColliderGeometry { get; init; }
    public string MeshSourceFileName { get; init; } = string.Empty;
    public string? MeshOriginalPath { get; init; }
    public long MeshPathId { get; init; }
    public int FirstSubMesh { get; init; }
    public int SubMeshCount { get; init; } // <= 0 means all submeshes
    public System.Numerics.Vector3 LocalMin { get; init; }
    public System.Numerics.Vector3 LocalMax { get; init; }
    public Scene3DRepresentationKind RepresentationKind { get; init; } = Scene3DRepresentationKind.FullQuality;
    public bool IsTemporaryRepresentation => Scene3DRepresentationGuard.IsTemporary(RepresentationKind);
}

public enum Scene3DShadingMode
{
    PbrApproximation = 0,
    ToonApproximation = 1,
    Unlit = 2,
    BasicFallback = 3
}

public enum Scene3DDisplayMode
{
    LitPbr = 0,
    AlbedoOnly = 1,
    Wireframe = 2,
    Normals = 3,
    ShadingHeatmap = 4
}

public enum Scene3DDiagnosticBufferMode
{
    None = 0,
    Albedo = 1,
    BaseColor = 2,
    Normals = 3,
    Tangents = 4,
    Bitangents = 5,
    Depth = 6,
    LinearDepth = 7,
    ObjectId = 8,
    MaterialId = 9,
    Uv0 = 10,
    Uv1 = 11,
    Metallic = 12,
    Roughness = 13,
    Smoothness = 14,
    AmbientOcclusion = 15,
    Emission = 16,
    Alpha = 17,
    DirectLighting = 18,
    IndirectLighting = 19,
    ShadowMask = 20,
    Lightmaps = 21,
    ReflectionProbes = 22,
    MotionVectors = 23,
    GBuffer = 24,
    PrePostProcessing = 25,
    PostPostProcessing = 26
}

public readonly record struct Scene3DAssetRef(
    string SourceFileName,
    long PathId,
    string AssetUniqueId = "")
{
    public static readonly Scene3DAssetRef Empty = new(string.Empty, 0L, string.Empty);

    public bool IsValid => !string.IsNullOrWhiteSpace(SourceFileName) && PathId != 0;

    public string EffectiveUniqueId => !string.IsNullOrWhiteSpace(AssetUniqueId)
        ? AssetUniqueId
        : (IsValid ? $"{SourceFileName}#{PathId}" : string.Empty);
}

public enum Scene3DTonemapping { None, Neutral, Aces }

public enum Scene3DRendererFeatureSupportKind
{
    Supported,
    PartiallySupported,
    Disabled,
    UnavailableCustomLogic,
    MissingResource
}

public enum Scene3DUrpFeatureKind
{
    UnknownCustom,
    ScreenSpaceAmbientOcclusion,
    Decal,
    RenderObjects,
    FullScreenPass,
    ScreenSpaceShadows,
    HighlightPlus
}

public readonly record struct Scene3DHighlightGlowPass(float Offset, float Alpha, NumericsVector4 Color);

public sealed record Scene3DHighlightEffectInfo
{
    public Scene3DAssetRef Source { get; init; }
    public Scene3DAssetRef Owner { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public bool ActiveInHierarchy { get; init; }
    public bool Highlighted { get; init; }
    public bool Ignore { get; init; }
    public uint CamerasLayerMask { get; init; }
    public int SubMeshMask { get; init; }
    public bool ConstantWidth { get; init; }
    public bool CullBackFaces { get; init; }
    public float AlphaCutOff { get; init; }
    public float Outline { get; init; }
    public float OutlineWidth { get; init; }
    public NumericsVector4 OutlineColor { get; init; }
    public int OutlineQuality { get; init; }
    public int OutlineVisibility { get; init; }
    public float Glow { get; init; }
    public float GlowWidth { get; init; }
    public NumericsVector4 GlowColor { get; init; }
    public int GlowQuality { get; init; }
    public int GlowVisibility { get; init; }
    public int GlowBlendMode { get; init; }
    public float GlowMagicNumber1 { get; init; }
    public float GlowMagicNumber2 { get; init; }
    public IReadOnlyList<Scene3DHighlightGlowPass> GlowPasses { get; init; } = [];
    public float InnerGlow { get; init; }
    public float InnerGlowWidth { get; init; }
    public NumericsVector4 InnerGlowColor { get; init; }
    public float Overlay { get; init; }
    public NumericsVector4 OverlayColor { get; init; }
    public IReadOnlyList<Scene3DAssetRef> Targets { get; init; } = [];
}

public sealed record Scene3DRendererFeatureDescriptor(
    string Name,
    string ClassName,
    string AssemblyName,
    Scene3DUrpFeatureKind Kind,
    bool IsActive,
    int RenderPassEvent,
    int OrderIndex,
    Scene3DRendererFeatureSupportKind SupportKind,
    string Detail,
    uint LayerMask = uint.MaxValue,
    int RenderQueueType = 0,
    bool OverrideDepthState = false,
    bool WriteDepth = true,
    int DepthCompareFunction = 4,
    bool OverrideStencil = false,
    int StencilRef = 0,
    int FullScreenRequirements = 0,
    Scene3DAssetRef OverrideMaterial = default,
    int FullScreenPassIndex = 0);

public readonly record struct Scene3DUrpRendererSettings(
    int RenderingMode = 0, // 0=Forward, 1=Deferred, 2=ForwardPlus, 3=DeferredPlus
    int DecalTechnique = 0, // 0=None/Off, 1=DBuffer, 2=ScreenSpace
    int DBufferSurfaceData = 0, // 0=MRT1, 1=MRT2, 2=MRT3
    bool DecalLayers = false,
    int DecalNormalBlend = 0, // 0=Low, 1=Medium, 2=High
    float DecalMaxDrawDistance = 1000f,
    bool SsaoEnabled = false,
    float SsaoIntensity = 0f,
    float SsaoRadius = 0.35f,
    float SsaoDirectLightingStrength = 0.25f,
    bool ReflectionProbeBlending = true,
    bool ReflectionProbeBoxProjection = true,
    bool ReflectionProbeAtlas = false,
    SettingProvenance Provenance = SettingProvenance.Default)
{
    public bool AccurateGbufferNormals { get; init; } = false;
    public int AdditionalLightsRenderingMode { get; init; } = 1; // 0=Disabled, 1=PerPixel, 2=PerVertex
    public bool LightLayers { get; init; } = false;
    public bool RequireDepthTexture { get; init; } = false;
    public bool RequireOpaqueTexture { get; init; } = false;
    public bool ScreenSpaceShadowsEnabled { get; init; } = false;
    public bool SsaoAfterOpaque { get; init; } = false;
    public int SsaoSource { get; init; } = 0; // 0=Depth, 1=DepthNormals
    public bool SsaoDownsample { get; init; } = true;
    public int SsaoSampleCount { get; init; } = 0;
    public int UrpGeneration { get; init; } = 0; // 0=Auto, 4/5/6=LWRP, 7/10/12/14/17=URP
    public IReadOnlyList<Scene3DRendererFeatureDescriptor>? RendererFeatures { get; init; }

    public bool IsDeferred => RenderingMode is 1 or 3;
    public bool IsDeferredPlus => RenderingMode == 3;
    public bool IsForwardPlus => RenderingMode == 2;
    public bool UsesClusteredLighting => RenderingMode is 2 or 3;
    public RenderPathKind ResolvedRenderPath => RenderPathKindMapping.FromUrpRenderingMode(RenderingMode);
    public bool HasDecals => DecalTechnique is 1 or 2;
    public bool UsesDBufferDecals => DecalTechnique == 1;
    public bool UsesScreenSpaceDecals => DecalTechnique == 2;
    public bool RequiresDepthNormalsPrepass => UsesScreenSpaceDecals || UsesDBufferDecals || SsaoEnabled;

    public bool Equals(Scene3DUrpRendererSettings other)
    {
        if (RenderingMode != other.RenderingMode
            || DecalTechnique != other.DecalTechnique
            || DBufferSurfaceData != other.DBufferSurfaceData
            || DecalLayers != other.DecalLayers
            || DecalNormalBlend != other.DecalNormalBlend
            || !DecalMaxDrawDistance.Equals(other.DecalMaxDrawDistance)
            || SsaoEnabled != other.SsaoEnabled
            || !SsaoIntensity.Equals(other.SsaoIntensity)
            || !SsaoRadius.Equals(other.SsaoRadius)
            || !SsaoDirectLightingStrength.Equals(other.SsaoDirectLightingStrength)
            || ReflectionProbeBlending != other.ReflectionProbeBlending
            || ReflectionProbeBoxProjection != other.ReflectionProbeBoxProjection
            || ReflectionProbeAtlas != other.ReflectionProbeAtlas
            || Provenance != other.Provenance
            || AccurateGbufferNormals != other.AccurateGbufferNormals
            || AdditionalLightsRenderingMode != other.AdditionalLightsRenderingMode
            || LightLayers != other.LightLayers
            || RequireDepthTexture != other.RequireDepthTexture
            || RequireOpaqueTexture != other.RequireOpaqueTexture
            || ScreenSpaceShadowsEnabled != other.ScreenSpaceShadowsEnabled
            || SsaoAfterOpaque != other.SsaoAfterOpaque
            || SsaoSource != other.SsaoSource
            || SsaoDownsample != other.SsaoDownsample
            || SsaoSampleCount != other.SsaoSampleCount
            || UrpGeneration != other.UrpGeneration)
        {
            return false;
        }

        var left = RendererFeatures;
        var right = other.RendererFeatures;
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        int leftCount = left?.Count ?? 0;
        int rightCount = right?.Count ?? 0;
        if (leftCount != rightCount)
        {
            return false;
        }
        for (int i = 0; i < leftCount; i++)
        {
            if (!EqualityComparer<Scene3DRendererFeatureDescriptor>.Default.Equals(left![i], right![i]))
            {
                return false;
            }
        }
        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(RenderingMode);
        hash.Add(DecalTechnique);
        hash.Add(DBufferSurfaceData);
        hash.Add(DecalLayers);
        hash.Add(DecalNormalBlend);
        hash.Add(DecalMaxDrawDistance);
        hash.Add(SsaoEnabled);
        hash.Add(SsaoIntensity);
        hash.Add(SsaoRadius);
        hash.Add(SsaoDirectLightingStrength);
        hash.Add(ReflectionProbeBlending);
        hash.Add(ReflectionProbeBoxProjection);
        hash.Add(ReflectionProbeAtlas);
        hash.Add(Provenance);
        hash.Add(AccurateGbufferNormals);
        hash.Add(AdditionalLightsRenderingMode);
        hash.Add(LightLayers);
        hash.Add(RequireDepthTexture);
        hash.Add(RequireOpaqueTexture);
        hash.Add(ScreenSpaceShadowsEnabled);
        hash.Add(SsaoAfterOpaque);
        hash.Add(SsaoSource);
        hash.Add(SsaoDownsample);
        hash.Add(SsaoSampleCount);
        hash.Add(UrpGeneration);
        if (RendererFeatures is { Count: > 0 } features)
        {
            hash.Add(features.Count);
            for (int i = 0; i < features.Count; i++)
            {
                hash.Add(features[i]);
            }
        }
        return hash.ToHashCode();
    }
}

public readonly record struct Scene3DUrpBloomState(
    bool Enabled,
    float Threshold,
    float Intensity,
    float Scatter,
    float Clamp,
    NumericsVector3 TintLinear)
{
    public static Scene3DUrpBloomState Default => new(false, 0.9f, 0f, 0.7f, 65472f, NumericsVector3.One);
}

public readonly record struct Scene3DUrpVignetteState(
    bool Enabled,
    NumericsVector3 ColorLinear,
    NumericsVector2 Center,
    float Intensity,
    float Smoothness,
    bool Rounded)
{
    public static Scene3DUrpVignetteState Default => new(false, NumericsVector3.Zero, new NumericsVector2(0.5f, 0.5f), 0f, 0.2f, false);
}

public readonly record struct Scene3DUrpWhiteBalanceState(
    float Temperature,
    float Tint)
{
    public static Scene3DUrpWhiteBalanceState Default => new(0f, 0f);
}

public readonly record struct Scene3DUrpLiftGammaGainState(
    NumericsVector4 Lift,
    NumericsVector4 Gamma,
    NumericsVector4 Gain)
{
    public static readonly NumericsVector4 NeutralTrackball = new(1f, 1f, 1f, 0f);
    public static Scene3DUrpLiftGammaGainState Default => new(NeutralTrackball, NeutralTrackball, NeutralTrackball);
}

public readonly record struct Scene3DUrpShadowsMidtonesHighlightsState(
    NumericsVector4 Shadows,
    NumericsVector4 Midtones,
    NumericsVector4 Highlights,
    float ShadowsStart,
    float ShadowsEnd,
    float HighlightsStart,
    float HighlightsEnd)
{
    public static Scene3DUrpShadowsMidtonesHighlightsState Default =>
        new(NumericsVector4.One, NumericsVector4.One, NumericsVector4.One, 0f, 0.3f, 0.55f, 1f);
}

public sealed record Scene3DUrpBloomOverride(
    bool? Enabled = null,
    float? Threshold = null,
    float? Intensity = null,
    float? Scatter = null,
    float? Clamp = null,
    NumericsVector3? TintLinear = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue
        || Threshold.HasValue
        || Intensity.HasValue
        || Scatter.HasValue
        || Clamp.HasValue
        || TintLinear.HasValue;
}

public sealed record Scene3DUrpVignetteOverride(
    bool? Enabled = null,
    NumericsVector3? ColorLinear = null,
    NumericsVector2? Center = null,
    float? Intensity = null,
    float? Smoothness = null,
    bool? Rounded = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue
        || ColorLinear.HasValue
        || Center.HasValue
        || Intensity.HasValue
        || Smoothness.HasValue
        || Rounded.HasValue;
}

public sealed record Scene3DUrpWhiteBalanceOverride(
    float? Temperature = null,
    float? Tint = null)
{
    public bool HasAnyOverride => Temperature.HasValue || Tint.HasValue;
}

public sealed record Scene3DUrpLiftGammaGainOverride(
    NumericsVector4? Lift = null,
    NumericsVector4? Gamma = null,
    NumericsVector4? Gain = null)
{
    public bool HasAnyOverride => Lift.HasValue || Gamma.HasValue || Gain.HasValue;
}

public sealed record Scene3DUrpShadowsMidtonesHighlightsOverride(
    NumericsVector4? Shadows = null,
    NumericsVector4? Midtones = null,
    NumericsVector4? Highlights = null,
    float? ShadowsStart = null,
    float? ShadowsEnd = null,
    float? HighlightsStart = null,
    float? HighlightsEnd = null)
{
    public bool HasAnyOverride =>
        Shadows.HasValue
        || Midtones.HasValue
        || Highlights.HasValue
        || ShadowsStart.HasValue
        || ShadowsEnd.HasValue
        || HighlightsStart.HasValue
        || HighlightsEnd.HasValue;
}

public readonly record struct Scene3DCameraColor(
    float PostExposure, float Contrast, float Saturation, Scene3DTonemapping Tonemapping, bool HdrGrading)
{
    public NumericsVector3? ColorFilterOverride { get; init; }
    public NumericsVector3 ColorFilter => ColorFilterOverride ?? NumericsVector3.One;
    public float HueShift { get; init; }
    public Scene3DUrpBloomState? BloomState { get; init; }
    public Scene3DUrpBloomState Bloom => BloomState ?? Scene3DUrpBloomState.Default;
    public Scene3DUrpVignetteState? VignetteState { get; init; }
    public Scene3DUrpVignetteState Vignette => VignetteState ?? Scene3DUrpVignetteState.Default;
    public Scene3DUrpWhiteBalanceState? WhiteBalanceState { get; init; }
    public Scene3DUrpWhiteBalanceState WhiteBalance => WhiteBalanceState ?? Scene3DUrpWhiteBalanceState.Default;
    public Scene3DUrpLiftGammaGainState? LiftGammaGainState { get; init; }
    public Scene3DUrpLiftGammaGainState LiftGammaGain => LiftGammaGainState ?? Scene3DUrpLiftGammaGainState.Default;
    public Scene3DUrpShadowsMidtonesHighlightsState? ShadowsMidtonesHighlightsState { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsState ShadowsMidtonesHighlights =>
        ShadowsMidtonesHighlightsState ?? Scene3DUrpShadowsMidtonesHighlightsState.Default;

    public bool HasExtendedPostFx =>
        ColorFilterOverride.HasValue
        || MathF.Abs(HueShift) > 1e-4f
        || (BloomState is { Enabled: true, Intensity: > 1e-5f })
        || (VignetteState is { Enabled: true, Intensity: > 1e-5f })
        || WhiteBalanceState.HasValue
        || LiftGammaGainState.HasValue
        || ShadowsMidtonesHighlightsState.HasValue;

    // Mode zero belongs to the inspection camera. The URP modes occupy 1..3 (LDR) and 4..6 (HDR).
    public System.Numerics.Vector4 ShaderParameters => new(
        MathF.Pow(2f, PostExposure), 1f + Contrast / 100f, 1f + Saturation / 100f,
        1 + (int)Tonemapping + (HdrGrading ? 3 : 0));
}

public readonly record struct Scene3DVolumeCollider(System.Numerics.Vector3 Center,
    System.Numerics.Quaternion Rotation, System.Numerics.Vector3 Extents, float Radius)
{
    public float DistanceSquared(System.Numerics.Vector3 position)
    {
        var local = System.Numerics.Vector3.Transform(position - Center, System.Numerics.Quaternion.Conjugate(Rotation));
        // Extents describe the box, the capsule's central segment, or a point for a sphere.
        var closest = System.Numerics.Vector3.Clamp(local, -Extents, Extents);
        float distance = System.Numerics.Vector3.Distance(local, closest);
        float outside = Math.Max(0f, distance - Radius);
        return outside * outside;
    }
}

public sealed record Scene3DNearestGroupSelector(NumericsVector3 PlayerPositionUnity, NumericsVector3?[] TargetsUnity)
{
    public int Select(NumericsVector3? cameraPositionUnity)
    {
        var position = cameraPositionUnity ?? PlayerPositionUnity;
        int selected = -1;
        float nearest = float.PositiveInfinity;
        for (int i = 0; i < TargetsUnity.Length; i++)
        {
            if (TargetsUnity[i] is not { } target) continue;
            float distance = NumericsVector3.DistanceSquared(position, target);
            if (distance < nearest)
            {
                nearest = distance;
                selected = i;
            }
        }
        return selected;
    }
}

public readonly record struct Scene3DGroupMembership(int Selector, int Group)
{
    public static bool IsActive(Scene3DGroupMembership[] memberships, ReadOnlySpan<int> selections)
    {
        foreach (var membership in memberships)
            if ((uint)membership.Selector >= (uint)selections.Length || selections[membership.Selector] != membership.Group)
                return false;
        return true;
    }
}

public sealed record Scene3DColorVolume(float Weight, float BlendDistance, Scene3DVolumeCollider[]? Colliders,
    float? PostExposure, float? Contrast, float? Saturation, Scene3DTonemapping? Tonemapping)
{
    public int Layer { get; init; }
    public Scene3DGroupMembership[] Groups { get; init; } = [];
    public NumericsVector3? ColorFilter { get; init; }
    public float? HueShift { get; init; }
    public Scene3DUrpBloomOverride? Bloom { get; init; }
    public Scene3DUrpVignetteOverride? Vignette { get; init; }
    public Scene3DUrpWhiteBalanceOverride? WhiteBalance { get; init; }
    public Scene3DUrpLiftGammaGainOverride? LiftGammaGain { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights { get; init; }

    public bool HasAnyOverride =>
        PostExposure.HasValue
        || Contrast.HasValue
        || Saturation.HasValue
        || Tonemapping.HasValue
        || ColorFilter.HasValue
        || HueShift.HasValue
        || Bloom is { HasAnyOverride: true }
        || Vignette is { HasAnyOverride: true }
        || WhiteBalance is { HasAnyOverride: true }
        || LiftGammaGain is { HasAnyOverride: true }
        || ShadowsMidtonesHighlights is { HasAnyOverride: true };
}

public sealed record Scene3DCameraVolumeStack(bool HdrGrading, Scene3DCameraGrading? InspectionGrading,
    IReadOnlyList<Scene3DColorVolume> Volumes)
{
    public Scene3DColorVolume? DefaultProfile { get; init; }

    public Scene3DCameraColor Evaluate(System.Numerics.Vector3 cameraPositionUnity, ReadOnlySpan<int> selections = default,
        Scene3DCameraInfo? camera = null)
    {
        if (camera is { RenderPostProcessing: false }) return default;
        var grading = camera == null ? InspectionGrading : camera.Grading;
        if (grading == null) return default;
        var position = grading.Value.TriggerUnity ?? cameraPositionUnity;

        float postExposure = 0f;
        float contrast = 0f;
        float saturation = 0f;
        var tonemapping = Scene3DTonemapping.None;
        var colorFilter = NumericsVector3.One;
        float hueShift = 0f;

        var bloom = Scene3DUrpBloomState.Default;
        var vignette = Scene3DUrpVignetteState.Default;
        var whiteBalance = Scene3DUrpWhiteBalanceState.Default;
        var lgg = Scene3DUrpLiftGammaGainState.Default;
        var smh = Scene3DUrpShadowsMidtonesHighlightsState.Default;

        bool hasColorFilter = false;
        bool hasBloom = false;
        bool hasVignette = false;
        bool hasWhiteBalance = false;
        bool hasLgg = false;
        bool hasSmh = false;

        if (DefaultProfile is { } defaultVolume)
        {
            float defaultWeight = float.IsFinite(defaultVolume.Weight) && defaultVolume.Weight > 0f
                ? Math.Clamp(defaultVolume.Weight, 0f, 1f)
                : 1f;
            ApplyVolume(defaultVolume, defaultWeight);
        }

        foreach (var volume in Volumes)
        {
            if ((uint)volume.Layer >= 32u || (grading.Value.LayerMask & (1u << volume.Layer)) == 0) continue;
            if (!Scene3DGroupMembership.IsActive(volume.Groups, selections)) continue;
            float weight = float.IsFinite(volume.Weight) ? Math.Clamp(volume.Weight, 0f, 1f) : 0f;
            if (volume.Colliders is { } colliders)
            {
                float nearest = float.PositiveInfinity;
                foreach (var collider in colliders)
                    nearest = Math.Min(nearest, collider.DistanceSquared(position));
                float safeBlend = float.IsFinite(volume.BlendDistance) ? MathF.Max(0f, volume.BlendDistance) : 0f;
                float blendSquared = safeBlend * safeBlend;
                if (nearest > blendSquared)
                    continue;
                if (blendSquared > 0f)
                    weight *= 1f - nearest / blendSquared;
            }
            if (weight <= 0f)
                continue;
            ApplyVolume(volume, weight);
        }

        return new Scene3DCameraColor(postExposure, contrast, saturation, tonemapping, HdrGrading)
        {
            ColorFilterOverride = hasColorFilter ? colorFilter : null,
            HueShift = hueShift,
            BloomState = hasBloom ? bloom : null,
            VignetteState = hasVignette ? vignette : null,
            WhiteBalanceState = hasWhiteBalance ? whiteBalance : null,
            LiftGammaGainState = hasLgg ? lgg : null,
            ShadowsMidtonesHighlightsState = hasSmh ? smh : null
        };

        void ApplyVolume(Scene3DColorVolume volume, float weight)
        {
            if (volume.PostExposure is { } pe && float.IsFinite(pe))
                postExposure = float.Lerp(postExposure, pe, weight);
            if (volume.Contrast is { } ct && float.IsFinite(ct))
                contrast = float.Lerp(contrast, ct, weight);
            if (volume.Saturation is { } sat && float.IsFinite(sat))
                saturation = float.Lerp(saturation, sat, weight);
            if (volume.Tonemapping is { } tm)
                tonemapping = tm;
            if (volume.ColorFilter is { } cf)
            {
                colorFilter = NumericsVector3.Lerp(colorFilter, SanitizeVec3(cf, colorFilter), weight);
                hasColorFilter = true;
            }
            if (volume.HueShift is { } hs && float.IsFinite(hs))
                hueShift = float.Lerp(hueShift, hs, weight);

            if (volume.Bloom is { HasAnyOverride: true } b)
            {
                bool enabled = b.Enabled ?? (b.Intensity is > 0f ? true : bloom.Enabled);
                float threshold = b.Threshold is { } bt && float.IsFinite(bt) ? float.Lerp(bloom.Threshold, bt, weight) : bloom.Threshold;
                float intensity = b.Intensity is { } bi && float.IsFinite(bi) ? float.Lerp(bloom.Intensity, bi, weight) : bloom.Intensity;
                float scatter = b.Scatter is { } bs && float.IsFinite(bs) ? float.Lerp(bloom.Scatter, bs, weight) : bloom.Scatter;
                float clamp = b.Clamp is { } bc && float.IsFinite(bc) ? float.Lerp(bloom.Clamp, bc, weight) : bloom.Clamp;
                var tint = b.TintLinear is { } btl ? NumericsVector3.Lerp(bloom.TintLinear, SanitizeVec3(btl, bloom.TintLinear), weight) : bloom.TintLinear;
                bloom = new Scene3DUrpBloomState(enabled, threshold, intensity, scatter, clamp, tint);
                hasBloom = true;
            }

            if (volume.Vignette is { HasAnyOverride: true } v)
            {
                bool enabled = v.Enabled ?? (v.Intensity is > 0f ? true : vignette.Enabled);
                var color = v.ColorLinear is { } vc ? NumericsVector3.Lerp(vignette.ColorLinear, SanitizeVec3(vc, vignette.ColorLinear), weight) : vignette.ColorLinear;
                var center = v.Center is { } vctr ? NumericsVector2.Lerp(vignette.Center, SanitizeVec2(vctr, vignette.Center), weight) : vignette.Center;
                float intensity = v.Intensity is { } vi && float.IsFinite(vi) ? float.Lerp(vignette.Intensity, vi, weight) : vignette.Intensity;
                float smoothness = v.Smoothness is { } vs && float.IsFinite(vs) ? float.Lerp(vignette.Smoothness, vs, weight) : vignette.Smoothness;
                bool rounded = v.Rounded ?? vignette.Rounded;
                vignette = new Scene3DUrpVignetteState(enabled, color, center, intensity, smoothness, rounded);
                hasVignette = true;
            }

            if (volume.WhiteBalance is { HasAnyOverride: true } wb)
            {
                float temp = wb.Temperature is { } t && float.IsFinite(t) ? float.Lerp(whiteBalance.Temperature, t, weight) : whiteBalance.Temperature;
                float tint = wb.Tint is { } ti && float.IsFinite(ti) ? float.Lerp(whiteBalance.Tint, ti, weight) : whiteBalance.Tint;
                whiteBalance = new Scene3DUrpWhiteBalanceState(temp, tint);
                hasWhiteBalance = true;
            }

            if (volume.LiftGammaGain is { HasAnyOverride: true } lggOv)
            {
                var lift = lggOv.Lift is { } lf ? NumericsVector4.Lerp(lgg.Lift, SanitizeVec4(lf, lgg.Lift), weight) : lgg.Lift;
                var gamma = lggOv.Gamma is { } gm ? NumericsVector4.Lerp(lgg.Gamma, SanitizeVec4(gm, lgg.Gamma), weight) : lgg.Gamma;
                var gain = lggOv.Gain is { } gn ? NumericsVector4.Lerp(lgg.Gain, SanitizeVec4(gn, lgg.Gain), weight) : lgg.Gain;
                lgg = new Scene3DUrpLiftGammaGainState(lift, gamma, gain);
                hasLgg = true;
            }

            if (volume.ShadowsMidtonesHighlights is { HasAnyOverride: true } smhOv)
            {
                var shadows = smhOv.Shadows is { } sh ? NumericsVector4.Lerp(smh.Shadows, SanitizeVec4(sh, smh.Shadows), weight) : smh.Shadows;
                var midtones = smhOv.Midtones is { } md ? NumericsVector4.Lerp(smh.Midtones, SanitizeVec4(md, smh.Midtones), weight) : smh.Midtones;
                var highlights = smhOv.Highlights is { } hl ? NumericsVector4.Lerp(smh.Highlights, SanitizeVec4(hl, smh.Highlights), weight) : smh.Highlights;
                float sStart = smhOv.ShadowsStart is { } ss && float.IsFinite(ss) ? float.Lerp(smh.ShadowsStart, ss, weight) : smh.ShadowsStart;
                float sEnd = smhOv.ShadowsEnd is { } se && float.IsFinite(se) ? float.Lerp(smh.ShadowsEnd, se, weight) : smh.ShadowsEnd;
                float hStart = smhOv.HighlightsStart is { } hs2 && float.IsFinite(hs2) ? float.Lerp(smh.HighlightsStart, hs2, weight) : smh.HighlightsStart;
                float hEnd = smhOv.HighlightsEnd is { } he && float.IsFinite(he) ? float.Lerp(smh.HighlightsEnd, he, weight) : smh.HighlightsEnd;
                smh = new Scene3DUrpShadowsMidtonesHighlightsState(shadows, midtones, highlights, sStart, sEnd, hStart, hEnd);
                hasSmh = true;
            }
        }

        static NumericsVector2 SanitizeVec2(NumericsVector2 v, NumericsVector2 fallback) => new(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y);

        static NumericsVector3 SanitizeVec3(NumericsVector3 v, NumericsVector3 fallback) => new(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z);

        static NumericsVector4 SanitizeVec4(NumericsVector4 v, NumericsVector4 fallback) => new(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z,
            float.IsFinite(v.W) ? v.W : fallback.W);
    }
}

public readonly record struct Scene3DHdrpFrameSettings(
    bool LightLayers,
    bool Decals,
    int DecalBufferCount,
    bool DecalSurfaceGradient = false,
    bool HighPrecisionDecalNormal = false,
    bool DecalLayers = false,
    float DecalDrawDistance = 1000f,
    int DirectionalShadowResolution0 = 256,
    int DirectionalShadowResolution1 = 512,
    int DirectionalShadowResolution2 = 1024,
    int DirectionalShadowResolution3 = 2048,
    int PunctualShadowResolution0 = 256,
    int PunctualShadowResolution1 = 512,
    int PunctualShadowResolution2 = 1024,
    int PunctualShadowResolution3 = 2048,
    int HdrpGeneration = 14,
    int SubsurfaceSampleBudget = 0,
    int SupportedLitShaderMode = 2,
    SettingProvenance Provenance = SettingProvenance.Default)
{
    public int ResolveDirectionalShadowResolution(int level) => level switch
    {
        0 => DirectionalShadowResolution0 > 0 ? DirectionalShadowResolution0 : 256,
        1 => DirectionalShadowResolution1 > 0 ? DirectionalShadowResolution1 : 512,
        2 => DirectionalShadowResolution2 > 0 ? DirectionalShadowResolution2 : 1024,
        3 => DirectionalShadowResolution3 > 0 ? DirectionalShadowResolution3 : 2048,
        _ => DirectionalShadowResolution2 > 0 ? DirectionalShadowResolution2 : 1024
    };

    public int ResolvePunctualShadowResolution(int level) => level switch
    {
        0 => PunctualShadowResolution0 > 0 ? PunctualShadowResolution0 : 256,
        1 => PunctualShadowResolution1 > 0 ? PunctualShadowResolution1 : 512,
        2 => PunctualShadowResolution2 > 0 ? PunctualShadowResolution2 : 1024,
        3 => PunctualShadowResolution3 > 0 ? PunctualShadowResolution3 : 2048,
        _ => PunctualShadowResolution1 > 0 ? PunctualShadowResolution1 : 512
    };
}

public enum Scene3DHdrpSkyType
{
    None = 0,
    Hdri = 1,
    Procedural = 2,
    Gradient = 3,
    PhysicallyBased = 4
}

public enum Scene3DHdrpSkyAmbientMode
{
    Static = 0,
    Dynamic = 1
}

public enum Scene3DHdrpSkyIntensityMode
{
    Exposure = 0,
    Lux = 1,
    Multiplier = 2
}

public enum Scene3DHdrpPhysicallyBasedSkyModel
{
    EarthSimple = 0,
    EarthAdvanced = 1,
    Custom = 2
}

public enum Scene3DHdrpExposureMode
{
    Fixed = 0,
    Automatic = 1,
    CurveMapping = 2,
    UsePhysicalCamera = 3,
    AutomaticHistogram = 4
}

public enum Scene3DHdrpTonemappingMode
{
    None = 0,
    Neutral = 1,
    Aces = 2,
    Custom = 3,
    External = 4
}

public enum Scene3DHdrpClearColorMode
{
    Sky = 0,
    Color = 1,
    None = 2
}

public readonly record struct Scene3DHdrpCameraData(
    Scene3DHdrpClearColorMode ClearColorMode,
    System.Numerics.Vector4 BackgroundColorHdr,
    uint VolumeLayerMask,
    System.Numerics.Vector3? VolumeAnchorOverrideUnity = null,
    uint ProbeLayerMask = uint.MaxValue,
    int SubsurfaceSampleBudget = 0,
    int SupportedLitShaderMode = 2,
    SettingProvenance Provenance = SettingProvenance.Default,
    int CameraLitShaderMode = -1,
    bool CustomRenderingSettings = false)
{
    public Scene3DHdrpFrameSettings? FrameSettingsOverride { get; init; }
    public bool StopNaNs { get; init; }
    public int AntialiasingMode { get; init; }
    public bool Dithering { get; init; }
    public bool ClearDepth { get; init; } = true;
}

public sealed record Scene3DHdrpCustomPassDescriptor(
    string Name,
    string ClassName,
    string AssemblyName,
    int InjectionPoint,
    int OrderIndex,
    bool IsActive,
    Scene3DRendererFeatureSupportKind SupportKind,
    string Detail,
    Scene3DAssetRef FullScreenMaterial = default,
    int FullScreenPassIndex = 0,
    uint LayerMask = uint.MaxValue,
    int ClearFlags = 0,
    float FadeRadius = 0f)
{
    public string? MaterialPassName { get; init; }
}

public readonly record struct Scene3DHdrpSkyBaseOverride(
    float? Rotation = null,
    Scene3DHdrpSkyIntensityMode? IntensityMode = null,
    float? Exposure = null,
    float? Multiplier = null,
    float? UpperHemisphereLuxValue = null,
    float? DesiredLuxValue = null)
{
    public bool HasAnyOverride =>
        Rotation.HasValue
        || IntensityMode.HasValue
        || Exposure.HasValue
        || Multiplier.HasValue
        || UpperHemisphereLuxValue.HasValue
        || DesiredLuxValue.HasValue;
}

public sealed record Scene3DHdrpVisualEnvironmentOverride(
    Scene3DHdrpSkyType? SkyType = null,
    Scene3DHdrpSkyAmbientMode? SkyAmbientMode = null)
{
    public bool HasAnyOverride => SkyType.HasValue || SkyAmbientMode.HasValue;
}

public sealed record Scene3DHdrpHdriSkyOverride(
    Scene3DHdrpSkyBaseOverride Sky = default,
    Scene3DAssetRef? Cubemap = null)
{
    public bool HasAnyOverride => Sky.HasAnyOverride || Cubemap.HasValue;
}

public sealed record Scene3DHdrpPhysicallyBasedSkyOverride(
    Scene3DHdrpSkyBaseOverride Sky = default,
    Scene3DHdrpPhysicallyBasedSkyModel? ModelType = null,
    float? AirDensityR = null,
    float? AirDensityG = null,
    float? AirDensityB = null,
    System.Numerics.Vector3? AirTint = null,
    float? AerosolDensity = null,
    System.Numerics.Vector3? AerosolTint = null,
    float? AerosolAnisotropy = null,
    System.Numerics.Vector3? GroundTint = null,
    System.Numerics.Vector3? HorizonTint = null,
    System.Numerics.Vector3? ZenithTint = null,
    float? HorizonZenithShift = null,
    float? ColorSaturation = null,
    float? SpaceEmissionMultiplier = null,
    float? GroundEmissionMultiplier = null)
{
    public bool HasAnyOverride =>
        Sky.HasAnyOverride
        || ModelType.HasValue
        || AirDensityR.HasValue
        || AirDensityG.HasValue
        || AirDensityB.HasValue
        || AirTint.HasValue
        || AerosolDensity.HasValue
        || AerosolTint.HasValue
        || AerosolAnisotropy.HasValue
        || GroundTint.HasValue
        || HorizonTint.HasValue
        || ZenithTint.HasValue
        || HorizonZenithShift.HasValue
        || ColorSaturation.HasValue
        || SpaceEmissionMultiplier.HasValue
        || GroundEmissionMultiplier.HasValue;
}

public sealed record Scene3DHdrpGradientSkyOverride(
    Scene3DHdrpSkyBaseOverride Sky = default,
    System.Numerics.Vector3? Top = null,
    System.Numerics.Vector3? Middle = null,
    System.Numerics.Vector3? Bottom = null,
    float? GradientDiffusion = null)
{
    public bool HasAnyOverride =>
        Sky.HasAnyOverride
        || Top.HasValue
        || Middle.HasValue
        || Bottom.HasValue
        || GradientDiffusion.HasValue;
}

public sealed record Scene3DHdrpIndirectLightingOverride(
    float? IndirectDiffuseMultiplier = null,
    uint? IndirectDiffuseLayers = null,
    float? ReflectionLightingMultiplier = null,
    uint? ReflectionLayers = null,
    float? ReflectionProbeIntensityMultiplier = null)
{
    public bool HasAnyOverride =>
        IndirectDiffuseMultiplier.HasValue
        || IndirectDiffuseLayers.HasValue
        || ReflectionLightingMultiplier.HasValue
        || ReflectionLayers.HasValue
        || ReflectionProbeIntensityMultiplier.HasValue;
}

public readonly record struct Scene3DHdrpExposureCurvePoint(float Time, float Value);

public sealed record Scene3DHdrpExposureOverride(
    Scene3DHdrpExposureMode? Mode = null,
    float? FixedExposure = null,
    float? Compensation = null,
    float? LimitMin = null,
    float? LimitMax = null,
    int? MeteringMode = null,
    int? AdaptationMode = null,
    float? AdaptationSpeedDarkToLight = null,
    float? AdaptationSpeedLightToDark = null,
    float? HistogramLowPercent = null,
    float? HistogramHighPercent = null,
    int? TargetMidGray = null,
    System.Numerics.Vector2? ProceduralCenter = null,
    System.Numerics.Vector2? ProceduralRadii = null,
    float? ProceduralSoftness = null)
{
    public IReadOnlyList<Scene3DHdrpExposureCurvePoint>? CurveMap { get; init; }
    public IReadOnlyList<Scene3DHdrpExposureCurvePoint>? LimitMinCurveMap { get; init; }
    public IReadOnlyList<Scene3DHdrpExposureCurvePoint>? LimitMaxCurveMap { get; init; }

    public bool HasAnyOverride =>
        Mode.HasValue
        || FixedExposure.HasValue
        || Compensation.HasValue
        || LimitMin.HasValue
        || LimitMax.HasValue
        || MeteringMode.HasValue
        || AdaptationMode.HasValue
        || AdaptationSpeedDarkToLight.HasValue
        || AdaptationSpeedLightToDark.HasValue
        || HistogramLowPercent.HasValue
        || HistogramHighPercent.HasValue
        || TargetMidGray.HasValue
        || ProceduralCenter.HasValue
        || ProceduralRadii.HasValue
        || ProceduralSoftness.HasValue
        || CurveMap is { Count: > 0 }
        || LimitMinCurveMap is { Count: > 0 }
        || LimitMaxCurveMap is { Count: > 0 };
}

public sealed record Scene3DHdrpTonemappingOverride(
    Scene3DHdrpTonemappingMode? Mode = null)
{
    public bool HasAnyOverride => Mode.HasValue;
}

public sealed record Scene3DHdrpColorAdjustmentsOverride(
    float? PostExposure = null,
    float? Contrast = null,
    System.Numerics.Vector3? ColorFilter = null,
    float? HueShift = null,
    float? Saturation = null)
{
    public bool HasAnyOverride =>
        PostExposure.HasValue
        || Contrast.HasValue
        || ColorFilter.HasValue
        || HueShift.HasValue
        || Saturation.HasValue;
}

public sealed record Scene3DHdrpShadowSettingsOverride(
    bool? InterCascadeBorders = null,
    float? MaxShadowDistance = null,
    float? DirectionalTransmissionMultiplier = null,
    int? CascadeShadowSplitCount = null,
    float? CascadeShadowSplit0 = null,
    float? CascadeShadowSplit1 = null,
    float? CascadeShadowSplit2 = null,
    float? CascadeShadowBorder0 = null,
    float? CascadeShadowBorder1 = null,
    float? CascadeShadowBorder2 = null,
    float? CascadeShadowBorder3 = null)
{
    public bool HasAnyOverride =>
        InterCascadeBorders.HasValue
        || MaxShadowDistance.HasValue
        || DirectionalTransmissionMultiplier.HasValue
        || CascadeShadowSplitCount.HasValue
        || CascadeShadowSplit0.HasValue
        || CascadeShadowSplit1.HasValue
        || CascadeShadowSplit2.HasValue
        || CascadeShadowBorder0.HasValue
        || CascadeShadowBorder1.HasValue
        || CascadeShadowBorder2.HasValue
        || CascadeShadowBorder3.HasValue;
}

public sealed record Scene3DHdrpFogOverride(
    bool? Enabled = null,
    int? ColorMode = null,
    System.Numerics.Vector3? ColorLinear = null,
    System.Numerics.Vector3? TintLinear = null,
    float? MaxFogDistance = null,
    float? MipFogMaxMip = null,
    float? MipFogNear = null,
    float? MipFogFar = null,
    float? BaseHeight = null,
    float? MaximumHeight = null,
    float? MeanFreePath = null,
    bool? EnableVolumetricFog = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue
        || ColorMode.HasValue
        || ColorLinear.HasValue
        || TintLinear.HasValue
        || MaxFogDistance.HasValue
        || MipFogMaxMip.HasValue
        || MipFogNear.HasValue
        || MipFogFar.HasValue
        || BaseHeight.HasValue
        || MaximumHeight.HasValue
        || MeanFreePath.HasValue
        || EnableVolumetricFog.HasValue;
}

public sealed record Scene3DHdrpBloomOverride(
    float? Threshold = null,
    float? Intensity = null,
    float? Scatter = null,
    System.Numerics.Vector3? TintLinear = null,
    float? DirtIntensity = null)
{
    public bool HasAnyOverride =>
        Threshold.HasValue
        || Intensity.HasValue
        || Scatter.HasValue
        || TintLinear.HasValue
        || DirtIntensity.HasValue;
}

public sealed record Scene3DHdrpVignetteOverride(
    int? Mode = null,
    System.Numerics.Vector3? ColorLinear = null,
    System.Numerics.Vector2? Center = null,
    float? Intensity = null,
    float? Smoothness = null,
    float? Roundness = null,
    bool? Rounded = null,
    float? Opacity = null)
{
    public bool HasAnyOverride =>
        Mode.HasValue
        || ColorLinear.HasValue
        || Center.HasValue
        || Intensity.HasValue
        || Smoothness.HasValue
        || Roundness.HasValue
        || Rounded.HasValue
        || Opacity.HasValue;
}

public sealed record Scene3DHdrpAoOverride(
    float? Intensity = null,
    float? DirectLightingStrength = null,
    float? Radius = null,
    float? SpecularOcclusion = null,
    int? StepCount = null,
    int? MaximumRadiusInPixels = null)
{
    public bool HasAnyOverride =>
        Intensity.HasValue
        || DirectLightingStrength.HasValue
        || Radius.HasValue
        || SpecularOcclusion.HasValue
        || StepCount.HasValue
        || MaximumRadiusInPixels.HasValue;
}

public sealed record Scene3DHdrpContactShadowsOverride(
    bool? Enable = null,
    float? Length = null,
    float? Opacity = null,
    float? DistanceScaleFactor = null,
    float? MaxDistance = null,
    float? MinDistance = null,
    float? FadeDistance = null,
    float? FadeInDistance = null,
    float? RayBias = null,
    float? ThicknessScale = null,
    int? SampleCount = null)
{
    public bool HasAnyOverride =>
        Enable.HasValue
        || Length.HasValue
        || Opacity.HasValue
        || DistanceScaleFactor.HasValue
        || MaxDistance.HasValue
        || MinDistance.HasValue
        || FadeDistance.HasValue
        || FadeInDistance.HasValue
        || RayBias.HasValue
        || ThicknessScale.HasValue
        || SampleCount.HasValue;
}

public readonly record struct Scene3DHdrpSsrOverride(
    bool? Enabled = null,
    int? Algorithm = null,
    float? MinSmoothness = null,
    float? SmoothnessFadeStart = null,
    int? MaxRaySteps = null,
    float? ScreenFadeDistance = null,
    float? ObjectThickness = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue
        || Algorithm.HasValue
        || MinSmoothness.HasValue
        || SmoothnessFadeStart.HasValue
        || MaxRaySteps.HasValue
        || ScreenFadeDistance.HasValue
        || ObjectThickness.HasValue;
}

public readonly record struct Scene3DHdrpMicroShadowsOverride(
    bool? Enable = null,
    float? Opacity = null)
{
    public bool HasAnyOverride => Enable.HasValue || Opacity.HasValue;
}

public readonly record struct Scene3DHdrpGlobalIlluminationOverride(
    bool? Enable = null,
    int? RaySteps = null,
    float? MaxRayDistance = null,
    float? DepthBufferThickness = null,
    bool? FullResolution = null)
{
    public bool HasAnyOverride =>
        Enable.HasValue
        || RaySteps.HasValue
        || MaxRayDistance.HasValue
        || DepthBufferThickness.HasValue
        || FullResolution.HasValue;
}

public readonly record struct Scene3DHdrpDiffusionProfile(
    uint Hash,
    System.Numerics.Vector3 ScatteringDistance,
    float ScatteringDistanceMultiplier,
    System.Numerics.Vector3 TransmissionTintLinear,
    System.Numerics.Vector2 ThicknessRemap,
    float WorldScale,
    float Ior,
    uint TransmissionMode,
    uint TexturingMode)
{
    public float SmoothnessMultiplierA { get; init; } = 1f;
    public float SmoothnessMultiplierB { get; init; } = 1f;
    public float LobeMix { get; init; } = 0.5f;
    public float DiffuseShadingPower { get; init; } = 1f;
    public System.Numerics.Vector3 BorderAttenuationColor { get; init; } = System.Numerics.Vector3.One;
}

public sealed record Scene3DHdrpVolume(
    bool IsGlobal,
    float Priority,
    float Weight,
    float BlendDistance,
    int Layer,
    Scene3DVolumeCollider[]? Colliders = null,
    Scene3DHdrpVisualEnvironmentOverride? VisualEnvironment = null,
    Scene3DHdrpHdriSkyOverride? HdriSky = null,
    Scene3DHdrpPhysicallyBasedSkyOverride? PhysicallyBasedSky = null,
    Scene3DHdrpGradientSkyOverride? GradientSky = null,
    Scene3DHdrpIndirectLightingOverride? IndirectLighting = null,
    Scene3DHdrpExposureOverride? Exposure = null,
    Scene3DHdrpTonemappingOverride? Tonemapping = null,
    Scene3DHdrpColorAdjustmentsOverride? ColorAdjustments = null,
    Scene3DHdrpShadowSettingsOverride? ShadowSettings = null,
    Scene3DHdrpFogOverride? Fog = null,
    Scene3DHdrpBloomOverride? Bloom = null,
    Scene3DHdrpVignetteOverride? Vignette = null,
    Scene3DHdrpAoOverride? AmbientOcclusion = null,
    Scene3DHdrpContactShadowsOverride? ContactShadows = null)
{
    public Scene3DUrpWhiteBalanceOverride? WhiteBalance { get; init; }
    public Scene3DUrpLiftGammaGainOverride? LiftGammaGain { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights { get; init; }
    public Scene3DHdrpSsrOverride? ScreenSpaceReflection { get; init; }
    public Scene3DHdrpMicroShadowsOverride? MicroShadows { get; init; }
    public Scene3DHdrpGlobalIlluminationOverride? GlobalIllumination { get; init; }

    public bool HasAnyOverride =>
        VisualEnvironment is { HasAnyOverride: true }
        || HdriSky is { HasAnyOverride: true }
        || PhysicallyBasedSky is { HasAnyOverride: true }
        || GradientSky is { HasAnyOverride: true }
        || IndirectLighting is { HasAnyOverride: true }
        || Exposure is { HasAnyOverride: true }
        || Tonemapping is { HasAnyOverride: true }
        || ColorAdjustments is { HasAnyOverride: true }
        || ShadowSettings is { HasAnyOverride: true }
        || Fog is { HasAnyOverride: true }
        || Bloom is { HasAnyOverride: true }
        || Vignette is { HasAnyOverride: true }
        || AmbientOcclusion is { HasAnyOverride: true }
        || ContactShadows is { HasAnyOverride: true }
        || WhiteBalance is { HasAnyOverride: true }
        || LiftGammaGain is { HasAnyOverride: true }
        || ShadowsMidtonesHighlights is { HasAnyOverride: true }
        || ScreenSpaceReflection is { HasAnyOverride: true }
        || MicroShadows is { HasAnyOverride: true }
        || GlobalIllumination is { HasAnyOverride: true };
}

public sealed record Scene3DHdrpVolumeStack(
    Scene3DHdrpVolume? DefaultProfile,
    IReadOnlyList<Scene3DHdrpVolume> Volumes,
    int LensAttenuationMode = 0,
    uint DefaultVolumeLayerMask = 1u,
    IReadOnlyList<Scene3DHdrpDiffusionProfile>? DiffusionProfiles = null);

public readonly record struct Scene3DHdrpLight(
    float Radius,
    float FadeDistance,
    bool ApplyRangeAttenuation,
    bool AffectDiffuse,
    bool AffectSpecular,
    int SpotShape,
    bool CastsShadows = false,
    float ShadowDimmer = 1f,
    System.Numerics.Vector3 ShadowTintLinear = default,
    bool PenumbraTint = false,
    float NormalBias = 0.75f,
    float SlopeBias = 0.5f,
    float ShadowNearPlane = 0.1f,
    float ShadowFadeDistance = 10000f,
    int ShadowResolution = 512,
    int ShadowMaskChannel = -1,
    bool UseCustomSpotShadowCone = false,
    float CustomSpotShadowCone = 30f,
    int GpuLightType = -1,
    System.Numerics.Vector3 RightLH = default,
    System.Numerics.Vector3 UpLH = default,
    float ShapeWidth = 0.5f,
    float ShapeHeight = 0.5f,
    float AspectRatio = 1f,
    float BarnDoorAngle = 90f,
    float BarnDoorLength = 0.05f,
    float SpotIesCutoffPercent = 100f,
    Scene3DAssetRef? CookieTextureRef = null,
    int CookieMode = 0,
    float AngularDiameter = Scene3DHdrpLight.DefaultAngularDiameter)
{
    public const float DefaultAngularDiameter = 0.5f;

    public int ResolveGpuLightType(LightType kind) => GpuLightType is >= 0 and <= 7
        ? GpuLightType
        : (int)kind switch
        {
            1 => 0, // Directional
            0 => SpotShape switch { 1 => 3, 2 => 4, _ => 2 }, // SpotCone / ProjectorPyramid / ProjectorBox
            2 => 1, // Point
            3 => 6, // Rectangle
            4 => 7, // Disc
            5 => 3, // Pyramid
            6 => 4, // Box
            7 => 5, // Tube
            _ => 1
        };
}

public sealed record Scene3DHdrpDecalProjectorInfo(
    string Name,
    long GameObjectPathId,
    int Layer,
    string MaterialName,
    string MaterialSourceFileName,
    string? MaterialOriginalPath,
    long MaterialPathId,
    Matrix4x4 DecalToWorldLH,
    System.Numerics.Quaternion ResolvedRotationLH,
    System.Numerics.Vector3 WorldBoundsMinLH,
    System.Numerics.Vector3 WorldBoundsMaxLH,
    System.Numerics.Vector3 BoundingCenterLH,
    float BoundingRadius,
    float DrawDistance,
    float FadeScale,
    float StartAngleFade,
    float EndAngleFade,
    System.Numerics.Vector2 UVScale,
    System.Numerics.Vector2 UVBias,
    float FadeFactor,
    uint DecalLayerMask,
    bool AffectsTransparency,
    int ScaleMode,
    System.Numerics.Vector3 Size,
    System.Numerics.Vector3 Offset,
    string SourceFileName = "");

public sealed record Scene3DHeightFogVolume(Scene3DVolumeCollider Collider, float FadeDistance,
    IReadOnlyDictionary<string, System.Numerics.Vector4> Values);

public sealed record Scene3DHeightFog(Scene3DAssetRef Owner, int RenderQueue, Matrix4x4? CameraRelativeBasis,
    Scene3DHeightFogVolume[] Volumes)
{
    public bool Owns(Scene3DRenderItem item) => item.GameObjectPathId == Owner.PathId &&
        string.Equals(item.SourceFileName, Owner.SourceFileName, StringComparison.OrdinalIgnoreCase);

    public (Scene3DHeightFogVolume? Volume, float Weight) SelectVolume(NumericsVector3 eye)
    {
        Scene3DHeightFogVolume? selected = null;
        float nearest = float.PositiveInfinity;
        foreach (var volume in Volumes)
        {
            float distance = volume.Collider.DistanceSquared(eye);
            if (distance > volume.FadeDistance * volume.FadeDistance || distance >= nearest) continue;
            selected = volume;
            nearest = distance;
        }
        return (selected, selected == null ? 0 : nearest == 0 ? 1 : 1 - MathF.Sqrt(nearest) / selected.FadeDistance);
    }
}

public sealed class Scene3DEnvironmentInfo
{
    // A URP camera with post-processing disabled has an empty stack.
    public bool UsesUniversalPipeline => CameraVolumes != null || UrpSettings.HasValue;
    public string? ActiveRenderPipeline { get; init; }
    public string DefaultRenderer { get; init; } = string.Empty;
    public Scene3DCameraInfo[] Cameras { get; init; } = [];
    public string? OriginalShaderError { get; init; }
    public Scene3DCameraVolumeStack? CameraVolumes { get; init; }
    public Scene3DUrpRendererSettings? UrpSettings { get; init; }
    public IReadOnlyList<Scene3DHdrpDecalProjectorInfo>? UrpDecalProjectors { get; init; }
    public Scene3DNearestGroupSelector[] GroupSelectors { get; init; } = [];
    public IReadOnlyDictionary<string, System.Numerics.Vector4> ShaderVectors { get; init; } = new Dictionary<string, System.Numerics.Vector4>();
    public Scene3DHdrpFrameSettings? HdrpSettings { get; init; }
    public Scene3DHdrpVolumeStack? HdrpVolumes { get; init; }
    public IReadOnlyList<Scene3DHdrpDecalProjectorInfo> HdrpDecalProjectors { get; init; } = Array.Empty<Scene3DHdrpDecalProjectorInfo>();
    public IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? HdrpCustomPasses { get; init; }
    public Scene3DHeightFog? HeightFog { get; init; }
    public RenderPipelineDescriptor? PipelineDescriptor { get; init; }
    public IReadOnlyDictionary<int, Scene3DUrpRendererSettings>? UrpRenderersByIndex { get; init; }
    public IReadOnlyDictionary<int, string>? RendererNamesByIndex { get; init; }
    public IReadOnlyList<Scene3DRendererFeatureDescriptor> RendererFeatures { get; init; } = Array.Empty<Scene3DRendererFeatureDescriptor>();
    public IReadOnlyList<Scene3DHighlightEffectInfo> HighlightEffects { get; init; } = [];
    public SettingProvenance EnvironmentProvenance { get; init; } = SettingProvenance.Default;

    public Scene3DHdrpFrameSettings? ResolveHdrpFrameSettingsForCamera(Scene3DCameraInfo? camera) =>
        camera?.Hdrp?.FrameSettingsOverride ?? HdrpSettings;

    public IReadOnlyList<Scene3DHdrpCustomPassDescriptor> GetUnavailableHdrpCustomPasses()
    {
        if (HdrpCustomPasses is not { Count: > 0 } passes)
        {
            return Array.Empty<Scene3DHdrpCustomPassDescriptor>();
        }

        var collected = new List<Scene3DHdrpCustomPassDescriptor>();
        for (int i = 0; i < passes.Count; i++)
        {
            var pass = passes[i];
            if (pass != null && pass.SupportKind == Scene3DRendererFeatureSupportKind.UnavailableCustomLogic)
            {
                collected.Add(pass);
            }
        }

        if (collected.Count > 1)
        {
            collected.Sort(static (a, b) =>
            {
                int cmp = a.InjectionPoint.CompareTo(b.InjectionPoint);
                if (cmp != 0) return cmp;
                cmp = a.OrderIndex.CompareTo(b.OrderIndex);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.Name, b.Name);
            });
        }

        return collected;
    }

    public IReadOnlyList<Scene3DRendererFeatureDescriptor> GetRendererFeaturesForCamera(Scene3DCameraInfo? camera)
    {
        if (UrpRenderersByIndex != null
            && camera != null
            && camera.RendererIndex >= 0
            && UrpRenderersByIndex.TryGetValue(camera.RendererIndex, out var cameraSettings))
        {
            return cameraSettings.RendererFeatures ?? Array.Empty<Scene3DRendererFeatureDescriptor>();
        }

        return ResolveUrpSettingsForCamera(camera)?.RendererFeatures ?? RendererFeatures;
    }

    public IReadOnlyList<Scene3DRendererFeatureDescriptor> GetUnavailableCustomFeatures()
    {
        var collected = new List<Scene3DRendererFeatureDescriptor>();
        var seen = new HashSet<(string Name, string ClassName, string AssemblyName, int RenderPassEvent, int OrderIndex)>();

        void AddFrom(IReadOnlyList<Scene3DRendererFeatureDescriptor>? list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var feature = list[i];
                if (feature == null || feature.SupportKind != Scene3DRendererFeatureSupportKind.UnavailableCustomLogic)
                {
                    continue;
                }
                if (seen.Add((feature.Name, feature.ClassName, feature.AssemblyName, feature.RenderPassEvent, feature.OrderIndex)))
                {
                    collected.Add(feature);
                }
            }
        }

        AddFrom(RendererFeatures);
        if (UrpRenderersByIndex != null)
        {
            foreach (var settings in UrpRenderersByIndex.Values)
            {
                AddFrom(settings.RendererFeatures);
            }
        }

        if (collected.Count > 1)
        {
            collected.Sort(static (a, b) =>
            {
                int cmp = a.RenderPassEvent.CompareTo(b.RenderPassEvent);
                if (cmp != 0) return cmp;
                cmp = a.OrderIndex.CompareTo(b.OrderIndex);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.Name, b.Name);
            });
        }

        return collected;
    }

    public Scene3DUrpRendererSettings? ResolveUrpSettingsForCamera(Scene3DCameraInfo? camera)
    {
        if (UrpRenderersByIndex != null)
        {
            if (camera != null && camera.RendererIndex >= 0
                && UrpRenderersByIndex.TryGetValue(camera.RendererIndex, out var cameraSettings))
            {
                return cameraSettings;
            }

            if (PipelineDescriptor != null
                && UrpRenderersByIndex.TryGetValue(PipelineDescriptor.DefaultRendererIndex, out var defaultSettings))
            {
                return defaultSettings;
            }
        }

        return UrpSettings;
    }

    public string ResolveRendererNameForCamera(Scene3DCameraInfo? camera)
    {
        if (camera != null)
        {
            if (!string.IsNullOrWhiteSpace(camera.Renderer))
            {
                return camera.Renderer;
            }

            if (camera.RendererIndex >= 0)
            {
                if (RendererNamesByIndex != null
                    && RendererNamesByIndex.TryGetValue(camera.RendererIndex, out var indexedName)
                    && !string.IsNullOrWhiteSpace(indexedName))
                {
                    return indexedName;
                }

                if (PipelineDescriptor != null)
                {
                    var match = FindRendererDescriptor(PipelineDescriptor.Renderers, camera.RendererIndex);
                    if (match != null && !string.IsNullOrWhiteSpace(match.Name))
                    {
                        return match.Name;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(DefaultRenderer))
        {
            return DefaultRenderer;
        }

        if (PipelineDescriptor != null)
        {
            var defaultMatch = FindRendererDescriptor(PipelineDescriptor.Renderers, PipelineDescriptor.DefaultRendererIndex);
            if (defaultMatch != null && !string.IsNullOrWhiteSpace(defaultMatch.Name))
            {
                return defaultMatch.Name;
            }
        }

        return string.Empty;
    }

    public RenderPathKind ResolveRenderingPathForCamera(Scene3DCameraInfo? camera)
    {
        if (camera != null && camera.RenderingPath != RenderPathKind.Unknown)
        {
            return camera.RenderingPath;
        }

        if (PipelineDescriptor is { } descriptor)
        {
            if (descriptor.Family is RenderPipelineFamily.Urp or RenderPipelineFamily.Lwrp)
            {
                if (camera != null && camera.RendererIndex >= 0)
                {
                    var match = FindRendererDescriptor(descriptor.Renderers, camera.RendererIndex);
                    if (match != null && match.RenderingPath != RenderPathKind.Unknown)
                    {
                        return match.RenderingPath;
                    }

                    if (UrpRenderersByIndex != null
                        && UrpRenderersByIndex.TryGetValue(camera.RendererIndex, out var cameraUrp))
                    {
                        return cameraUrp.ResolvedRenderPath;
                    }
                }

                if (descriptor.RenderingPath != RenderPathKind.Unknown)
                {
                    return descriptor.RenderingPath;
                }
            }
            else if (descriptor.Family == RenderPipelineFamily.Hdrp)
            {
                int assetMode = HdrpSettings?.SupportedLitShaderMode ?? camera?.Hdrp?.SupportedLitShaderMode ?? 2;
                int cameraMode = camera?.Hdrp?.CameraLitShaderMode ?? -1;
                var hdrpPath = RenderPathKindMapping.ResolveHdrpCameraPath(cameraMode, assetMode);
                if (hdrpPath != RenderPathKind.Unknown)
                {
                    return hdrpPath;
                }
            }
            else if (descriptor.Family == RenderPipelineFamily.BuiltIn)
            {
                var builtInPath = camera != null
                    ? RenderPathKindMapping.FromBuiltInCameraRenderingPath(camera.RawUnityRenderingPath)
                    : RenderPathKind.Unknown;
                if (builtInPath != RenderPathKind.Unknown)
                {
                    return builtInPath;
                }

                if (descriptor.RenderingPath != RenderPathKind.Unknown)
                {
                    return descriptor.RenderingPath;
                }
            }

            if (descriptor.RenderingPath != RenderPathKind.Unknown)
            {
                return descriptor.RenderingPath;
            }
        }

        if (camera != null)
        {
            var builtInCameraPath = RenderPathKindMapping.FromBuiltInCameraRenderingPath(camera.RawUnityRenderingPath);
            if (builtInCameraPath != RenderPathKind.Unknown)
            {
                return builtInCameraPath;
            }

            if (camera.Hdrp is { } hdrpCamera)
            {
                return RenderPathKindMapping.ResolveHdrpCameraPath(
                    hdrpCamera.CameraLitShaderMode,
                    HdrpSettings?.SupportedLitShaderMode ?? hdrpCamera.SupportedLitShaderMode);
            }
        }

        if (ResolveUrpSettingsForCamera(camera) is { } urpSettings)
        {
            return urpSettings.ResolvedRenderPath;
        }

        if (HdrpSettings is { } hdrpSettings)
        {
            return RenderPathKindMapping.FromHdrpSupportedLitShaderMode(hdrpSettings.SupportedLitShaderMode);
        }

        return RenderPathKind.Unknown;
    }

    public string ComputeEffectivePipelineSignature(Scene3DCameraInfo? camera, int? qualityLevelOverride = null)
    {
        var sb = new System.Text.StringBuilder(256);
        RenderPipelineSignature.AppendString(sb, PipelineDescriptor?.ComputeResolutionSignature());
        RenderPipelineSignature.AppendString(sb, ActiveRenderPipeline);
        RenderPipelineSignature.AppendString(sb, DefaultRenderer);
        RenderPipelineSignature.AppendByte(sb, (byte)EnvironmentProvenance);
        RenderPipelineSignature.AppendBool(sb, qualityLevelOverride.HasValue);
        RenderPipelineSignature.AppendInt(sb, qualityLevelOverride ?? -1);

        var resolvedRendererName = ResolveRendererNameForCamera(camera);
        var resolvedPath = ResolveRenderingPathForCamera(camera);
        RenderPipelineSignature.AppendString(sb, resolvedRendererName);
        RenderPipelineSignature.AppendByte(sb, (byte)resolvedPath);

        RenderPipelineSignature.AppendBool(sb, camera != null);
        if (camera != null)
        {
            RenderPipelineSignature.AppendInt(sb, camera.RendererIndex);
            RenderPipelineSignature.AppendInt(sb, camera.RawUnityRenderingPath);
            RenderPipelineSignature.AppendBool(sb, camera.RenderPostProcessing);
            RenderPipelineSignature.AppendBool(sb, camera.RenderShadows);
            RenderPipelineSignature.AppendNullableBool(sb, camera.AllowHdr);
            RenderPipelineSignature.AppendNullableBool(sb, camera.AllowMsaa);
            RenderPipelineSignature.AppendBool(sb, camera.IsOverlay);
            RenderPipelineSignature.AppendByte(sb, (byte)camera.SettingsProvenance);
            RenderPipelineSignature.AppendBool(sb, camera.Lens != null);
            if (camera.Lens is { } lens)
            {
                RenderPipelineSignature.AppendInt(sb, lens.Iso);
                RenderPipelineSignature.AppendSingle(sb, lens.ShutterSpeed);
                RenderPipelineSignature.AppendSingle(sb, lens.Aperture);
                RenderPipelineSignature.AppendBool(sb, lens.HasPhysicalExposure);
            }
            RenderPipelineSignature.AppendBool(sb, camera.Hdrp.HasValue);
            if (camera.Hdrp is { } hdrpCam)
            {
                RenderPipelineSignature.AppendInt(sb, (int)hdrpCam.ClearColorMode);
                RenderPipelineSignature.AppendSingle(sb, hdrpCam.BackgroundColorHdr.X);
                RenderPipelineSignature.AppendSingle(sb, hdrpCam.BackgroundColorHdr.Y);
                RenderPipelineSignature.AppendSingle(sb, hdrpCam.BackgroundColorHdr.Z);
                RenderPipelineSignature.AppendSingle(sb, hdrpCam.BackgroundColorHdr.W);
                RenderPipelineSignature.AppendInt(sb, unchecked((int)hdrpCam.VolumeLayerMask));
                RenderPipelineSignature.AppendBool(sb, hdrpCam.VolumeAnchorOverrideUnity.HasValue);
                if (hdrpCam.VolumeAnchorOverrideUnity is { } anchor)
                {
                    RenderPipelineSignature.AppendSingle(sb, anchor.X);
                    RenderPipelineSignature.AppendSingle(sb, anchor.Y);
                    RenderPipelineSignature.AppendSingle(sb, anchor.Z);
                }
                RenderPipelineSignature.AppendInt(sb, unchecked((int)hdrpCam.ProbeLayerMask));
                RenderPipelineSignature.AppendInt(sb, hdrpCam.SupportedLitShaderMode);
                RenderPipelineSignature.AppendInt(sb, hdrpCam.CameraLitShaderMode);
                RenderPipelineSignature.AppendBool(sb, hdrpCam.CustomRenderingSettings);
                RenderPipelineSignature.AppendInt(sb, hdrpCam.SubsurfaceSampleBudget);
                RenderPipelineSignature.AppendBool(sb, hdrpCam.StopNaNs);
                RenderPipelineSignature.AppendInt(sb, hdrpCam.AntialiasingMode);
                RenderPipelineSignature.AppendBool(sb, hdrpCam.Dithering);
                RenderPipelineSignature.AppendBool(sb, hdrpCam.ClearDepth);
                RenderPipelineSignature.AppendByte(sb, (byte)hdrpCam.Provenance);
            }
        }

        var urp = ResolveUrpSettingsForCamera(camera);
        RenderPipelineSignature.AppendBool(sb, urp.HasValue);
        if (urp is { } u)
        {
            RenderPipelineSignature.AppendInt(sb, u.RenderingMode);
            RenderPipelineSignature.AppendInt(sb, u.DecalTechnique);
            RenderPipelineSignature.AppendInt(sb, u.DBufferSurfaceData);
            RenderPipelineSignature.AppendBool(sb, u.DecalLayers);
            RenderPipelineSignature.AppendInt(sb, u.DecalNormalBlend);
            RenderPipelineSignature.AppendSingle(sb, u.DecalMaxDrawDistance);
            RenderPipelineSignature.AppendBool(sb, u.SsaoEnabled);
            RenderPipelineSignature.AppendSingle(sb, u.SsaoIntensity);
            RenderPipelineSignature.AppendSingle(sb, u.SsaoRadius);
            RenderPipelineSignature.AppendSingle(sb, u.SsaoDirectLightingStrength);
            RenderPipelineSignature.AppendBool(sb, u.ReflectionProbeBlending);
            RenderPipelineSignature.AppendBool(sb, u.ReflectionProbeBoxProjection);
            RenderPipelineSignature.AppendBool(sb, u.ReflectionProbeAtlas);
            RenderPipelineSignature.AppendByte(sb, (byte)u.Provenance);
            RenderPipelineSignature.AppendBool(sb, u.AccurateGbufferNormals);
            RenderPipelineSignature.AppendInt(sb, u.AdditionalLightsRenderingMode);
            RenderPipelineSignature.AppendBool(sb, u.LightLayers);
            RenderPipelineSignature.AppendBool(sb, u.RequireDepthTexture);
            RenderPipelineSignature.AppendBool(sb, u.RequireOpaqueTexture);
            RenderPipelineSignature.AppendBool(sb, u.ScreenSpaceShadowsEnabled);
            RenderPipelineSignature.AppendBool(sb, u.SsaoAfterOpaque);
            RenderPipelineSignature.AppendInt(sb, u.SsaoSource);
            RenderPipelineSignature.AppendBool(sb, u.SsaoDownsample);
            RenderPipelineSignature.AppendInt(sb, u.SsaoSampleCount);
            RenderPipelineSignature.AppendInt(sb, u.UrpGeneration);
            if (u.RendererFeatures is { Count: > 0 } features)
            {
                RenderPipelineSignature.AppendInt(sb, features.Count);
                for (int i = 0; i < features.Count; i++)
                {
                    var f = features[i];
                    RenderPipelineSignature.AppendString(sb, f.Name);
                    RenderPipelineSignature.AppendString(sb, f.ClassName);
                    RenderPipelineSignature.AppendString(sb, f.AssemblyName);
                    RenderPipelineSignature.AppendInt(sb, (int)f.Kind);
                    RenderPipelineSignature.AppendBool(sb, f.IsActive);
                    RenderPipelineSignature.AppendInt(sb, f.RenderPassEvent);
                    RenderPipelineSignature.AppendInt(sb, f.OrderIndex);
                    RenderPipelineSignature.AppendInt(sb, (int)f.SupportKind);
                    RenderPipelineSignature.AppendInt(sb, unchecked((int)f.LayerMask));
                    RenderPipelineSignature.AppendInt(sb, f.RenderQueueType);
                    RenderPipelineSignature.AppendBool(sb, f.OverrideDepthState);
                    RenderPipelineSignature.AppendBool(sb, f.WriteDepth);
                    RenderPipelineSignature.AppendInt(sb, f.DepthCompareFunction);
                    RenderPipelineSignature.AppendBool(sb, f.OverrideStencil);
                    RenderPipelineSignature.AppendInt(sb, f.StencilRef);
                    RenderPipelineSignature.AppendInt(sb, f.FullScreenRequirements);
                    RenderPipelineSignature.AppendString(sb, f.OverrideMaterial.EffectiveUniqueId);
                    RenderPipelineSignature.AppendInt(sb, f.FullScreenPassIndex);
                }
            }
            else
            {
                RenderPipelineSignature.AppendInt(sb, 0);
            }
        }

        var effectiveHdrp = ResolveHdrpFrameSettingsForCamera(camera);
        RenderPipelineSignature.AppendBool(sb, effectiveHdrp.HasValue);
        if (effectiveHdrp is { } h)
        {
            RenderPipelineSignature.AppendInt(sb, h.HdrpGeneration);
            RenderPipelineSignature.AppendInt(sb, h.SupportedLitShaderMode);
            RenderPipelineSignature.AppendBool(sb, h.LightLayers);
            RenderPipelineSignature.AppendBool(sb, h.Decals);
            RenderPipelineSignature.AppendInt(sb, h.DecalBufferCount);
            RenderPipelineSignature.AppendBool(sb, h.DecalSurfaceGradient);
            RenderPipelineSignature.AppendBool(sb, h.HighPrecisionDecalNormal);
            RenderPipelineSignature.AppendBool(sb, h.DecalLayers);
            RenderPipelineSignature.AppendSingle(sb, h.DecalDrawDistance);
            RenderPipelineSignature.AppendInt(sb, h.SubsurfaceSampleBudget);
            RenderPipelineSignature.AppendByte(sb, (byte)h.Provenance);
        }

        if (HdrpCustomPasses is { Count: > 0 } customPasses)
        {
            RenderPipelineSignature.AppendInt(sb, customPasses.Count);
            for (int i = 0; i < customPasses.Count; i++)
            {
                var cp = customPasses[i];
                RenderPipelineSignature.AppendString(sb, cp.Name);
                RenderPipelineSignature.AppendString(sb, cp.ClassName);
                RenderPipelineSignature.AppendString(sb, cp.AssemblyName);
                RenderPipelineSignature.AppendInt(sb, cp.InjectionPoint);
                RenderPipelineSignature.AppendInt(sb, cp.OrderIndex);
                RenderPipelineSignature.AppendBool(sb, cp.IsActive);
                RenderPipelineSignature.AppendInt(sb, (int)cp.SupportKind);
                RenderPipelineSignature.AppendString(sb, cp.FullScreenMaterial.EffectiveUniqueId);
                RenderPipelineSignature.AppendInt(sb, cp.FullScreenPassIndex);
                RenderPipelineSignature.AppendInt(sb, unchecked((int)cp.LayerMask));
                RenderPipelineSignature.AppendInt(sb, cp.ClearFlags);
                RenderPipelineSignature.AppendSingle(sb, cp.FadeRadius);
            }
        }
        else
        {
            RenderPipelineSignature.AppendInt(sb, 0);
        }

        return RenderPipelineSignature.ComputeSha256Hex(sb);
    }

    private static ResolvedRendererDescriptor? FindRendererDescriptor(
        IReadOnlyList<ResolvedRendererDescriptor> renderers,
        int index)
    {
        for (int i = 0; i < renderers.Count; i++)
        {
            if (renderers[i].Index == index)
            {
                return renderers[i];
            }
        }

        return null;
    }

    public int[] SelectGroups(NumericsVector3? cameraPositionUnity) =>
        GroupSelectors.Length == 0
            ? Array.Empty<int>()
            : Array.ConvertAll(GroupSelectors, selector => selector.Select(cameraPositionUnity));

    internal void SelectGroups(NumericsVector3? cameraPositionUnity, Span<int> destination)
    {
        var selectors = GroupSelectors;
        for (int i = 0; i < selectors.Length; i++)
        {
            destination[i] = selectors[i].Select(cameraPositionUnity);
        }
    }

    public Scene3DCameraColor? EvaluateCameraColor(NumericsVector3 cameraPositionUnity, Scene3DCameraInfo? camera = null) =>
        CameraVolumes?.Evaluate(cameraPositionUnity, SelectGroups(cameraPositionUnity), camera);
    public bool HasRenderSettings { get; init; }
    public Scene3DAssetRef SkyboxMaterial { get; init; }
    public Scene3DAssetRef SunLight { get; init; }

    public int AmbientMode { get; init; } // 0=Skybox, 1=Trilight, 3=Flat, 4=Custom
    public System.Numerics.Vector3 AmbientSkyColor { get; init; } = new(0.212f, 0.227f, 0.259f);
    public System.Numerics.Vector3 AmbientEquatorColor { get; init; } = new(0.114f, 0.125f, 0.133f);
    public System.Numerics.Vector3 AmbientGroundColor { get; init; } = new(0.047f, 0.043f, 0.035f);
    public float AmbientIntensity { get; init; } = 1f;
    public System.Numerics.Vector3 SubtractiveShadowColor { get; init; } = new(0.42f, 0.478f, 0.627f);
    /// <summary>
    /// Optional 27-float L2 Spherical Harmonics probe in native Unity LH SH basis
    /// (<c>sh[0..8]</c> R, <c>sh[9..17]</c> G, <c>sh[18..26]</c> B).
    /// </summary>
    public float[]? AmbientProbeSh { get; init; }

    public int DefaultReflectionMode { get; init; } // 0=Skybox, 1=Custom
    public int DefaultReflectionResolution { get; init; } = 128;
    public float ReflectionIntensity { get; init; } = 1f;
    public int ReflectionBounces { get; init; } = 1;
    public Scene3DAssetRef CustomReflectionTexture { get; init; }
    public Scene3DAssetRef GeneratedSkyboxReflectionTexture { get; init; }

    public bool FogEnabled { get; init; }
    public int FogMode { get; init; } = 3; // 1=Linear, 2=Exp, 3=Exp2
    public System.Numerics.Vector3 FogColor { get; init; } = new(0.5f, 0.5f, 0.5f);
    public float FogDensity { get; init; } = 0.01f;
    public float LinearFogStart { get; init; }
    public float LinearFogEnd { get; init; } = 300f;

    public int LightmapsMode { get; init; }
    public bool UseShadowmask { get; init; }
    public Scene3DAssetRef LightProbesAsset { get; init; }
    public IReadOnlyList<Scene3DLightProbeProxyVolumeInfo> LightProbeProxyVolumes { get; init; } = Array.Empty<Scene3DLightProbeProxyVolumeInfo>();
    public Scene3DShadowSettingsInfo? ShadowSettings { get; init; }
    public Scene3DAssetRef AdaptiveProbeVolumeAsset { get; init; } = Scene3DAssetRef.Empty;
    public Scene3DLightingProvenance? LightingProvenance { get; init; }
}

public enum Scene3DLightingDataSource : byte
{
    Absent = 0,
    Original = 1,
    Approximated = 2,
    SynthesizedFallback = 3
}

public sealed record Scene3DLightProbeProxyVolumeInfo(
    long GameObjectPathId,
    string SourceFileName,
    int BoundingBoxMode,
    NumericsVector3 Origin,
    NumericsVector3 Size,
    Matrix4x4 WorldToLocal,
    int ProbePositionMode,
    int ResolutionX,
    int ResolutionY,
    int ResolutionZ,
    int RefreshMode,
    int DataFormat);

public sealed record Scene3DShadowSettingsInfo(
    float ShadowDistance,
    int CascadeCount,
    float Cascade2Split,
    NumericsVector3 Cascade4Split,
    float CascadeBorder,
    int MainLightShadowResolution,
    int AdditionalLightShadowResolution,
    bool SoftShadows,
    int SoftShadowQuality,
    int ShadowmaskMode,
    bool IsOriginalData)
{
    public bool ShadowsEnabled { get; init; } = true;
}

public sealed record Scene3DLightingProvenance(
    Scene3DLightingDataSource DirectLights = Scene3DLightingDataSource.Absent,
    bool StudioSunSubstituted = false,
    bool HasApproximatedNonPunctualLights = false,
    Scene3DLightingDataSource Cookies = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource BakedMixedDedup = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource AmbientSh = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource LightProbes = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource LightProbeProxyVolumes = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource AdaptiveProbeVolumes = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource Lightmaps = Scene3DLightingDataSource.Absent,
    bool LightmapsDirectional = false,
    Scene3DLightingDataSource Shadowmask = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource ShadowSettings = Scene3DLightingDataSource.Absent,
    Scene3DLightingDataSource CutoutShadowMaps = Scene3DLightingDataSource.Absent,
    string Summary = "");

public sealed record Scene3DLightmapEntry(
    int Index,
    Scene3DAssetRef ColorLightmap,
    Scene3DAssetRef DirLightmap,
    Scene3DAssetRef ShadowMask);

public sealed record Scene3DReflectionProbeInfo(
    string Name,
    System.Numerics.Vector3 WorldPositionRH,
    System.Numerics.Vector3 BoxSize,
    System.Numerics.Vector3 BoxOffsetRH,
    float Intensity,
    float BlendDistance,
    bool BoxProjection,
    int Importance,
    bool IsHdr,
    int Mode,
    bool IsEnabled,
    Scene3DAssetRef BakedTexture,
    Scene3DAssetRef CustomBakedTexture)
{
    public System.Numerics.Quaternion WorldToProbeRotationUnity { get; init; } = System.Numerics.Quaternion.Identity;
    public uint LightLayerMask { get; init; } = uint.MaxValue;
    public float ProbeWeight { get; init; } = 1f;
    public bool IsSphereInfluence { get; init; }
    public float SphereRadius { get; init; }
    public bool IsHdrpProbe { get; init; }
    public string SourceFileName { get; init; } = string.Empty;
    public long GameObjectPathId { get; init; }
    public int ProbeType { get; init; }
    public System.Numerics.Vector3 BlendDistancePositive { get; init; }
    public System.Numerics.Vector3 BlendDistanceNegative { get; init; }
    public float SphereBlendDistance { get; init; }
    public bool UseInfluenceVolumeAsProxyVolume { get; init; } = true;
    public int ProxyShape { get; init; }
    public System.Numerics.Vector3 ProxyBoxSize { get; init; }
    public float ProxySphereRadius { get; init; }
    public System.Numerics.Vector3 CapturePositionProxySpace { get; init; }
    public float MinProjectionDistance { get; init; }

    public Scene3DAssetRef EffectiveTexture =>
        Mode == 2 && CustomBakedTexture.IsValid
            ? CustomBakedTexture
            : (BakedTexture.IsValid ? BakedTexture : CustomBakedTexture);
}

public sealed record Scene3DLightInfo(
    string Name,
    LightType Kind,
    System.Numerics.Vector3 DirectionOrPositionRH,
    System.Numerics.Vector3 ColorRgb,
    float Intensity,
    float Range,
    bool IsEnabled,
    System.Numerics.Vector3 DirectionRH = default,
    float SpotAngle = 30f,
    float InnerSpotAngle = 0f,
    int ShadowType = 0,
    float ShadowStrength = 1f,
    float ShadowBias = 0.05f,
    float ShadowNormalBias = 0.4f,
    float ShadowNearPlane = 0.2f,
    int ShadowResolution = -1,
    bool UseColorTemperature = false,
    float ColorTemperature = 6570f,
    int Lightmapping = LightBakingOutput.Realtime,
    float BounceIntensity = 1f,
    uint RenderingLayerMask = uint.MaxValue,
    string SourceFileName = "",
    long LightPathId = 0,
    bool IsSun = false,
    int BakingOutputLightmapType = LightBakingOutput.Realtime,
    int MixedLightingMode = 2,
    int OcclusionMaskChannel = -1,
    bool IsBaked = false)
{
    public int LightUnit { get; init; } = -1;
    public float LuxAtDistance { get; init; } = 1f;
    public bool EnableSpotReflector { get; init; }
    public bool InteractsWithSky { get; init; } = true;
    public uint CullingMask { get; init; } = uint.MaxValue;
    public int ProbeOcclusionLightIndex { get; init; } = -1;
    public Scene3DAssetRef CookieRef { get; init; } = Scene3DAssetRef.Empty;
    public System.Numerics.Vector2 CookieSize2D { get; init; }
    public System.Numerics.Vector2 AreaSize { get; init; }
    public int Shape { get; init; }
    public float ShapeRadius { get; init; }
    public int ShadowCustomResolution { get; init; } = -1;
    public Scene3DGroupMembership[] Groups { get; init; } = [];
    public bool IsRealtimeContributor => IsEnabled && float.IsFinite(Intensity) && Intensity > 0f
        && (Kind is LightType.Directional or LightType.Spot or LightType.Point
            || ((int)Kind is >= 5 and <= 7)
            || ((int)Kind is 3 or 4 && Hdrp.HasValue))
        && !(IsBaked && BakingOutputLightmapType == LightBakingOutput.Baked);
    public Scene3DHdrpLight? Hdrp { get; init; }

    public bool IsSubtractive => IsBaked && BakingOutputLightmapType == LightBakingOutput.Mixed
        && MixedLightingMode == LightBakingOutput.Subtractive;

    public System.Numerics.Vector4 OcclusionProbeChannels => BakingOutputLightmapType == LightBakingOutput.Mixed
        ? OcclusionMaskChannel switch
        {
            0 => System.Numerics.Vector4.UnitX,
            1 => System.Numerics.Vector4.UnitY,
            2 => System.Numerics.Vector4.UnitZ,
            3 => System.Numerics.Vector4.UnitW,
            _ => System.Numerics.Vector4.Zero
        }
        : System.Numerics.Vector4.Zero;
    public System.Numerics.Vector3 EffectiveDirectionRH
    {
        get
        {
            if (DirectionRH.LengthSquared() > 1e-8f)
            {
                return System.Numerics.Vector3.Normalize(DirectionRH);
            }
            if (Kind == LightType.Directional && DirectionOrPositionRH.LengthSquared() > 1e-8f)
            {
                return System.Numerics.Vector3.Normalize(DirectionOrPositionRH);
            }
            return System.Numerics.Vector3.UnitZ;
        }
    }

    public System.Numerics.Vector3 EffectiveColorRgb
    {
        get
        {
            var baseColor = new System.Numerics.Vector3(
                float.IsFinite(ColorRgb.X) ? MathF.Max(0f, ColorRgb.X) : 1f,
                float.IsFinite(ColorRgb.Y) ? MathF.Max(0f, ColorRgb.Y) : 1f,
                float.IsFinite(ColorRgb.Z) ? MathF.Max(0f, ColorRgb.Z) : 1f);
            if (!UseColorTemperature)
            {
                return baseColor;
            }

            var linear = new System.Numerics.Vector3(
                SrgbToLinearChannel(baseColor.X),
                SrgbToLinearChannel(baseColor.Y),
                SrgbToLinearChannel(baseColor.Z)) * CorrelatedColorTemperatureToLinearRgb(ColorTemperature);
            return new System.Numerics.Vector3(
                LinearToSrgbChannel(linear.X),
                LinearToSrgbChannel(linear.Y),
                LinearToSrgbChannel(linear.Z));
        }
    }

    public System.Numerics.Vector3 EffectiveColorLinear
    {
        get
        {
            var baseLinear = new System.Numerics.Vector3(
                SrgbToLinearChannel(float.IsFinite(ColorRgb.X) ? MathF.Max(0f, ColorRgb.X) : 1f),
                SrgbToLinearChannel(float.IsFinite(ColorRgb.Y) ? MathF.Max(0f, ColorRgb.Y) : 1f),
                SrgbToLinearChannel(float.IsFinite(ColorRgb.Z) ? MathF.Max(0f, ColorRgb.Z) : 1f));
            return UseColorTemperature
                ? baseLinear * CorrelatedColorTemperatureToLinearRgb(ColorTemperature)
                : baseLinear;
        }
    }

    public static float ConvertHdrpIntensityToPhysical(
        LightType kind,
        float intensity,
        int lightUnit,
        float luxAtDistance = 1f,
        float outerSpotAngleDeg = 30f,
        bool enableSpotReflector = false,
        float shapeWidth = 1f,
        float shapeHeight = 1f,
        float shapeRadius = 0.5f,
        int areaLightShape = 0,
        float lensAttenuation = 1.2f)
    {
        // EV100 is logarithmic. Zero and negative exposures still emit light.
        if (!float.IsFinite(intensity) || (lightUnit != 4 && intensity <= 0f))
        {
            return 0f;
        }

        if (kind == LightType.Directional)
        {
            return lightUnit switch
            {
                2 => intensity,
                4 => MathF.Pow(2f, intensity) * 2.5f,
                _ => intensity
            };
        }

        if (kind is LightType.Area or LightType.Disc || (int)kind == 7)
        {
            float area = ResolveAreaLightSurfaceArea(kind, areaLightShape, shapeWidth, shapeHeight, shapeRadius);
            return lightUnit switch
            {
                3 => intensity,
                0 => area > 1e-6f ? intensity / (MathF.PI * area) : 0f,
                1 => area > 1e-6f ? intensity / area : 0f,
                4 => MathF.Pow(2f, intensity - 3f),
                _ => intensity
            };
        }

        if (kind is LightType.Point or LightType.Spot || (int)kind is 5 or 6)
        {
            switch (lightUnit)
            {
                case 1:
                    return intensity;
                case 0:
                    if (kind == LightType.Spot && enableSpotReflector)
                    {
                        float halfAngleRad = Math.Clamp(float.IsFinite(outerSpotAngleDeg) ? outerSpotAngleDeg : 30f, 0.01f, 179.9f) * (MathF.PI / 360f);
                        float solidAngle = 2f * MathF.PI * (1f - MathF.Cos(halfAngleRad));
                        return intensity / MathF.Max(solidAngle, 1e-6f);
                    }
                    return intensity / (4f * MathF.PI);
                case 2:
                    float dist = float.IsFinite(luxAtDistance) && luxAtDistance > 0f ? luxAtDistance : 1f;
                    return intensity * dist * dist;
                case 4:
                    return MathF.Pow(2f, intensity - 3f);
                default:
                    return intensity;
            }
        }

        return intensity;

        static float ResolveAreaLightSurfaceArea(LightType lightKind, int shape, float width, float height, float radius)
        {
            float w = float.IsFinite(width) ? MathF.Max(width, 0f) : 0f;
            float h = float.IsFinite(height) ? MathF.Max(height, 0f) : 0f;
            float r = float.IsFinite(radius) ? MathF.Max(radius, 0f) : 0f;
            if (lightKind == LightType.Disc || shape == 2)
            {
                return MathF.PI * r * r;
            }
            if ((int)lightKind == 7 || shape == 1)
            {
                return 2f * MathF.PI * r * w;
            }
            return w * h;
        }
    }

    public static System.Numerics.Vector3 CorrelatedColorTemperatureToLinearRgb(float kelvin)
    {
        float t = float.IsFinite(kelvin) ? Math.Clamp(kelvin, 1667f, 25000f) : 6570f;
        float invT = 1f / t;
        float invT2 = invT * invT;
        float invT3 = invT2 * invT;

        float x = t <= 4000f
            ? -0.2661239e9f * invT3 - 0.2343589e6f * invT2 + 0.8776956e3f * invT + 0.179910f
            : -3.0258469e9f * invT3 + 2.1070379e6f * invT2 + 0.2226347e3f * invT + 0.240390f;

        float x2 = x * x;
        float x3 = x2 * x;
        float y = t <= 2222f
            ? -1.1063814f * x3 - 1.34811020f * x2 + 2.18555832f * x - 0.20219683f
            : t <= 4000f
                ? -0.9549476f * x3 - 1.37418593f * x2 + 2.09137015f * x - 0.16748867f
                : 3.0817580f * x3 - 5.87338670f * x2 + 3.75112997f * x - 0.37001483f;

        if (!float.IsFinite(y) || y <= 1e-6f)
        {
            return System.Numerics.Vector3.One;
        }

        float xyzX = x / y;
        float xyzZ = (1f - x - y) / y;

        float r = MathF.Max(0f, 3.2404542f * xyzX - 1.5371385f - 0.4985314f * xyzZ);
        float g = MathF.Max(0f, -0.9692660f * xyzX + 1.8760108f + 0.0415560f * xyzZ);
        float b = MathF.Max(0f, 0.0556434f * xyzX - 0.2040259f + 1.0572252f * xyzZ);

        float maxChannel = MathF.Max(r, MathF.Max(g, b));
        if (maxChannel <= 1e-6f)
        {
            return System.Numerics.Vector3.One;
        }

        return new System.Numerics.Vector3(r / maxChannel, g / maxChannel, b / maxChannel);
    }

    private static float SrgbToLinearChannel(float c)
    {
        if (c <= 0f) return 0f;
        if (c <= 0.04045f) return c / 12.92f;
        return MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    private static float LinearToSrgbChannel(float c)
    {
        if (c <= 0f) return 0f;
        if (c <= 0.0031308f) return c * 12.92f;
        return 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    public static System.Numerics.Vector3 CorrelatedColorTemperatureToRgb(float kelvin)
    {
        var linear = CorrelatedColorTemperatureToLinearRgb(kelvin);
        return new System.Numerics.Vector3(
            LinearToSrgbChannel(linear.X),
            LinearToSrgbChannel(linear.Y),
            LinearToSrgbChannel(linear.Z));
    }
}

public sealed record Scene3DEffectiveLighting(
    System.Numerics.Vector3 KeyLightDirection,
    System.Numerics.Vector3 KeyLightColor,
    System.Numerics.Vector3 FillLightDirection,
    System.Numerics.Vector3 FillLightColor,
    System.Numerics.Vector3 AmbientColor,
    bool UsingSceneLights,
    string SummaryText)
{
    public IReadOnlyList<Scene3DLightInfo> AdditionalLights { get; init; } = Array.Empty<Scene3DLightInfo>();
    public Scene3DLightInfo? MainLightInfo { get; init; }
    public Scene3DCameraInfo? Camera { get; init; }
    public Scene3DEnvironmentInfo? Environment { get; init; }
    public bool UseSceneLights { get; init; }
    public Scene3DLightingProvenance? Provenance { get; init; }
}

public sealed record Scene3DTextureRef(
    int TextureIndex,
    string AssetUniqueId,
    bool PreserveAlpha,
    bool IsNormalMap = false,
    int TerrainMeshIndex = -1,
    Scene3DRepresentationKind RepresentationKind = Scene3DRepresentationKind.FullQuality)
{
    public bool IsTemporaryRepresentation => Scene3DRepresentationGuard.IsTemporary(RepresentationKind);
    public MaterialSamplerSettings? Sampler { get; init; }
    public NormalMapDescriptor? NormalDescriptor { get; init; }
}

public sealed record Scene3DResolvedSurface(
    System.Numerics.Vector4 BaseColor,
    string TextureAssetId,
    System.Numerics.Vector4 UvScaleOffset,
    bool PreserveAlpha,
    string MaterialName,
    Texture2D? DirectTexture = null,
    float Metallic = 0f,
    float Roughness = 0.65f,
    float AlphaCutoff = 0.5f,
    int AlphaMode = 0, // 0=Opaque, 1=Mask/Cutout, 2=Blend
    bool IsUnlit = false,
    System.Numerics.Vector3 EmissionColor = default,
    string NormalTextureAssetId = "",
    float NormalScale = 1f,
    string MaskTextureAssetId = "",
    int MaskPackingKind = 0, // 0=None, 1=UnityMetallicGlossMap(R=Metal,A=Smooth), 2=HdrpMaskMap(R=Metal,G=AO,A=Smooth), 3=GltfMetallicRoughness(G=Rough,B=Metal), 4=OcclusionOnly(G=AO), 5=OrmRoughnessMetallic, 6=UnitySpecGloss, 7=RmaRoughnessMetallicAo, 8=MraoMetallicRoughnessAo, 9=AlbedoAlphaSmoothness
    string EmissionTextureAssetId = "",
    bool IsDoubleSided = false,
    bool IsToon = false,
    Scene3DShadingMode ShadingMode = Scene3DShadingMode.PbrApproximation,
    string ShaderName = "",
    string MaterialAssetId = "",
    string MaterialSourceFileName = "",
    long MaterialPathId = 0,
    Texture2D? DirectNormalTexture = null,
    Texture2D? DirectMaskTexture = null,
    Texture2D? DirectEmissionTexture = null,
    bool IsVertexColorMaterial = false,
    HdrpLitMaterial? HdrpLit = null)
{
    public ReconstructedMaterial? ReconstructedMaterial { get; init; }
    public float OcclusionStrength { get; init; } = 1f;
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
    public System.Numerics.Vector4 NormalUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 MaskUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 EmissionUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 DetailUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 HeightUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public int BaseUvChannel { get; init; }
    public int DetailUvChannel { get; init; }
    public bool SmoothnessFromAlbedoAlpha { get; init; }
    public System.Numerics.Vector2 MetallicRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 AoRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 SmoothnessRemap { get; init; } = new(0f, 1f);
    public bool IsSpecularWorkflow { get; init; }
    public System.Numerics.Vector3 SpecularColor { get; init; } = new(0.2f, 0.2f, 0.2f);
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
    public System.Numerics.Vector3 SubsurfaceColor { get; init; } = System.Numerics.Vector3.One;
    public float EmissiveExposureWeight { get; init; } = 1f;
    public MaterialInstanceOverrides? InstanceOverrides { get; init; }
    public string DetailAlbedoTextureAssetId { get; init; } = string.Empty;
    public Texture2D? DirectDetailAlbedoTexture { get; init; }
    public string DetailNormalTextureAssetId { get; init; } = string.Empty;
    public Texture2D? DirectDetailNormalTexture { get; init; }
    public string HeightTextureAssetId { get; init; } = string.Empty;
    public Texture2D? DirectHeightTexture { get; init; }
}

public sealed class Scene3DRenderItem
{
    public HdrpLitMaterial? HdrpLit { get; init; }
    public ReconstructedMaterial? ReconstructedMaterial { get; init; }
    public string TerrainDataId { get; init; } = string.Empty;
    public int Index { get; init; }
    public int MeshIndex { get; init; } = -1;
    public int TextureIndex { get; init; } = -1;
    public int NormalTextureIndex { get; init; } = -1;
    public float NormalScale { get; init; } = 1f;
    public float OcclusionStrength { get; init; } = 1f;
    public int MaskTextureIndex { get; init; } = -1;
    public int MaskPackingKind { get; init; }
    public int EmissionTextureIndex { get; init; } = -1;
    public int DetailAlbedoTextureIndex { get; init; } = -1;
    public int DetailNormalTextureIndex { get; init; } = -1;
    public int HeightTextureIndex { get; init; } = -1;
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
    public System.Numerics.Vector4 NormalUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 MaskUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 EmissionUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 DetailUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public System.Numerics.Vector4 HeightUvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public int BaseUvChannel { get; init; }
    public int DetailUvChannel { get; init; }
    public bool SmoothnessFromAlbedoAlpha { get; init; }
    public System.Numerics.Vector2 MetallicRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 AoRemap { get; init; } = new(0f, 1f);
    public System.Numerics.Vector2 SmoothnessRemap { get; init; } = new(0f, 1f);
    public bool IsSpecularWorkflow { get; init; }
    public System.Numerics.Vector3 SpecularColor { get; init; } = new(0.2f, 0.2f, 0.2f);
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
    public System.Numerics.Vector3 SubsurfaceColor { get; init; } = System.Numerics.Vector3.One;
    public float EmissiveExposureWeight { get; init; } = 1f;
    public MaterialInstanceOverrides? InstanceOverrides { get; init; }
    public string Name { get; init; } = string.Empty;
    public string HierarchyPath { get; init; } = string.Empty;
    public int Layer { get; init; }
    public string LayerName { get; init; } = "Default";
    public bool IsActive { get; init; } = true;
    public bool IsCollider { get; init; }
    public ColliderKind? ColliderKind { get; init; }
    public bool IsTrigger { get; init; }
    public bool PreserveAlpha { get; init; }
    public float Metallic { get; init; }
    public float Roughness { get; init; } = 0.65f;
    public float AlphaCutoff { get; init; } = 0.5f;
    public int AlphaMode { get; init; } // 0=Opaque, 1=Mask, 2=Blend
    public bool IsUnlit { get; init; }
    public bool IsDoubleSided { get; init; }
    public bool IsToon { get; init; }
    public Scene3DShadingMode ShadingMode { get; init; } = Scene3DShadingMode.PbrApproximation;
    public System.Numerics.Vector3 EmissionColor { get; init; }
    public string MaterialName { get; init; } = string.Empty;
    public string ShaderName { get; init; } = string.Empty;
    public string MaterialSourceFileName { get; init; } = string.Empty;
    public string MaterialAssetId { get; init; } = string.Empty;
    public long MaterialPathId { get; init; }
    public string MeshSourceFileName { get; init; } = string.Empty;
    public long MeshPathId { get; init; }
    public Mesh? SourceMesh { get; set; }
    public ColliderMeshGeometry? ColliderGeometry { get; init; }
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;
    public System.Numerics.Vector3 WorldMin { get; init; }
    public System.Numerics.Vector3 WorldMax { get; init; }
    public System.Numerics.Vector4 Tint { get; init; } = new(0.80f, 0.82f, 0.86f, 1.0f);
    public System.Numerics.Vector4 UvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public byte CastShadows { get; init; } = Renderer.ShadowCastingModeOn;
    public byte ReceiveShadows { get; init; } = 1;
    public bool StaticShadowCaster { get; init; }
    public bool HasProbeAnchor { get; init; }
    public System.Numerics.Vector3 ProbeAnchorWorldPos { get; init; }
    public Scene3DAssetRef LightProbeVolumeOverride { get; init; } = Scene3DAssetRef.Empty;
    public int LightmapIndex { get; init; } = -1;
    public System.Numerics.Vector4 LightmapScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public int DynamicLightmapIndex { get; init; } = -1;
    public System.Numerics.Vector4 DynamicLightmapScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
    public byte ReflectionProbeUsage { get; init; } = 1;
    public byte LightProbeUsage { get; init; } = 1;
    public uint RenderingLayerMask { get; init; } = 1;
    public bool IsVertexColorMaterial { get; init; }
    public bool IsShadowsOnly => CastShadows == Renderer.ShadowCastingModeShadowsOnly;
    public int LodGroupIndex { get; init; } = -1;
    public uint LodMask { get; init; }
    public long GameObjectPathId { get; init; }
    public string SourceFileName { get; init; } = string.Empty;
    public Scene3DRepresentationKind RepresentationKind { get; init; } = Scene3DRepresentationKind.FullQuality;
    public bool IsTemporaryRepresentation => Scene3DRepresentationGuard.IsTemporary(RepresentationKind);
}

public sealed record Scene3DLodGroupInfo(
    System.Numerics.Vector3 WorldReferencePoint,
    float WorldSize,
    float[] ScreenRelativeTransitionHeights,
    bool Enabled,
    int FadeMode);

public sealed record Scene3DPickHit(
    Scene3DRenderItem Item,
    float Distance,
    System.Numerics.Vector3 WorldHitPoint,
    bool UsedTriangleTest);

public sealed record SceneLayerSummary(int Layer, string Name, int ItemCount);

public sealed class Scene3DPreviewSnapshot
{
    private int _shadingCountsComputed;
    private int _pbrItemCount;
    private int _toonItemCount;
    private int _unlitItemCount;
    private int _fallbackItemCount;

    public string SceneTitle { get; init; } = string.Empty;
    public IReadOnlyList<Scene3DUniqueMesh> UniqueMeshes { get; init; } = Array.Empty<Scene3DUniqueMesh>();
    public IReadOnlyList<Scene3DTextureRef> UniqueTextures { get; init; } = Array.Empty<Scene3DTextureRef>();
    public IReadOnlyDictionary<int, Texture2D>? DirectTexturesByIndex { get; set; }
    public IReadOnlyList<Scene3DRenderItem> Items { get; init; } = Array.Empty<Scene3DRenderItem>();
    public IReadOnlyList<SceneLayerSummary> Layers { get; init; } = Array.Empty<SceneLayerSummary>();
    public IReadOnlyList<Scene3DLightInfo> SceneLights { get; init; } = Array.Empty<Scene3DLightInfo>();
    public Scene3DEnvironmentInfo? Environment { get; init; }
    public IReadOnlyList<Scene3DLightmapEntry> Lightmaps { get; init; } = Array.Empty<Scene3DLightmapEntry>();
    public IReadOnlyList<Scene3DReflectionProbeInfo> ReflectionProbes { get; init; } = Array.Empty<Scene3DReflectionProbeInfo>();
    public IReadOnlyList<Scene3DLodGroupInfo>? LodGroups { get; init; }
    public IReadOnlyList<Scene3DTerrainColliderInfo> TerrainColliders { get; init; } = Array.Empty<Scene3DTerrainColliderInfo>();
    public System.Numerics.Vector3 BoundsMin { get; init; }
    public System.Numerics.Vector3 BoundsMax { get; init; }
    /// <summary>
    /// Outlier-resistant framing bounds (IQR/percentile filtered) so a single far skybox or helper
    /// never pushes the camera kilometers away from the dense scene geometry.
    /// </summary>
    public System.Numerics.Vector3 FocusBoundsMin { get; init; }
    public System.Numerics.Vector3 FocusBoundsMax { get; init; }
    public int RendererItemCount { get; init; }
    public int ColliderItemCount { get; init; }
    public int UniqueMeshCount => UniqueMeshes.Count;
    public int UniqueTextureCount => UniqueTextures.Count;
    public int SkippedLodRendererCount { get; init; }
    public int SkippedAuxiliaryRendererCount { get; init; }
    public int UnassignedMeshRendererCount { get; init; }

    public bool CanPreview(bool entireScene, int reportedRendererCount)
    {
        if (Items.Count > 0) return true;
        if (!entireScene) return false;
        if (reportedRendererCount > 0)
        {
            int accounted = UnassignedMeshRendererCount + SkippedAuxiliaryRendererCount + SkippedLodRendererCount;
            return accounted >= reportedRendererCount && accounted > 0;
        }
        if (reportedRendererCount == 0) return true;
        return UnassignedMeshRendererCount > 0 || Environment is { HasRenderSettings: true } or { Cameras.Length: > 0 };
    }

    public int PbrItemCount
    {
        get { EnsureShadingCountsComputed(); return _pbrItemCount; }
    }

    public int ToonItemCount
    {
        get { EnsureShadingCountsComputed(); return _toonItemCount; }
    }

    public int UnlitItemCount
    {
        get { EnsureShadingCountsComputed(); return _unlitItemCount; }
    }

    public int FallbackItemCount
    {
        get { EnsureShadingCountsComputed(); return _fallbackItemCount; }
    }

    private void EnsureShadingCountsComputed()
    {
        if (Volatile.Read(ref _shadingCountsComputed) != 0)
        {
            return;
        }

        int pbr = 0;
        int toon = 0;
        int unlit = 0;
        int fallback = 0;
        var items = Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.IsCollider)
            {
                continue;
            }

            switch (item.ShadingMode)
            {
                case Scene3DShadingMode.ToonApproximation:
                    toon++;
                    break;
                case Scene3DShadingMode.Unlit:
                    unlit++;
                    break;
                case Scene3DShadingMode.BasicFallback:
                    fallback++;
                    break;
                default:
                    pbr++;
                    break;
            }
        }

        _pbrItemCount = pbr;
        _toonItemCount = toon;
        _unlitItemCount = unlit;
        _fallbackItemCount = fallback;
        Volatile.Write(ref _shadingCountsComputed, 1);
    }

    /// <summary>
    /// Clears all strong references to Unity <see cref="Mesh"/> and <see cref="Texture2D"/> objects
    /// so their parent <see cref="SerializedFile"/> and bundle streams can be garbage-collected immediately.
    /// </summary>
    public void ReleaseRetainedUnityAssets()
    {
        for (int i = 0; i < UniqueMeshes.Count; i++)
        {
            UniqueMeshes[i].SourceMesh = null;
        }
        for (int i = 0; i < Items.Count; i++)
        {
            Items[i].SourceMesh = null;
        }
        DirectTexturesByIndex = null;
    }

    /// <summary>
    /// Releases temporary CPU vertex/index arrays on unique meshes after GPU VBO/EBO upload completes.
    /// </summary>
    public void ReleasePreparedMeshGeometries()
    {
        for (int i = 0; i < UniqueMeshes.Count; i++)
        {
            UniqueMeshes[i].PreparedGeometry = null;
        }
    }
}

/// <summary>
/// Ephemeral per-load string deduplication pool for snapshot assembly so tens of thousands of
/// render items sharing a small set of shaders, materials, meshes, layers, and source files
/// reference canonical string instances without bloating managed heap or pinning strings globally.
/// </summary>
internal sealed class Scene3DStringPool
{
    private readonly Dictionary<string, string> _pool;

    public Scene3DStringPool(int initialCapacity = 256)
    {
        _pool = new Dictionary<string, string>(initialCapacity, StringComparer.Ordinal);
    }

    public string Intern(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (_pool.TryGetValue(value, out var existing))
        {
            return existing;
        }

        _pool[value] = value;
        return value;
    }

    public string? InternNullable(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (_pool.TryGetValue(value, out var existing))
        {
            return existing;
        }

        _pool[value] = value;
        return value;
    }
}


/// <summary>
/// Compact, vertex-compacted CPU triangle payload in right-handed OpenGL local space
/// used by <see cref="Scene3DOcclusionCuller"/> to rasterize nearby opaque occluders
/// without touching GPU buffers or large unused static-batch vertex arrays.
/// </summary>
public sealed class Scene3DOccluderMesh
{
    public static readonly Scene3DOccluderMesh Empty = new(Array.Empty<float>(), Array.Empty<int>());

    public Scene3DOccluderMesh(float[] positions, int[] indices)
    {
        Positions = positions ?? Array.Empty<float>();
        Indices = indices ?? Array.Empty<int>();
    }

    /// <summary>Packed [x0, y0, z0, x1, y1, z1, ...] in right-handed local space.</summary>
    public float[] Positions { get; }

    /// <summary>Triangle indices with right-handed CCW front-face winding.</summary>
    public int[] Indices { get; }

    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
    public bool IsValid => Positions.Length >= 9 && Indices.Length >= 3;

    /// <summary>
    /// Extracts a compact position-only occluder mesh from an interleaved GPU vertex buffer,
    /// stripping unused vertices so static-batched submesh slices keep minimal memory and transform cost.
    /// </summary>
    public static Scene3DOccluderMesh FromInterleavedPosNormUv(
        float[] interleavedVertices,
        int[] indices,
        int floatStride = 8)
    {
        if (interleavedVertices == null || indices == null || floatStride < 3 || indices.Length < 3)
        {
            return Empty;
        }

        int srcVertexCount = interleavedVertices.Length / floatStride;
        if (srcVertexCount < 3)
        {
            return Empty;
        }

        int triIndexCount = (indices.Length / 3) * 3;
        if (triIndexCount < 3)
        {
            return Empty;
        }

        var remap = new int[srcVertexCount];
        Array.Fill(remap, -1);

        int usedVertexCount = 0;
        var compactIndices = new int[triIndexCount];
        int validIndexCount = 0;

        for (int i = 0; i < triIndexCount; i += 3)
        {
            int i0 = indices[i];
            int i1 = indices[i + 1];
            int i2 = indices[i + 2];
            if ((uint)i0 >= (uint)srcVertexCount || (uint)i1 >= (uint)srcVertexCount || (uint)i2 >= (uint)srcVertexCount)
            {
                continue;
            }
            if (i0 == i1 || i1 == i2 || i2 == i0)
            {
                continue;
            }

            int r0 = remap[i0];
            if (r0 < 0) { r0 = usedVertexCount++; remap[i0] = r0; }
            int r1 = remap[i1];
            if (r1 < 0) { r1 = usedVertexCount++; remap[i1] = r1; }
            int r2 = remap[i2];
            if (r2 < 0) { r2 = usedVertexCount++; remap[i2] = r2; }

            compactIndices[validIndexCount++] = r0;
            compactIndices[validIndexCount++] = r1;
            compactIndices[validIndexCount++] = r2;
        }

        if (validIndexCount < 3 || usedVertexCount < 3)
        {
            return Empty;
        }

        if (validIndexCount != compactIndices.Length)
        {
            Array.Resize(ref compactIndices, validIndexCount);
        }

        var compactPositions = new float[usedVertexCount * 3];
        for (int srcIdx = 0; srcIdx < srcVertexCount; srcIdx++)
        {
            int dstIdx = remap[srcIdx];
            if (dstIdx < 0) continue;
            int so = srcIdx * floatStride;
            int doff = dstIdx * 3;
            compactPositions[doff + 0] = interleavedVertices[so + 0];
            compactPositions[doff + 1] = interleavedVertices[so + 1];
            compactPositions[doff + 2] = interleavedVertices[so + 2];
        }

        return new Scene3DOccluderMesh(compactPositions, compactIndices);
    }

    /// <summary>
    /// Builds a right-handed occluder mesh directly from a Unity <see cref="Mesh"/>,
    /// matching the X-reflection and triangle winding reversal used by Scene 3D rendering.
    /// </summary>
    public static Scene3DOccluderMesh FromUnityMesh(Mesh mesh, int firstSubMesh = 0, int subMeshCount = 0)
    {
        if (mesh == null) return Empty;
        mesh.EnsureProcessed();
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            return Empty;
        }

        int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
        if (vCount < 3) return Empty;

        var src = mesh.m_Indices;
        var rhIndices = new List<int>(src.Count);
        bool usedSubMeshes = false;
        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            int endSub = subMeshCount > 0
                ? Math.Min(mesh.m_SubMeshes.Length, startSub + subMeshCount)
                : mesh.m_SubMeshes.Length;
            int cursor = 0;
            for (int s = 0; s < endSub; s++)
            {
                int count = (int)mesh.m_SubMeshes[s].indexCount;
                uint baseV = mesh.m_SubMeshes[s].baseVertex;
                if (s >= startSub && count >= 3)
                {
                    int limit = Math.Min(src.Count, cursor + count);
                    for (int i = cursor; i + 2 < limit; i += 3)
                    {
                        ulong i0 = (ulong)src[i] + baseV;
                        ulong i1 = (ulong)src[i + 1] + baseV;
                        ulong i2 = (ulong)src[i + 2] + baseV;
                        if (i0 < (ulong)vCount && i1 < (ulong)vCount && i2 < (ulong)vCount)
                        {
                            rhIndices.Add((int)i0);
                            rhIndices.Add((int)i2);
                            rhIndices.Add((int)i1);
                        }
                    }
                }
                cursor += count;
            }
            usedSubMeshes = subMeshCount > 0 || cursor > 0;
        }
        if (!usedSubMeshes)
        {
            for (int i = 0; i + 2 < src.Count; i += 3)
            {
                uint i0 = src[i];
                uint i1 = src[i + 1];
                uint i2 = src[i + 2];
                if (i0 < (uint)vCount && i1 < (uint)vCount && i2 < (uint)vCount)
                {
                    rhIndices.Add((int)i0);
                    rhIndices.Add((int)i2);
                    rhIndices.Add((int)i1);
                }
            }
        }

        if (rhIndices.Count < 3) return Empty;

        var verts = new float[vCount * 3];
        for (int v = 0; v < vCount; v++)
        {
            int so = v * posStride;
            int doff = v * 3;
            float x = mesh.m_Vertices[so];
            float y = mesh.m_Vertices[so + 1];
            float z = mesh.m_Vertices[so + 2];
            verts[doff + 0] = float.IsFinite(x) ? -x : 0f;
            verts[doff + 1] = float.IsFinite(y) ? y : 0f;
            verts[doff + 2] = float.IsFinite(z) ? z : 0f;
        }

        return FromInterleavedPosNormUv(verts, rhIndices.ToArray(), floatStride: 3);
    }
}
