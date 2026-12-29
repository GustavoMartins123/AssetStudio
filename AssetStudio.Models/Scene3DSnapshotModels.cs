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
    bool IsActive)
{
    public int TeleportGeneration { get; init; }
}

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

public enum Scene3DTonemapping { None = 0, Neutral = 1, Aces = 2, Custom = 3, External = 4 }

[Flags]
public enum PostFxEffectFlags : ulong
{
    None = 0UL,
    StopNaN = 1UL << 0,
    Ssao = 1UL << 1,
    PlanarReflections = 1UL << 2,
    ScreenSpaceReflections = 1UL << 3,
    VolumetricFog = 1UL << 4,
    Fog = 1UL << 5,
    Refraction = 1UL << 6,
    MotionBlur = 1UL << 7,
    DepthOfField = 1UL << 8,
    AutoExposure = 1UL << 9,
    Bloom = 1UL << 10,
    PaniniProjection = 1UL << 11,
    LensDistortion = 1UL << 12,
    ChromaticAberration = 1UL << 13,
    WhiteBalance = 1UL << 14,
    ColorAdjustments = 1UL << 15,
    ChannelMixer = 1UL << 16,
    LiftGammaGain = 1UL << 17,
    ShadowsMidtonesHighlights = 1UL << 18,
    SplitToning = 1UL << 19,
    ColorCurves = 1UL << 20,
    ColorLookup = 1UL << 21,
    Tonemapping = 1UL << 22,
    Vignette = 1UL << 23,
    FilmGrain = 1UL << 24,
    Dithering = 1UL << 25,
    All = (1UL << 26) - 1UL
}

public enum PostFxStageKind
{
    ScreenSpaceLighting = 0,
    PreTonemapHdr = 1,
    Tonemap = 2,
    PostTonemapLdr = 3
}

public readonly record struct PostFxIsolationMask(
    PostFxEffectFlags EnabledFlags,
    PostFxEffectFlags SoloEffect = PostFxEffectFlags.None)
{
    public static PostFxIsolationMask All => new(PostFxEffectFlags.All, PostFxEffectFlags.None);
    public static PostFxIsolationMask None => new(PostFxEffectFlags.None, PostFxEffectFlags.None);
    public static PostFxIsolationMask Solo(PostFxEffectFlags effect) => new(effect, effect);

    public bool HasSolo => SoloEffect != PostFxEffectFlags.None;

    public bool IsEnabled(PostFxEffectFlags effect) =>
        SoloEffect != PostFxEffectFlags.None
            ? (SoloEffect & effect) != 0
            : (EnabledFlags & effect) == effect;

    public bool IsStageActive(PostFxEffectFlags effect, bool isHdrStage) =>
        IsEnabled(effect) && PostFxEffectMetadata.IsHdrStage(effect) == isHdrStage;
}

public static class PostFxEffectMetadata
{
    public static PostFxStageKind GetStage(PostFxEffectFlags effect) => effect switch
    {
        PostFxEffectFlags.Ssao or PostFxEffectFlags.PlanarReflections or PostFxEffectFlags.ScreenSpaceReflections
            or PostFxEffectFlags.VolumetricFog or PostFxEffectFlags.Fog or PostFxEffectFlags.Refraction
            => PostFxStageKind.ScreenSpaceLighting,
        PostFxEffectFlags.Tonemapping => PostFxStageKind.Tonemap,
        PostFxEffectFlags.FilmGrain or PostFxEffectFlags.Dithering
            => PostFxStageKind.PostTonemapLdr,
        PostFxEffectFlags.None => PostFxStageKind.PreTonemapHdr,
        _ => PostFxStageKind.PreTonemapHdr
    };

    public static bool IsHdrStage(PostFxEffectFlags effect) =>
        GetStage(effect) is PostFxStageKind.ScreenSpaceLighting or PostFxStageKind.PreTonemapHdr;
}

public readonly record struct Scene3DColorCurvePoint(
    float Time,
    float Value,
    float InTangent = 0f,
    float OutTangent = 0f);

public sealed record Scene3DColorCurve(
    Scene3DColorCurvePoint[] Points,
    bool Loop = false,
    float ZeroValue = 0f)
{
    public static Scene3DColorCurve IdentityLinear { get; } = new(
        [new Scene3DColorCurvePoint(0f, 0f, 1f, 1f), new Scene3DColorCurvePoint(1f, 1f, 1f, 1f)],
        Loop: false,
        ZeroValue: 0f);

    public static Scene3DColorCurve IdentityHueSat { get; } = new(
        Array.Empty<Scene3DColorCurvePoint>(),
        Loop: true,
        ZeroValue: 0.5f);

    public bool HasPoints => Points is { Length: > 0 };

    public float Evaluate(float x)
    {
        if (Points is not { Length: > 0 } pts)
        {
            return ZeroValue;
        }
        float safeX = float.IsFinite(x) ? x : 0f;
        if (Loop)
        {
            safeX -= MathF.Floor(safeX);
        }
        if (pts.Length == 1)
        {
            return float.IsFinite(pts[0].Value) ? pts[0].Value : ZeroValue;
        }

        if (!Loop)
        {
            if (safeX <= pts[0].Time) return pts[0].Value;
            int last = pts.Length - 1;
            if (safeX >= pts[last].Time) return pts[last].Value;
            for (int i = 1; i < pts.Length; i++)
            {
                if (safeX <= pts[i].Time)
                {
                    return EvaluateSegment(pts[i - 1], pts[i], safeX);
                }
            }
            return pts[last].Value;
        }

        int n = pts.Length;
        for (int i = 0; i < n; i++)
        {
            var p0 = pts[i];
            var p1 = i + 1 < n ? pts[i + 1] : new Scene3DColorCurvePoint(pts[0].Time + 1f, pts[0].Value, pts[0].InTangent, pts[0].OutTangent);
            float q = safeX < pts[0].Time ? safeX + 1f : safeX;
            if (q >= p0.Time && q <= p1.Time)
            {
                return EvaluateSegment(p0, p1, q);
            }
        }
        return pts[0].Value;
    }

    public void BakeRow(Span<float> destination, float minX = 0f, float maxX = 1f)
    {
        if (destination.IsEmpty) return;
        if (destination.Length == 1)
        {
            destination[0] = Evaluate(minX);
            return;
        }
        float span = maxX - minX;
        float inv = 1f / (destination.Length - 1);
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = Evaluate(minX + span * (i * inv));
        }
    }

    public static Scene3DColorCurve Lerp(Scene3DColorCurve a, Scene3DColorCurve b, float w)
    {
        float t = float.IsFinite(w) ? Math.Clamp(w, 0f, 1f) : 0f;
        if (t <= 0f) return a;
        if (t >= 1f) return b;
        if (!a.HasPoints && !b.HasPoints)
        {
            return new Scene3DColorCurve(Array.Empty<Scene3DColorCurvePoint>(), a.Loop || b.Loop, float.Lerp(a.ZeroValue, b.ZeroValue, t));
        }
        var times = new List<float>((a.Points?.Length ?? 0) + (b.Points?.Length ?? 0));
        if (a.Points != null)
        {
            for (int i = 0; i < a.Points.Length; i++) times.Add(a.Points[i].Time);
        }
        if (b.Points != null)
        {
            for (int i = 0; i < b.Points.Length; i++) times.Add(b.Points[i].Time);
        }
        times.Sort();
        var merged = new List<Scene3DColorCurvePoint>(times.Count);
        for (int i = 0; i < times.Count; i++)
        {
            float tm = times[i];
            if (merged.Count > 0 && MathF.Abs(tm - merged[^1].Time) <= 1e-5f) continue;
            float va = a.Evaluate(tm);
            float vb = b.Evaluate(tm);
            merged.Add(new Scene3DColorCurvePoint(tm, float.Lerp(va, vb, t)));
        }
        return new Scene3DColorCurve(merged.ToArray(), a.Loop || b.Loop, float.Lerp(a.ZeroValue, b.ZeroValue, t));
    }

    private static float EvaluateSegment(Scene3DColorCurvePoint p0, Scene3DColorCurvePoint p1, float x)
    {
        float dt = p1.Time - p0.Time;
        if (!float.IsFinite(dt) || dt <= 1e-6f)
        {
            return p1.Value;
        }
        float u = (x - p0.Time) / dt;
        if (p0.OutTangent == 0f && p1.InTangent == 0f)
        {
            return p0.Value + (p1.Value - p0.Value) * u;
        }
        if (!float.IsFinite(p0.OutTangent) || !float.IsFinite(p1.InTangent))
        {
            return p0.Value;
        }
        float u2 = u * u;
        float u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;
        float v = h00 * p0.Value + h10 * (p0.OutTangent * dt) + h01 * p1.Value + h11 * (p1.InTangent * dt);
        return float.IsFinite(v) ? v : p0.Value + (p1.Value - p0.Value) * u;
    }
}

public sealed record Scene3DColorCurvesState(
    Scene3DColorCurve? Master = null,
    Scene3DColorCurve? Red = null,
    Scene3DColorCurve? Green = null,
    Scene3DColorCurve? Blue = null,
    Scene3DColorCurve? HueVsHue = null,
    Scene3DColorCurve? HueVsSat = null,
    Scene3DColorCurve? SatVsSat = null,
    Scene3DColorCurve? LumVsSat = null)
{
    public static Scene3DColorCurvesState Default { get; } = new();

    public bool HasAnyCurve =>
        Master is { HasPoints: true }
        || Red is { HasPoints: true }
        || Green is { HasPoints: true }
        || Blue is { HasPoints: true }
        || HueVsHue is { HasPoints: true }
        || HueVsSat is { HasPoints: true }
        || SatVsSat is { HasPoints: true }
        || LumVsSat is { HasPoints: true };

    public void BakeLut(Span<NumericsVector4> rows, int width)
    {
        if (width <= 0 || rows.Length < width * 2) return;
        var master = Master ?? Scene3DColorCurve.IdentityLinear;
        var red = Red ?? Scene3DColorCurve.IdentityLinear;
        var green = Green ?? Scene3DColorCurve.IdentityLinear;
        var blue = Blue ?? Scene3DColorCurve.IdentityLinear;
        var hvh = HueVsHue ?? Scene3DColorCurve.IdentityHueSat;
        var hvs = HueVsSat ?? Scene3DColorCurve.IdentityHueSat;
        var svs = SatVsSat ?? Scene3DColorCurve.IdentityHueSat;
        var lvs = LumVsSat ?? Scene3DColorCurve.IdentityHueSat;
        float inv = width > 1 ? 1f / (width - 1) : 0f;
        for (int i = 0; i < width; i++)
        {
            float x = i * inv;
            rows[i] = new NumericsVector4(red.Evaluate(x), green.Evaluate(x), blue.Evaluate(x), master.Evaluate(x));
            rows[width + i] = new NumericsVector4(hvh.Evaluate(x), hvs.Evaluate(x), svs.Evaluate(x), lvs.Evaluate(x));
        }
    }
}

public sealed record Scene3DColorCurvesOverride(
    Scene3DColorCurve? Master = null,
    Scene3DColorCurve? Red = null,
    Scene3DColorCurve? Green = null,
    Scene3DColorCurve? Blue = null,
    Scene3DColorCurve? HueVsHue = null,
    Scene3DColorCurve? HueVsSat = null,
    Scene3DColorCurve? SatVsSat = null,
    Scene3DColorCurve? LumVsSat = null)
{
    public bool HasAnyOverride =>
        Master != null || Red != null || Green != null || Blue != null
        || HueVsHue != null || HueVsSat != null || SatVsSat != null || LumVsSat != null;
}

public readonly record struct Scene3DChannelMixerState(
    NumericsVector3 RedOut,
    NumericsVector3 GreenOut,
    NumericsVector3 BlueOut)
{
    public static Scene3DChannelMixerState Default => new(
        new NumericsVector3(1f, 0f, 0f),
        new NumericsVector3(0f, 1f, 0f),
        new NumericsVector3(0f, 0f, 1f));

    public bool IsIdentity =>
        (RedOut - new NumericsVector3(1f, 0f, 0f)).LengthSquared() <= 1e-8f
        && (GreenOut - new NumericsVector3(0f, 1f, 0f)).LengthSquared() <= 1e-8f
        && (BlueOut - new NumericsVector3(0f, 0f, 1f)).LengthSquared() <= 1e-8f;
}

public sealed record Scene3DChannelMixerOverride(
    float? RedOutRedIn = null,
    float? RedOutGreenIn = null,
    float? RedOutBlueIn = null,
    float? GreenOutRedIn = null,
    float? GreenOutGreenIn = null,
    float? GreenOutBlueIn = null,
    float? BlueOutRedIn = null,
    float? BlueOutGreenIn = null,
    float? BlueOutBlueIn = null)
{
    public bool HasAnyOverride =>
        RedOutRedIn.HasValue || RedOutGreenIn.HasValue || RedOutBlueIn.HasValue
        || GreenOutRedIn.HasValue || GreenOutGreenIn.HasValue || GreenOutBlueIn.HasValue
        || BlueOutRedIn.HasValue || BlueOutGreenIn.HasValue || BlueOutBlueIn.HasValue;
}

public readonly record struct Scene3DColorLookupState(
    Scene3DAssetRef Texture,
    float Contribution,
    bool IsLogHdr = false,
    bool Is3D = false)
{
    public static Scene3DColorLookupState Default => new(Scene3DAssetRef.Empty, 0f, false, false);
    public bool IsActive => Texture.IsValid && float.IsFinite(Contribution) && Contribution > 0f;
}

public sealed record Scene3DColorLookupOverride(
    Scene3DAssetRef? Texture = null,
    float? Contribution = null,
    bool? IsLogHdr = null,
    bool? Is3D = null)
{
    public bool HasAnyOverride => Texture.HasValue || Contribution.HasValue || IsLogHdr.HasValue || Is3D.HasValue;
}

public readonly record struct Scene3DTonemappingCustomParams(
    float ToeStrength = 0f,
    float ToeLength = 0.5f,
    float ShoulderStrength = 0f,
    float ShoulderLength = 0.5f,
    float ShoulderAngle = 0f,
    float Gamma = 1f,
    Scene3DAssetRef LutTexture = default,
    float LutContribution = 1f)
{
    public Scene3DAssetRef? LutTextureOverride { get; init; }
    public static Scene3DTonemappingCustomParams Default => new(0f, 0.5f, 0f, 0.5f, 0f, 1f, Scene3DAssetRef.Empty, 1f);
}

public readonly record struct Scene3DPaniniProjectionState(
    float Distance,
    float CropToFit)
{
    public static Scene3DPaniniProjectionState Default => new(0f, 1f);
    public bool IsActive => float.IsFinite(Distance) && Distance > 0f;
}

public sealed record Scene3DPaniniProjectionOverride(
    float? Distance = null,
    float? CropToFit = null)
{
    public bool HasAnyOverride => Distance.HasValue || CropToFit.HasValue;
}

public readonly record struct Scene3DSplitToningState(
    NumericsVector3 ShadowsColor,
    NumericsVector3 HighlightsColor,
    float Balance)
{
    public static readonly NumericsVector3 NeutralGray = new(0.5f, 0.5f, 0.5f);
    public static Scene3DSplitToningState Default => new(NeutralGray, NeutralGray, 0f);
    public bool IsActive =>
        NumericsVector3.DistanceSquared(ShadowsColor, NeutralGray) > 1e-6f
        || NumericsVector3.DistanceSquared(HighlightsColor, NeutralGray) > 1e-6f
        || MathF.Abs(Balance) > 1e-4f;
}

public sealed record Scene3DSplitToningOverride(
    NumericsVector3? ShadowsColor = null,
    NumericsVector3? HighlightsColor = null,
    float? Balance = null)
{
    public bool HasAnyOverride => ShadowsColor.HasValue || HighlightsColor.HasValue || Balance.HasValue;
}

public readonly record struct Scene3DDofState(
    int Mode,
    float GaussianStart,
    float GaussianEnd,
    float GaussianMaxRadius,
    float FocusDistance,
    float FocalLength,
    float Aperture,
    float NearFocusStart,
    float NearFocusEnd,
    float FarFocusStart,
    float FarFocusEnd,
    float NearMaxBlur,
    float FarMaxBlur,
    int BladeCount = 5,
    float BladeCurvature = 1f,
    float BladeRotation = 0f,
    bool HighQualitySampling = false)
{
    public static Scene3DDofState Default => new(0, 10f, 30f, 1f, 10f, 50f, 5.6f, 0f, 4f, 10f, 20f, 4f, 8f);
    public bool IsActive => Mode != 0;
}

public sealed record Scene3DDofOverride(
    int? Mode = null,
    float? GaussianStart = null,
    float? GaussianEnd = null,
    float? GaussianMaxRadius = null,
    float? FocusDistance = null,
    float? FocalLength = null,
    float? Aperture = null,
    float? NearFocusStart = null,
    float? NearFocusEnd = null,
    float? FarFocusStart = null,
    float? FarFocusEnd = null,
    float? NearMaxBlur = null,
    float? FarMaxBlur = null,
    int? BladeCount = null,
    float? BladeCurvature = null,
    float? BladeRotation = null,
    bool? HighQualitySampling = null)
{
    public bool HasAnyOverride =>
        Mode.HasValue || GaussianStart.HasValue || GaussianEnd.HasValue || GaussianMaxRadius.HasValue
        || FocusDistance.HasValue || FocalLength.HasValue || Aperture.HasValue
        || NearFocusStart.HasValue || NearFocusEnd.HasValue || FarFocusStart.HasValue || FarFocusEnd.HasValue
        || NearMaxBlur.HasValue || FarMaxBlur.HasValue
        || BladeCount.HasValue || BladeCurvature.HasValue || BladeRotation.HasValue || HighQualitySampling.HasValue;
}

public readonly record struct Scene3DMotionBlurState(
    float Intensity,
    float Clamp,
    float MinimumVelocity,
    float MaximumVelocity,
    float ShutterAngle,
    int Quality,
    int SampleCount = 0)
{
    public static Scene3DMotionBlurState Default => new(0f, 0.05f, 0f, 0f, 180f, 1, 0);
    public bool IsActive => (float.IsFinite(Intensity) && Intensity > 0f) || (float.IsFinite(ShutterAngle) && ShutterAngle > 0f && SampleCount > 0);
}

public sealed record Scene3DMotionBlurOverride(
    float? Intensity = null,
    float? Clamp = null,
    float? MinimumVelocity = null,
    float? MaximumVelocity = null,
    float? ShutterAngle = null,
    int? Quality = null,
    int? SampleCount = null)
{
    public bool HasAnyOverride =>
        Intensity.HasValue || Clamp.HasValue || MinimumVelocity.HasValue || MaximumVelocity.HasValue
        || ShutterAngle.HasValue || Quality.HasValue || SampleCount.HasValue;
}

public readonly record struct Scene3DChromaticAberrationState(
    float Intensity,
    Scene3DAssetRef SpectralLut,
    int MaxSamples)
{
    public static Scene3DChromaticAberrationState Default => new(0f, Scene3DAssetRef.Empty, 3);
    public bool IsActive => float.IsFinite(Intensity) && Intensity > 0f;
}

public sealed record Scene3DChromaticAberrationOverride(
    float? Intensity = null,
    Scene3DAssetRef? SpectralLut = null,
    int? MaxSamples = null)
{
    public bool HasAnyOverride => Intensity.HasValue || SpectralLut.HasValue || MaxSamples.HasValue;
}

public readonly record struct Scene3DLensDistortionState(
    float Intensity,
    float XMultiplier,
    float YMultiplier,
    NumericsVector2 Center,
    float Scale)
{
    public static Scene3DLensDistortionState Default => new(0f, 1f, 1f, new NumericsVector2(0.5f, 0.5f), 1f);
    public bool IsActive => float.IsFinite(Intensity) && MathF.Abs(Intensity) > 0f;
}

public sealed record Scene3DLensDistortionOverride(
    float? Intensity = null,
    float? XMultiplier = null,
    float? YMultiplier = null,
    NumericsVector2? Center = null,
    float? Scale = null)
{
    public bool HasAnyOverride =>
        Intensity.HasValue || XMultiplier.HasValue || YMultiplier.HasValue || Center.HasValue || Scale.HasValue;
}

public readonly record struct Scene3DFilmGrainState(
    int LookupType,
    float Intensity,
    float Response,
    Scene3DAssetRef CustomTexture,
    float Size = 1f,
    bool Colored = false)
{
    public static Scene3DFilmGrainState Default => new(0, 0f, 0.8f, Scene3DAssetRef.Empty, 1f, false);
    public bool IsActive => float.IsFinite(Intensity) && Intensity > 0f;
}

public sealed record Scene3DFilmGrainOverride(
    int? LookupType = null,
    float? Intensity = null,
    float? Response = null,
    Scene3DAssetRef? CustomTexture = null,
    float? Size = null,
    bool? Colored = null)
{
    public bool HasAnyOverride =>
        LookupType.HasValue || Intensity.HasValue || Response.HasValue
        || CustomTexture.HasValue || Size.HasValue || Colored.HasValue;
}

public readonly record struct Scene3DExposureState(
    bool IsAutoExposure,
    float MinLuminance,
    float MaxLuminance,
    float KeyValue,
    int AdaptationMode,
    float SpeedUp,
    float SpeedDown,
    NumericsVector2 Filtering,
    Scene3DAssetRef WeightTextureMask = default,
    int LuminanceSource = 0,
    bool HistogramUseCurveRemapping = false,
    bool CenterAroundExposureTarget = false)
{
    public static Scene3DExposureState Default => new(false, -9f, 9f, 1f, 0, 2f, 1f, new NumericsVector2(50f, 95f));
}

public sealed record Scene3DExposureOverride(
    bool? IsAutoExposure = null,
    float? MinLuminance = null,
    float? MaxLuminance = null,
    float? KeyValue = null,
    int? AdaptationMode = null,
    float? SpeedUp = null,
    float? SpeedDown = null,
    NumericsVector2? Filtering = null,
    Scene3DAssetRef? WeightTextureMask = null,
    int? LuminanceSource = null,
    bool? HistogramUseCurveRemapping = null,
    bool? CenterAroundExposureTarget = null)
{
    public bool HasAnyOverride =>
        IsAutoExposure.HasValue || MinLuminance.HasValue || MaxLuminance.HasValue || KeyValue.HasValue
        || AdaptationMode.HasValue || SpeedUp.HasValue || SpeedDown.HasValue || Filtering.HasValue
        || WeightTextureMask.HasValue || LuminanceSource.HasValue
        || HistogramUseCurveRemapping.HasValue || CenterAroundExposureTarget.HasValue;
}

public readonly record struct Scene3DScreenSpaceReflectionState(
    bool Enabled,
    int Algorithm,
    float MinSmoothness,
    float SmoothnessFadeStart,
    int MaxRaySteps,
    float ScreenFadeDistance,
    float ObjectThickness,
    float MaxRayDistance,
    float Intensity,
    bool ReflectSky = true)
{
    public static Scene3DScreenSpaceReflectionState Default => new(false, 0, 0.5f, 0.6f, 32, 0.1f, 0.05f, 30f, 1f, true);
    public bool IsActive => Enabled && float.IsFinite(Intensity) && Intensity > 0f && MaxRaySteps > 0;
}

public sealed record Scene3DScreenSpaceReflectionOverride(
    bool? Enabled = null,
    int? Algorithm = null,
    float? MinSmoothness = null,
    float? SmoothnessFadeStart = null,
    int? MaxRaySteps = null,
    float? ScreenFadeDistance = null,
    float? ObjectThickness = null,
    float? MaxRayDistance = null,
    float? Intensity = null,
    bool? ReflectSky = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue || Algorithm.HasValue || MinSmoothness.HasValue || SmoothnessFadeStart.HasValue
        || MaxRaySteps.HasValue || ScreenFadeDistance.HasValue || ObjectThickness.HasValue
        || MaxRayDistance.HasValue || Intensity.HasValue || ReflectSky.HasValue;
}

public readonly record struct Scene3DAmbientOcclusionState(
    bool Enabled,
    int Mode,
    float Intensity,
    float DirectLightingStrength,
    float Radius,
    float SpecularOcclusion,
    int StepCount,
    int MaximumRadiusInPixels,
    float ThicknessModifier,
    NumericsVector3 ColorLinear,
    int Quality = 1,
    int Source = 0,
    bool Downsample = true)
{
    public static Scene3DAmbientOcclusionState Default => new(false, 0, 0f, 0f, 0.5f, 0.5f, 6, 40, 1f, NumericsVector3.Zero);
    public bool IsActive => Enabled && float.IsFinite(Intensity) && Intensity > 0f;
}

public sealed record Scene3DAmbientOcclusionOverride(
    bool? Enabled = null,
    int? Mode = null,
    float? Intensity = null,
    float? DirectLightingStrength = null,
    float? Radius = null,
    float? SpecularOcclusion = null,
    int? StepCount = null,
    int? MaximumRadiusInPixels = null,
    float? ThicknessModifier = null,
    NumericsVector3? ColorLinear = null,
    int? Quality = null,
    int? Source = null,
    bool? Downsample = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue || Mode.HasValue || Intensity.HasValue || DirectLightingStrength.HasValue
        || Radius.HasValue || SpecularOcclusion.HasValue || StepCount.HasValue
        || MaximumRadiusInPixels.HasValue || ThicknessModifier.HasValue || ColorLinear.HasValue
        || Quality.HasValue || Source.HasValue || Downsample.HasValue;
}

public readonly record struct Scene3DFogState(
    bool Enabled,
    bool EnableVolumetricFog,
    bool ExcludeSkybox,
    int ColorMode,
    NumericsVector3 ColorLinear,
    NumericsVector3 TintLinear,
    float MaxFogDistance,
    float BaseHeight,
    float MaximumHeight,
    float MeanFreePath,
    NumericsVector3 AlbedoLinear,
    float Anisotropy,
    float DepthExtent,
    float SliceDistributionUniformity,
    float GlobalLightProbeDimmer)
{
    public static Scene3DFogState Default => new(
        false, false, false, 1, new NumericsVector3(0.5f), NumericsVector3.One,
        5000f, 0f, 50f, 400f, NumericsVector3.One, 0f, 64f, 0.75f, 1f);
}

public sealed record Scene3DFogOverride(
    bool? Enabled = null,
    bool? EnableVolumetricFog = null,
    bool? ExcludeSkybox = null,
    int? ColorMode = null,
    NumericsVector3? ColorLinear = null,
    NumericsVector3? TintLinear = null,
    float? MaxFogDistance = null,
    float? BaseHeight = null,
    float? MaximumHeight = null,
    float? MeanFreePath = null,
    NumericsVector3? AlbedoLinear = null,
    float? Anisotropy = null,
    float? DepthExtent = null,
    float? SliceDistributionUniformity = null,
    float? GlobalLightProbeDimmer = null)
{
    public bool HasAnyOverride =>
        Enabled.HasValue || EnableVolumetricFog.HasValue || ExcludeSkybox.HasValue || ColorMode.HasValue
        || ColorLinear.HasValue || TintLinear.HasValue || MaxFogDistance.HasValue || BaseHeight.HasValue
        || MaximumHeight.HasValue || MeanFreePath.HasValue || AlbedoLinear.HasValue || Anisotropy.HasValue
        || DepthExtent.HasValue || SliceDistributionUniformity.HasValue || GlobalLightProbeDimmer.HasValue;
}

public sealed record Scene3DPlanarProbeInfo(
    string Name,
    NumericsVector3 PlaneOriginUnity,
    NumericsVector3 PlaneNormalUnity,
    NumericsVector3 PlaneRightUnity,
    NumericsVector3 PlaneForwardUnity,
    NumericsVector2 HalfExtents,
    float PlaneThickness = 0.25f,
    float ClipPlaneOffset = 0.01f,
    int Resolution = 256,
    float Intensity = 1f,
    float Weight = 1f,
    float BlendDistance = 0.25f,
    uint LightLayerMask = uint.MaxValue,
    bool IsEnabled = true,
    string SourceFileName = "",
    long GameObjectPathId = 0);

public sealed record Scene3DLocalVolumetricFogInfo(
    string Name,
    string SourceFileName,
    long GameObjectPathId,
    NumericsVector3 WorldPositionUnity,
    System.Numerics.Quaternion WorldRotationUnity,
    NumericsVector3 Size,
    NumericsVector3 AlbedoLinear,
    float MeanFreePath,
    float Anisotropy,
    Scene3DAssetRef TextureMask = default,
    NumericsVector3 TextureScrollingSpeed = default,
    NumericsVector3 TextureTiling = default,
    float BlendDistance = 0f,
    NumericsVector3 PositiveFade = default,
    NumericsVector3 NegativeFade = default,
    bool InvertFade = false,
    float DistanceFadeStart = 10000f,
    float DistanceFadeEnd = 10000f,
    bool IsEnabled = true,
    float Priority = 0f)
{
    public int BlendingMode { get; init; } = 1;
    public int FalloffMode { get; init; }
}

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
    int FullScreenPassIndex = 0,
    int StencilCompareFunction = 8,
    int StencilPassOp = 0,
    int StencilFailOp = 0,
    int StencilZFailOp = 0,
    byte StencilReadMask = 255,
    byte StencilWriteMask = 255);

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
    public float SoftKnee { get; init; } = 0.5f;
    public float Diffusion { get; init; } = 7f;
    public float AnamorphicRatio { get; init; }
    public bool FastMode { get; init; }
    public bool HighQualityFiltering { get; init; }
    public Scene3DAssetRef DirtTexture { get; init; }
    public float DirtIntensity { get; init; }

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
    public int Mode { get; init; }
    public float Roundness { get; init; } = 1f;
    public float Opacity { get; init; } = 1f;
    public Scene3DAssetRef MaskTexture { get; init; }

    internal bool IsActive => Enabled && (Mode == 1 ? Opacity > 0f && MaskTexture.IsValid : Intensity > 0f);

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
    public static readonly NumericsVector4 NeutralTrackball = new(1f, 1f, 1f, 0f);
    public static Scene3DUrpShadowsMidtonesHighlightsState Default =>
        new(NeutralTrackball, NeutralTrackball, NeutralTrackball, 0f, 0.3f, 0.55f, 1f);
}

public sealed record Scene3DUrpBloomOverride(
    bool? Enabled = null,
    float? Threshold = null,
    float? Intensity = null,
    float? Scatter = null,
    float? Clamp = null,
    NumericsVector3? TintLinear = null)
{
    public float? SoftKnee { get; init; }
    public float? Diffusion { get; init; }
    public float? AnamorphicRatio { get; init; }
    public bool? FastMode { get; init; }
    public bool? HighQualityFiltering { get; init; }
    public Scene3DAssetRef? DirtTexture { get; init; }
    public float? DirtIntensity { get; init; }

    public bool HasAnyOverride =>
        Enabled.HasValue
        || Threshold.HasValue
        || Intensity.HasValue
        || Scatter.HasValue
        || Clamp.HasValue
        || TintLinear.HasValue
        || SoftKnee.HasValue
        || Diffusion.HasValue
        || AnamorphicRatio.HasValue
        || FastMode.HasValue
        || HighQualityFiltering.HasValue
        || DirtTexture.HasValue
        || DirtIntensity.HasValue;
}

public sealed record Scene3DUrpVignetteOverride(
    bool? Enabled = null,
    NumericsVector3? ColorLinear = null,
    NumericsVector2? Center = null,
    float? Intensity = null,
    float? Smoothness = null,
    bool? Rounded = null)
{
    public int? Mode { get; init; }
    public float? Roundness { get; init; }
    public float? Opacity { get; init; }
    public Scene3DAssetRef? MaskTexture { get; init; }

    public bool HasAnyOverride =>
        Enabled.HasValue
        || ColorLinear.HasValue
        || Center.HasValue
        || Intensity.HasValue
        || Smoothness.HasValue
        || Rounded.HasValue
        || Mode.HasValue
        || Roundness.HasValue
        || Opacity.HasValue
        || MaskTexture.HasValue;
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
    public Scene3DChannelMixerState? ChannelMixerState { get; init; }
    public Scene3DColorCurvesState? ColorCurvesState { get; init; }
    public Scene3DColorLookupState? ColorLookupState { get; init; }
    public Scene3DSplitToningState? SplitToningState { get; init; }
    public Scene3DPaniniProjectionState? PaniniProjectionState { get; init; }
    public Scene3DTonemappingCustomParams? TonemappingCustom { get; init; }
    public Scene3DExposureState? ExposureState { get; init; }
    public Scene3DDofState? DepthOfFieldState { get; init; }
    public Scene3DMotionBlurState? MotionBlurState { get; init; }
    public Scene3DChromaticAberrationState? ChromaticAberrationState { get; init; }
    public Scene3DLensDistortionState? LensDistortionState { get; init; }
    public Scene3DFilmGrainState? FilmGrainState { get; init; }
    public Scene3DScreenSpaceReflectionState? ScreenSpaceReflectionState { get; init; }
    public Scene3DAmbientOcclusionState? AmbientOcclusionState { get; init; }
    public Scene3DFogState? FogState { get; init; }
    public bool StopNaN { get; init; }
    public bool Dithering { get; init; }

    public bool HasExtendedPostFx =>
        ColorFilterOverride.HasValue
        || MathF.Abs(HueShift) > 1e-4f
        || (BloomState is { Enabled: true, Intensity: > 1e-5f })
        || Vignette.IsActive
        || WhiteBalanceState.HasValue
        || LiftGammaGainState.HasValue
        || ShadowsMidtonesHighlightsState.HasValue
        || ChannelMixerState is { IsIdentity: false }
        || ColorCurvesState is { HasAnyCurve: true }
        || ColorLookupState is { IsActive: true }
        || SplitToningState is { IsActive: true }
        || PaniniProjectionState is { IsActive: true }
        || Tonemapping is Scene3DTonemapping.Custom or Scene3DTonemapping.External
        || ExposureState is { IsAutoExposure: true }
        || DepthOfFieldState is { IsActive: true }
        || MotionBlurState is { IsActive: true }
        || ChromaticAberrationState is { IsActive: true }
        || LensDistortionState is { IsActive: true }
        || FilmGrainState is { IsActive: true }
        || ScreenSpaceReflectionState is { IsActive: true }
        || AmbientOcclusionState is { IsActive: true }
        || FogState is { Enabled: true }
        || StopNaN
        || Dithering;

    // Mode zero belongs to the inspection camera. URP None/Neutral/Aces occupy 1..3 (LDR) and 4..6 (HDR); Custom/External occupy 7..8 (LDR) and 9..10 (HDR).
    public System.Numerics.Vector4 ShaderParameters
    {
        get
        {
            float mode = Tonemapping switch
            {
                Scene3DTonemapping.Custom => HdrGrading ? 9f : 7f,
                Scene3DTonemapping.External => HdrGrading ? 10f : 8f,
                _ => 1 + (int)Tonemapping + (HdrGrading ? 3 : 0)
            };
            return new(MathF.Pow(2f, PostExposure), 1f + Contrast / 100f, 1f + Saturation / 100f, mode);
        }
    }
}

public readonly record struct Scene3DVolumeCollider(System.Numerics.Vector3 Center,
    System.Numerics.Quaternion Rotation, System.Numerics.Vector3 Extents, float Radius)
{
    internal static float VolumeWeight(bool global, float weight, float blendDistance,
        IReadOnlyList<Scene3DVolumeCollider>? colliders, NumericsVector3 position)
    {
        if (!float.IsFinite(weight) || weight <= 0f) return 0f;
        weight = Math.Min(weight, 1f);
        if (global) return weight;
        if (colliders is not { Count: > 0 }) return 0f;

        float nearestSquared = float.PositiveInfinity;
        for (int i = 0; i < colliders.Count; i++)
        {
            float squared = colliders[i].DistanceSquared(position);
            if (squared <= 0f) return weight;
            if (squared < nearestSquared) nearestSquared = squared;
        }

        // Unity's VolumeManager interpolates the squared closest-point distance.
        if (!float.IsFinite(blendDistance) || blendDistance <= 0f) return 0f;
        float blendSquared = blendDistance * blendDistance;
        return nearestSquared < blendSquared ? weight * (1f - nearestSquared / blendSquared) : 0f;
    }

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
    public float Priority { get; init; }
    public bool IsGlobal { get; init; } = Colliders == null;
    public Scene3DGroupMembership[] Groups { get; init; } = [];
    public NumericsVector3? ColorFilter { get; init; }
    public float? HueShift { get; init; }
    public Scene3DUrpBloomOverride? Bloom { get; init; }
    public Scene3DUrpVignetteOverride? Vignette { get; init; }
    public Scene3DUrpWhiteBalanceOverride? WhiteBalance { get; init; }
    public Scene3DUrpLiftGammaGainOverride? LiftGammaGain { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights { get; init; }
    public Scene3DChannelMixerOverride? ChannelMixer { get; init; }
    public Scene3DColorCurvesOverride? ColorCurves { get; init; }
    public Scene3DColorLookupOverride? ColorLookup { get; init; }
    public Scene3DSplitToningOverride? SplitToning { get; init; }
    public Scene3DPaniniProjectionOverride? PaniniProjection { get; init; }
    public Scene3DTonemappingCustomParams? TonemappingCustom { get; init; }
    public Scene3DExposureOverride? Exposure { get; init; }
    public Scene3DDofOverride? DepthOfField { get; init; }
    public Scene3DMotionBlurOverride? MotionBlur { get; init; }
    public Scene3DChromaticAberrationOverride? ChromaticAberration { get; init; }
    public Scene3DLensDistortionOverride? LensDistortion { get; init; }
    public Scene3DFilmGrainOverride? FilmGrain { get; init; }
    public Scene3DScreenSpaceReflectionOverride? ScreenSpaceReflection { get; init; }
    public Scene3DAmbientOcclusionOverride? AmbientOcclusion { get; init; }
    public Scene3DFogOverride? Fog { get; init; }
    public bool? StopNaN { get; init; }
    public bool? Dithering { get; init; }

    public bool HasAnyOverride =>
        PostExposure.HasValue
        || Contrast.HasValue
        || Saturation.HasValue
        || Tonemapping.HasValue
        || TonemappingCustom.HasValue
        || ColorFilter.HasValue
        || HueShift.HasValue
        || Bloom is { HasAnyOverride: true }
        || Vignette is { HasAnyOverride: true }
        || WhiteBalance is { HasAnyOverride: true }
        || LiftGammaGain is { HasAnyOverride: true }
        || ShadowsMidtonesHighlights is { HasAnyOverride: true }
        || ChannelMixer is { HasAnyOverride: true }
        || ColorCurves is { HasAnyOverride: true }
        || ColorLookup is { HasAnyOverride: true }
        || SplitToning is { HasAnyOverride: true }
        || PaniniProjection is { HasAnyOverride: true }
        || Exposure is { HasAnyOverride: true }
        || DepthOfField is { HasAnyOverride: true }
        || MotionBlur is { HasAnyOverride: true }
        || ChromaticAberration is { HasAnyOverride: true }
        || LensDistortion is { HasAnyOverride: true }
        || FilmGrain is { HasAnyOverride: true }
        || ScreenSpaceReflection is { HasAnyOverride: true }
        || AmbientOcclusion is { HasAnyOverride: true }
        || Fog is { HasAnyOverride: true }
        || StopNaN.HasValue
        || Dithering.HasValue;
}

public sealed record Scene3DCameraVolumeStack(bool HdrGrading, Scene3DCameraGrading? InspectionGrading,
    IReadOnlyList<Scene3DColorVolume> Volumes)
{
    public Scene3DColorVolume? DefaultProfile { get; init; }
    public string? PipelineFamilyName { get; init; }
    public int PipelineMajorVersion { get; init; }
    public int PipelineMinorVersion { get; init; }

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
        Scene3DTonemappingCustomParams? tonemappingCustom = null;
        var colorFilter = NumericsVector3.One;
        float hueShift = 0f;

        var bloom = Scene3DUrpBloomState.Default;
        var vignette = Scene3DUrpVignetteState.Default;
        var whiteBalance = Scene3DUrpWhiteBalanceState.Default;
        var lgg = Scene3DUrpLiftGammaGainState.Default;
        var smh = Scene3DUrpShadowsMidtonesHighlightsState.Default;
        var channelMixer = Scene3DChannelMixerState.Default;
        var colorCurves = Scene3DColorCurvesState.Default;
        var colorLookup = Scene3DColorLookupState.Default;
        var splitToning = Scene3DSplitToningState.Default;
        var panini = Scene3DPaniniProjectionState.Default;
        var exposure = Scene3DExposureState.Default;
        var dof = Scene3DDofState.Default;
        var motionBlur = Scene3DMotionBlurState.Default;
        var chromatic = Scene3DChromaticAberrationState.Default;
        var lensDistortion = Scene3DLensDistortionState.Default;
        var filmGrain = Scene3DFilmGrainState.Default;
        var ssr = Scene3DScreenSpaceReflectionState.Default;
        var ao = Scene3DAmbientOcclusionState.Default;
        var fog = Scene3DFogState.Default;
        bool stopNaN = camera?.StopNaN ?? false;
        bool dithering = camera?.Hdrp?.Dithering ?? false;

        bool hasColorFilter = false;
        bool hasBloom = false;
        bool hasVignette = false;
        bool hasWhiteBalance = false;
        bool hasLgg = false;
        bool hasSmh = false;
        bool hasChannelMixer = false;
        bool hasColorCurves = false;
        bool hasColorLookup = false;
        bool hasSplitToning = false;
        bool hasPanini = false;
        bool hasExposure = false;
        bool hasDof = false;
        bool hasMotionBlur = false;
        bool hasChromatic = false;
        bool hasLensDistortion = false;
        bool hasFilmGrain = false;
        bool hasSsr = false;
        bool hasAo = false;
        bool hasFog = false;

        if (DefaultProfile is { } defaultVolume)
        {
            ApplyVolume(defaultVolume, 1f);
        }

        int volCount = Volumes.Count;
        bool isSorted = true;
        for (int i = 1; i < volCount; i++)
        {
            if (Volumes[i].Priority < Volumes[i - 1].Priority)
            {
                isSorted = false;
                break;
            }
        }

        if (isSorted)
        {
            for (int i = 0; i < volCount; i++)
            {
                ApplyVolumeWithSpatialWeight(Volumes[i], position, grading.Value.LayerMask, selections);
            }
        }
        else
        {
            Span<int> order = volCount <= 64 ? stackalloc int[volCount] : new int[volCount];
            for (int i = 0; i < volCount; i++) order[i] = i;
            for (int i = 1; i < volCount; i++)
            {
                int key = order[i];
                float keyPriority = Volumes[key].Priority;
                int j = i - 1;
                while (j >= 0 && Volumes[order[j]].Priority > keyPriority)
                {
                    order[j + 1] = order[j];
                    j--;
                }
                order[j + 1] = key;
            }
            for (int i = 0; i < volCount; i++)
            {
                ApplyVolumeWithSpatialWeight(Volumes[order[i]], position, grading.Value.LayerMask, selections);
            }
        }

        return new Scene3DCameraColor(postExposure, contrast, saturation, tonemapping, HdrGrading)
        {
            ColorFilterOverride = hasColorFilter ? colorFilter : null,
            HueShift = hueShift,
            BloomState = hasBloom ? bloom : null,
            VignetteState = hasVignette ? vignette : null,
            WhiteBalanceState = hasWhiteBalance ? whiteBalance : null,
            LiftGammaGainState = hasLgg ? lgg : null,
            ShadowsMidtonesHighlightsState = hasSmh ? smh : null,
            ChannelMixerState = hasChannelMixer ? channelMixer : null,
            ColorCurvesState = hasColorCurves ? colorCurves : null,
            ColorLookupState = hasColorLookup ? colorLookup : null,
            SplitToningState = hasSplitToning ? splitToning : null,
            PaniniProjectionState = hasPanini ? panini : null,
            TonemappingCustom = tonemappingCustom,
            ExposureState = hasExposure ? exposure : null,
            DepthOfFieldState = hasDof ? dof : null,
            MotionBlurState = hasMotionBlur ? motionBlur : null,
            ChromaticAberrationState = hasChromatic ? chromatic : null,
            LensDistortionState = hasLensDistortion ? lensDistortion : null,
            FilmGrainState = hasFilmGrain ? filmGrain : null,
            ScreenSpaceReflectionState = hasSsr ? ssr : null,
            AmbientOcclusionState = hasAo ? ao : null,
            FogState = hasFog ? fog : null,
            StopNaN = stopNaN,
            Dithering = dithering
        };

        void ApplyVolumeWithSpatialWeight(Scene3DColorVolume volume, NumericsVector3 pos, uint layerMask, ReadOnlySpan<int> sel)
        {
            if ((uint)volume.Layer >= 32u || (layerMask & (1u << volume.Layer)) == 0) return;
            if (!Scene3DGroupMembership.IsActive(volume.Groups, sel)) return;
            float weight = Scene3DVolumeCollider.VolumeWeight(volume.IsGlobal, volume.Weight,
                volume.BlendDistance, volume.Colliders, pos);
            if (weight <= 0f) return;
            ApplyVolume(volume, weight);
        }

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
            if (volume.TonemappingCustom is { } tmc)
            {
                var prev = tonemappingCustom ?? Scene3DTonemappingCustomParams.Default;
                var nextLut = weight > 0f
                    ? (tmc.LutTextureOverride.HasValue
                        ? tmc.LutTextureOverride.Value
                        : (tmc.LutTexture.IsValid ? tmc.LutTexture : prev.LutTexture))
                    : prev.LutTexture;
                tonemappingCustom = new Scene3DTonemappingCustomParams(
                    LerpFinite(prev.ToeStrength, tmc.ToeStrength, weight),
                    LerpFinite(prev.ToeLength, tmc.ToeLength, weight),
                    LerpFinite(prev.ShoulderStrength, tmc.ShoulderStrength, weight),
                    LerpFinite(prev.ShoulderLength, tmc.ShoulderLength, weight),
                    LerpFinite(prev.ShoulderAngle, tmc.ShoulderAngle, weight),
                    LerpFinite(prev.Gamma, tmc.Gamma, weight),
                    nextLut,
                    LerpFinite(prev.LutContribution, tmc.LutContribution, weight))
                {
                    LutTextureOverride = tmc.LutTextureOverride.HasValue ? tmc.LutTextureOverride : prev.LutTextureOverride
                };
            }
            if (volume.ColorFilter is { } cf)
            {
                colorFilter = NumericsVector3.Lerp(colorFilter, SanitizeVec3(cf, colorFilter), weight);
                hasColorFilter = true;
            }
            if (volume.HueShift is { } hs && float.IsFinite(hs))
                hueShift = float.Lerp(hueShift, hs, weight);

            if (volume.Bloom is { HasAnyOverride: true } b)
            {
                bool enabled = b.Enabled ?? (b.Intensity is > 0f || bloom.Enabled);
                float threshold = b.Threshold is { } bt && float.IsFinite(bt) ? float.Lerp(bloom.Threshold, bt, weight) : bloom.Threshold;
                float intensity = b.Intensity is { } bi && float.IsFinite(bi) ? float.Lerp(bloom.Intensity, bi, weight) : bloom.Intensity;
                float scatter = b.Scatter is { } bs && float.IsFinite(bs) ? float.Lerp(bloom.Scatter, bs, weight) : bloom.Scatter;
                float clamp = b.Clamp is { } bc && float.IsFinite(bc) ? float.Lerp(bloom.Clamp, bc, weight) : bloom.Clamp;
                var tint = b.TintLinear is { } btl ? NumericsVector3.Lerp(bloom.TintLinear, SanitizeVec3(btl, bloom.TintLinear), weight) : bloom.TintLinear;
                float softKnee = b.SoftKnee is { } bsk && float.IsFinite(bsk) ? float.Lerp(bloom.SoftKnee, bsk, weight) : bloom.SoftKnee;
                float diffusion = b.Diffusion is { } bd && float.IsFinite(bd) ? float.Lerp(bloom.Diffusion, bd, weight) : bloom.Diffusion;
                float anamorphic = b.AnamorphicRatio is { } ba && float.IsFinite(ba) ? float.Lerp(bloom.AnamorphicRatio, ba, weight) : bloom.AnamorphicRatio;
                bool fastMode = b.FastMode.HasValue ? b.FastMode.Value : bloom.FastMode;
                bool hq = b.HighQualityFiltering.HasValue ? b.HighQualityFiltering.Value : bloom.HighQualityFiltering;
                var dirtTex = b.DirtTexture.HasValue ? b.DirtTexture.Value : bloom.DirtTexture;
                float dirtInt = b.DirtIntensity is { } bdi && float.IsFinite(bdi) ? float.Lerp(bloom.DirtIntensity, bdi, weight) : bloom.DirtIntensity;
                bloom = new Scene3DUrpBloomState(enabled, threshold, intensity, scatter, clamp, tint)
                {
                    SoftKnee = softKnee,
                    Diffusion = diffusion,
                    AnamorphicRatio = anamorphic,
                    FastMode = fastMode,
                    HighQualityFiltering = hq,
                    DirtTexture = dirtTex,
                    DirtIntensity = dirtInt
                };
                hasBloom = true;
            }

            if (volume.Vignette is { HasAnyOverride: true } v)
            {
                var color = v.ColorLinear is { } vc ? NumericsVector3.Lerp(vignette.ColorLinear, SanitizeVec3(vc, vignette.ColorLinear), weight) : vignette.ColorLinear;
                var center = v.Center is { } vctr ? NumericsVector2.Lerp(vignette.Center, SanitizeVec2(vctr, vignette.Center), weight) : vignette.Center;
                float intensity = v.Intensity is { } vi && float.IsFinite(vi) ? float.Lerp(vignette.Intensity, vi, weight) : vignette.Intensity;
                float smoothness = v.Smoothness is { } vs && float.IsFinite(vs) ? float.Lerp(vignette.Smoothness, vs, weight) : vignette.Smoothness;
                bool rounded = v.Rounded.HasValue ? v.Rounded.Value : vignette.Rounded;
                int mode = v.Mode.HasValue ? v.Mode.Value : vignette.Mode;
                float roundness = v.Roundness is { } vr && float.IsFinite(vr) ? float.Lerp(vignette.Roundness, vr, weight) : vignette.Roundness;
                float opacity = v.Opacity is { } vo && float.IsFinite(vo) ? float.Lerp(vignette.Opacity, vo, weight) : vignette.Opacity;
                var maskTex = v.MaskTexture.HasValue ? v.MaskTexture.Value : vignette.MaskTexture;
                bool enabled = v.Enabled ?? (mode == 1 ? opacity > 0f && maskTex.IsValid : intensity > 0f);
                vignette = new Scene3DUrpVignetteState(enabled, color, center, intensity, smoothness, rounded)
                {
                    Mode = mode,
                    Roundness = roundness,
                    Opacity = opacity,
                    MaskTexture = maskTex
                };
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

            if (volume.ChannelMixer is { HasAnyOverride: true } cm)
            {
                var rOut = new NumericsVector3(
                    LerpOptionalFinite(channelMixer.RedOut.X, cm.RedOutRedIn, weight),
                    LerpOptionalFinite(channelMixer.RedOut.Y, cm.RedOutGreenIn, weight),
                    LerpOptionalFinite(channelMixer.RedOut.Z, cm.RedOutBlueIn, weight));
                var gOut = new NumericsVector3(
                    LerpOptionalFinite(channelMixer.GreenOut.X, cm.GreenOutRedIn, weight),
                    LerpOptionalFinite(channelMixer.GreenOut.Y, cm.GreenOutGreenIn, weight),
                    LerpOptionalFinite(channelMixer.GreenOut.Z, cm.GreenOutBlueIn, weight));
                var bOut = new NumericsVector3(
                    LerpOptionalFinite(channelMixer.BlueOut.X, cm.BlueOutRedIn, weight),
                    LerpOptionalFinite(channelMixer.BlueOut.Y, cm.BlueOutGreenIn, weight),
                    LerpOptionalFinite(channelMixer.BlueOut.Z, cm.BlueOutBlueIn, weight));
                channelMixer = new Scene3DChannelMixerState(rOut, gOut, bOut);
                hasChannelMixer = true;
            }

            if (volume.ColorCurves is { HasAnyOverride: true } cc)
            {
                colorCurves = new Scene3DColorCurvesState(
                    cc.Master != null ? Scene3DColorCurve.Lerp(colorCurves.Master ?? Scene3DColorCurve.IdentityLinear, cc.Master, weight) : colorCurves.Master,
                    cc.Red != null ? Scene3DColorCurve.Lerp(colorCurves.Red ?? Scene3DColorCurve.IdentityLinear, cc.Red, weight) : colorCurves.Red,
                    cc.Green != null ? Scene3DColorCurve.Lerp(colorCurves.Green ?? Scene3DColorCurve.IdentityLinear, cc.Green, weight) : colorCurves.Green,
                    cc.Blue != null ? Scene3DColorCurve.Lerp(colorCurves.Blue ?? Scene3DColorCurve.IdentityLinear, cc.Blue, weight) : colorCurves.Blue,
                    cc.HueVsHue != null ? Scene3DColorCurve.Lerp(colorCurves.HueVsHue ?? Scene3DColorCurve.IdentityHueSat, cc.HueVsHue, weight) : colorCurves.HueVsHue,
                    cc.HueVsSat != null ? Scene3DColorCurve.Lerp(colorCurves.HueVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.HueVsSat, weight) : colorCurves.HueVsSat,
                    cc.SatVsSat != null ? Scene3DColorCurve.Lerp(colorCurves.SatVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.SatVsSat, weight) : colorCurves.SatVsSat,
                    cc.LumVsSat != null ? Scene3DColorCurve.Lerp(colorCurves.LumVsSat ?? Scene3DColorCurve.IdentityHueSat, cc.LumVsSat, weight) : colorCurves.LumVsSat);
                hasColorCurves = true;
            }

            if (volume.ColorLookup is { HasAnyOverride: true } lut)
            {
                colorLookup = new Scene3DColorLookupState(
                    lut.Texture.HasValue ? lut.Texture.Value : colorLookup.Texture,
                    LerpOptionalFinite(colorLookup.Contribution, lut.Contribution, weight),
                    lut.IsLogHdr.HasValue ? lut.IsLogHdr.Value : colorLookup.IsLogHdr,
                    lut.Is3D.HasValue ? lut.Is3D.Value : colorLookup.Is3D);
                hasColorLookup = true;
            }

            if (volume.SplitToning is { HasAnyOverride: true } st)
            {
                splitToning = new Scene3DSplitToningState(
                    st.ShadowsColor is { } ss ? NumericsVector3.Lerp(splitToning.ShadowsColor, SanitizeVec3(ss, splitToning.ShadowsColor), weight) : splitToning.ShadowsColor,
                    st.HighlightsColor is { } hh ? NumericsVector3.Lerp(splitToning.HighlightsColor, SanitizeVec3(hh, splitToning.HighlightsColor), weight) : splitToning.HighlightsColor,
                    LerpOptionalFinite(splitToning.Balance, st.Balance, weight));
                hasSplitToning = true;
            }

            if (volume.PaniniProjection is { HasAnyOverride: true } pp)
            {
                panini = new Scene3DPaniniProjectionState(
                    LerpOptionalFinite(panini.Distance, pp.Distance, weight),
                    LerpOptionalFinite(panini.CropToFit, pp.CropToFit, weight));
                hasPanini = true;
            }

            if (volume.Exposure is { HasAnyOverride: true } ex)
            {
                exposure = new Scene3DExposureState(
                    ex.IsAutoExposure.HasValue ? ex.IsAutoExposure.Value : exposure.IsAutoExposure,
                    LerpOptionalFinite(exposure.MinLuminance, ex.MinLuminance, weight),
                    LerpOptionalFinite(exposure.MaxLuminance, ex.MaxLuminance, weight),
                    LerpOptionalFinite(exposure.KeyValue, ex.KeyValue, weight),
                    ex.AdaptationMode.HasValue ? ex.AdaptationMode.Value : exposure.AdaptationMode,
                    LerpOptionalFinite(exposure.SpeedUp, ex.SpeedUp, weight),
                    LerpOptionalFinite(exposure.SpeedDown, ex.SpeedDown, weight),
                    ex.Filtering is { } f ? NumericsVector2.Lerp(exposure.Filtering, SanitizeVec2(f, exposure.Filtering), weight) : exposure.Filtering,
                    ex.WeightTextureMask.HasValue ? ex.WeightTextureMask.Value : exposure.WeightTextureMask,
                    ex.LuminanceSource.HasValue ? ex.LuminanceSource.Value : exposure.LuminanceSource,
                    ex.HistogramUseCurveRemapping.HasValue ? ex.HistogramUseCurveRemapping.Value : exposure.HistogramUseCurveRemapping,
                    ex.CenterAroundExposureTarget.HasValue ? ex.CenterAroundExposureTarget.Value : exposure.CenterAroundExposureTarget);
                hasExposure = true;
            }

            if (volume.DepthOfField is { HasAnyOverride: true } df)
            {
                dof = new Scene3DDofState(
                    df.Mode.HasValue ? df.Mode.Value : dof.Mode,
                    LerpOptionalFinite(dof.GaussianStart, df.GaussianStart, weight),
                    LerpOptionalFinite(dof.GaussianEnd, df.GaussianEnd, weight),
                    LerpOptionalFinite(dof.GaussianMaxRadius, df.GaussianMaxRadius, weight),
                    LerpOptionalFinite(dof.FocusDistance, df.FocusDistance, weight),
                    LerpOptionalFinite(dof.FocalLength, df.FocalLength, weight),
                    LerpOptionalFinite(dof.Aperture, df.Aperture, weight),
                    LerpOptionalFinite(dof.NearFocusStart, df.NearFocusStart, weight),
                    LerpOptionalFinite(dof.NearFocusEnd, df.NearFocusEnd, weight),
                    LerpOptionalFinite(dof.FarFocusStart, df.FarFocusStart, weight),
                    LerpOptionalFinite(dof.FarFocusEnd, df.FarFocusEnd, weight),
                    LerpOptionalFinite(dof.NearMaxBlur, df.NearMaxBlur, weight),
                    LerpOptionalFinite(dof.FarMaxBlur, df.FarMaxBlur, weight),
                    df.BladeCount.HasValue ? Math.Max(3, (int)float.Lerp(dof.BladeCount, df.BladeCount.Value, weight)) : dof.BladeCount,
                    LerpOptionalFinite(dof.BladeCurvature, df.BladeCurvature, weight),
                    LerpOptionalFinite(dof.BladeRotation, df.BladeRotation, weight),
                    df.HighQualitySampling.HasValue ? df.HighQualitySampling.Value : dof.HighQualitySampling);
                hasDof = true;
            }

            if (volume.MotionBlur is { HasAnyOverride: true } mb)
            {
                motionBlur = new Scene3DMotionBlurState(
                    LerpOptionalFinite(motionBlur.Intensity, mb.Intensity, weight),
                    LerpOptionalFinite(motionBlur.Clamp, mb.Clamp, weight),
                    LerpOptionalFinite(motionBlur.MinimumVelocity, mb.MinimumVelocity, weight),
                    LerpOptionalFinite(motionBlur.MaximumVelocity, mb.MaximumVelocity, weight),
                    LerpOptionalFinite(motionBlur.ShutterAngle, mb.ShutterAngle, weight),
                    mb.Quality.HasValue ? mb.Quality.Value : motionBlur.Quality,
                    mb.SampleCount.HasValue ? Math.Max(1, (int)float.Lerp(motionBlur.SampleCount, mb.SampleCount.Value, weight)) : motionBlur.SampleCount);
                hasMotionBlur = true;
            }

            if (volume.ChromaticAberration is { HasAnyOverride: true } ca)
            {
                chromatic = new Scene3DChromaticAberrationState(
                    LerpOptionalFinite(chromatic.Intensity, ca.Intensity, weight),
                    ca.SpectralLut.HasValue ? ca.SpectralLut.Value : chromatic.SpectralLut,
                    ca.MaxSamples.HasValue ? Math.Max(1, (int)float.Lerp(chromatic.MaxSamples, ca.MaxSamples.Value, weight)) : chromatic.MaxSamples);
                hasChromatic = true;
            }

            if (volume.LensDistortion is { HasAnyOverride: true } ld)
            {
                lensDistortion = new Scene3DLensDistortionState(
                    LerpOptionalFinite(lensDistortion.Intensity, ld.Intensity, weight),
                    LerpOptionalFinite(lensDistortion.XMultiplier, ld.XMultiplier, weight),
                    LerpOptionalFinite(lensDistortion.YMultiplier, ld.YMultiplier, weight),
                    ld.Center is { } lc ? NumericsVector2.Lerp(lensDistortion.Center, SanitizeVec2(lc, lensDistortion.Center), weight) : lensDistortion.Center,
                    LerpOptionalFinite(lensDistortion.Scale, ld.Scale, weight));
                hasLensDistortion = true;
            }

            if (volume.FilmGrain is { HasAnyOverride: true } fg)
            {
                filmGrain = new Scene3DFilmGrainState(
                    fg.LookupType.HasValue ? fg.LookupType.Value : filmGrain.LookupType,
                    LerpOptionalFinite(filmGrain.Intensity, fg.Intensity, weight),
                    LerpOptionalFinite(filmGrain.Response, fg.Response, weight),
                    fg.CustomTexture.HasValue ? fg.CustomTexture.Value : filmGrain.CustomTexture,
                    LerpOptionalFinite(filmGrain.Size, fg.Size, weight),
                    fg.Colored.HasValue ? fg.Colored.Value : filmGrain.Colored);
                hasFilmGrain = true;
            }

            if (volume.ScreenSpaceReflection is { HasAnyOverride: true } sr)
            {
                ssr = new Scene3DScreenSpaceReflectionState(
                    sr.Enabled.HasValue ? sr.Enabled.Value : ssr.Enabled,
                    sr.Algorithm.HasValue ? sr.Algorithm.Value : ssr.Algorithm,
                    LerpOptionalFinite(ssr.MinSmoothness, sr.MinSmoothness, weight),
                    LerpOptionalFinite(ssr.SmoothnessFadeStart, sr.SmoothnessFadeStart, weight),
                    sr.MaxRaySteps.HasValue ? Math.Max(1, (int)float.Lerp(ssr.MaxRaySteps, sr.MaxRaySteps.Value, weight)) : ssr.MaxRaySteps,
                    LerpOptionalFinite(ssr.ScreenFadeDistance, sr.ScreenFadeDistance, weight),
                    LerpOptionalFinite(ssr.ObjectThickness, sr.ObjectThickness, weight),
                    LerpOptionalFinite(ssr.MaxRayDistance, sr.MaxRayDistance, weight),
                    LerpOptionalFinite(ssr.Intensity, sr.Intensity, weight),
                    sr.ReflectSky.HasValue ? sr.ReflectSky.Value : ssr.ReflectSky);
                hasSsr = true;
            }

            if (volume.AmbientOcclusion is { HasAnyOverride: true } aoo)
            {
                ao = new Scene3DAmbientOcclusionState(
                    aoo.Enabled.HasValue ? aoo.Enabled.Value : ao.Enabled,
                    aoo.Mode.HasValue ? aoo.Mode.Value : ao.Mode,
                    LerpOptionalFinite(ao.Intensity, aoo.Intensity, weight),
                    LerpOptionalFinite(ao.DirectLightingStrength, aoo.DirectLightingStrength, weight),
                    LerpOptionalFinite(ao.Radius, aoo.Radius, weight),
                    LerpOptionalFinite(ao.SpecularOcclusion, aoo.SpecularOcclusion, weight),
                    aoo.StepCount.HasValue ? Math.Max(1, (int)float.Lerp(ao.StepCount, aoo.StepCount.Value, weight)) : ao.StepCount,
                    aoo.MaximumRadiusInPixels.HasValue ? Math.Max(1, (int)float.Lerp(ao.MaximumRadiusInPixels, aoo.MaximumRadiusInPixels.Value, weight)) : ao.MaximumRadiusInPixels,
                    LerpOptionalFinite(ao.ThicknessModifier, aoo.ThicknessModifier, weight),
                    aoo.ColorLinear is { } aoc ? NumericsVector3.Lerp(ao.ColorLinear, SanitizeVec3(aoc, ao.ColorLinear), weight) : ao.ColorLinear,
                    aoo.Quality.HasValue ? aoo.Quality.Value : ao.Quality,
                    aoo.Source.HasValue ? aoo.Source.Value : ao.Source,
                    aoo.Downsample.HasValue ? aoo.Downsample.Value : ao.Downsample);
                hasAo = true;
            }

            if (volume.Fog is { HasAnyOverride: true } fg2)
            {
                fog = new Scene3DFogState(
                    fg2.Enabled.HasValue ? fg2.Enabled.Value : fog.Enabled,
                    fg2.EnableVolumetricFog.HasValue ? fg2.EnableVolumetricFog.Value : fog.EnableVolumetricFog,
                    fg2.ExcludeSkybox.HasValue ? fg2.ExcludeSkybox.Value : fog.ExcludeSkybox,
                    fg2.ColorMode.HasValue ? fg2.ColorMode.Value : fog.ColorMode,
                    fg2.ColorLinear is { } fc ? NumericsVector3.Lerp(fog.ColorLinear, SanitizeVec3(fc, fog.ColorLinear), weight) : fog.ColorLinear,
                    fg2.TintLinear is { } ft ? NumericsVector3.Lerp(fog.TintLinear, SanitizeVec3(ft, fog.TintLinear), weight) : fog.TintLinear,
                    LerpOptionalFinite(fog.MaxFogDistance, fg2.MaxFogDistance, weight),
                    LerpOptionalFinite(fog.BaseHeight, fg2.BaseHeight, weight),
                    LerpOptionalFinite(fog.MaximumHeight, fg2.MaximumHeight, weight),
                    LerpOptionalFinite(fog.MeanFreePath, fg2.MeanFreePath, weight),
                    fg2.AlbedoLinear is { } fa ? NumericsVector3.Lerp(fog.AlbedoLinear, SanitizeVec3(fa, fog.AlbedoLinear), weight) : fog.AlbedoLinear,
                    LerpOptionalFinite(fog.Anisotropy, fg2.Anisotropy, weight),
                    LerpOptionalFinite(fog.DepthExtent, fg2.DepthExtent, weight),
                    LerpOptionalFinite(fog.SliceDistributionUniformity, fg2.SliceDistributionUniformity, weight),
                    LerpOptionalFinite(fog.GlobalLightProbeDimmer, fg2.GlobalLightProbeDimmer, weight));
                hasFog = true;
            }

            if (volume.StopNaN.HasValue)
                stopNaN = volume.StopNaN.Value;
            if (volume.Dithering.HasValue)
                dithering = volume.Dithering.Value;
        }

        static float LerpFinite(float current, float target, float w) =>
            float.IsFinite(target) ? float.Lerp(current, target, w) : current;

        static float LerpOptionalFinite(float current, float? target, float w) =>
            target is { } v && float.IsFinite(v) ? float.Lerp(current, v, w) : current;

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
    public Scene3DAssetRef? WeightTextureMask { get; init; }
    public int? LuminanceSource { get; init; }
    public bool? HistogramUseCurveRemapping { get; init; }
    public bool? CenterAroundExposureTarget { get; init; }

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
        || LimitMaxCurveMap is { Count: > 0 }
        || WeightTextureMask.HasValue
        || LuminanceSource.HasValue
        || HistogramUseCurveRemapping.HasValue
        || CenterAroundExposureTarget.HasValue;
}

public sealed record Scene3DHdrpTonemappingOverride(
    Scene3DHdrpTonemappingMode? Mode = null)
{
    public Scene3DTonemappingCustomParams? CustomParams { get; init; }
    public bool HasAnyOverride => Mode.HasValue || CustomParams.HasValue;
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
    public System.Numerics.Vector3? AlbedoLinear { get; init; }
    public float? Anisotropy { get; init; }
    public float? DepthExtent { get; init; }
    public float? SliceDistributionUniformity { get; init; }
    public float? GlobalLightProbeDimmer { get; init; }

    public int? FogControlMode { get; init; }
    public float? ScreenResolutionPercentage { get; init; }
    public int? VolumeSliceCount { get; init; }
    public float? VolumetricFogBudget { get; init; }
    public float? ResolutionDepthRatio { get; init; }
    public bool? DirectionalLightsOnly { get; init; }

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
        || EnableVolumetricFog.HasValue
        || AlbedoLinear.HasValue
        || Anisotropy.HasValue
        || DepthExtent.HasValue
        || SliceDistributionUniformity.HasValue
        || GlobalLightProbeDimmer.HasValue
        || FogControlMode.HasValue || ScreenResolutionPercentage.HasValue || VolumeSliceCount.HasValue
        || VolumetricFogBudget.HasValue || ResolutionDepthRatio.HasValue || DirectionalLightsOnly.HasValue;
}

public sealed record Scene3DHdrpBloomOverride(
    float? Threshold = null,
    float? Intensity = null,
    float? Scatter = null,
    System.Numerics.Vector3? TintLinear = null,
    float? DirtIntensity = null)
{
    public Scene3DAssetRef? DirtTexture { get; init; }
    public bool? HighQualityFiltering { get; init; }
    public float? SoftKnee { get; init; }
    public float? Diffusion { get; init; }
    public float? AnamorphicRatio { get; init; }

    public bool HasAnyOverride =>
        Threshold.HasValue
        || Intensity.HasValue
        || Scatter.HasValue
        || TintLinear.HasValue
        || DirtIntensity.HasValue
        || DirtTexture.HasValue
        || HighQualityFiltering.HasValue
        || SoftKnee.HasValue
        || Diffusion.HasValue
        || AnamorphicRatio.HasValue;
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
    public Scene3DAssetRef? MaskTexture { get; init; }

    public bool HasAnyOverride =>
        Mode.HasValue
        || ColorLinear.HasValue
        || Center.HasValue
        || Intensity.HasValue
        || Smoothness.HasValue
        || Roundness.HasValue
        || Rounded.HasValue
        || Opacity.HasValue
        || MaskTexture.HasValue;
}

public sealed record Scene3DHdrpAoOverride(
    float? Intensity = null,
    float? DirectLightingStrength = null,
    float? Radius = null,
    float? SpecularOcclusion = null,
    int? StepCount = null,
    int? MaximumRadiusInPixels = null)
{
    public int? Source { get; init; }
    public bool? Downsample { get; init; }
    public int? Quality { get; init; }
    public bool? UseGtao { get; init; }

    public bool HasAnyOverride =>
        Intensity.HasValue
        || DirectLightingStrength.HasValue
        || Radius.HasValue
        || SpecularOcclusion.HasValue
        || StepCount.HasValue
        || MaximumRadiusInPixels.HasValue
        || Source.HasValue
        || Downsample.HasValue
        || Quality.HasValue
        || UseGtao.HasValue;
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
    internal float? MaxRayDistance { get; init; }
    internal float? Intensity { get; init; }
    internal bool? ReflectSky { get; init; }
    public bool HasAnyOverride =>
        Enabled.HasValue
        || Algorithm.HasValue
        || MinSmoothness.HasValue
        || SmoothnessFadeStart.HasValue
        || MaxRaySteps.HasValue
        || ScreenFadeDistance.HasValue
        || ObjectThickness.HasValue
        || MaxRayDistance.HasValue
        || Intensity.HasValue
        || ReflectSky.HasValue;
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
    internal bool? StopNaN { get; init; }
    internal bool? Dithering { get; init; }
    public Scene3DUrpWhiteBalanceOverride? WhiteBalance { get; init; }
    public Scene3DUrpLiftGammaGainOverride? LiftGammaGain { get; init; }
    public Scene3DUrpShadowsMidtonesHighlightsOverride? ShadowsMidtonesHighlights { get; init; }
    public Scene3DHdrpSsrOverride? ScreenSpaceReflection { get; init; }
    public Scene3DHdrpMicroShadowsOverride? MicroShadows { get; init; }
    public Scene3DHdrpGlobalIlluminationOverride? GlobalIllumination { get; init; }
    public Scene3DColorCurvesOverride? ColorCurves { get; init; }
    public Scene3DChannelMixerOverride? ChannelMixer { get; init; }
    public Scene3DColorLookupOverride? ColorLookup { get; init; }
    public Scene3DSplitToningOverride? SplitToning { get; init; }
    public Scene3DPaniniProjectionOverride? PaniniProjection { get; init; }
    public Scene3DDofOverride? DepthOfField { get; init; }
    public Scene3DMotionBlurOverride? MotionBlur { get; init; }
    public Scene3DChromaticAberrationOverride? ChromaticAberration { get; init; }
    public Scene3DLensDistortionOverride? LensDistortion { get; init; }
    public Scene3DFilmGrainOverride? FilmGrain { get; init; }

    public bool HasAnyOverride =>
        StopNaN.HasValue || Dithering.HasValue
        || VisualEnvironment is { HasAnyOverride: true }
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
        || GlobalIllumination is { HasAnyOverride: true }
        || ColorCurves is { HasAnyOverride: true }
        || ChannelMixer is { HasAnyOverride: true }
        || ColorLookup is { HasAnyOverride: true }
        || SplitToning is { HasAnyOverride: true }
        || PaniniProjection is { HasAnyOverride: true }
        || DepthOfField is { HasAnyOverride: true }
        || MotionBlur is { HasAnyOverride: true }
        || ChromaticAberration is { HasAnyOverride: true }
        || LensDistortion is { HasAnyOverride: true }
        || FilmGrain is { HasAnyOverride: true };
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
    private Scene3DCameraVolumeStack? _cameraVolumes;
    private Scene3DHdrpVolumeStack? _hdrpVolumes;

    internal Scene3DEnvironmentInfo WithVolumeStacks(Scene3DCameraVolumeStack? cameraVolumes, Scene3DHdrpVolumeStack? hdrpVolumes)
    {
        var copy = (Scene3DEnvironmentInfo)MemberwiseClone();
        copy._cameraVolumes = cameraVolumes;
        copy._hdrpVolumes = hdrpVolumes;
        return copy;
    }

    // A URP camera with post-processing disabled has an empty stack.
    public bool UsesUniversalPipeline
    {
        get
        {
            if (PipelineDescriptor?.Family is RenderPipelineFamily.BuiltIn
                or RenderPipelineFamily.Hdrp
                or RenderPipelineFamily.CustomSrp)
            {
                return false;
            }

            if (IsNonUniversalPipelineLabel(ActiveRenderPipeline)
                || IsNonUniversalPipelineLabel(CameraVolumes?.PipelineFamilyName))
            {
                return false;
            }

            if (PipelineDescriptor?.Family is RenderPipelineFamily.Urp or RenderPipelineFamily.Lwrp
                || IsUniversalOrLightweightPipelineLabel(ActiveRenderPipeline)
                || IsUniversalOrLightweightPipelineLabel(CameraVolumes?.PipelineFamilyName)
                || UrpSettings.HasValue)
            {
                return true;
            }

            return CameraVolumes != null
                && string.IsNullOrWhiteSpace(CameraVolumes.PipelineFamilyName)
                && PipelineDescriptor == null
                && string.IsNullOrWhiteSpace(ActiveRenderPipeline);
        }
    }

    private static bool IsNonUniversalPipelineLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        string trimmed = label.Trim();
        return string.Equals(trimmed, "Built-in", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "BuiltIn", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Built-in Render Pipeline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "High Definition", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "High Definition Render Pipeline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "HDRP", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Custom SRP", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "CustomSRP", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUniversalOrLightweightPipelineLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        string trimmed = label.Trim();
        return string.Equals(trimmed, "Universal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Universal Render Pipeline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "URP", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Lightweight", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Lightweight Render Pipeline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "LWRP", StringComparison.OrdinalIgnoreCase);
    }
    public string? ActiveRenderPipeline { get; init; }
    public string DefaultRenderer { get; init; } = string.Empty;
    public Scene3DCameraInfo[] Cameras { get; init; } = [];
    public string? OriginalShaderError { get; init; }
    public Scene3DCameraVolumeStack? CameraVolumes { get => _cameraVolumes; init => _cameraVolumes = value; }
    public Scene3DUrpRendererSettings? UrpSettings { get; init; }
    public IReadOnlyList<Scene3DHdrpDecalProjectorInfo>? UrpDecalProjectors { get; init; }
    public Scene3DNearestGroupSelector[] GroupSelectors { get; init; } = [];
    public IReadOnlyDictionary<string, System.Numerics.Vector4> ShaderVectors { get; init; } = new Dictionary<string, System.Numerics.Vector4>();
    public Scene3DHdrpFrameSettings? HdrpSettings { get; init; }
    public Scene3DHdrpVolumeStack? HdrpVolumes { get => _hdrpVolumes; init => _hdrpVolumes = value; }
    public IReadOnlyList<Scene3DHdrpDecalProjectorInfo> HdrpDecalProjectors { get; init; } = Array.Empty<Scene3DHdrpDecalProjectorInfo>();
    public IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? HdrpCustomPasses { get; init; }
    public Scene3DHeightFog? HeightFog { get; init; }
    public RenderPipelineDescriptor? PipelineDescriptor { get; init; }
    public IReadOnlyDictionary<int, Scene3DUrpRendererSettings>? UrpRenderersByIndex { get; init; }
    public IReadOnlyDictionary<int, string>? RendererNamesByIndex { get; init; }
    public IReadOnlyList<Scene3DRendererFeatureDescriptor> RendererFeatures { get; init; } = Array.Empty<Scene3DRendererFeatureDescriptor>();
    public IReadOnlyList<Scene3DHighlightEffectInfo> HighlightEffects { get; init; } = [];
    public IReadOnlyList<Scene3DPlanarProbeInfo> PlanarReflectionProbes { get; init; } = Array.Empty<Scene3DPlanarProbeInfo>();
    public IReadOnlyList<Scene3DLocalVolumetricFogInfo> LocalVolumetricFogs { get; init; } = Array.Empty<Scene3DLocalVolumetricFogInfo>();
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
    public uint SortingLayerID { get; init; }
    public short SortingLayer { get; init; }
    public short SortingOrder { get; init; }
    public int RendererPriority { get; init; }
    public float SortingFudge { get; init; }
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

public sealed record Scene3DSortingLayerEntry(uint UniqueId, string Name, int Order, bool Locked = false);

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
    public IReadOnlyList<Scene3DSortingLayerEntry> SortingLayers { get; init; } = Array.Empty<Scene3DSortingLayerEntry>();
    public IReadOnlyList<Scene3DLightInfo> SceneLights { get; init; } = Array.Empty<Scene3DLightInfo>();
    public Scene3DEnvironmentInfo? Environment { get; init; }
    public IReadOnlyList<Scene3DLightmapEntry> Lightmaps { get; init; } = Array.Empty<Scene3DLightmapEntry>();
    public IReadOnlyList<Scene3DReflectionProbeInfo> ReflectionProbes { get; init; } = Array.Empty<Scene3DReflectionProbeInfo>();
    public IReadOnlyList<Scene3DLodGroupInfo>? LodGroups { get; init; }
    public IReadOnlyList<Scene3DTerrainColliderInfo> TerrainColliders { get; init; } = Array.Empty<Scene3DTerrainColliderInfo>();
    public IReadOnlyList<Scene3DAssetRef> ParticleSystems { get; init; } = Array.Empty<Scene3DAssetRef>();
    public IReadOnlyList<Scene3DAssetRef> TrailAndLineRenderers { get; init; } = Array.Empty<Scene3DAssetRef>();
    public IReadOnlyList<Scene3DAssetRef> Canvases { get; init; } = Array.Empty<Scene3DAssetRef>();
    public IReadOnlyList<Scene3DAssetRef> UiDocuments { get; init; } = Array.Empty<Scene3DAssetRef>();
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
