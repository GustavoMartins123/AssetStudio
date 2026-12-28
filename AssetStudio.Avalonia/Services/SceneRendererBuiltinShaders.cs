#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Surface feature flag bitmask packed into <see cref="FallbackObjectCb.SurfaceFlags"/>.
/// </summary>
[Flags]
internal enum FallbackSurfaceFlags : uint
{
    None = 0u,
    AlphaClip = 1u << 0,
    HasNormalMap = 1u << 1,
    HasMaskMap = 1u << 2,
    HasEmissionMap = 1u << 3,
    HasLightmap = 1u << 4,
    Unlit = 1u << 5,
    Toon = 1u << 6,
    ReceiveShadows = 1u << 7,
    Water = 1u << 8,
    HasDirLightmap = 1u << 9,
    HasShadowMask = 1u << 10,
    FogLinear = 1u << 11,
    FogExp = 1u << 12,
    FogExp2 = 1u << 13,
    DoubleSided = 1u << 14,
    UseVertexColor = 1u << 15,
    BuiltInStandard = 1u << 16,
    SpecularWorkflow = 1u << 17,
    NormalEncodingDxt5nm = 1u << 18,
    NormalEncodingObjectSpace = 1u << 19,
    NormalFlipGreen = 1u << 20,
    SmoothnessFromAlbedoAlpha = 1u << 21,
    HasDetailAlbedoMap = 1u << 22,
    HasDetailNormalMap = 1u << 23,
    HasHeightMap = 1u << 24,
    HasClearCoat = 1u << 25,
    HasAnisotropy = 1u << 26,
    HasTransmission = 1u << 27,
    HasSubsurface = 1u << 28,
    DetailUsesUv1 = 1u << 29,
    BaseUsesUv1 = 1u << 30,
    RgbMLightmap = 1u << 31
}

/// <summary>
/// Channel packing modes supported by <see cref="FallbackObjectCb.MaskMode"/> for <c>_MaskMap</c> (<c>t2</c>).
/// Matches <c>Scene3DRenderItem.MaskPackingKind</c>.
/// </summary>
internal enum FallbackMaskPackingMode : uint
{
    None = 0u,
    UnityMetallicSmoothness = 1u,
    HdrpUrpMaskMap = 2u,
    GltfMetallicRoughness = 3u,
    OcclusionOnly = 4u,
    OrmRoughnessMetallic = 5u,
    UnitySpecGloss = 6u,
    RmaRoughnessMetallicAo = 7u,
    MraoMetallicRoughnessAo = 8u,
    AlbedoAlphaSmoothness = 9u
}

/// <summary>
/// Extended feature flag bitmask packed into <see cref="FallbackExtendedCb.ExtendedFlags"/>.
/// </summary>
[Flags]
internal enum FallbackExtendedFlags : uint
{
    None = 0u,
    HasNormalSt = 1u << 0,
    HasMaskSt = 1u << 1,
    HasEmissionSt = 1u << 2,
    HasDetailSt = 1u << 3,
    HasHeightSt = 1u << 4,
    HasMetallicRemap = 1u << 5,
    HasAoRemap = 1u << 6,
    HasSmoothnessRemap = 1u << 7,
    HasDetailScales = 1u << 8,
    CustomNormalSampler = 1u << 9,
    CustomMaskSampler = 1u << 10,
    CustomEmissionSampler = 1u << 11,
    DetailNormalDxt5nm = 1u << 12,
    DetailNormalFlipGreen = 1u << 13
}

/// <summary>
/// Fixed-length sequential array of 16 <see cref="NumericsVector4"/> elements (256 bytes),
/// compatible with <see cref="Marshal.SizeOf{T}()"/>, <see cref="Unsafe.SizeOf{T}()"/>,
/// and <see cref="MemoryMarshal.AsBytes{T}(Span{T})"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Vector4Array16
{
    public const int Length = 16;
    public const int SizeInBytes = 256;

    public NumericsVector4 E0;
    public NumericsVector4 E1;
    public NumericsVector4 E2;
    public NumericsVector4 E3;
    public NumericsVector4 E4;
    public NumericsVector4 E5;
    public NumericsVector4 E6;
    public NumericsVector4 E7;
    public NumericsVector4 E8;
    public NumericsVector4 E9;
    public NumericsVector4 E10;
    public NumericsVector4 E11;
    public NumericsVector4 E12;
    public NumericsVector4 E13;
    public NumericsVector4 E14;
    public NumericsVector4 E15;

    public NumericsVector4 this[int index]
    {
        readonly get
        {
            if ((uint)index >= Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, "Index must be in [0, 15].");
            }
            return Unsafe.Add(ref Unsafe.AsRef(in E0), index);
        }
        set
        {
            if ((uint)index >= Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index), index, "Index must be in [0, 15].");
            }
            Unsafe.Add(ref E0, index) = value;
        }
    }
}

/// <summary>
/// Per-frame constant buffer (<c>cb0</c>, 1408 bytes / 88 float4 registers) shared by
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrVs"/> and
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrPs"/>.
/// All matrices are stored in row-major <see cref="NumericsMatrix4x4"/> memory order
/// (upload directly with zero transpose).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SceneFrameCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 1408;
    public const int MaxAdditionalLights = 16;

    /// <summary>Offset 0 (64B): Row-major Unity LH View * Reversed-Z Projection matrix.</summary>
    public NumericsMatrix4x4 ViewProj;

    /// <summary>Offset 64 (16B): xyz = camera world position (Unity LH), w = unused.</summary>
    public NumericsVector4 CameraPos;

    /// <summary>Offset 80 (16B): xyz = direction toward the main light (Unity LH), w = HDRP minimum roughness.</summary>
    public NumericsVector4 MainLightDir;

    /// <summary>Offset 96 (16B): rgb = linear main directional light color * intensity.</summary>
    public NumericsVector4 MainLightColor;

    /// <summary>Offset 112 (16B): (strength [0..1], soft [&gt;0.5 = 9-tap tent PCF], fadeScale, fadeBias).</summary>
    public NumericsVector4 MainLightShadowParams;

    /// <summary>Offset 128 (64B): Row-major world-to-shadow-texture matrix mapping posWS to (u, v, depth, w).</summary>
    public NumericsMatrix4x4 MainLightWorldToShadow;

    /// <summary>Offset 192 (16B): (1/width, 1/height, width, height) of the shadow map.</summary>
    public NumericsVector4 MainLightShadowmapSize;

    /// <summary>Offset 208 (16B): Unity unity_FogParams = (density/sqrt(ln2), density/ln2, -1/(end-start), end/(end-start)). (0,0,0,1) is an exact no-op.</summary>
    public NumericsVector4 FogParams;

    /// <summary>Offset 224 (16B): rgb = linear scene fog color.</summary>
    public NumericsVector4 FogColor;

    /// <summary>Offset 240 (16B): Unity L0+L1 red SH coefficients (unity_SHAr).</summary>
    public NumericsVector4 SHAr;

    /// <summary>Offset 256 (16B): Unity L0+L1 green SH coefficients (unity_SHAg).</summary>
    public NumericsVector4 SHAg;

    /// <summary>Offset 272 (16B): Unity L0+L1 blue SH coefficients (unity_SHAb).</summary>
    public NumericsVector4 SHAb;

    /// <summary>Offset 288 (16B): Unity L2 red SH coefficients (unity_SHBr).</summary>
    public NumericsVector4 SHBr;

    /// <summary>Offset 304 (16B): Unity L2 green SH coefficients (unity_SHBg).</summary>
    public NumericsVector4 SHBg;

    /// <summary>Offset 320 (16B): Unity L2 blue SH coefficients (unity_SHBb).</summary>
    public NumericsVector4 SHBb;

    /// <summary>Offset 336 (16B): Unity L2 final SH coefficients (unity_SHC).</summary>
    public NumericsVector4 SHC;

    /// <summary>Offset 352 (16B): (intensity, exponent [0 = direct linear scale], 0, 0) for unity_SpecCube0.</summary>
    public NumericsVector4 SpecCubeHdr;

    /// <summary>Offset 368 (4B): Active additional light count clamped to [0, 16].</summary>
    public int AdditionalLightCount;

    /// <summary>Offset 372 (4B): number of 32-bit light masks per screen tile.</summary>
    public int HdrpLightTileWords;

    /// <summary>Offset 376 (4B): screen tile columns.</summary>
    public int HdrpLightTileColumns;

    /// <summary>Offset 380 (4B): screen tiles per light mask plane.</summary>
    public int HdrpLightTileCount;

    /// <summary>Offset 384 (256B): xyz = direction toward light (w=0) or world position (w=1).</summary>
    public Vector4Array16 AdditionalLightPos;

    /// <summary>Offset 640 (256B): rgb = linear color * intensity for each additional light.</summary>
    public Vector4Array16 AdditionalLightColor;

    /// <summary>Offset 896 (256B): (invRangeSq, 1, spotAngleScale, spotAngleOffset) matching URP attenuation.</summary>
    public Vector4Array16 AdditionalLightAtten;

    /// <summary>Offset 1152 (256B): xyz = -forwardLH (direction toward spot light) matching URP _AdditionalLightsSpotDir.</summary>
    public Vector4Array16 AdditionalLightSpotDir;

    public static SceneFrameCb CreateDefault() => new()
    {
        ViewProj = NumericsMatrix4x4.Identity,
        MainLightDir = new NumericsVector4(0f, 1f, 0f, 0f),
        MainLightWorldToShadow = NumericsMatrix4x4.Identity,
        MainLightShadowmapSize = new NumericsVector4(1f / 2048f, 1f / 2048f, 2048f, 2048f),
        FogParams = new NumericsVector4(0f, 0f, 0f, 1f),
        SpecCubeHdr = new NumericsVector4(1f, 0f, 0f, 0f)
    };
}

/// <summary>
/// Per-object constant buffer (<c>cb1</c>, 240 bytes / 15 float4 registers) shared by
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrVs"/> and
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FallbackObjectCb
{
    public const int Slot = 1;
    public const int SizeInBytes = 240;

    /// <summary>Offset 0 (64B): Row-major Unity LH object-to-world transform.</summary>
    public NumericsMatrix4x4 ObjectToWorld;

    /// <summary>Offset 64 (64B): Row-major inverse of ObjectToWorld (used for normal transform without transpose).</summary>
    public NumericsMatrix4x4 WorldToObject;

    /// <summary>Offset 128 (16B): w = handedness sign (+1 normal, -1 mirrored transform).</summary>
    public NumericsVector4 WorldTransformParams;

    /// <summary>Offset 144 (16B): (scale.x, scale.y, offset.x, offset.y) applied to TEXCOORD1.</summary>
    public NumericsVector4 LightmapST;

    /// <summary>Offset 160 (16B): Linear RGBA base albedo multiplier.</summary>
    public NumericsVector4 BaseColor;

    /// <summary>Offset 176 (16B): rgb = linear emission color, w = emission strength multiplier.</summary>
    public NumericsVector4 EmissionColor;

    /// <summary>Offset 192 (16B): (scale.x, scale.y, offset.x, offset.y) applied to TEXCOORD0.</summary>
    public NumericsVector4 UvScaleOffset;

    /// <summary>Offset 208 (16B): (metallic [0..1], smoothness [0..1], normalScale, occlusionStrength [0..1]).</summary>
    public NumericsVector4 PbrParams;

    /// <summary>Offset 224 (4B): Alpha test cutoff threshold when <see cref="FallbackSurfaceFlags.AlphaClip"/> is set.</summary>
    public float AlphaCutoff;

    /// <summary>Offset 228 (4B): <see cref="FallbackMaskPackingMode"/> value for _MaskMap (t2).</summary>
    public uint MaskMode;

    /// <summary>Offset 232 (4B): <see cref="FallbackSurfaceFlags"/> bitmask.</summary>
    public uint SurfaceFlags;

    /// <summary>Offset 236 (4B): Linear HDR multiplier applied to unity_Lightmap (values &lt;= 0 default to 1.0).</summary>
    public float LightmapHdrScale;

    public static FallbackObjectCb CreateDefault() => new()
    {
        ObjectToWorld = NumericsMatrix4x4.Identity,
        WorldToObject = NumericsMatrix4x4.Identity,
        WorldTransformParams = new NumericsVector4(0f, 0f, 0f, 1f),
        LightmapST = new NumericsVector4(1f, 1f, 0f, 0f),
        BaseColor = NumericsVector4.One,
        EmissionColor = NumericsVector4.Zero,
        UvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        PbrParams = new NumericsVector4(0f, 0.5f, 1f, 1f),
        AlphaCutoff = 0.5f,
        MaskMode = 0u,
        SurfaceFlags = 0u,
        LightmapHdrScale = 1f
    };
}

/// <summary>
/// Extended per-material constant buffer (<c>cb7</c>, 176 bytes / 11 float4 registers) consumed by
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrPs"/> for secondary UV transforms, remaps,
/// specular workflow, parallax/height, detail maps, clear coat, anisotropy, transmission, and subsurface scattering.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FallbackExtendedCb
{
    public const int Slot = 7;
    public const int SizeInBytes = 176;

    public NumericsVector4 NormalUvScaleOffset;
    public NumericsVector4 MaskUvScaleOffset;
    public NumericsVector4 EmissionUvScaleOffset;
    public NumericsVector4 DetailUvScaleOffset;
    public NumericsVector4 HeightUvScaleOffset;
    public NumericsVector4 MetallicAoRemap;
    public NumericsVector4 SmoothnessDetailParams;
    public NumericsVector4 SpecularColorAndParallax;
    public NumericsVector4 CoatAnisoTransmission;
    public NumericsVector4 SubsurfaceColorAndMask;
    public float Ior;
    public float HeightScale;
    public uint ExtendedFlags;
    public uint ExtendedReserved0;

    public static FallbackExtendedCb CreateDefault() => new()
    {
        NormalUvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        MaskUvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        EmissionUvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        DetailUvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        HeightUvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        MetallicAoRemap = new NumericsVector4(0f, 1f, 0f, 1f),
        SmoothnessDetailParams = new NumericsVector4(0f, 1f, 1f, 1f),
        SpecularColorAndParallax = new NumericsVector4(0.04f, 0.04f, 0.04f, 0f),
        CoatAnisoTransmission = new NumericsVector4(0f, 0.15f, 0f, 0f),
        SubsurfaceColorAndMask = new NumericsVector4(1f, 1f, 1f, 0f),
        Ior = 1.5f,
        HeightScale = 0f,
        ExtendedFlags = 0u,
        ExtendedReserved0 = 0u
    };
}

/// <summary>
/// Per-instance transform and lightmap UV transform element (144 bytes / 9 float4 registers)
/// packed into <c>cb2</c> (<c>FallbackInstanceCb</c>) for <see cref="SceneRendererBuiltinShaders.FallbackPbrInstancedVs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FallbackInstanceData
{
    public const int Slot = 2;
    public const int MaxInstances = 256;
    public const int SizeInBytes = 144;
    public const int MaxBufferBytes = MaxInstances * SizeInBytes;

    /// <summary>Offset 0 (64B): Row-major Unity LH object-to-world transform.</summary>
    public NumericsMatrix4x4 ObjectToWorld;

    /// <summary>Offset 64 (64B): Row-major inverse of ObjectToWorld.</summary>
    public NumericsMatrix4x4 WorldToObject;

    /// <summary>Offset 128 (16B): (scale.x, scale.y, offset.x, offset.y) applied to TEXCOORD1.</summary>
    public NumericsVector4 LightmapST;
}

/// <summary>
/// Constants for the per-instance matrix table (<c>cb1</c>, up to 511 row-major 4x4 matrices)
/// consumed by <see cref="SceneRendererBuiltinShaders.ShadowCasterInstancedVs"/>.
/// </summary>
internal static class ShadowCasterInstanceCb
{
    public const int Slot = 1;
    public const int MaxInstances = 511;
    public const int ElementSizeInBytes = 64;
    public const int MaxBufferBytes = MaxInstances * ElementSizeInBytes;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 192 bytes / 12 float4 registers) for
/// <see cref="SceneRendererBuiltinShaders.ShadowCasterOpaqueVs"/> and
/// <see cref="SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ShadowCasterCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 192;

    /// <summary>Offset 0 (64B): Row-major directional light View * Reversed-Z Ortho Projection matrix.</summary>
    public NumericsMatrix4x4 LightViewProj;

    /// <summary>Offset 64 (64B): Row-major Unity LH object-to-world transform.</summary>
    public NumericsMatrix4x4 ObjectToWorld;

    /// <summary>Offset 128 (16B): (depthBias, normalBias, 0, 0) following Unity _ShadowBias sign convention (negative pushes away from light).</summary>
    public NumericsVector4 ShadowBias;

    /// <summary>Offset 144 (16B): xyz = unit direction toward directional light (Unity LH).</summary>
    public NumericsVector4 LightDir;

    /// <summary>Offset 160 (16B): (scale.x, scale.y, offset.x, offset.y) applied to TEXCOORD0.</summary>
    public NumericsVector4 UvScaleOffset;

    /// <summary>Offset 176 (16B): (alphaCutoff, optionalAlphaScale [&lt;= 0 defaults to 1.0], 0, 0).</summary>
    public NumericsVector4 Cutoff;

    public static ShadowCasterCb CreateDefault() => new()
    {
        LightViewProj = NumericsMatrix4x4.Identity,
        ObjectToWorld = NumericsMatrix4x4.Identity,
        ShadowBias = NumericsVector4.Zero,
        LightDir = new NumericsVector4(0f, 1f, 0f, 0f),
        UvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
        Cutoff = new NumericsVector4(0.5f, 1f, 0f, 0f)
    };
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 176 bytes / 11 float4 registers) for
/// <see cref="SceneRendererBuiltinShaders.ScreenSpaceShadowCollectPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ScreenSpaceShadowCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 480;

    /// <summary>Offset 0 (64B): Row-major inverse of (View * Reversed-Z Projection) to reconstruct world position from depth.</summary>
    public NumericsMatrix4x4 InvViewProj;

    /// <summary>Offset 64 (64B): Row-major cascade 0 world-to-shadow-texture matrix mapping posWS to (u, v, depth, w).</summary>
    public NumericsMatrix4x4 MainLightWorldToShadow;

    /// <summary>Offset 128 (64B): Row-major cascade 1 world-to-shadow-texture matrix.</summary>
    public NumericsMatrix4x4 CascadeWorldToShadow1;

    /// <summary>Offset 192 (64B): Row-major cascade 2 world-to-shadow-texture matrix.</summary>
    public NumericsMatrix4x4 CascadeWorldToShadow2;

    /// <summary>Offset 256 (64B): Row-major cascade 3 world-to-shadow-texture matrix.</summary>
    public NumericsMatrix4x4 CascadeWorldToShadow3;

    /// <summary>Offset 320 (64B): World-space culling spheres (xyz = center LH) for cascades 0..3.</summary>
    public NumericsVector4 SplitSphere0;
    public NumericsVector4 SplitSphere1;
    public NumericsVector4 SplitSphere2;
    public NumericsVector4 SplitSphere3;

    /// <summary>Offset 384 (16B): Squared radii for cascade split spheres 0..3.</summary>
    public NumericsVector4 SplitSqRadii;

    /// <summary>Offset 400 (16B): Crossfade border fractions for cascades 0..3.</summary>
    public NumericsVector4 CascadeBorders;

    /// <summary>Offset 416 (16B): xyz = camera world position (Unity LH) for shadow distance fade.</summary>
    public NumericsVector4 CameraPos;

    /// <summary>Offset 432 (16B): (strength [0..1], soft [&gt;0.5 = 5x5 tent PCF], fadeScale, fadeBias).</summary>
    public NumericsVector4 MainLightShadowParams;

    /// <summary>Offset 448 (16B): (1/width, 1/height, width, height) of the shadow atlas.</summary>
    public NumericsVector4 MainLightShadowmapSize;

    /// <summary>Offset 464 (16B): x = active cascade count (1..4).</summary>
    public NumericsVector4 CascadeParams;

    public static ScreenSpaceShadowCb CreateDefault() => new()
    {
        InvViewProj = NumericsMatrix4x4.Identity,
        MainLightWorldToShadow = NumericsMatrix4x4.Identity,
        CascadeWorldToShadow1 = NumericsMatrix4x4.Identity,
        CascadeWorldToShadow2 = NumericsMatrix4x4.Identity,
        CascadeWorldToShadow3 = NumericsMatrix4x4.Identity,
        MainLightShadowParams = new NumericsVector4(1f, 1f, 0f, 0f),
        MainLightShadowmapSize = new NumericsVector4(1f / 2048f, 1f / 2048f, 2048f, 2048f),
        CascadeParams = new NumericsVector4(1f, 0f, 0f, 0f)
    };
}

/// <summary>
/// Pixel-only constant buffer (<c>cb9</c>, 208 bytes / 13 float4 registers) for
/// <see cref="SceneRendererBuiltinShaders.FallbackPbrPs"/> carrying dual reflection probe OBB
/// box projection, real mip counts, HDR decode instructions, sky fallback, and fog distance mode.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FallbackProbeCb
{
    public const int Slot = 9;
    public const int SizeInBytes = 208;

    public NumericsVector4 SpecCube0BoxMin;
    public NumericsVector4 SpecCube0BoxMax;
    public NumericsVector4 SpecCube0ProbePos;
    public NumericsVector4 SpecCube0Rotation;
    public NumericsVector4 SpecCube0Hdr;
    public NumericsVector4 SpecCube1BoxMin;
    public NumericsVector4 SpecCube1BoxMax;
    public NumericsVector4 SpecCube1ProbePos;
    public NumericsVector4 SpecCube1Rotation;
    public NumericsVector4 SpecCube1Hdr;
    public NumericsVector4 SkySpecCubeHdr;
    public NumericsVector4 ProbeBlendParams;
    public NumericsVector4 FogForwardAndMode;

    public static FallbackProbeCb CreateDefault() => new()
    {
        SpecCube0BoxMin = new NumericsVector4(-1000f, -1000f, -1000f, 0f),
        SpecCube0BoxMax = new NumericsVector4(1000f, 1000f, 1000f, 1e-4f),
        SpecCube0ProbePos = NumericsVector4.Zero,
        SpecCube0Rotation = NumericsVector4.UnitW,
        SpecCube0Hdr = new NumericsVector4(1f, 1f, 0f, 0f),
        SpecCube1BoxMin = new NumericsVector4(-1000f, -1000f, -1000f, 0f),
        SpecCube1BoxMax = new NumericsVector4(1000f, 1000f, 1000f, 1e-4f),
        SpecCube1ProbePos = NumericsVector4.Zero,
        SpecCube1Rotation = NumericsVector4.UnitW,
        SpecCube1Hdr = new NumericsVector4(1f, 1f, 0f, 0f),
        SkySpecCubeHdr = new NumericsVector4(1f, 1f, 0f, 0f),
        ProbeBlendParams = new NumericsVector4(1f, 0f, 0f, 0f),
        FogForwardAndMode = new NumericsVector4(0f, 0f, 0f, 1f)
    };
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes / 1 float4 register) for
/// <see cref="SceneRendererBuiltinShaders.CubemapPrefilterPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct CubemapPrefilterCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    /// <summary>Offset 0 (4B): Cubemap face index (0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z).</summary>
    public uint FaceIndex;

    /// <summary>Offset 4 (4B): Perceptual roughness in [0..1] (&lt;= 0.001 executes crisp mip-0 pass-through).</summary>
    public float Roughness;

    /// <summary>Offset 8 (4B): Resolution in pixels of one source cubemap face (e.g. 128).</summary>
    public float SourceSize;

    /// <summary>Offset 12 (4B): Importance-sampling tap count (0 defaults to 32).</summary>
    public uint SampleCount;

    public static CubemapPrefilterCb CreateDefault(uint faceIndex = 0u, float roughness = 0f, float sourceSize = 128f, uint sampleCount = 32u) => new()
    {
        FaceIndex = faceIndex,
        Roughness = roughness,
        SourceSize = sourceSize,
        SampleCount = sampleCount
    };
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes / 1 float4 register) for <see cref="SceneRendererBuiltinShaders.HdrpSkyCopyPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpSkyCopyCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    public uint FaceIndex;
    public float CosRot;
    public float SinRot;
    public float Intensity;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes / 1 float4 register) for <see cref="SceneRendererBuiltinShaders.HdrpSkyStripPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpSkyStripCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    public float SampleMip;
    public float Pad0;
    public float Pad1;
    public float Pad2;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 112 bytes / 7 float4 registers) for <see cref="SceneRendererBuiltinShaders.HdrpSkyBackdropPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpSkyBackdropCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 112;

    public NumericsMatrix4x4 InvViewProj;
    public NumericsVector4 SkyParams;
    public NumericsVector4 BackgroundColorHdr;
    public NumericsVector4 OrthoForward;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 256 bytes / 16 float4 registers) for <see cref="SceneRendererBuiltinShaders.HdrpTonemapResolvePs"/>
/// shared across HDRP and URP post-processing resolve passes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpCameraColorCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 256;

    public NumericsVector4 CameraColor;
    public NumericsVector4 ColorFilterAndHue;
    public NumericsVector4 BloomCurve;
    public NumericsVector4 BloomTintAndIntensity;
    public NumericsVector4 VignetteParams0;
    public NumericsVector4 VignetteParams1;
    public NumericsVector4 VignetteColor;
    public NumericsVector4 WhiteBalanceCoeffs;
    public NumericsVector4 LggLift;
    public NumericsVector4 LggGamma;
    public NumericsVector4 LggGain;
    public NumericsVector4 SmhShadows;
    public NumericsVector4 SmhMidtones;
    public NumericsVector4 SmhHighlights;
    public NumericsVector4 SmhRanges;
    public NumericsVector4 PostFxFlags;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes / 1 float4 register) for <see cref="SceneRendererBuiltinShaders.HdrpApplyDistortionPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpDistortionApplyCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    public NumericsVector4 ScreenSize;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 112 bytes / 7 float4 registers) shared by
/// <see cref="SceneRendererBuiltinShaders.HdrpSsaoPs"/> and <see cref="SceneRendererBuiltinShaders.HdrpSsaoBlurPs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpSsaoCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 112;

    public NumericsMatrix4x4 InvViewProj;
    public NumericsVector4 ScreenSize;
    public NumericsVector4 Params0;
    public NumericsVector4 Params1;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 48 bytes / 3 float4 registers) for <see cref="SceneRendererBuiltinShaders.HdrpAutoExpDown128Ps"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpAutoExpMeterCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 48;

    public NumericsVector4 MeterParams;
    public NumericsVector4 SrcTexelSize;
    public NumericsVector4 ProceduralMask;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes / 1 float4 register) for <see cref="SceneRendererBuiltinShaders.HdrpAutoExpReducePs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpAutoExpReduceCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    public NumericsVector4 SrcInvSize;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 48 bytes / 3 float4 registers) for <see cref="SceneRendererBuiltinShaders.HdrpAutoExpResolvePs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpAutoExpResolveCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 48;

    public NumericsVector4 Params0;
    public NumericsVector4 Params1;
    public NumericsVector4 Params2;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 32 bytes / 2 float4 registers) shared by HDRP Bloom prefilter, downsample, and upsample passes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HdrpBloomCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 32;

    public NumericsVector4 Params0;
    public NumericsVector4 Params1;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 32 bytes) for <see cref="SceneRendererBuiltinShaders.HiZBuildCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HiZBuildCb
{
    public const int Slot = 0;
    public const int SizeInBytes = 32;

    public uint SrcWidth;
    public uint SrcHeight;
    public uint DstWidth;
    public uint DstHeight;
    public uint IsReversedZ;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 272 bytes) for <see cref="SceneRendererBuiltinShaders.FrustumHiZCullCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuCullConstants
{
    public const int Slot = 0;
    public const int SizeInBytes = 272;

    public NumericsMatrix4x4 CurrViewProj;
    public NumericsMatrix4x4 HiZViewProj;
    public NumericsVector4 FrustumPlane0;
    public NumericsVector4 FrustumPlane1;
    public NumericsVector4 FrustumPlane2;
    public NumericsVector4 FrustumPlane3;
    public NumericsVector4 FrustumPlane4;
    public NumericsVector4 FrustumPlane5;
    public uint InstanceCount;
    public uint PassMode;
    public uint UseHiZ;
    public uint IsReversedZ;
    public uint HiZMip0Width;
    public uint HiZMip0Height;
    public uint HiZMipCount;
    public float DepthBias;
    public float FullResWidth;
    public float FullResHeight;
    public uint IndirectArgBaseUInt;
    public uint Pad0;
}

/// <summary>
/// Per-instance culling input element (48 bytes) consumed by <see cref="SceneRendererBuiltinShaders.FrustumHiZCullCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuCullInstanceInput
{
    public const int SizeInBytes = 48;
    public const uint FlagBypassHiZ = 1u << 0;
    public const uint FlagForceVisible = 1u << 1;

    public NumericsVector3 AabbMin;
    public uint BatchIndex;
    public NumericsVector3 AabbMax;
    public uint LocalIndex;
    public uint GlobalPayloadIndex;
    public uint Flags;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>
/// Per-batch indirect argument descriptor (32 bytes) consumed by <see cref="SceneRendererBuiltinShaders.FrustumHiZCullCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuCullBatchDesc
{
    public const int SizeInBytes = 32;
    public const uint FlagFallbackInstanced = 1u << 0;
    public const uint FlagUnityCbCompacted = 1u << 1;

    public uint IndirectArgUIntOffset;
    public uint OutputPayloadBase;
    public uint MaxBatchInstances;
    public uint Flags;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
    public uint Pad3;
}

/// <summary>
/// Constant buffer (<c>cb0</c>, 16 bytes) for <see cref="SceneRendererBuiltinShaders.CompactUnityInstancedCbCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UnityCbCompactConstants
{
    public const int Slot = 0;
    public const int SizeInBytes = 16;

    public uint TaskCount;
    public uint IndirectArgBaseUInt;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>
/// Per-constant-buffer compaction task (48 bytes) consumed by <see cref="SceneRendererBuiltinShaders.CompactUnityInstancedCbCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UnityCbCompactTask
{
    public const int SizeInBytes = 48;
    public const uint NoInstanceCountField = 0xFFFFFFFFu;

    public uint BatchIndirectArgUIntOffset;
    public uint VisibleIndicesBase;
    public uint BatchTotalInstances;
    public uint SliceBaseUInt;
    public uint SliceLengthUInts;
    public uint InstanceCountFieldUIntOffset;
    public uint InstanceCountIsFloat;
    public uint FirstArrayTaskIndex;
    public uint ArrayTaskCount;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>
/// Per-array slice compaction range (16 bytes) consumed by <see cref="SceneRendererBuiltinShaders.CompactUnityInstancedCbCs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct UnityCbArrayTask
{
    public const int SizeInBytes = 16;

    public uint ArrayBaseOffsetUInt;
    public uint ElementStrideUInts;
    public uint MaxElements;
    public uint Pad0;
}

/// <summary>
/// Per-batch indirect offset constant buffer (<c>cb2</c>, 16 bytes) for <see cref="SceneRendererBuiltinShaders.FallbackPbrInstancedIndirectVs"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FallbackIndirectBatchCb
{
    public const int Slot = 2;
    public const int SizeInBytes = 16;

    public uint BaseVisibleOffset;
    public uint Pad0;
    public uint Pad1;
    public uint Pad2;
}

/// <summary>
/// Metadata entry describing one precompiled SM 4.0 DXBC shader blob.
/// </summary>
internal readonly record struct BuiltinDxbcShaderInfo(
    string Name,
    ShaderPreviewProgramKind Stage,
    byte[] Bytecode);

/// <summary>
/// Metadata entry describing a paired built-in graphics pipeline (vertex + fragment stages and vertex layout).
/// </summary>
internal readonly record struct BuiltinDxbcPipelineInfo(
    string Name,
    byte[] VertexBytecode,
    byte[] FragmentBytecode,
    IReadOnlyList<PreviewVertexAttribute> VertexAttributes,
    int VertexStride,
    bool DepthOnly);

/// <summary>
/// Precompiled SM 4.0 DXBC built-in shaders for the unified GPU SceneRenderer.
/// Executed natively by Direct3D 11 on Windows and transpiled via <c>DxbcToGlslTranslator</c>
/// on Linux/macOS OpenGL with zero runtime shader compiler dependency.
/// </summary>
internal static class SceneRendererBuiltinShaders
{
    // --- Texture and sampler slot bindings ---

    // Pass 1: Fallback PBR Uber-Shader (cb0 = SceneFrameCb, cb1 = FallbackObjectCb)
    public const int FallbackBaseMapSlot = 0;
    public const int FallbackNormalMapSlot = 1;
    public const int FallbackMaskMapSlot = 2;
    public const int FallbackEmissionMapSlot = 3;
    public const int FallbackShadowMapSlot = 4;
    public const int FallbackSpecCubeSlot = 5;
    public const int FallbackLightmapSlot = 6;
    public const int FallbackLightmapDirSlot = 7;
    public const int FallbackShadowMaskSlot = 8;
    public const int HdrpFgdSlot = 9;
    public const int HdrpReflectionSlot = 11;
    public const int HdrpSecondReflectionSlot = 12;
    public const int FallbackDetailAlbedoMapSlot = 38;
    public const int FallbackDetailNormalMapSlot = 39;
    public const int FallbackHeightMapSlot = 40;
    public const int FallbackSpecCube1Slot = 42;
    public const int FallbackSkySpecCubeSlot = 43;
    public const int FallbackLinearSamplerSlot = 0;
    public const int FallbackShadowCmpSamplerSlot = 1;
    public const int FallbackLinearClampSamplerSlot = 2;
    public const int FallbackNormalSamplerSlot = 3;
    public const int FallbackMaskSamplerSlot = 4;
    public const int FallbackEmissionSamplerSlot = 5;
    public const int FallbackDetailAlbedoSamplerSlot = 6;
    public const int FallbackDetailNormalSamplerSlot = 7;
    public const int FallbackHeightSamplerSlot = 8;

    // Pass 2: Fallback ShadowCaster (cb0 = ShadowCasterCb)
    public const int ShadowCasterBaseMapSlot = 0;
    public const int ShadowCasterLinearSamplerSlot = 0;

    // Pass 3: Camera color resolve (cb0 = CameraColorCb) and built-in gamma merge
    public const int ResolveSourceTexSlot = 0;
    public const int ResolveLinearSamplerSlot = 0;

    // Pass 4: Built-in Screen-Space Shadow Collector (cb0 = ScreenSpaceShadowCb)
    public const int ScreenSpaceDepthTexSlot = 0;
    public const int ScreenSpaceShadowMapSlot = 1;
    public const int ScreenSpacePointSamplerSlot = 0;
    public const int ScreenSpaceShadowCmpSamplerSlot = 1;

    // Pass 5: Skybox-to-Cubemap Mip Prefilter (cb0 = CubemapPrefilterCb)
    public const int CubemapPrefilterSourceSlot = 0;
    public const int CubemapPrefilterSamplerSlot = 0;

    // Pass 6: Octahedral Reflection Probe Atlas Blit (cb0 = ProbeBlit)
    public const int ReflectionProbeAtlasSourceSlot = 0;
    public const int ReflectionProbeAtlasSamplerSlot = 0;

    /// <summary>
    /// Input layout matching <see cref="ShaderPreviewRenderer.Vertex"/> for <see cref="FallbackPbrVs"/>.
    /// </summary>
    internal static readonly PreviewVertexAttribute[] FallbackPbrVertexAttributes =
    [
        new("POSITION", 0, 0, 4),
        new("NORMAL", 0, 16, 4),
        new("TANGENT", 0, 32, 4),
        new("COLOR", 0, 48, 4),
        new("TEXCOORD", 0, 64, 4),
        new("TEXCOORD", 1, 80, 4),
        new("BLENDWEIGHT", 0, 192, 4),
        new("BLENDINDICES", 0, 208, 4, PreviewVertexAttributeFormat.UInt32)
    ];

    /// <summary>
    /// Input layout matching <see cref="ShaderPreviewRenderer.Vertex"/> for <see cref="ShadowCasterOpaqueVs"/>.
    /// </summary>
    internal static readonly PreviewVertexAttribute[] ShadowCasterVertexAttributes =
    [
        new("POSITION", 0, 0, 4),
        new("NORMAL", 0, 16, 4),
        new("TEXCOORD", 0, 64, 4),
        new("BLENDWEIGHT", 0, 192, 4),
        new("BLENDINDICES", 0, 208, 4, PreviewVertexAttributeFormat.UInt32)
    ];

    /// <summary>
    /// Empty vertex layout for procedural <c>SV_VertexID</c> fullscreen triangle passes.
    /// </summary>
    internal static readonly PreviewVertexAttribute[] FullscreenVertexAttributes = [];

    // --- Embedded verified SM 4.0 DXBC bytecode ---

    // Precompiled SM 4.0 DXBC (3420 bytes)
    private static readonly byte[] _FallbackPbrVs = Convert.FromBase64String(
        "RFhCQ/FB4Xw+niaPhYCuTT3z4MgBAAAAXA0AAAUAAAA0AAAAoAYAALAHAABoCAAA4AwAAFJERUZkBgAAAgAAAHwAAAACAAAAHAAA" +
        "AAAE/v8AyQQAOgYAAFwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAaQAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAEA" +
        "AABTY2VuZUZyYW1lQ2IARmFsbGJhY2tPYmplY3RDYgCrq1wAAAAWAAAArAAAAIAFAAAAAAAAAAAAAGkAAAAMAAAAWAQAAPAAAAAA" +
        "AAAAAAAAALwCAAAAAAAAQAAAAAIAAADIAgAAAAAAANgCAABAAAAAEAAAAAAAAADkAgAAAAAAAPQCAABQAAAAEAAAAAAAAADkAgAA" +
        "AAAAAAEDAABgAAAAEAAAAAAAAADkAgAAAAAAABADAABwAAAAEAAAAAAAAADkAgAAAAAAACYDAACAAAAAQAAAAAAAAADIAgAAAAAA" +
        "AD0DAADAAAAAEAAAAAAAAADkAgAAAAAAAFQDAADQAAAAEAAAAAAAAADkAgAAAAAAAF4DAADgAAAAEAAAAAAAAADkAgAAAAAAAGcD" +
        "AADwAAAAEAAAAAAAAADkAgAAAAAAAGwDAAAAAQAAEAAAAAAAAADkAgAAAAAAAHEDAAAQAQAAEAAAAAAAAADkAgAAAAAAAHYDAAAg" +
        "AQAAEAAAAAAAAADkAgAAAAAAAHsDAAAwAQAAEAAAAAAAAADkAgAAAAAAAIADAABAAQAAEAAAAAAAAADkAgAAAAAAAIUDAABQAQAA" +
        "EAAAAAAAAADkAgAAAAAAAIkDAABgAQAAEAAAAAAAAADkAgAAAAAAAJUDAABwAQAAEAAAAAAAAACsAwAAAAAAALwDAACAAQAAAAEA" +
        "AAAAAADQAwAAAAAAAOADAACAAgAAAAEAAAAAAAD4AwAAAAAAAAgEAACAAwAAAAEAAAAAAAAgBAAAAAAAADAEAACABAAAAAEAAAAA" +
        "AABIBAAAAAAAAFZpZXdQcm9qAKurqwIAAwAEAAQAAAAAAAAAAABDYW1lcmFQb3MAq6sBAAMAAQAEAAAAAAAAAAAATWFpbkxpZ2h0" +
        "RGlyAE1haW5MaWdodENvbG9yAE1haW5MaWdodFNoYWRvd1BhcmFtcwBNYWluTGlnaHRXb3JsZFRvU2hhZG93AE1haW5MaWdodFNo" +
        "YWRvd21hcFNpemUARm9nUGFyYW1zAEZvZ0NvbG9yAFNIQXIAU0hBZwBTSEFiAFNIQnIAU0hCZwBTSEJiAFNIQwBTcGVjQ3ViZUhk" +
        "cgBBZGRpdGlvbmFsTGlnaHRDb3VudACrqwEAAgABAAQAAAAAAAAAAABBZGRpdGlvbmFsTGlnaHRQb3MAqwEAAwABAAQAEAAAAAAA" +
        "AABBZGRpdGlvbmFsTGlnaHRDb2xvcgCrq6sBAAMAAQAEABAAAAAAAAAAQWRkaXRpb25hbExpZ2h0QXR0ZW4Aq6urAQADAAEABAAQ" +
        "AAAAAAAAAEFkZGl0aW9uYWxMaWdodFNwb3REaXIAqwEAAwABAAQAEAAAAAAAAAB4BQAAAAAAAEAAAAACAAAAyAIAAAAAAACGBQAA" +
        "QAAAAEAAAAACAAAAyAIAAAAAAACUBQAAgAAAABAAAAAAAAAA5AIAAAAAAACpBQAAkAAAABAAAAACAAAA5AIAAAAAAAC0BQAAoAAA" +
        "ABAAAAAAAAAA5AIAAAAAAAC+BQAAsAAAABAAAAAAAAAA5AIAAAAAAADMBQAAwAAAABAAAAACAAAA5AIAAAAAAADaBQAA0AAAABAA" +
        "AAAAAAAA5AIAAAAAAADkBQAA4AAAAAQAAAAAAAAA8AUAAAAAAAAABgAA5AAAAAQAAAAAAAAADAYAAAAAAAAcBgAA6AAAAAQAAAAA" +
        "AAAADAYAAAAAAAApBgAA7AAAAAQAAAAAAAAA8AUAAAAAAABPYmplY3RUb1dvcmxkAFdvcmxkVG9PYmplY3QAV29ybGRUcmFuc2Zv" +
        "cm1QYXJhbXMATGlnaHRtYXBTVABCYXNlQ29sb3IARW1pc3Npb25Db2xvcgBVdlNjYWxlT2Zmc2V0AFBiclBhcmFtcwBBbHBoYUN1" +
        "dG9mZgAAAAMAAQABAAAAAAAAAAAATWFza01vZGUAq6urAAATAAEAAQAAAAAAAAAAAFN1cmZhY2VGbGFncwBMaWdodG1hcEhkclNj" +
        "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");

    // Precompiled SM 5.0 DXBC (91000 bytes)
    private static readonly byte[] _FallbackPbrPs = Convert.FromBase64String(
        "RFhCQ8UcKqrBwBBPkk4wVjwI2uUBAAAAeGMBAAUAAAA0AAAA0BcAAKwYAADgGAAA3GIBAFJERUaUFwAABgAAAHwFAAAdAAAAPAAA" +
        "AAAF//8AgQQAbBcAAFJEMTE8AAAAGAAAACAAAAAoAAAAJAAAAAwAAAAAAAAA3AMAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEA" +
        "AADqAwAAAwAAAAAAAAAAAAAAAAAAAAEAAAABAAAAAwAAAPsDAAADAAAAAAAAAAAAAAAAAAAAAgAAAAEAAAABAAAADgQAAAMAAAAA" +
        "AAAAAAAAAAAAAAADAAAAAQAAAAEAAAAcBAAAAwAAAAAAAAAAAAAAAAAAAAQAAAABAAAAAQAAACgEAAADAAAAAAAAAAAAAAAAAAAA" +
        "BQAAAAEAAAABAAAAOAQAAAMAAAAAAAAAAAAAAAAAAAAGAAAAAQAAAAEAAABMBAAAAwAAAAAAAAAAAAAAAAAAAAcAAAABAAAAAQAA" +
        "AGAEAAADAAAAAAAAAAAAAAAAAAAACAAAAAEAAAABAAAAbgQAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0AAAB2BAAAAgAAAAUA" +
        "AAAEAAAA/////wEAAAABAAAADQAAAIAEAAACAAAABQAAAAQAAAD/////AgAAAAEAAAANAAAAiAQAAAIAAAAFAAAABAAAAP////8D" +
        "AAAAAQAAAA0AAACUBAAAAgAAAAUAAAAEAAAA/////wQAAAABAAAADQAAAKcEAAACAAAABQAAAAkAAAD/////BQAAAAEAAAANAAAA" +
        "sQQAAAIAAAAFAAAABAAAAP////8GAAAAAQAAAA0AAAC9BAAAAgAAAAUAAAAEAAAA/////wcAAAABAAAADQAAAMwEAAACAAAABQAA" +
        "AAQAAAD/////CAAAAAEAAAANAAAA2gQAAAIAAAAFAAAABAAAAP////8mAAAAAQAAAA0AAADqBAAAAgAAAAUAAAAEAAAA/////ycA" +
        "AAABAAAADQAAAPoEAAACAAAABQAAAAQAAAD/////KAAAAAEAAAANAAAABAUAAAUAAAAGAAAAAQAAAFAAAAApAAAAAQAAAAEAAAAQ" +
        "BQAAAgAAAAUAAAAJAAAA/////yoAAAABAAAADQAAABoFAAACAAAABQAAAAkAAAD/////KwAAAAEAAAANAAAAJgUAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAQAAAAEAAAAzBQAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAAQAAAEQFAAAAAAAAAAAAAAAAAAAAAAAABwAA" +
        "AAEAAAABAAAAVwUAAAAAAAAAAAAAAAAAAAAAAAAIAAAAAQAAAAEAAABpBQAAAAAAAAAAAAAAAAAAAAAAAAkAAAABAAAAAQAAAExp" +
        "bmVhclNhbXBsZXIAU2hhZG93Q21wU2FtcGxlcgBMaW5lYXJDbGFtcFNhbXBsZXIATm9ybWFsU2FtcGxlcgBNYXNrU2FtcGxlcgBF" +
        "bWlzc2lvblNhbXBsZXIARGV0YWlsQWxiZWRvU2FtcGxlcgBEZXRhaWxOb3JtYWxTYW1wbGVyAEhlaWdodFNhbXBsZXIAQmFzZU1h" +
        "cABOb3JtYWxNYXAATWFza01hcABFbWlzc2lvbk1hcABNYWluTGlnaHRTaGFkb3dtYXAAU3BlY0N1YmUwAExpZ2h0bWFwVGV4AExp" +
        "Z2h0bWFwRGlyVGV4AFNoYWRvd01hc2tUZXgARGV0YWlsQWxiZWRvTWFwAERldGFpbE5vcm1hbE1hcABIZWlnaHRNYXAARXh0cmFM" +
        "aWdodHMAU3BlY0N1YmUxAFNreVNwZWNDdWJlAFNjZW5lRnJhbWVDYgBGYWxsYmFja09iamVjdENiAEZhbGxiYWNrRXh0ZW5kZWRD" +
        "YgBGYWxsYmFja0Nhc2NhZGVDYgBGYWxsYmFja1Byb2JlQ2IAq6urJgUAABYAAAAMBgAAgAUAAAAAAAAAAAAAMwUAAAwAAAC4CwAA" +
        "8AAAAAAAAAAAAAAARAUAAA4AAACQDgAAsAAAAAAAAAAAAAAAVwUAAAYAAADEEQAAgAEAAAAAAAAAAAAAaQUAAA0AAABsEwAA0AAA" +
        "AAAAAAAAAAAABAUAAAEAAABIFgAAUAAAAAAAAAADAAAAfAkAAAAAAABAAAAAAAAAAJAJAAAAAAAA/////wAAAAD/////AAAAALQJ" +
        "AABAAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAADsCQAAUAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8A" +
        "AAAA+QkAAGAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAAgKAABwAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA" +
        "/////wAAAAAeCgAAgAAAAEAAAAACAAAAkAkAAAAAAAD/////AAAAAP////8AAAAANQoAAMAAAAAQAAAAAgAAAMgJAAAAAAAA////" +
        "/wAAAAD/////AAAAAEwKAADQAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAABWCgAA4AAAABAAAAACAAAAyAkAAAAA" +
        "AAD/////AAAAAP////8AAAAAXwoAAPAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAGQKAAAAAQAAEAAAAAIAAADI" +
        "CQAAAAAAAP////8AAAAA/////wAAAABpCgAAEAEAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAbgoAACABAAAQAAAA" +
        "AgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAHMKAAAwAQAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAAB4CgAAQAEA" +
        "ABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAfQoAAFABAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAIEK" +
        "AABgAQAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAACNCgAAcAEAABAAAAACAAAAqAoAAAAAAAD/////AAAAAP////8A" +
        "AAAAzAoAAIABAAAAAQAAAgAAAOAKAAAAAAAA/////wAAAAD/////AAAAAAQLAACAAgAAAAEAAAIAAAAcCwAAAAAAAP////8AAAAA" +
        "/////wAAAABACwAAgAMAAAABAAACAAAAWAsAAAAAAAD/////AAAAAP////8AAAAAfAsAAIAEAAAAAQAAAgAAAJQLAAAAAAAA////" +
        "/wAAAAD/////AAAAAFZpZXdQcm9qAGZsb2F0NHg0AKurAgADAAQABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACFCQAAQ2FtZXJh" +
        "UG9zAGZsb2F0NACrq6sBAAMAAQAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAL4JAABNYWluTGlnaHREaXIATWFpbkxpZ2h0Q29s" +
        "b3IATWFpbkxpZ2h0U2hhZG93UGFyYW1zAE1haW5MaWdodFdvcmxkVG9TaGFkb3cATWFpbkxpZ2h0U2hhZG93bWFwU2l6ZQBGb2dQ" +
        "YXJhbXMARm9nQ29sb3IAU0hBcgBTSEFnAFNIQWIAU0hCcgBTSEJnAFNIQmIAU0hDAFNwZWNDdWJlSGRyAEFkZGl0aW9uYWxMaWdo" +
        "dENvdW50AGludDQAqwEAAgABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAogoAAEFkZGl0aW9uYWxMaWdodFBvcwCrAQADAAEA" +
        "BAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAC+CQAAQWRkaXRpb25hbExpZ2h0Q29sb3IAq6urAQADAAEABAAQAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAC+CQAAQWRkaXRpb25hbExpZ2h0QXR0ZW4Aq6urAQADAAEABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAC+CQAA" +
        "QWRkaXRpb25hbExpZ2h0U3BvdERpcgCrAQADAAEABAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAC+CQAAmA0AAAAAAABAAAAAAAAA" +
        "AJAJAAAAAAAA/////wAAAAD/////AAAAAKYNAABAAAAAQAAAAAIAAACQCQAAAAAAAP////8AAAAA/////wAAAAC0DQAAgAAAABAA" +
        "AAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAyQ0AAJAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAANQNAACg" +
        "AAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAADeDQAAsAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAA" +
        "7A0AAMAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAPoNAADQAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA////" +
        "/wAAAAAEDgAA4AAAAAQAAAACAAAAGA4AAAAAAAD/////AAAAAP////8AAAAAPA4AAOQAAAAEAAAAAgAAAEwOAAAAAAAA/////wAA" +
        "AAD/////AAAAAHAOAADoAAAABAAAAAIAAABMDgAAAAAAAP////8AAAAA/////wAAAAB9DgAA7AAAAAQAAAACAAAAGA4AAAAAAAD/" +
        "////AAAAAP////8AAAAAT2JqZWN0VG9Xb3JsZABXb3JsZFRvT2JqZWN0AFdvcmxkVHJhbnNmb3JtUGFyYW1zAExpZ2h0bWFwU1QA" +
        "QmFzZUNvbG9yAEVtaXNzaW9uQ29sb3IAVXZTY2FsZU9mZnNldABQYnJQYXJhbXMAQWxwaGFDdXRvZmYAZmxvYXQAq6sAAAMAAQAB" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAOAABNYXNrTW9kZQBkd29yZACrAAATAAEAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AABFDgAAU3VyZmFjZUZsYWdzAExpZ2h0bWFwSGRyU2NhbGUAq6vAEAAAAAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8A" +
        "AAAA1BAAABAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAOYQAAAgAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA" +
        "/////wAAAAD8EAAAMAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAEBEAAEAAAAAQAAAAAgAAAMgJAAAAAAAA////" +
        "/wAAAAD/////AAAAACQRAABQAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAAA0EQAAYAAAABAAAAACAAAAyAkAAAAA" +
        "AAD/////AAAAAP////8AAAAASxEAAHAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAGQRAACAAAAAEAAAAAIAAADI" +
        "CQAAAAAAAP////8AAAAA/////wAAAAB6EQAAkAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAkREAAKAAAAAEAAAA" +
        "AgAAABgOAAAAAAAA/////wAAAAD/////AAAAAJURAACkAAAABAAAAAIAAAAYDgAAAAAAAP////8AAAAA/////wAAAAChEQAAqAAA" +
        "AAQAAAACAAAATA4AAAAAAAD/////AAAAAP////8AAAAArxEAAKwAAAAEAAAAAAAAAEwOAAAAAAAA/////wAAAAD/////AAAAAE5v" +
        "cm1hbFV2U2NhbGVPZmZzZXQATWFza1V2U2NhbGVPZmZzZXQARW1pc3Npb25VdlNjYWxlT2Zmc2V0AERldGFpbFV2U2NhbGVPZmZz" +
        "ZXQASGVpZ2h0VXZTY2FsZU9mZnNldABNZXRhbGxpY0FvUmVtYXAAU21vb3RobmVzc0RldGFpbFBhcmFtcwBTcGVjdWxhckNvbG9y" +
        "QW5kUGFyYWxsYXgAQ29hdEFuaXNvVHJhbnNtaXNzaW9uAFN1YnN1cmZhY2VDb2xvckFuZE1hc2sASW9yAEhlaWdodFNjYWxlAEV4" +
        "dGVuZGVkRmxhZ3MARXh0ZW5kZWRSZXNlcnZlZDAAq6urtBIAAAAAAAAAAQAAAgAAAMwSAAAAAAAA/////wAAAAD/////AAAAAPAS" +
        "AAAAAQAAQAAAAAIAAAAEEwAAAAAAAP////8AAAAA/////wAAAAAoEwAAQAEAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8A" +
        "AAAAPBMAAFABAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAEsTAABgAQAAEAAAAAIAAADICQAAAAAAAP////8AAAAA" +
        "/////wAAAABZEwAAcAEAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAQ2FzY2FkZVdvcmxkVG9TaGFkb3cAq6urAgAD" +
        "AAQABAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACFCQAAQ2FzY2FkZVNwbGl0U3BoZXJlcwABAAMAAQAEAAQAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAL4JAABDYXNjYWRlU3BsaXRTcVJhZGlpAENhc2NhZGVCb3JkZXJzAENhc2NhZGVQYXJhbXMARXh0cmFMaWdodHNN" +
        "ZXRhAKurq3QVAAAAAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAACEFQAAEAAAABAAAAACAAAAyAkAAAAAAAD/////" +
        "AAAAAP////8AAAAAlBUAACAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAKYVAAAwAAAAEAAAAAIAAADICQAAAAAA" +
        "AP////8AAAAA/////wAAAAC4FQAAQAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAxRUAAFAAAAAQAAAAAgAAAMgJ" +
        "AAAAAAAA/////wAAAAD/////AAAAANUVAABgAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAADlFQAAcAAAABAAAAAC" +
        "AAAAyAkAAAAAAAD/////AAAAAP////8AAAAA9xUAAIAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAAAkWAACQAAAA" +
        "EAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAAAAAWFgAAoAAAABAAAAACAAAAyAkAAAAAAAD/////AAAAAP////8AAAAAJRYA" +
        "ALAAAAAQAAAAAgAAAMgJAAAAAAAA/////wAAAAD/////AAAAADYWAADAAAAAEAAAAAIAAADICQAAAAAAAP////8AAAAA/////wAA" +
        "AABTcGVjQ3ViZTBCb3hNaW4AU3BlY0N1YmUwQm94TWF4AFNwZWNDdWJlMFByb2JlUG9zAFNwZWNDdWJlMFJvdGF0aW9uAFNwZWND" +
        "dWJlMEhkcgBTcGVjQ3ViZTFCb3hNaW4AU3BlY0N1YmUxQm94TWF4AFNwZWNDdWJlMVByb2JlUG9zAFNwZWNDdWJlMVJvdGF0aW9u" +
        "AFNwZWNDdWJlMUhkcgBTa3lTcGVjQ3ViZUhkcgBQcm9iZUJsZW5kUGFyYW1zAEZvZ0ZvcndhcmRBbmRNb2RlAHAWAAAAAAAAUAAA" +
        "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" +
        "ABAACAAAAEcAAI3CAACAQ1UVAIIAEAAIAAAA5goQAAoAAAAGcBAABAAAAABgEAABAAAAOgAQAAcAAAAyAAAJggAQAAYAAAA6ABAA" +
        "CAAAAAFAAAAAAIBAOgAQAAYAAAAAAAAHMgAQAAoAAACGABAABwAAAEYAEAAMAAAANAAABzIAEAAKAAAARgAQAAkAAABGABAACgAA" +
        "ADMAAAcyABAACgAAAOYKEAAJAAAARgAQAAoAAABHAACNwgAAgENVFQCCABAACAAAAEYAEAAKAAAABnAQAAQAAAAAYBAAAQAAADoA" +
        "EAAHAAAAMgAACYIAEAAGAAAAOgAQAAgAAAABQAAAAACAQToAEAAGAAAANgAABUIAEAAMAAAAAUAAAAAAAAAAAAAHMgAQAAoAAACG" +
        "ABAABwAAAOYKEAAMAAAANAAABzIAEAAKAAAARgAQAAkAAABGABAACgAAADMAAAcyABAACgAAAOYKEAAJAAAARgAQAAoAAABHAACN" +
        "wgAAgENVFQCCABAACAAAAEYAEAAKAAAABnAQAAQAAAAAYBAAAQAAADoAEAAHAAAAMgAACYIAEAAGAAAAOgAQAAgAAAABQAAAAADA" +
        "QToAEAAGAAAAMgAADfIAEAAKAAAARoQgAAAAAAAMAAAAAkAAAAAAgD8AAIC/AAAAQAAAgL+GCBAABwAAADQAAAfyABAACgAAAEYE" +
        "EAAJAAAARg4QAAoAAAAzAAAH8gAQAAoAAADmDhAACQAAAEYOEAAKAAAARwAAjcIAAIBDVRUAggAQAAgAAABGABAACgAAAAZwEAAE" +
        "AAAAAGAQAAEAAAA6ABAABwAAADIAAAmCABAABgAAADoAEAAIAAAAAUAAAAAAgEE6ABAABgAAAEcAAI3CAACAQ1UVAIIAEAAIAAAA" +
        "5goQAAoAAAAGcBAABAAAAABgEAABAAAAOgAQAAcAAAAyAAAJggAQAAYAAAA6ABAACAAAAAFAAAAAAIBAOgAQAAYAAAA4AAAIEgAQ" +
        "AAoAAAAKgCAAAAAAAAwAAAABQAAAAAAAwDYAAAiiABAACgAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAAAAABzIAEAAKAAAAhgAQAAcA" +
        "AABGABAACgAAADQAAAcyABAACgAAAEYAEAAJAAAARgAQAAoAAAAzAAAHMgAQAAoAAADmChAACQAAAEYAEAAKAAAARwAAjcIAAIBD" +
        "VRUAggAQAAgAAABGABAACgAAAAZwEAAEAAAAAGAQAAEAAAA6ABAABwAAADIAAAmCABAABgAAADoAEAAIAAAAAUAAAAAAwEA6ABAA" +
        "BgAAADYAAAdCABAACgAAAAqAIIBBAAAAAAAAAAwAAAAAAAAHMgAQAAoAAACGABAABwAAAOYKEAAKAAAANAAABzIAEAAKAAAARgAQ" +
        "AAkAAABGABAACgAAADMAAAcyABAACgAAAOYKEAAJAAAARgAQAAoAAABHAACNwgAAgENVFQCCABAACAAAAEYAEAAKAAAABnAQAAQA" +
        "AAAAYBAAAQAAADoAEAAHAAAAMgAACYIAEAAGAAAAOgAQAAgAAAABQAAAAADAQToAEAAGAAAANAAABzIAEAAKAAAAhgAQAAcAAABG" +
        "ABAACQAAADMAAAcyABAACgAAAOYKEAAJAAAARgAQAAoAAABHAACNwgAAgENVFQCCABAACAAAAEYAEAAKAAAABnAQAAQAAAAAYBAA" +
        "AQAAADoAEAAHAAAAMgAACYIAEAAGAAAAOgAQAAgAAAABQAAAAAAQQjoAEAAGAAAANgAABhIAEAAKAAAACoAgAAAAAAAMAAAANgAA" +
        "CKIAEAAKAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHMgAQAAoAAACGABAABwAAAEYAEAAKAAAANAAABzIAEAAKAAAARgAQAAkA" +
        "AABGABAACgAAADMAAAcyABAACgAAAOYKEAAJAAAARgAQAAoAAABHAACNwgAAgENVFQCCABAACAAAAEYAEAAKAAAABnAQAAQAAAAA" +
        "YBAAAQAAADoAEAAHAAAAMgAACYIAEAAGAAAAOgAQAAgAAAABQAAAAADAQToAEAAGAAAAOAAACEIAEAAKAAAACoAgAAAAAAAMAAAA" +
        "AUAAAAAAAEAAAAAHMgAQAAoAAACGABAABwAAAOYKEAAKAAAANAAABzIAEAAKAAAARgAQAAkAAABGABAACgAAADMAAAcyABAACgAA" +
        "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" +
        "CgAQAAkAAAA4AAAHEgAQABkAAAAKABAACQAAADoAEAARAAAAOAAAByIAEAAZAAAAOgAQAAgAAAA6ABAAEgAAADgAAAdCABAAGQAA" +
        "ABoAEAAOAAAAOgAQABcAAAAQAAAHggAQABEAAABGAhAAGQAAAEYCEAAZAAAANAAAB4IAEAARAAAAOgAQABEAAAABQAAAvTeGNQ4A" +
        "AAeCABAAEQAAADoAEAAXAAAAOgAQABEAAAA4AAAHggAQABEAAAA6ABAAEQAAADoAEAARAAAAOAAAB4IAEAARAAAAOgAQABcAAAA6" +
        "ABAAEQAAADgAAAcSABAABAAAADoAEAAIAAAAOgAQABMAAAA4AAAHIgAQAAQAAAAKABAACQAAADoAEAAUAAAAEAAAB4IAEAASAAAA" +
        "RgIQAAQAAABGAhAABAAAAEsAAAWCABAAEgAAADoAEAASAAAAOAAABxIAEAAXAAAAOgAQAAgAAAA6ABAAFQAAADgAAAciABAAFwAA" +
        "AAoAEAAJAAAAOgAQABYAAAAQAAAHggAQABMAAABGAhAAFwAAAEYCEAAXAAAASwAABYIAEAATAAAAOgAQABMAAAA4AAAHggAQABMA" +
        "AAAqABAABAAAADoAEAATAAAAMgAACYIAEAASAAAAKgAQABcAAAA6ABAAEgAAADoAEAATAAAANAAAB4IAEAASAAAAOgAQABIAAAAB" +
        "QAAArMUnNw4AAAeCABAAEgAAAAFAAAAAAAA/OgAQABIAAAAAAAALsgAQABcAAABGCBCAQQAAABIAAAACQAAAAACAPwAAgD8AAAAA" +
        "AACAPwAAAAiCABAAEwAAADoAEIBBAAAAEAAAAAFAAAAAAIA/OAAAB4IAEAAUAAAAOgAQABMAAAA6ABAAEwAAADgAAAeCABAAFAAA" +
        "ADoAEAAUAAAAOgAQABQAAAA4AAAHggAQABMAAAA6ABAAEwAAADoAEAAUAAAAMgAACbIAEAAXAAAARgwQABcAAAD2DxAAEwAAAEYI" +
        "EAASAAAAAAAAC3IAEAAZAAAARgMQgEEAAAAXAAAAAkAAAAAAgD8AAIA/AACAPwAAAAA4AAAHggAQABEAAAA6ABAAEQAAADoAEAAS" +
        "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" +
        "GgAAAEYDEAAaAAAANAAAB4IAEAAbAAAAOgAQABsAAAABQAAArMUnN0QAAAWCABAAHQAAADoAEAAbAAAAOAAAB3IAEAAeAAAARgMQ" +
        "ABoAAAD2DxAAHQAAADgAAAeCABAAFwAAADoAEAAXAAAAOgAQABsAAAAxAAAHEgAQABoAAAA6ABAAFwAAAAFAAAAAAIA/MgAACSIA" +
        "EAAaAAAAOgAQABcAAAABQAAAAADIQQFAAAAAAIA/DgAACiIAEAAaAAAAAkAAAAAAgD8AAIA/AACAPwAAgD8aABAAGgAAADIAAAqC" +
        "ABAAFwAAADoAEIBBAAAAFwAAADoAEAAXAAAAAUAAAAAAgD80AAAHggAQABcAAAA6ABAAFwAAAAFAAAAAAAAAOAAAByIAEAAaAAAA" +
        "OgAQABcAAAAaABAAGgAAAAEAAAcSABAAGgAAABoAEAAaAAAACgAQABoAAAA4AAAHggAQABcAAAA6ABAAFwAAADoAEAAXAAAADgAA" +
        "B4IAEAAXAAAAOgAQABcAAAA6ABAAGwAAADcAAAmCABAAHgAAABoAEAAHAAAACgAQABoAAAA6ABAAFwAAABAAAAeCABAAFwAAAEYC" +
        "EAAbAAAARgIQABsAAAAxAAAHEgAQABoAAAABQAAAd8wrMjoAEAAXAAAARAAABYIAEAAXAAAAOgAQABcAAAA4AAAHcgAQABsAAAD2" +
        "DxAAFwAAAEYCEAAbAAAANwAADHIAEAAYAAAABgAQABoAAABGAhAAGwAAAAJAAAAAAAAAAACAPwAAAAAAAAAANwAACfIAEAAbAAAA" +
        "9g8QABkAAABGDhAAHgAAAEYOEAAYAAAAMQAAB4IAEAAXAAAAAUAAAAAAAAAKABAAHAAAADkAAAcSABAAGAAAABoAEAAcAAAAAUAA" +
        "AAAAAAA8AAAHggAQABcAAAA6ABAAFwAAAAoAEAAYAAAANgAABTIAEAAdAAAA5goQABwAAAAQAAAHEgAQABgAAABGAhAAHQAAAEYC" +
        "EAAbAAAAMiAACRIAEAAYAAAACgAQABgAAAAKABAAHAAAABoAEAAcAAAAOAAABxIAEAAYAAAACgAQABgAAAAKABAAGAAAADgAAAcS" +
        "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" +
        "ABkAAAA6ABAAGQAAADgAAAdyABAAHwAAAPYPEAAZAAAARgIQAB0AAAAQIAAHggAQABkAAABGAhAAGwAAAEYCEAAfAAAAECAABxIA" +
        "EAAcAAAARgIQABEAAABGAhAAHwAAADgAAAciABAAHAAAADoAEAAZAAAAOgAQABkAAAAyAAAJIgAQABwAAAAaABAAHAAAACoAEAAI" +
        "AAAAAUAAAAAAAL8AAAAIggAQAB4AAAAqABCAQQAAABwAAAABQAAAAACAPzgAAAeCABAAHwAAADoAEAAeAAAAOgAQAB4AAAA4AAAH" +
        "ggAQAB8AAAA6ABAAHwAAADoAEAAfAAAAOAAAB4IAEAAeAAAAOgAQAB4AAAA6ABAAHwAAADIAAAmCABAAHgAAABoAEAAcAAAAOgAQ" +
        "AB4AAAABQAAAAACAPzIAAAkiABAAHAAAABoAEAAcAAAAKgAQAAoAAAABQAAAAACAPzgAAAciABAAHAAAABoAEAAcAAAAOgAQAB4A" +
        "AAAyAAAKggAQAB4AAAAKABAAHAAAAAoAEAADAAAACgAQgEEAAAAcAAAAMgAACRIAEAAcAAAACgAQABwAAAA6ABAAHgAAAAFAAAAA" +
        "AIA/MgAACRIAEAAcAAAACgAQABwAAAAKABAAHAAAAAFAAACVv9YzDgAABxIAEAAcAAAACgAQAAMAAAAKABAAHAAAADgAAAeCABAA" +
        "HgAAACoAEAAEAAAAKgAQABwAAAAPAAAHggAQAB4AAAD2DxAAHgAAAPYPEAAKAAAAAAAAB4IAEAAfAAAAKgAQAAQAAAAqABAAHAAA" +
        "ADIAAAmCABAAHgAAADoAEAAAAAAAOgAQAB8AAAA6ABAAHgAAAAAAAAeCABAAHgAAADoAEAAeAAAAAUAAAKzFJzcOAAAHggAQAB4A" +
        "AAABQAAAAAAAPzoAEAAeAAAAAAAACIIAEAAZAAAAOgAQgEEAAAAZAAAAAUAAAAAAgD84AAAHggAQAB8AAAA6ABAAGQAAADoAEAAZ" +
        "AAAAOAAAB4IAEAAfAAAAOgAQAB8AAAA6ABAAHwAAADgAAAeCABAAGQAAADoAEAAZAAAAOgAQAB8AAAAyAAAJcgAQACAAAAD2DxAA" +
        "GQAAAEYCEAAVAAAARgIQABIAAAA4AAAHggAQABkAAAAKABAAHAAAADoAEAAeAAAAOAAAB3IAEAAgAAAA9g8QABkAAABGAhAAIAAA" +
        "ADIAAAlyABAAIAAAAEYCEAAaAAAAVgUQABwAAABGAhAAIAAAADgAAAdyABAAIAAAAEYCEAAYAAAARgIQACAAAAA4AAAHcgAQACAA" +
        "AACmChAAHAAAAEYCEAAgAAAANwAACXIAEAAdAAAAVgUQAAcAAABGAhAAHwAAAEYCEAAdAAAAOAAAB3IAEAAdAAAA9g8QABsAAABG" +
        "AhAAHQAAADcAAAlyABAAHQAAAPYPEAAaAAAARgIQAB0AAABGAhAAEQAAABAgAAeCABAAGQAAAEYCEAARAAAARgIQAB0AAAAQIAAH" +
        "ggAQABoAAABGAhAAHQAAAEYCEAALAAAAOAAAB4IAEAAZAAAAOgAQABkAAAA6ABAAGQAAADIAAAmCABAAGQAAADoAEAAZAAAAOgAQ" +
        "AAsAAAABQAAAAACAPzgAAAeCABAAGQAAADoAEAAZAAAAOgAQABkAAAA0AAAHggAQABkAAAA6ABAAGQAAAAFAAACsxSc3DgAAB4IA" +
        "EAAZAAAACgAQAAMAAAA6ABAAGQAAADgAAAeCABAAGwAAACoAEAAcAAAAKgAQABwAAAAyAAAJggAQABsAAAA6ABAAGwAAADoAEAAQ" +
        "AAAACgAQAAMAAABLAAAFggAQABsAAAA6ABAAGwAAADgAAAeCABAAGwAAACoAEAAEAAAAOgAQABsAAAAyAAAJggAQABsAAAAqABAA" +
        "HAAAADoAEAARAAAAOgAQABsAAAA0AAAHggAQABsAAAA6ABAAGwAAAAFAAACsxSc3DgAAB4IAEAAbAAAAAUAAAAAAAD86ABAAGwAA" +
        "AAAAAAiCABAAGgAAADoAEIBBAAAAGgAAAAFAAAAAAIA/OAAABxIAEAAcAAAAOgAQABoAAAA6ABAAGgAAADgAAAcSABAAHAAAAAoA" +
        "EAAcAAAACgAQABwAAAA4AAAHggAQABoAAAA6ABAAGgAAAAoAEAAcAAAAMgAACXIAEAAdAAAARgIQABUAAAD2DxAAGgAAAEYCEAAS" +
        "AAAAAAAAC3IAEAAfAAAARgIQgEEAAAAdAAAAAkAAAAAAgD8AAIA/AACAPwAAAAA4AAAHggAQABkAAAA6ABAAGQAAADoAEAAbAAAA" +
        "OAAAB3IAEAAdAAAARgIQAB0AAAD2DxAAGQAAADIAAAlyABAAHQAAAEYCEAAfAAAARgIQABoAAABGAhAAHQAAADgAAAdyABAAHQAA" +
        "AEYCEAAYAAAARgIQAB0AAAA4AAAHcgAQAB0AAACmChAAHAAAAEYCEAAdAAAANwAACXIAEAAeAAAAVgUQAAcAAABGAhAAIAAAAEYC" +
        "EAAdAAAAFQAAATgAAAeCABAAGQAAADoAEAAcAAAAOgAQABwAAAAyAAAJggAQABkAAAA6ABAAGQAAADoAEAAUAAAAAUAAAAAAgD84" +
        "AAAHggAQABkAAAA6ABAAGQAAADoAEAAZAAAANAAAB4IAEAAZAAAAOgAQABkAAAABQAAArMUnNw4AAAeCABAAGQAAADoAEAATAAAA" +
        "OgAQABkAAAA4AAAHggAQABoAAAAqABAAHAAAACoAEAAcAAAAMgAACYIAEAAaAAAAOgAQABoAAAA6ABAAEgAAADoAEAATAAAASwAA" +
        "BYIAEAAaAAAAOgAQABoAAAA4AAAHggAQABoAAAAqABAABAAAADoAEAAaAAAAMgAACYIAEAAaAAAAKgAQABwAAAAaABAADgAAADoA" +
        "EAAaAAAANAAAB4IAEAAaAAAAOgAQABoAAAABQAAArMUnNw4AAAeCABAAGgAAAAFAAAAAAAA/OgAQABoAAAAAAAAIggAQABsAAAA6" +
        "ABCAQQAAAB0AAAABQAAAAACAPzgAAAcSABAAHAAAADoAEAAbAAAAOgAQABsAAAA4AAAHEgAQABwAAAAKABAAHAAAAAoAEAAcAAAA" +
        "OAAAB4IAEAAbAAAAOgAQABsAAAAKABAAHAAAADIAAAmCABAAGwAAADoAEAAbAAAAAUAAAI/CdT8BQAAACtcjPTgAAAcSABAAHAAA" +
        "ADoAEAAEAAAAOgAQABsAAAAyAAAKggAQABsAAAA6ABCAQQAAAAQAAAA6ABAAGwAAAAFAAAAAAIA/OAAAB4IAEAAZAAAAOgAQABkA" +
        "AAA6ABAAGgAAADgAAAeCABAAGQAAAAoAEAAcAAAAOgAQABkAAAA4AAAHsgAQABwAAABGCBAAGAAAAPYPEAAZAAAAOAAAB7IAEAAc" +
        "AAAApgoQABwAAABGDBAAHAAAADIAAAmyABAAHAAAAEYIEAAeAAAA9g8QABsAAABGDBAAHAAAADcAAAmyABAAHAAAAAYAEAAIAAAA" +
        "RgwQABwAAABGCBAAHgAAABIAAAE2AAAIsgAQABwAAAACQAAAAAAAAAAAAAAAAAAAAAAAABUAAAE2IAAGggAQABkAAAA6ABCAQQAA" +
        "ABcAAAA4AAAHggAQABkAAAA6ABAAFQAAADoAEAAZAAAAOAAAB3IAEAAdAAAAlgcQAA0AAAD2DxAAGQAAADIAAAlyABAAHQAAAEYC" +
        "EAAdAAAARgIQABgAAABGAxAAHAAAADcAAAmyABAAHAAAAPYPEAACAAAARggQAB0AAABGDBAAHAAAAAAAAAeCABAAFwAAADoAEAAX" +
        "AAAAAUAAAAAAAD84IAAHggAQABcAAAA6ABAAFwAAAAFAAACrqio/AAAACIIAEAAXAAAAKgAQgEEAAAAcAAAAOgAQABcAAAA0AAAH" +
        "ggAQABcAAAA6ABAAFwAAAAFAAAAAAAAAMgAADHIAEAAdAAAARgIQABEAAAACQAAAMzOzPjMzsz4zM7M+AAAAAEYCEAAbAAAAEAAA" +
        "B4IAEAAZAAAARgIQAB0AAABGAhAAHQAAADEAAAeCABAAGgAAAAFAAAB3zCsyOgAQABkAAABEAAAFggAQABkAAAA6ABAAGQAAADgA" +
        "AAdyABAAHQAAAPYPEAAZAAAARgIQAB0AAAA3AAAJcgAQAB0AAAD2DxAAGgAAAEYCEAAdAAAARgIQABsAAAAQIAAIggAQABkAAABG" +
        "AhAACwAAAEYCEIBBAAAAHQAAADgAAAeCABAAGgAAADoAEAAZAAAAOgAQABkAAAA4AAAHggAQABkAAAA6ABAAGQAAADoAEAAaAAAA" +
        "OAAAB4IAEAAZAAAAOgAQABkAAAABQAAAAAAAPzIAAAmCABAAFwAAADoAEAAXAAAAAUAAAAAAAD86ABAAGQAAADgAAAeCABAAFwAA" +
        "AAoAEAANAAAAOgAQABcAAAA4AAAHcgAQAB0AAAD2DxAAFwAAAEYCEAAXAAAAMgAACXIAEAAdAAAARgIQAB0AAABGAhAAGAAAAEYD" +
        "EAAcAAAANwAACXIAEAAcAAAABgAQAAIAAABGAhAAHQAAAEYDEAAcAAAAAAAAB3IAEAAZAAAARgIQABkAAABGAhAAHAAAABIAAAEQ" +
        "IAAHggAQABcAAABGAhAAEQAAAEYCEAAbAAAAMQAAB4IAEAAZAAAAAUAAAAAAAAA6ABAAFwAAAB8ABAM6ABAAGQAAAAAAAAdyABAA" +
        "HAAAAEYCEAALAAAARgIQABsAAAAQAAAHggAQABkAAABGAhAAHAAAAEYCEAAcAAAANAAAB4IAEAAaAAAAOgAQABkAAAABQAAAbxKD" +
        "OkQAAAWCABAAGgAAADoAEAAaAAAAOAAAB3IAEAAdAAAA9g8QABoAAABGAhAAHAAAABAgAAeCABAAGgAAAEYCEAAbAAAARgIQAB0A" +
        "AAAQIAAHEgAQABsAAABGAhAAEQAAAEYCEAAdAAAAOAAAByIAEAAbAAAAOgAQABoAAAA6ABAAGgAAADIAAAkiABAAGwAAABoAEAAb" +
        "AAAAKgAQAAgAAAABQAAAAAAAvwAAAAhCABAAGwAAADoAEIBBAAAAFwAAAAFAAAAAAIA/OAAAB4IAEAAbAAAAKgAQABsAAAAqABAA" +
        "GwAAADgAAAeCABAAGwAAADoAEAAbAAAAOgAQABsAAAA4AAAHQgAQABsAAAAqABAAGwAAADoAEAAbAAAAMgAACUIAEAAbAAAAGgAQ" +
        "ABsAAAAqABAAGwAAAAFAAAAAAIA/MgAACSIAEAAbAAAAGgAQABsAAAAqABAACgAAAAFAAAAAAIA/OAAAByIAEAAbAAAAGgAQABsA" +
        "AAAqABAAGwAAADIAAApCABAAGwAAAAoAEAAbAAAACgAQAAMAAAAKABCAQQAAABsAAAAyAAAJEgAQABsAAAAKABAAGwAAACoAEAAb" +
        "AAAAAUAAAAAAgD8yAAAJEgAQABsAAAAKABAAGwAAAAoAEAAbAAAAAUAAAJW/1jMOAAAHEgAQABsAAAAKABAAAwAAAAoAEAAbAAAA" +
        "OAAAB0IAEAAbAAAAKgAQAAQAAAA6ABAAFwAAAA8AAAdCABAAGwAAAKYKEAAbAAAA9g8QAAoAAAAAAAAHggAQABsAAAAqABAABAAA" +
        "ADoAEAAXAAAAMgAACUIAEAAbAAAAOgAQAAAAAAA6ABAAGwAAACoAEAAbAAAAAAAAB0IAEAAbAAAAKgAQABsAAAABQAAArMUnNw4A" +
        "AAdCABAAGwAAAAFAAAAAAAA/KgAQABsAAAAAAAAIggAQABoAAAA6ABCAQQAAABoAAAABQAAAAACAPzgAAAeCABAAGwAAADoAEAAa" +
        "AAAAOgAQABoAAAA4AAAHggAQABsAAAA6ABAAGwAAADoAEAAbAAAAOAAAB4IAEAAaAAAAOgAQABoAAAA6ABAAGwAAADIAAAlyABAA" +
        "HgAAAPYPEAAaAAAARgIQABUAAABGAhAAEgAAADgAAAeCABAAGgAAACoAEAAbAAAACgAQABsAAAA4AAAH0gAQABsAAAD2DxAAGgAA" +
        "AAYJEAAeAAAAMgAACXIAEAAbAAAARgIQABoAAABWBRAAGwAAAIYDEAAbAAAAOAAAB3IAEAAbAAAARgIQABgAAABGAhAAGwAAADgA" +
        "AAdyABAAGwAAAPYPEAAXAAAARgIQABsAAAA3AAAJcgAQABwAAABWBRAABwAAAEYCEAAdAAAARgIQABwAAAAxAAAHggAQABoAAAAB" +
        "QAAAd8wrMjoAEAAZAAAARAAABYIAEAAZAAAAOgAQABkAAAA4AAAHcgAQABwAAAD2DxAAGQAAAEYCEAAcAAAANwAACXIAEAAcAAAA" +
        "9g8QABoAAABGAhAAHAAAAEYCEAARAAAAECAAB4IAEAAZAAAARgIQABEAAABGAhAAHAAAABAgAAeCABAAGgAAAEYCEAAcAAAARgIQ" +
        "AAsAAAA4AAAHggAQABkAAAA6ABAAGQAAADoAEAAZAAAAMgAACYIAEAAZAAAAOgAQABkAAAA6ABAACwAAAAFAAAAAAIA/OAAAB4IA" +
        "EAAZAAAAOgAQABkAAAA6ABAAGQAAADQAAAeCABAAGQAAADoAEAAZAAAAAUAAAKzFJzcOAAAHggAQABkAAAAKABAAAwAAADoAEAAZ" +
        "AAAAOAAAB4IAEAAbAAAAOgAQABcAAAA6ABAAFwAAADIAAAmCABAAGwAAADoAEAAbAAAAOgAQABAAAAAKABAAAwAAAEsAAAWCABAA" +
        "GwAAADoAEAAbAAAAOAAAB4IAEAAbAAAAKgAQAAQAAAA6ABAAGwAAADIAAAmCABAAGwAAADoAEAAXAAAAOgAQABEAAAA6ABAAGwAA" +
        "ADQAAAeCABAAGwAAADoAEAAbAAAAAUAAAKzFJzcOAAAHggAQABsAAAABQAAAAAAAPzoAEAAbAAAAAAAACIIAEAAaAAAAOgAQgEEA" +
        "AAAaAAAAAUAAAAAAgD84AAAHEgAQABwAAAA6ABAAGgAAADoAEAAaAAAAOAAABxIAEAAcAAAACgAQABwAAAAKABAAHAAAADgAAAeC" +
        "ABAAGgAAADoAEAAaAAAACgAQABwAAAAyAAAJcgAQABwAAABGAhAAFQAAAPYPEAAaAAAARgIQABIAAAAAAAALcgAQAB0AAABGAhCA" +
        "QQAAABwAAAACQAAAAACAPwAAgD8AAIA/AAAAADgAAAeCABAAGQAAADoAEAAZAAAAOgAQABsAAAA4AAAHcgAQABwAAABGAhAAHAAA" +
        "APYPEAAZAAAAMgAACXIAEAAaAAAARgIQAB0AAABGAhAAGgAAAEYCEAAcAAAAOAAAB3IAEAAYAAAARgIQABgAAABGAhAAGgAAADgA" +
        "AAdyABAAGAAAAPYPEAAXAAAARgIQABgAAAA3AAAJcgAQABgAAABWBRAABwAAAEYCEAAbAAAARgIQABgAAAASAAABNgAACHIAEAAY" +
        "AAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAVAAABAAAAB3IAEAAZAAAARgIQABgAAABGAhAAGQAAABUAAAEeAAAHggAQABYAAAA6ABAA" +
        "FgAAAAFAAAABAAAAFgAAARIAAAEkAAAIEgAQAAAAAAAKgCAAAAAAABcAAAABQAAAAAAAACUAAAcSABAAAAAAAAoAEAAAAAAAAUAA" +
        "ABAAAAAxAAAHEgAQAAEAAAABQAAAAAAAAAoAEAAKAAAAMQAAByIAEAABAAAAAUAAAAAAAAA6ABAABAAAABAAAAeCABAAAQAAAEYC" +
        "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" +
        "CwAAADoAEAAUAAAANAAAB4IAEAAUAAAAOgAQABQAAAABQAAArMUnNw4AAAeCABAAFAAAAAFAAAAAAAA/OgAQABQAAAAAAAAIggAQ" +
        "ABMAAAA6ABCAQQAAABMAAAABQAAAAACAPzgAAAeCABAAGQAAADoAEAATAAAAOgAQABMAAAA4AAAHggAQABkAAAA6ABAAGQAAADoA" +
        "EAAZAAAAOAAAB4IAEAATAAAAOgAQABMAAAA6ABAAGQAAADIAAAlyABAAGgAAAIYDEAAKAAAA9g8QABMAAABGAhAAEgAAAAAAAAty" +
        "ABAAGwAAAEYCEIBBAAAAGgAAAAJAAAAAAIA/AACAPwAAgD8AAAAAOAAAB4IAEAASAAAAOgAQABIAAAA6ABAAFAAAADgAAAdyABAA" +
        "GgAAAEYCEAAaAAAA9g8QABIAAAAyAAAJcgAQABoAAABGAhAAGwAAAEYCEAATAAAARgIQABoAAAA4AAAHcgAQABoAAABGAhAAFQAA" +
        "AEYCEAAaAAAAOAAAB3IAEAAaAAAApgoQABgAAABGAhAAGgAAADcAAAmyABAAGAAAAFYFEAAHAAAARggQABwAAABGCBAAGgAAABUA" +
        "AAE4AAAHggAQABIAAAA6ABAAFgAAADoAEAAWAAAAMgAACYIAEAASAAAAOgAQABIAAAA6ABAAEQAAAAFAAAAAAIA/OAAAB4IAEAAS" +
        "AAAAOgAQABIAAAA6ABAAEgAAADQAAAeCABAAEgAAADoAEAASAAAAAUAAAKzFJzcOAAAHggAQABIAAAA6ABAAEAAAADoAEAASAAAA" +
        "OAAAB4IAEAATAAAAKgAQABgAAAAqABAAGAAAADIAAAmCABAAEwAAADoAEAATAAAAGgAQAA4AAAA6ABAAEAAAAEsAAAWCABAAEwAA" +
        "ADoAEAATAAAAOAAAB4IAEAATAAAAKgAQAAQAAAA6ABAAEwAAADIAAAmCABAAEwAAACoAEAAYAAAAKgAQAAgAAAA6ABAAEwAAADQA" +
        "AAeCABAAEwAAADoAEAATAAAAAUAAAKzFJzcOAAAHggAQABMAAAABQAAAAAAAPzoAEAATAAAAAAAACIIAEAAUAAAAOgAQgEEAAAAX" +
        "AAAAAUAAAAAAgD84AAAHggAQABYAAAA6ABAAFAAAADoAEAAUAAAAOAAAB4IAEAAWAAAAOgAQABYAAAA6ABAAFgAAADgAAAeCABAA" +
        "FAAAADoAEAAUAAAAOgAQABYAAAAyAAAJggAQABQAAAA6ABAAFAAAAAFAAACPwnU/AUAAAArXIz04AAAHggAQABYAAAA6ABAABAAA" +
        "ADoAEAAUAAAAMgAACoIAEAAUAAAAOgAQgEEAAAAEAAAAOgAQABQAAAABQAAAAACAPzgAAAeCABAAEgAAADoAEAASAAAAOgAQABMA" +
        "AAA4AAAHggAQABIAAAA6ABAAFgAAADoAEAASAAAAOAAAB3IAEAAaAAAARgIQABUAAAD2DxAAEgAAADgAAAdyABAAGgAAAKYKEAAY" +
        "AAAARgIQABoAAAAyAAAJcgAQABoAAABGAxAAGAAAAPYPEAAUAAAARgIQABoAAAA3AAAJsgAQABgAAABWBRAAAQAAAEYIEAAaAAAA" +
        "RgwQABgAAAASAAABNgAACLIAEAAYAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAVAAABNiAABoIAEAASAAAAGgAQgEEAAAAKAAAAOAAA" +
        "B4IAEAASAAAAGgAQAAkAAAA6ABAAEgAAADgAAAdyABAAGgAAAJYHEAANAAAA9g8QABIAAAAyAAAJcgAQABoAAABGAhAAGgAAAEYC" +
        "EAAVAAAARgMQABgAAAA3AAAJsgAQABgAAAAGABAAAQAAAEYIEAAaAAAARgwQABgAAAAAAAAHIgAQAAoAAAAaABAACgAAAAFAAAAA" +
        "AAA/OCAAByIAEAAKAAAAGgAQAAoAAAABQAAAq6oqPwAAAAgiABAACgAAACoAEIBBAAAAGAAAABoAEAAKAAAANAAAByIAEAAKAAAA" +
        "GgAQAAoAAAABQAAAAAAAADIAAAxyABAAGgAAAEYCEAARAAAAAkAAADMzsz4zM7M+MzOzPgAAAABGAhAAFwAAABAAAAeCABAAEgAA" +
        "AEYCEAAaAAAARgIQABoAAAAxAAAHggAQABMAAAABQAAAd8wrMjoAEAASAAAARAAABYIAEAASAAAAOgAQABIAAAA4AAAHcgAQABoA" +
        "AAD2DxAAEgAAAEYCEAAaAAAANwAACXIAEAAaAAAA9g8QABMAAABGAhAAGgAAAEYCEAAXAAAAECAACIIAEAASAAAARgIQAAsAAABG" +
        "AhCAQQAAABoAAAA4AAAHggAQABMAAAA6ABAAEgAAADoAEAASAAAAOAAAB4IAEAASAAAAOgAQABIAAAA6ABAAEwAAADgAAAeCABAA" +
        "EgAAADoAEAASAAAAAUAAAAAAAD8yAAAJIgAQAAoAAAAaABAACgAAAAFAAAAAAAA/OgAQABIAAAA4AAAHIgAQAAoAAAAaABAACgAA" +
        "AAoAEAANAAAAOAAAB3IAEAAaAAAAVgUQAAoAAABGAhAAEAAAADIAAAlyABAAGgAAAEYCEAAaAAAARgIQABUAAABGAxAAGAAAADcA" +
        "AAlyABAAGAAAAAYAEAACAAAARgIQABoAAABGAxAAGAAAAAAAAAdyABAAGQAAAEYCEAAYAAAARgIQABkAAAASAAABECAAByIAEAAK" +
        "AAAARgIQABEAAABGAhAAFwAAADEAAAeCABAAEgAAAAFAAAAAAAAAGgAQAAoAAAAfAAQDOgAQABIAAAAAAAAHcgAQABgAAABGAhAA" +
        "CwAAAEYCEAAXAAAAEAAAB4IAEAASAAAARgIQABgAAABGAhAAGAAAADQAAAeCABAAEwAAADoAEAASAAAAAUAAAG8SgzpEAAAFggAQ" +
        "ABMAAAA6ABAAEwAAADgAAAdyABAAGgAAAPYPEAATAAAARgIQABgAAAAQIAAHggAQABMAAABGAhAAFwAAAEYCEAAaAAAAECAAB4IA" +
        "EAAUAAAARgIQABEAAABGAhAAGgAAADgAAAeCABAAFgAAADoAEAATAAAAOgAQABMAAAAyAAAJggAQABYAAAA6ABAAFgAAADoAEAAC" +
        "AAAAAUAAAAAAAL8AAAAIEgAQABcAAAAaABCAQQAAAAoAAAABQAAAAACAPzgAAAciABAAFwAAAAoAEAAXAAAACgAQABcAAAA4AAAH" +
        "IgAQABcAAAAaABAAFwAAABoAEAAXAAAAOAAABxIAEAAXAAAACgAQABcAAAAaABAAFwAAADIAAAkSABAAFwAAADoAEAAWAAAACgAQ" +
        "ABcAAAABQAAAAACAPzIAAAmCABAAFgAAADoAEAAWAAAACgAQAAQAAAABQAAAAACAPzgAAAeCABAAFgAAADoAEAAWAAAACgAQABcA" +
        "AAAyAAAKEgAQABcAAAA6ABAAFAAAAAoAEAADAAAAOgAQgEEAAAAUAAAAMgAACYIAEAAUAAAAOgAQABQAAAAKABAAFwAAAAFAAAAA" +
        "AIA/MgAACYIAEAAUAAAAOgAQABQAAAA6ABAAFAAAAAFAAACVv9YzDgAAB4IAEAAUAAAACgAQAAMAAAA6ABAAFAAAADgAAAcSABAA" +
        "FwAAACoAEAAEAAAAGgAQAAoAAAAPAAAHEgAQABcAAAAGABAAFwAAAFYFEAAEAAAAAAAAByIAEAAXAAAAKgAQAAQAAAAaABAACgAA" +
        "ADIAAAkSABAAFwAAADoAEAAAAAAAGgAQABcAAAAKABAAFwAAAAAAAAcSABAAFwAAAAoAEAAXAAAAAUAAAKzFJzcOAAAHEgAQABcA" +
        "AAABQAAAAAAAPwoAEAAXAAAAAAAACIIAEAATAAAAOgAQgEEAAAATAAAAAUAAAAAAgD84AAAHIgAQABcAAAA6ABAAEwAAADoAEAAT" +
        "AAAAOAAAByIAEAAXAAAAGgAQABcAAAAaABAAFwAAADgAAAeCABAAEwAAADoAEAATAAAAGgAQABcAAAAyAAAJ4gAQABcAAAD2DxAA" +
        "EwAAAAYOEAAKAAAABgkQABIAAAA4AAAHggAQABMAAAA6ABAAFAAAAAoAEAAXAAAAOAAAB3IAEAAXAAAA9g8QABMAAACWBxAAFwAA" +
        "ADIAAAlyABAAFwAAAEYCEAATAAAA9g8QABYAAABGAhAAFwAAADgAAAdyABAAFwAAAEYCEAAVAAAARgIQABcAAAA4AAAHcgAQABcA" +
        "AABWBRAACgAAAEYCEAAXAAAANwAACXIAEAAYAAAAVgUQAAcAAABGAhAAGgAAAEYCEAAYAAAAMQAAB4IAEAATAAAAAUAAAHfMKzI6" +
        "ABAAEgAAAEQAAAWCABAAEgAAADoAEAASAAAAOAAAB3IAEAAYAAAA9g8QABIAAABGAhAAGAAAADcAAAlyABAAGAAAAPYPEAATAAAA" +
        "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" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    // Precompiled SM 4.0 DXBC (2180 bytes)
    private static readonly byte[] _ShadowCasterOpaqueVs = Convert.FromBase64String(
        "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" +
        "AAAAAAA=");

    // Precompiled SM 4.0 DXBC (168 bytes)
    private static readonly byte[] _ShadowCasterOpaquePs = Convert.FromBase64String(
        "RFhCQyQs9auIc0dosAOa7cFBdJABAAAAqAAAAAMAAAAsAAAAhAAAAJQAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAAAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTggAAAAAAAAACAAAAFNI" +
        "RFIMAAAAQAAAAAMAAAA+AAAB");

    // Precompiled SM 4.0 DXBC (424 bytes)
    private static readonly byte[] _ShadowCasterAlphaClipPs = Convert.FromBase64String(
        "RFhCQ5nSPpZA5UpwpT1URNQVgqYBAAAAqAEAAAMAAAAsAAAAhAAAAJQAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTggAAAAAAAAACAAAAFNI" +
        "RFIMAQAAQAAAAEMAAABZAAAERo4gAAAAAAAMAAAAWgAAAwBgEAAAAAAAWBgABABwEAAAAAAAVVUAAGIQAAMyEBAAAQAAAGgAAAIC" +
        "AAAAMQAACBIAEAAAAAAAAUAAAAAAAAAagCAAAAAAAAsAAAA3AAAKEgAQAAAAAAAKABAAAAAAABqAIAAAAAAACwAAAAFAAAAAAIA/" +
        "RQAACfIAEAABAAAARhAQAAEAAABGfhAAAAAAAABgEAAAAAAAMgAACxIAEAAAAAAAOgAQAAEAAAAKABAAAAAAAAqAIIBBAAAAAAAA" +
        "AAsAAAAxAAAHEgAQAAAAAAAKABAAAAAAAAFAAAAAAAAADQAEAwoAEAAAAAAAPgAAAQ==");

    // Precompiled SM 4.0 DXBC (508 bytes)
    private static readonly byte[] _FullscreenVs = Convert.FromBase64String(
        "RFhCQ2A+3twZMghmOOoQSVaexrcBAAAA/AEAAAMAAAAsAAAAYAAAALgAAABJU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAAGAAAAAQAA" +
        "AAAAAAABAQAAU1ZfVmVydGV4SUQAT1NHTlAAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMA" +
        "AAABAAAAAwwAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq1NIRFI8AQAAQAABAE8AAABgAAAEEhAQAAAAAAAGAAAAZwAABPIgEAAA" +
        "AAAAAQAAAGUAAAMyIBAAAQAAAGgAAAIBAAAAKQAABxIAEAAAAAAAChAQAAAAAAABQAAAAQAAAAEAAAcSABAAAAAAAAoAEAAAAAAA" +
        "AUAAAAIAAABWAAAFEgAQAAAAAAAKABAAAAAAADIAAAkSIBAAAAAAAAoAEAAAAAAAAUAAAAAAAEABQAAAAACAvwEAAAdCABAAAAAA" +
        "AAoQEAAAAAAAAUAAAAIAAABWAAAFIgAQAAAAAAAqABAAAAAAADIAAAoiIBAAAAAAABoAEIBBAAAAAAAAAAFAAAAAAABAAUAAAAAA" +
        "gD82AAAFMiAQAAEAAABGABAAAAAAADYAAAjCIBAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAIA/PgAAAQ==");

    // Precompiled SM 4.0 DXBC (8352 bytes)
    private static readonly byte[] _AcesTonemapResolvePs = Convert.FromBase64String(
        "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" +
        "AAAAAAAAAAAA");

    // Precompiled SM 4.0 DXBC (1128 bytes)
    private static readonly byte[] _BuiltinGammaMergePs = Convert.FromBase64String(
        "RFhCQ5SWEwg7rh+yjtQr3I62fccBAAAAaAQAAAUAAAA0AAAA2AAAADABAABkAQAA7AMAAFJERUacAAAAAAAAAAAAAAACAAAAHAAAAAAE//8A" +
        "gQAAdAAAAFwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAagAAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0AAABMaW5lYXJTYW1w" +
        "bGVyAFNvdXJjZVRleABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTlAAAAACAAAACAAAADgAAAAAAAAAAQAA" +
        "AAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAA" +
        "AAAAAAAAAAADAAAAAAAAAA8AAABTVl9UYXJnZXQAq6tTSERSgAIAAEAAAACgAAAAWgAAAwBgEAAAAAAAWBgABABwEAAAAAAAVVUAAGIQAAMy" +
        "EBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIDAAAASAAAC/IAEAAAAAAARhAQAAEAAAA2eRAAAAAAAABgEAAAAAAAAUAAAAAAAAA0AAAK4gAQAAAA" +
        "AABWDhAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAAHQAABxIAEAABAAAAAUAAAG8SgzoKABAAAAAAABAAAAciABAAAQAAAJYHEAAAAAAAlgcQ" +
        "AAAAAAAdAAAHIgAQAAEAAAABQAAAvTeGNRoAEAABAAAAAQAABxIAEAABAAAAGgAQAAEAAAAKABAAAQAAAA0ABAMKABAAAQAAADgAAApyABAA" +
        "AQAAAJYHEAAAAAAAAkAAAJGDnj2Rg549kYOePQAAAAAAAAAKcgAQAAIAAACWBxAAAAAAAAJAAACuR2E9rkdhPa5HYT0AAAAAOAAACnIAEAAC" +
        "AAAARgIQAAIAAAACQAAAb6dyP2+ncj9vp3I/AAAAAC8AAAVyABAAAgAAAEYCEAACAAAAOAAACnIAEAACAAAARgIQAAIAAAACQAAAmpkZQJqZ" +
        "GUCamRlAAAAAABkAAAVyABAAAgAAAEYCEAACAAAAHQAACuIAEAAAAAAAAkAAAAAAAADmriU95q4lPeauJT1WDhAAAAAAADcAAAlyIBAAAAAA" +
        "AJYHEAAAAAAARgIQAAEAAABGAhAAAgAAADEAAAciABAAAAAAAAFAAABvEoM6CgAQAAAAAAA2IAAFEgAQAAAAAAAKABAAAAAAADcAAAmCIBAA" +
        "AAAAABoAEAAAAAAACgAQAAAAAAABQAAAAACAPz4AAAFTVEFUdAAAABMAAAADAAAAAAAAAAIAAAAMAAAAAAAAAAEAAAABAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    // Precompiled SM 4.0 DXBC (1868 bytes)
    private static readonly byte[] _BuiltinGammaTransparentMergePs = Convert.FromBase64String(
        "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" +
        "AAAAAAA=");

    // Precompiled SM 4.0 DXBC (2900 bytes)
    // Precompiled SM 4.0 DXBC (960 bytes)
    private static readonly byte[] _LinearToSrgbCopyPs = Convert.FromBase64String(
        "RFhCQ/KIk30Qu09QP/tiMP5v5uMBAAAAwAMAAAUAAAA0AAAA2AAAADABAABkAQAARAMAAFJERUacAAAAAAAAAAAAAAACAAAAHAAAAAAE//8A" +
        "gQAAdAAAAFwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAagAAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0AAABMaW5lYXJTYW1w" +
        "bGVyAFNvdXJjZVRleABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTlAAAAACAAAACAAAADgAAAAAAAAAAQAA" +
        "AAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAA" +
        "AAAAAAAAAAADAAAAAAAAAA8AAABTVl9UYXJnZXQAq6tTSERS2AEAAEAAAAB2AAAAWgAAAwBgEAAAAAAAWBgABABwEAAAAAAAVVUAAGIQAAMy" +
        "EBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIDAAAASAAAC/IAEAAAAAAARhAQAAEAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAAA0AAAKcgAQAAEA" +
        "AABGAhAAAAAAAAJAAAC9N4Y1vTeGNb03hjUAAAAALwAABXIAEAABAAAARgIQAAEAAAA4AAAKcgAQAAEAAABGAhAAAQAAAAJAAABVVdU+VVXV" +
        "PlVV1T4AAAAAGQAABXIAEAABAAAARgIQAAEAAAAyAAAPcgAQAAEAAABGAhAAAQAAAAJAAAA9Coc/PQqHPz0Khz8AAAAAAkAAAK5HYb2uR2G9" +
        "rkdhvQAAAAA0AAAKcgAQAAAAAABGAhAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAANiAABYIgEAAAAAAAOgAQAAAAAAA4AAAKcgAQAAIAAABG" +
        "AhAAAAAAAAJAAABSuE5BUrhOQVK4TkEAAAAAHQAACnIAEAAAAAAAAkAAABwuTTscLk07HC5NOwAAAABGAhAAAAAAADcAAAlyIBAAAAAAAEYC" +
        "EAAAAAAARgIQAAIAAABGAhAAAQAAAD4AAAFTVEFUdAAAAAwAAAADAAAAAAAAAAIAAAAIAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    private static readonly byte[] _ScreenSpaceShadowCollectPs = Convert.FromBase64String(
        "RFhCQ+GS+8CEzPVkAud05NDiYYUBAAAABE0AAAUAAAA0AAAAwAMAABgEAABMBAAAiEwAAFJERUaEAwAAAQAAABABAAAFAAAAHAAAAAAE//8AgQQAXAMAALwA" +
        "AAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAyQAAAAMAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAMAAADaAAAAAgAAAAUAAAAEAAAA/////wAAAAABAAAA" +
        "AQAAAOcAAAACAAAABQAAAAQAAAD/////AQAAAAEAAAANAAAA+gAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAEAAABQb2ludFNhbXBsZXIAU2hhZG93Q21w" +
        "U2FtcGxlcgBEZXB0aFRleHR1cmUATWFpbkxpZ2h0U2hhZG93bWFwAFNjcmVlblNwYWNlU2hhZG93Q2IAq6v6AAAADAAAACgBAADgAQAAAAAAAAAAAABIAgAA" +
        "AAAAAEAAAAACAAAAVAIAAAAAAABkAgAAQAAAAEAAAAACAAAAVAIAAAAAAAB7AgAAgAAAAEAAAAACAAAAVAIAAAAAAACRAgAAwAAAAEAAAAACAAAAVAIAAAAA" +
        "AACnAgAAAAEAAEAAAAACAAAAVAIAAAAAAAC9AgAAQAEAAEAAAAACAAAA1AIAAAAAAADkAgAAgAEAABAAAAACAAAA+AIAAAAAAAAIAwAAkAEAABAAAAACAAAA" +
        "+AIAAAAAAAAXAwAAoAEAABAAAAACAAAA+AIAAAAAAAAhAwAAsAEAABAAAAACAAAA+AIAAAAAAAA3AwAAwAEAABAAAAACAAAA+AIAAAAAAABOAwAA0AEAABAA" +
        "AAACAAAA+AIAAAAAAABJbnZWaWV3UHJvagACAAMABAAEAAAAAAAAAAAATWFpbkxpZ2h0V29ybGRUb1NoYWRvdwBDYXNjYWRlV29ybGRUb1NoYWRvdzEAQ2Fz" +
        "Y2FkZVdvcmxkVG9TaGFkb3cyAENhc2NhZGVXb3JsZFRvU2hhZG93MwBDYXNjYWRlU3BsaXRTcGhlcmVzAKurqwEAAwABAAQABAAAAAAAAABDYXNjYWRlU3Bs" +
        "aXRTcVJhZGlpAAEAAwABAAQAAAAAAAAAAABDYXNjYWRlQm9yZGVycwBDYW1lcmFQb3MATWFpbkxpZ2h0U2hhZG93UGFyYW1zAE1haW5MaWdodFNoYWRvd21h" +
        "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" +
        "cgAQAAYAAABGAhAAAQAAAAYAEAAAAAAARoIggEEAAAAAAAAAFQAAABAAAAcSABAAAwAAAEYCEAAGAAAARgIQAAYAAAAdAAAIIgAQAAMAAAAagCAAAAAAABgA" +
        "AAAKABAAAwAAAAEAAAciABAAAwAAABoAEAADAAAAGgAQAAQAAAAOAAAIIgAQAAYAAAAKABAAAwAAABqAIAAAAAAAGAAAADYAAAhSABAABgAAAAJAAAABAAAA" +
        "AAAAAAIAAAAAAAAANwAACTIAEAADAAAAVgUQAAMAAABGABAABgAAAEYAEAAFAAAANwAACTIAEAADAAAA9g8QAAIAAABGABAAAwAAAEYAEAAFAAAAIgAAB4IA" +
        "EAACAAAACgAQAAMAAAABQAAAAAAAAAEAAAeCABAAAgAAADoAEAACAAAAKgAQAAMAAAAyAAALcgAQAAUAAABGAhAAAQAAAAYAEAAAAAAARoIggEEAAAAAAAAA" +
        "FgAAABAAAAdCABAAAwAAAEYCEAAFAAAARgIQAAUAAAAdAAAIEgAQAAQAAAAqgCAAAAAAABgAAAAqABAAAwAAAAEAAAcSABAABAAAAAoAEAAEAAAAKgAQAAQA" +
        "AAAOAAAIggAQAAYAAAAqABAAAwAAACqAIAAAAAAAGAAAADcAAAkyABAABAAAAAYAEAAEAAAA5goQAAYAAABGABAAAwAAADcAAAkyABAAAwAAAPYPEAACAAAA" +
        "RgAQAAQAAABGABAAAwAAACIAAAeCABAAAgAAAAoAEAADAAAAAUAAAAAAAAABAAAHggAQAAIAAAA6ABAAAgAAADoAEAADAAAAMgAAC3IAEAAEAAAARgIQAAEA" +
        "AAAGABAAAAAAAEaCIIBBAAAAAAAAABcAAAAQAAAHQgAQAAMAAABGAhAABAAAAEYCEAAEAAAAHQAACIIAEAADAAAAOoAgAAAAAAAYAAAAKgAQAAMAAAABAAAH" +
        "ggAQAAMAAAA6ABAAAwAAADoAEAAEAAAADgAACCIAEAAEAAAAKgAQAAMAAAA6gCAAAAAAABgAAAA2AAAFEgAQAAQAAAABQAAAAwAAADcAAAnCABAAAwAAAPYP" +
        "EAADAAAABgQQAAQAAAAGBBAAAwAAADcAAAkyABAAAwAAAPYPEAACAAAA5goQAAMAAABGABAAAwAAACEAAAeCABAAAgAAAAoAEAADAAAAAUAAAAAAAAAfAAQD" +
        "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" +
        "BAAAAOYKEAAFAAAABnAQAAEAAAAAYBAAAQAAADoAEAACAAAAMgAACUIAEAAAAAAACgAQAAQAAAABQAAAAACAQCoAEAAAAAAAMgAADTIAEAACAAAARoAgAAAA" +
        "AAAcAAAAAkAAAAAAAEAAAABAAAAAAAAAAABGABAAAgAAADQAAAcyABAAAgAAAEYAEAADAAAARgAQAAIAAAAzAAAHMgAQAAIAAADmChAAAwAAAEYAEAACAAAA" +
        "RwAACxIAEAACAAAARgAQAAIAAAAGcBAAAQAAAABgEAABAAAAOgAQAAIAAAAAAAAHQgAQAAAAAAAqABAAAAAAAAoAEAACAAAAOAAAB0IAEAACAAAAKgAQAAAA" +
        "AAABQAAAAACAOxUAAAESAAABNgAABUIAEAACAAAAAUAAAAAAgD8VAAABAAAACEIAEAAAAAAAOgAQgEEAAAABAAAAKgAQAAIAAAAyAAAJggAQAAEAAAA6ABAA" +
        "AAAAACoAEAAAAAAAOgAQAAEAAAAVAAABFQAAARIAAAE2AAAFggAQAAEAAAABQAAAAACAPxUAAAEVAAABAAAAB0IAEAAAAAAAOgAQAAEAAAABQAAAAACAvzIA" +
        "AAkiABAAAAAAABoAEAAAAAAAKgAQAAAAAAABQAAAAACAPzIAAAvSABAAAAAAAAYJEAABAAAABgAQAAAAAAAGiSCAQQAAAAAAAAAaAAAAEAAABxIAEAAAAAAA" +
        "hgMQAAAAAACGAxAAAAAAADIgAAsSABAAAAAAAAoAEAAAAAAAKoAgAAAAAAAbAAAAOoAgAAAAAAAbAAAAAAAACEIAEAAAAAAAGgAQgEEAAAAAAAAAAUAAAAAA" +
        "gD8yAAAJciAQAAAAAAAGABAAAAAAAKYKEAAAAAAAVgUQAAAAAAA2AAAFgiAQAAAAAAABQAAAAACAPz4AAAFTVEFUdAAAAD8CAAAMAAAABAAAAAIAAABmAQAA" +
        "EAAAABkAAAALAAAADwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAABOAAAAAAAAAAAAAAAiAAAADwAAAAUAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAA");

    // Precompiled SM 4.0 DXBC (508 bytes)
    private static readonly byte[] _CubemapPrefilterVs = Convert.FromBase64String(
        "RFhCQ8L77Jr6g7j8TtL0KZzJVkQBAAAAzAIAAAUAAAA0AAAAgAAAALQAAAAMAQAAUAIAAFJERUZEAAAAAAAAAAAAAAAAAAAAHAAA" +
        "AAAE/v8AgQAAHAAAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOLAAAAAEAAAAIAAAAIAAAAAAA" +
        "AAAGAAAAAQAAAAAAAAABAQAAU1ZfVmVydGV4SUQAT1NHTlAAAAACAAAACAAAADgAAAAAAAAAAQAAAAMAAAAAAAAADwAAAEQAAAAA" +
        "AAAAAAAAAAMAAAABAAAAAwwAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq1NIRFI8AQAAQAABAE8AAABgAAAEEhAQAAAAAAAGAAAA" +
        "ZwAABPIgEAAAAAAAAQAAAGUAAAMyIBAAAQAAAGgAAAIBAAAAKQAABxIAEAAAAAAAChAQAAAAAAABQAAAAQAAAAEAAAcSABAAAAAA" +
        "AAoAEAAAAAAAAUAAAAIAAABWAAAFEgAQAAAAAAAKABAAAAAAADIAAAkSIBAAAAAAAAoAEAAAAAAAAUAAAAAAAEABQAAAAACAvwEA" +
        "AAdCABAAAAAAAAoQEAAAAAAAAUAAAAIAAABWAAAFIgAQAAAAAAAqABAAAAAAADIAAAoiIBAAAAAAABoAEIBBAAAAAAAAAAFAAAAA" +
        "AABAAUAAAAAAgD82AAAFMiAQAAEAAABGABAAAAAAADYAAAjCIBAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAIA/PgAAAVNUQVR0AAAA" +
        "CgAAAAEAAAAAAAAAAwAAAAIAAAABAAAAAgAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAIAAAAAAAAAAgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // Precompiled SM 4.0 DXBC (4168 bytes)
    private static readonly byte[] _CubemapPrefilterPs = Convert.FromBase64String(
        "RFhCQyaQ2MkzjPNW87YX75xj/hUBAAAAgBIAAAUAAAA0AAAA3AEAADQCAABoAgAABBIAAFJERUagAQAAAQAAALAAAAADAAAAHAAA" +
        "AAAE//8AgQAAdwEAAHwAAAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAjwAAAAIAAAAFAAAACQAAAP////8AAAAAAQAAAA0A" +
        "AACdAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAQAAAExpbmVhckNsYW1wU2FtcGxlcgBTb3VyY2VDdWJlbWFwAEN1YmVtYXBQ" +
        "cmVmaWx0ZXJDYgCdAAAABAAAAMgAAAAQAAAAAAAAAAAAAAAoAQAAAAAAAAQAAAACAAAANAEAAAAAAABEAQAABAAAAAQAAAACAAAA" +
        "UAEAAAAAAABgAQAACAAAAAQAAAACAAAAUAEAAAAAAABrAQAADAAAAAQAAAACAAAANAEAAAAAAABGYWNlSW5kZXgAq6sAABMAAQAB" +
        "AAAAAAAAAAAAUm91Z2huZXNzAKurAAADAAEAAQAAAAAAAAAAAFNvdXJjZVNpemUAU2FtcGxlQ291bnQATWljcm9zb2Z0IChSKSBI" +
        "TFNMIFNoYWRlciBDb21waWxlciAxMC4xAKtJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAAAAAAAAAPAAAARAAAAAAAAAAA" +
        "AAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAAAAAAAAAAAAAAAAMAAAAAAAAA" +
        "DwAAAFNWX1RhcmdldACrq1NIRFKUDwAAQAAAAOUDAABZAAAERo4gAAAAAAABAAAAWgAAAwBgEAAAAAAAWDAABABwEAAAAAAAVVUA" +
        "AGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIIAAAAIAAAC/IAEAAAAAAABoAgAAAAAAAAAAAAAkAAAAEAAAACAAAAAwAAAAQA" +
        "AAAyAAAJEgAQAAEAAAAKEBAAAQAAAAFAAAAAAABAAUAAAAAAgL82AAAFQgAQAAEAAAABQAAAAACAPzIAAAkSABAAAgAAAAoQEAAB" +
        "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" +
        "AAAFEgAQAAYAAAAKABAABgAAADgAAAcSABAABgAAAAoAEAAGAAAAAUAAAAAAAD80AAAHEgAQAAYAAAAKABAABgAAAAFAAAAAAAAA" +
        "MwAABxIAEAAGAAAAOgAQAAMAAAAKABAABgAAAEgAAAvyABAABwAAAJYHEAAFAAAARn4QAAAAAAAAYBAAAAAAAAoAEAAGAAAANAAA" +
        "CuIAEAAFAAAABgkQAAcAAAACQAAAAAAAAAAAAAAAAAAAAAAAADIAAAlyABAABAAAAJYHEAAFAAAAVgUQAAYAAABGAhAABAAAAAAA" +
        "AAeCABAABAAAADoAEAAEAAAAGgAQAAYAAAAVAAABHgAABxIAEAAFAAAACgAQAAUAAAABQAAAAQAAABYAAAExAAAHggAQAAAAAAAB" +
        "QAAAF7fRODoAEAAEAAAADgAAB3IAEAABAAAARgIQAAQAAAD2DxAABAAAAEgAAAvyABAAAgAAAEYCEAAAAAAARn4QAAAAAAAAYBAA" +
        "AAAAAAFAAAAAAAAANAAACnIAEAAAAAAARgIQAAIAAAACQAAAAAAAAAAAAAAAAAAAAAAAADcAAAlyIBAAAAAAAPYPEAAAAAAARgIQ" +
        "AAEAAABGAhAAAAAAADYAAAWCIBAAAAAAAAFAAAAAAIA/PgAAAVNUQVR0AAAAhQAAAAgAAAAAAAAAAgAAAE4AAAAMAAAACgAAAAIA" +
        "AAADAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAwAAAAAAAAAAAAAAAAAAAAkAAAAIAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAA=");

    /// <summary>Fallback PBR vertex shader (vs_4_0). Inputs: POSITION, NORMAL, TANGENT, COLOR, TEXCOORD0, TEXCOORD1.</summary>
    internal static byte[] FallbackPbrVs => _FallbackPbrVs;

    /// <summary>Fallback PBR pixel shader (ps_4_0). Outputs linear HDR RGBA into Rgba16Float.</summary>
    internal static byte[] FallbackPbrPs => _FallbackPbrPs;

    /// <summary>Fallback ShadowCaster vertex shader (vs_4_0). Applies Unity-style depth and normal bias.</summary>
    internal static byte[] ShadowCasterOpaqueVs => _ShadowCasterOpaqueVs;

    /// <summary>Fallback ShadowCaster opaque pixel shader (ps_4_0, zero render targets).</summary>
    internal static byte[] ShadowCasterOpaquePs => _ShadowCasterOpaquePs;

    /// <summary>Fallback ShadowCaster alpha-clip pixel shader (ps_4_0, clips t0 alpha against Cutoff.x).</summary>
    internal static byte[] ShadowCasterAlphaClipPs => _ShadowCasterAlphaClipPs;

    /// <summary>Procedural SV_VertexID fullscreen triangle vertex shader (vs_4_0, draw 3 vertices).</summary>
    internal static byte[] FullscreenVs => _FullscreenVs;

    /// <summary>Applies camera grading and tone mapping before linear-to-sRGB conversion (ps_4_0).</summary>
    internal static byte[] AcesTonemapResolvePs => _AcesTonemapResolvePs;

    /// <summary>Built-in gamma-to-linear HDR merge pixel shader (ps_4_0, discards untouched zero-alpha pixels).</summary>
    internal static byte[] BuiltinGammaMergePs => _BuiltinGammaMergePs;

    /// <summary>Built-in transparent gamma-to-linear premultiplied HDR merge pixel shader (ps_4_0).</summary>
    internal static byte[] BuiltinGammaTransparentMergePs => _BuiltinGammaTransparentMergePs;

    /// <summary>Extended linear-to-sRGB copy pixel shader for gamma camera texture inputs (ps_4_0).</summary>
    internal static byte[] LinearToSrgbCopyPs => _LinearToSrgbCopyPs;

    /// <summary>Built-in screen-space reversed-Z 9-tap PCF directional shadow collector pixel shader (ps_4_0).</summary>
    internal static byte[] ScreenSpaceShadowCollectPs => _ScreenSpaceShadowCollectPs;

    /// <summary>Procedural SV_VertexID fullscreen triangle vertex shader for cubemap mip prefiltering (vs_4_0).</summary>
    internal static byte[] CubemapPrefilterVs => _CubemapPrefilterVs;

    /// <summary>GGX importance-sampled cubemap face prefilter pixel shader (ps_4_0, crisp pass-through at mip 0).</summary>
    internal static byte[] CubemapPrefilterPs => _CubemapPrefilterPs;

    /// <summary>Octahedral reflection probe atlas bake pixel shader (ps_4_0, encodes cubemap into URP probe atlas).</summary>
    internal static byte[] ReflectionProbeAtlasPs { get; } = Convert.FromBase64String(
        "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" +
        "AAAAAAAAAAAAAA==");

    // Precompiled SM 4.0 DXBC (1336 bytes)
    private static readonly byte[] _HdrpSkyCopyPs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (1160 bytes)
    private static readonly byte[] _HdrpSkyStripPs = Convert.FromBase64String(
        "RFhCQ3HTolOfVMcoyZNI4X+J8/oBAAAAiAQAAAMAAAAsAAAAhAAAALgAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAA" +
        "AAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFLIAwAAQAAAAPIAAABZAAAERo4gAAAAAAABAAAAWgAAAwBgEAAA" +
        "AAAAWDAABABwEAAAAAAAVVUAAGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIFAAAAMgAACUIAEAAAAAAAGhAQAAEAAAABQAAA" +
        "AAAAQAFAAAAAAIC/MgAACSIAEAABAAAAGhAQAAEAAAABQAAAAAAAwAFAAAAAAIA/OAAAB4IAEAAAAAAAChAQAAEAAAABQAAAAADA" +
        "QEEAAAWCABAAAAAAADoAEAAAAAAAHAAABYIAEAAAAAAAOgAQAAAAAABUAAAHggAQAAAAAAA6ABAAAAAAAAFAAAAFAAAAVgAABYIA" +
        "EAABAAAAOgAQAAAAAAAyAAAKggAQAAEAAAAKEBAAAQAAAAFAAAAAAMBAOgAQgEEAAAABAAAAMgAACRIAEAACAAAAOgAQAAEAAAAB" +
        "QAAAAAAAQAFAAAAAAIC/IAAACvIAEAADAAAA9g8QAAAAAAACQAAAAQAAAAIAAAADAAAABAAAADYAAAVCABAABAAAAAFAAAAAAIC/" +
        "NgAABhIAEAAEAAAACgAQgEEAAAACAAAANgAACGIAEAACAAAAAkAAAAAAAAAAAIA/AACAvwAAAAA3AAAJUgAQAAEAAAD2DxAAAwAA" +
        "AAYBEAACAAAABgIQAAQAAAAyAAAJggAQAAIAAAAaEBAAAQAAAAFAAAAAAADAAUAAAAAAgD83AAAJcgAQAAEAAACmChAAAwAAAIYD" +
        "EAACAAAARgIQAAEAAAA2AAAFMgAQAAAAAABGABAAAgAAADcAAAlyABAAAAAAAFYFEAADAAAARgIQAAAAAABGAhAAAQAAADcAAAly" +
        "ABAAAAAAAAYAEAADAAAA5ggQAAIAAABGAhAAAAAAADgAAApyABAAAQAAANYEEAACAAAAAkAAAAAAgD8AAIA/AACAvwAAAAA3AAAJ" +
        "cgAQAAAAAAD2DxAAAAAAAEYCEAAAAAAARgIQAAEAAAAQAAAHggAQAAAAAABGAhAAAAAAAEYCEAAAAAAARAAABYIAEAAAAAAAOgAQ" +
        "AAAAAAA4AAAHcgAQAAAAAAD2DxAAAAAAAEYCEAAAAAAASAAADPIAEAAAAAAARgIQAAAAAABGfhAAAAAAAABgEAAAAAAACoAgAAAA" +
        "AAAAAAAANAAACnIAEAAAAAAARgIQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADMAAApyIBAAAAAAAEYCEAAAAAAAAkAAAADgf0cA" +
        "4H9HAOB/RwAAAAA2AAAFgiAQAAAAAAABQAAAAACAPz4AAAE=");

    // Precompiled SM 4.0 DXBC (1332 bytes)
    private static readonly byte[] _HdrpSkyBackdropPs = Convert.FromBase64String(
        "RFhCQw/G8Dt5VojCQomgl/ReYKYBAAAANAUAAAMAAAAsAAAAhAAAALgAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAA" +
        "AAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFJ0BAAAQAAAAB0BAABZAAAERo4gAAAAAAAHAAAAWgAAAwBgEAAA" +
        "AAAAWDAABABwEAAAAAAAVVUAAFgYAAQAcBAAAQAAAFVVAABiEAADMhAQAAEAAABlAAAD8iAQAAAAAABoAAACAwAAADEAAAsyABAA" +
        "AAAAAAJAAAAAAAA/AAAAPwAAAAAAAAAAdo8gAAAAAAAEAAAALQAACvIAEAABAAAAAkAAAAAAAAAAAAAAAAAAAAAAAABGfhAAAQAA" +
        "ADQAAAdCABAAAAAAAAoAEAABAAAAAUAAAAAAAAA0AAAIggAQAAAAAAAKgCAAAAAAAAQAAAABQAAAAAAAADcAAAkSABAAAAAAAAoA" +
        "EAAAAAAAKgAQAAAAAAA6ABAAAAAAAB8ABAMaABAAAAAAADQAAAviABAAAAAAAAaJIAAAAAAABQAAAAJAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAOAAAB+IAEAAAAAAABgAQAAAAAABWDhAAAAAAADMAAApyIBAAAAAAAJYHEAAAAAAAAkAAAADgf0cA4H9HAOB/RwAAAAA2AAAF" +
        "giAQAAAAAAABQAAAAACAPz4AAAEVAAABEAAACSIAEAAAAAAARoIgAAAAAAAGAAAARoIgAAAAAAAGAAAARAAABSIAEAAAAAAAGgAQ" +
        "AAAAAAA4AAAI4gAQAAAAAABWBRAAAAAAAAaJIAAAAAAABgAAADIAAAkSABAAAQAAAAoQEAABAAAAAUAAAAAAAEABQAAAAACAvzIA" +
        "AAoiABAAAQAAABoQEIBBAAAAAQAAAAFAAAAAAABAAUAAAAAAgD84AAAI8gAQAAIAAABWBRAAAQAAAEaOIAAAAAAAAQAAADIAAAry" +
        "ABAAAQAAAAYAEAABAAAARo4gAAAAAAAAAAAARg4QAAIAAAAyAAAN8gAQAAEAAABGjiAAAAAAAAIAAAACQAAAAAAAPwAAAD8AAAA/" +
        "AAAAP0YOEAABAAAAAAAACPIAEAABAAAARg4QAAEAAABGjiAAAAAAAAMAAAAOAAAHcgAQAAEAAABGAhAAAQAAAPYPEAABAAAAEAAA" +
        "B4IAEAABAAAARgIQAAEAAABGAhAAAQAAAEQAAAWCABAAAQAAADoAEAABAAAAOAAAB3IAEAABAAAA9g8QAAEAAABGAhAAAQAAADEA" +
        "AAiCABAAAQAAAAFAAAAAAAA/KoAgAAAAAAAEAAAANwAACeIAEAAAAAAA9g8QAAEAAABWDhAAAAAAAAYJEAABAAAASAAAC/IAEAAB" +
        "AAAAlgcQAAAAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAAA0AAAK4gAQAAAAAAAGCRAAAQAAAAJAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "MwAACuIAEAAAAAAAVg4QAAAAAAACQAAAAAAAAADgf0cA4H9HAOB/RzgAAAdyABAAAAAAAAYAEAAAAAAAlgcQAAAAAAAzAAAKciAQ" +
        "AAAAAABGAhAAAAAAAAJAAAAA4H9HAOB/RwDgf0cAAAAANgAABYIgEAAAAAAAAUAAAAAAgD8+AAAB");

    // Precompiled SM 4.0 DXBC (1312 bytes)
    private static readonly byte[] _HdrpApplyDistortionPs = Convert.FromBase64String(
        "RFhCQ7JzSTEqeI5BmDDBPdm8baABAAAAIAUAAAMAAAAsAAAAhAAAALgAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAwAARAAAAAAAAAAAAAAAAwAAAAEAAAADAAAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAA" +
        "AAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFJgBAAAQAAAABgBAABZAAAERo4gAAAAAAABAAAAWgAAAwBgEAAA" +
        "AAAAWBgABABwEAAAAAAAVVUAAFgYAAQAcBAAAQAAAFVVAABkIAAEMhAQAAAAAAABAAAAZQAAA/IgEAAAAAAAaAAAAgMAAAAbAAAF" +
        "MgAQAAAAAABGEBAAAAAAADYAAAjCABAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAALQAAB/IAEAABAAAARg8QAAAAAABGfhAAAQAA" +
        "ABgAAAdCABAAAQAAACoAEAABAAAAAUAAAAAAAAAfAAQDKgAQAAEAAAAtAAAH8iAQAAAAAABGDhAAAAAAAEZ+EAAAAAAAPgAAARUA" +
        "AAEbAAAGwgAQAAAAAAAGhCAAAAAAAAAAAAAkAAAKwgAQAAAAAACmDhAAAAAAAAJAAAAAAAAAAAAAAAEAAAABAAAAGwAABcIAEAAB" +
        "AAAABgQQAAEAAAAeAAAHMgAQAAAAAABGABAAAAAAAOYKEAABAAAAIgAACsIAEAABAAAABgQQAAAAAAACQAAAAAAAAAAAAAAAAAAA" +
        "AAAAADwAAAdCABAAAQAAADoAEAABAAAAKgAQAAEAAAAhAAAHMgAQAAIAAABGABAAAAAAAOYKEAAAAAAAPAAAB0IAEAABAAAAKgAQ" +
        "AAEAAAAKABAAAgAAADwAAAdCABAAAQAAABoAEAACAAAAKgAQAAEAAAAeAAAKwgAQAAAAAACmDhAAAAAAAAJAAAAAAAAAAAAAAP//" +
        "////////JAAACjIAEAAAAAAARgAQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAACUAAAcyABAAAAAAAOYKEAAAAAAARgAQAAAAAAA2" +
        "AAAIwgAQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAAC0AAAfyABAAAAAAAEYOEAAAAAAARn4QAAEAAAAYAAAHEgAQAAAAAAAqABAA" +
        "AAAAAAFAAAAAAAAAPAAABxIAEAAAAAAACgAQAAAAAAAqABAAAQAAADgAAAtiABAAAAAAAKaLIAAAAAAAAAAAAAJAAAAAAAAAAAAA" +
        "PwAAAD8AAAAAAAAAC8IAEAABAAAABoQgAAAAAAAAAAAAAkAAAAAAAAAAAAAAAAAAvwAAAL84AAAIwgAQAAEAAACmDhAAAQAAAKaO" +
        "IAAAAAAAAAAAADgAAAoyABAAAQAAAEYAEAABAAAAAkAAAGZmZj9mZmY/AAAAAAAAAAA3AAAMkgAQAAAAAAAGABAAAAAAAAJAAAAA" +
        "AAAAAAAAAAAAAAAAAAAABgQQAAEAAAAAAAAHkgAQAAAAAAAGDBAAAAAAAAYUEAAAAAAAOAAACJIAEAAAAAAABgwQAAAAAACmjiAA" +
        "AAAAAAAAAAA0AAAHMgAQAAAAAACWBRAAAAAAAMYAEAAAAAAAMwAABzIAEAAAAAAA5goQAAEAAABGABAAAAAAAEgAAAvyIBAAAAAA" +
        "AEYAEAAAAAAARn4QAAAAAAAAYBAAAAAAAAFAAAAAAAAAPgAAAQ==");

    // Precompiled SM 4.0 DXBC (5672 bytes)
    private static readonly byte[] _HdrpSsaoPs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (2580 bytes)
    private static readonly byte[] _HdrpSsaoBlurPs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (3928 bytes)
    private static readonly byte[] _HdrpAutoExpDown128Ps = Convert.FromBase64String(
        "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" +
        "KgAQgEEAAAAAAAAAAUAAAAAAgD8YAAALYgAQAAEAAAAGgCAAAAAAAAAAAAACQAAAAAAAAAAAAEAAAEBAAAAAAAAAAAkyABAAAgAA" +
        "AEYQEAABAAAARoAggEEAAAAAAAAAAgAAAA4AAAgyABAAAgAAAEYAEAACAAAA5oogAAAAAAACAAAADwAAB4IAEAAAAAAARgAQAAIA" +
        "AABGABAAAgAAAEsAAAWCABAAAAAAADoAEAAAAAAALwAABYIAEAAAAAAAOgAQAAAAAAA4AAAIggAQAAAAAAA6ABAAAAAAADqAIAAA" +
        "AAAAAAAAABkAAAWCABAAAAAAADoAEAAAAAAAAAAACIIAEAAAAAAAOgAQgEEAAAAAAAAAAUAAAAAAgD80AAAHggAQAAAAAAA6ABAA" +
        "AAAAAAFAAAAAAAAANwAACYIAEAAAAAAAKgAQAAEAAAA6ABAAAAAAAAFAAAAAAIA/NwAACUIAEAAAAAAAGgAQAAEAAAAqABAAAAAA" +
        "ADoAEAAAAAAANwAACSIAEAAAAAAACgAQAAEAAAAqABAAAAAAABoAEAAAAAAAOAAABxIgEAAAAAAAGgAQAAAAAAAKABAAAAAAADYA" +
        "AAjCIBAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAANgAABSIgEAAAAAAAGgAQAAAAAAA+AAABU1RBVHQAAABnAAAAAwAAAAAAAAAC" +
        "AAAAVAAAAAAAAAAAAAAAAgAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAGAAAAAAAAAAAAAAAAAAAAAwAAAAYAAAABAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

    // Precompiled SM 4.0 DXBC (1780 bytes)
    private static readonly byte[] _HdrpAutoExpReducePs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (2680 bytes)
    private static readonly byte[] _HdrpAutoExpResolvePs = Convert.FromBase64String(
        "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" +
        "AAAAAAYMEAAAAAAAPgAAAQ==");

    // Precompiled SM 4.0 DXBC (3424 bytes)
    private static readonly byte[] _HdrpBloomPrefilterPs = Convert.FromBase64String(
        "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" +
        "AAA4AAAHcgAQAAIAAAD2DxAAAAAAAEYCEAACAAAANAAAB4IAEAAAAAAAKgAQAAEAAAAaABAAAQAAADQAAAeCABAAAAAAADoAEAAA" +
        "AAAACgAQAAEAAAAAAAAJMgAQAAMAAAD2DxAAAAAAABaFIIBBAAAAAAAAAAAAAAA0AAAHggAQAAEAAAAKABAAAwAAAAFAAAAAAAAA" +
        "MwAACIIAEAABAAAAOgAQAAEAAAAqgCAAAAAAAAAAAAA4AAAHggAQAAEAAAA6ABAAAQAAADoAEAABAAAAOAAACIIAEAABAAAAOgAQ" +
        "AAEAAAA6gCAAAAAAAAAAAAA0AAAHggAQAAEAAAAaABAAAwAAADoAEAABAAAANAAAB4IAEAAAAAAAOgAQAAAAAAABQAAAF7fROA4A" +
        "AAeCABAAAAAAADoAEAABAAAAOgAQAAAAAAA4AAAHcgAQAAEAAAD2DxAAAAAAAEYCEAABAAAANAAAB4IAEAAAAAAAKgAQAAQAAAAa" +
        "ABAABAAAADQAAAeCABAAAAAAADoAEAAAAAAACgAQAAQAAAAAAAAJMgAQAAMAAAD2DxAAAAAAABaFIIBBAAAAAAAAAAAAAAA0AAAH" +
        "ggAQAAEAAAAKABAAAwAAAAFAAAAAAAAAMwAACIIAEAABAAAAOgAQAAEAAAAqgCAAAAAAAAAAAAA4AAAHggAQAAEAAAA6ABAAAQAA" +
        "ADoAEAABAAAAOAAACIIAEAABAAAAOgAQAAEAAAA6gCAAAAAAAAAAAAA0AAAHggAQAAEAAAAaABAAAwAAADoAEAABAAAANAAAB4IA" +
        "EAAAAAAAOgAQAAAAAAABQAAAF7fROA4AAAeCABAAAAAAADoAEAABAAAAOgAQAAAAAAA4AAAHcgAQAAMAAAD2DxAAAAAAAEYCEAAE" +
        "AAAANAAAB4IAEAAAAAAAKgAQAAAAAAAaABAAAAAAADQAAAeCABAAAAAAADoAEAAAAAAACgAQAAAAAAAAAAAJMgAQAAQAAAD2DxAA" +
        "AAAAABaFIIBBAAAAAAAAAAAAAAA0AAAHggAQAAEAAAAKABAABAAAAAFAAAAAAAAAMwAACIIAEAABAAAAOgAQAAEAAAAqgCAAAAAA" +
        "AAAAAAA4AAAHggAQAAEAAAA6ABAAAQAAADoAEAABAAAAOAAACIIAEAABAAAAOgAQAAEAAAA6gCAAAAAAAAAAAAA0AAAHggAQAAEA" +
        "AAAaABAABAAAADoAEAABAAAANAAAB4IAEAAAAAAAOgAQAAAAAAABQAAAF7fROA4AAAeCABAAAAAAADoAEAABAAAAOgAQAAAAAAA4" +
        "AAAHcgAQAAAAAAD2DxAAAAAAAEYCEAAAAAAAEAAACoIAEAAAAAAARgIQAAIAAAACQAAA0LNZPlkXNz+Y3ZM9AAAAAAAAAAeCABAA" +
        "AAAAADoAEAAAAAAAAUAAAAAAgD8OAAAKggAQAAAAAAACQAAAAACAPwAAgD8AAIA/AACAPzoAEAAAAAAAEAAACoIAEAABAAAARgIQ" +
        "AAEAAAACQAAA0LNZPlkXNz+Y3ZM9AAAAAAAAAAeCABAAAQAAADoAEAABAAAAAUAAAAAAgD8OAAAKggAQAAEAAAACQAAAAACAPwAA" +
        "gD8AAIA/AACAPzoAEAABAAAAEAAACoIAEAACAAAARgIQAAMAAAACQAAA0LNZPlkXNz+Y3ZM9AAAAAAAAAAeCABAAAgAAADoAEAAC" +
        "AAAAAUAAAAAAgD8OAAAKggAQAAIAAAACQAAAAACAPwAAgD8AAIA/AACAPzoAEAACAAAAEAAACoIAEAADAAAARgIQAAAAAAACQAAA" +
        "0LNZPlkXNz+Y3ZM9AAAAAAAAAAeCABAAAwAAADoAEAADAAAAAUAAAAAAgD8OAAAKggAQAAMAAAACQAAAAACAPwAAgD8AAIA/AACA" +
        "PzoAEAADAAAAOAAAB3IAEAABAAAA9g8QAAEAAABGAhAAAQAAADIAAAlyABAAAQAAAEYCEAACAAAA9g8QAAAAAABGAhAAAQAAADIA" +
        "AAlyABAAAQAAAEYCEAADAAAA9g8QAAIAAABGAhAAAQAAADIAAAlyABAAAAAAAEYCEAAAAAAA9g8QAAMAAABGAhAAAQAAAAAAAAeC" +
        "ABAAAAAAADoAEAAAAAAAOgAQAAEAAAAAAAAHggAQAAAAAAA6ABAAAgAAADoAEAAAAAAAAAAAB4IAEAAAAAAAOgAQAAMAAAA6ABAA" +
        "AAAAADQAAAeCABAAAAAAADoAEAAAAAAAAUAAAKzFJzcOAAAHcgAQAAAAAABGAhAAAAAAAPYPEAAAAAAANAAACnIgEAAAAAAARgIQ" +
        "AAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAWCIBAAAAAAAAFAAAAAAIA/PgAAAQ==");

    // Precompiled SM 4.0 DXBC (1920 bytes)
    private static readonly byte[] _HdrpBloomDownsamplePs = Convert.FromBase64String(
        "RFhCQ2hqGQCJGRHqW3jwQTf7G2wBAAAAgAcAAAMAAAAsAAAAhAAAALgAAABJU0dOUAAAAAIAAAAIAAAAOAAAAAAAAAABAAAAAwAA" +
        "AAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAA" +
        "AAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFLABgAAQAAAALABAABZAAAERo4gAAAAAAACAAAAWgAAAwBgEAAA" +
        "AAAAWBgABABwEAAAAAAAVVUAAGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIEAAAANgAABUIAEAAAAAAAAUAAAAAAAAA2AAAH" +
        "sgAQAAAAAABGhCCAQQAAAAAAAAABAAAAAAAAB/IAEAAAAAAARg4QAAAAAABGFBAAAQAAAEgAAAvyABAAAQAAAEYAEAAAAAAARn4Q" +
        "AAAAAAAAYBAAAAAAAAFAAAAAAAAASAAAC/IAEAAAAAAA5goQAAAAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAAA2AAAHEgAQAAIA" +
        "AAAKgCCAQQAAAAAAAAABAAAANgAACKIAEAACAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHMgAQAAIAAABGABAAAgAAAEYQEAAB" +
        "AAAASAAAC/IAEAADAAAARgAQAAIAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAAAAAAAHcgAQAAAAAABGAhAAAAAAAEYCEAADAAAA" +
        "NgAABkIAEAACAAAACoAgAAAAAAABAAAAAAAABzIAEAACAAAA5goQAAIAAABGEBAAAQAAAEgAAAvyABAAAgAAAEYAEAACAAAARn4Q" +
        "AAAAAAAAYBAAAAAAAAFAAAAAAAAAAAAAB3IAEAAAAAAARgIQAAAAAABGAhAAAgAAADYAAAUSABAAAgAAAAFAAAAAAAAANgAABiIA" +
        "EAACAAAAGoAgAAAAAAABAAAAAAAABzIAEAACAAAARgAQAAIAAABGEBAAAQAAAEgAAAvyABAAAgAAAEYAEAACAAAARn4QAAAAAAAA" +
        "YBAAAAAAAAFAAAAAAAAAAAAAB3IAEAAAAAAARgIQAAAAAABGAhAAAgAAADIAAA3yABAAAgAAAEaEIAAAAAAAAQAAAAJAAAAAAIA/" +
        "AACAvwAAgL8AAIA/RhQQAAEAAABIAAAL8gAQAAMAAABGABAAAgAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAAEgAAAvyABAAAgAA" +
        "AOYKEAACAAAARn4QAAAAAAAAYBAAAAAAAAFAAAAAAAAAAAAAB3IAEAABAAAARgIQAAEAAABGAhAAAwAAAAAAAAdyABAAAQAAAEYC" +
        "EAACAAAARgIQAAEAAAAAAAAIMgAQAAIAAABGEBAAAQAAAEaAIAAAAAAAAQAAAEgAAAvyABAAAgAAAEYAEAACAAAARn4QAAAAAAAA" +
        "YBAAAAAAAAFAAAAAAAAAAAAAB3IAEAABAAAARgIQAAEAAABGAhAAAgAAADgAAApyABAAAQAAAEYCEAABAAAAAkAAAAAAAD0AAAA9" +
        "AAAAPQAAAABIAAAL8gAQAAIAAABGEBAAAQAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAADIAAAxyABAAAQAAAEYCEAACAAAAAkAA" +
        "AAAAAD4AAAA+AAAAPgAAAABGAhAAAQAAADIAAAxyABAAAAAAAEYCEAAAAAAAAkAAAAAAgD0AAIA9AACAPQAAAABGAhAAAQAAADIA" +
        "AA3yABAAAQAAAEaEIAAAAAAAAQAAAAJAAAAAAAC/AAAAvwAAAD8AAAC/RhQQAAEAAABIAAAL8gAQAAIAAABGABAAAQAAAEZ+EAAA" +
        "AAAAAGAQAAAAAAABQAAAAAAAAEgAAAvyABAAAQAAAOYKEAABAAAARn4QAAAAAAAAYBAAAAAAAAFAAAAAAAAAAAAAB3IAEAABAAAA" +
        "RgIQAAEAAABGAhAAAgAAADIAAA3yABAAAgAAAEaEIAAAAAAAAQAAAAJAAAAAAAC/AAAAPwAAAD8AAAA/RhQQAAEAAABIAAAL8gAQ" +
        "AAMAAABGABAAAgAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAAEgAAAvyABAAAgAAAOYKEAACAAAARn4QAAAAAAAAYBAAAAAAAAFA" +
        "AAAAAAAAAAAAB3IAEAABAAAARgIQAAEAAABGAhAAAwAAAAAAAAdyABAAAQAAAEYCEAACAAAARgIQAAEAAAAyAAAMcgAQAAAAAABG" +
        "AhAAAQAAAAJAAAAAAAA+AAAAPgAAAD4AAAAARgIQAAAAAAA0AAAKcgAQAAEAAABGAhAAAAAAAAJAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "GAAAB3IAEAAAAAAARgIQAAAAAABGAhAAAAAAADMAAApyABAAAQAAAEYCEAABAAAAAkAAAADgf0cA4H9HAOB/RwAAAAABAAAHciAQ" +
        "AAAAAABGAhAAAAAAAEYCEAABAAAANgAABYIgEAAAAAAAAUAAAAAAgD8+AAAB");

    // Precompiled SM 4.0 DXBC (1680 bytes)
    private static readonly byte[] _HdrpBloomUpsamplePs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (16840 bytes)
    private static readonly byte[] _HdrpTonemapResolvePs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (1764 bytes)
    private static readonly byte[] _FallbackPbrInstancedVs = Convert.FromBase64String(
        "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");

    // Precompiled SM 4.0 DXBC (1428 bytes)
    private static readonly byte[] _ShadowCasterInstancedVs = Convert.FromBase64String(
        "RFhCQ7Zal1ZcPV23d6kJiVw9i+IBAAAAlAUAAAMAAAAsAAAAxAAAABwBAABJU0dOkAAAAAQAAAAIAAAAaAAAAAAAAAAAAAAAAwAA" +
        "AAAAAAAPBwAAcQAAAAAAAAAAAAAAAwAAAAEAAAAPBwAAeAAAAAAAAAAAAAAAAwAAAAIAAAAPAwAAgQAAAAAAAAAIAAAAAQAAAAMA" +
        "AAABAQAAUE9TSVRJT04ATk9STUFMAFRFWENPT1JEAFNWX0luc3RhbmNlSUQAq09TR05QAAAAAgAAAAgAAAA4AAAAAAAAAAEAAAAD" +
        "AAAAAAAAAA8AAABEAAAAAAAAAAAAAAADAAAAAQAAAAMMAABTVl9Qb3NpdGlvbgBURVhDT09SRACrq6tTSERScAQAAEAAAQAcAQAA" +
        "WQAABEaOIAAAAAAACwAAAFkIAARGjiAAAQAAAPwHAABfAAADchAQAAAAAABfAAADchAQAAEAAABfAAADMhAQAAIAAABgAAAEEhAQ" +
        "AAMAAAAIAAAAZwAABPIgEAAAAAAAAQAAAGUAAAMyIBAAAQAAAGgAAAIDAAAAEAAACRIAEAAAAAAARoIgAAAAAAAJAAAARoIgAAAA" +
        "AAAJAAAARAAABSIAEAAAAAAACgAQAAAAAAAxAAAHEgAQAAAAAAABQAAAd8wrMgoAEAAAAAAAOAAACOIAEAAAAAAAVgUQAAAAAAAG" +
        "iSAAAAAAAAkAAAA3AAAMcgAQAAAAAAAGABAAAAAAAJYHEAAAAAAAAkAAAAAAAAAAAIA/AAAAAAAAAAApAAAHggAQAAAAAAAKEBAA" +
        "AwAAAAFAAAACAAAAOAAACnIAEAABAAAAVhUQAAEAAABGgiAGAQAAAAEAAAA6ABAAAAAAADIAAAtyABAAAQAAAAYQEAABAAAARoIg" +
        "BAEAAAA6ABAAAAAAAEYCEAABAAAAMgAADHIAEAABAAAAphoQAAEAAABGgiAGAQAAAAIAAAA6ABAAAAAAAEYCEAABAAAAEAAAB4IA" +
        "EAABAAAARgIQAAEAAABGAhAAAQAAAEQAAAUSABAAAgAAADoAEAABAAAAMQAAB4IAEAABAAAAAUAAAHfMKzI6ABAAAQAAADgAAAdy" +
        "ABAAAQAAAEYCEAABAAAABgAQAAIAAAA3AAAMcgAQAAEAAAD2DxAAAQAAAEYCEAABAAAAAkAAAAAAAAAAAIA/AAAAAAAAAAAQIAAH" +
        "ggAQAAEAAABGAhAAAAAAAEYCEAABAAAAAAAACIIAEAABAAAAOgAQgEEAAAABAAAAAUAAAAAAgD84AAAIggAQAAEAAAA6ABAAAQAA" +
        "ABqAIAAAAAAACAAAADgAAApyABAAAgAAAFYVEAAAAAAARoIgBgEAAAABAAAAOgAQAAAAAAAyAAALcgAQAAIAAAAGEBAAAAAAAEaC" +
        "IAQBAAAAOgAQAAAAAABGAhAAAgAAADIAAAxyABAAAgAAAKYaEAAAAAAARoIgBgEAAAACAAAAOgAQAAAAAABGAhAAAgAAAAAAAApy" +
        "ABAAAgAAAEYCEAACAAAARoIgBgEAAAADAAAAOgAQAAAAAAAyAAAKcgAQAAAAAABGAhAAAAAAAAaAIAAAAAAACAAAAEYCEAACAAAA" +
        "MgAACXIAEAAAAAAARgIQAAEAAAD2DxAAAQAAAEYCEAAAAAAAOAAACPIAEAABAAAAVgUQAAAAAABGjiAAAAAAAAEAAAAyAAAK8gAQ" +
        "AAEAAAAGABAAAAAAAEaOIAAAAAAAAAAAAEYOEAABAAAAMgAACvIAEAAAAAAApgoQAAAAAABGjiAAAAAAAAIAAABGDhAAAQAAAAAA" +
        "AAjyIBAAAAAAAEYOEAAAAAAARo4gAAAAAAADAAAAMgAACzIgEAABAAAARhAQAAIAAABGgCAAAAAAAAoAAADmiiAAAAAAAAoAAAA+" +
        "AAAB");

    // Precompiled SM 5.0 DXBC (2132 bytes)
    private static readonly byte[] _HiZBuildCs = Convert.FromBase64String(
        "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");

    // Precompiled SM 5.0 DXBC (9380 bytes)
    private static readonly byte[] _FrustumHiZCullCs = Convert.FromBase64String(
        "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" +
        "AAUAAAA=");

    // Precompiled SM 5.0 DXBC (1700 bytes)
    private static readonly byte[] _CompactUnityInstancedCbCs = Convert.FromBase64String(
        "RFhCQ7zF2zVxblDuEHX7oRgKVm0BAAAApAYAAAMAAAAsAAAAPAAAAEwAAABJU0dOCAAAAAAAAAAIAAAAT1NHTggAAAAAAAAACAAA" +
        "AFNIRVhQBgAAUAAFAJQBAABqCAABWQAABEaOIAAAAAAAAQAAAKIAAAQAcBAAAAAAADAAAACiAAAEAHAQAAEAAAAQAAAAogAABABw" +
        "EAACAAAABAAAAKIAAAQAcBAAAwAAAAQAAABYCAAEAHAQAAQAAABERAAAngAABADgEQAAAAAABAAAAF8AAAISEAIAXwAAAhIgAgBo" +
        "AAACBAAAAJsAAARAAAAAAQAAAAEAAABQAAAHEgAQAAAAAAAKEAIACoAgAAAAAAAAAAAAHwAEAwoAEAAAAAAAPgAAARUAAAGnAACK" +
        "AoMBgIOZGQDyABAAAAAAAAoQAgABQAAAAAAAAEZ+EAAAAAAAHgAACBIAEAAAAAAACgAQAAAAAAAagCAAAAAAAAAAAAAeAAAHEgAQ" +
        "AAAAAAAKABAAAAAAAAFAAAABAAAALQAAiUIAAIADEREAEgAQAAAAAAAGABAAAAAAAEZ+EAAEAAAAHwAAAwoAEAAAAAAAPgAAARUA" +
        "AAGnAACKAoMBgIOZGQDyABAAAQAAAAoQAgABQAAAEAAAAEZ+EAAAAAAANgAABBIAEAACAAAACiACADAAAAFQAAAHIgAQAAIAAAAK" +
        "ABAAAgAAAAoAEAABAAAAAwAEAxoAEAACAAAAHgAAByIAEAACAAAAOgAQAAAAAAAKABAAAgAAAKcAAIsCIwCAg5kZAEIAEAACAAAA" +
        "GgAQAAIAAAABQAAAAAAAAAZwEAACAAAAqAAACRLgEQAAAAAAGgAQAAIAAAABQAAAAAAAACoAEAACAAAAHgAABxIAEAACAAAACgAQ" +
        "AAIAAAABQAAAQAAAABYAAAG+WAABTwAAB0IAEAAAAAAACgAQAAAAAAAqABAAAAAAAB8ABAMqABAAAAAAAKcAAIoCgwGAg5kZAEIA" +
        "EAAAAAAAChACAAFAAAAgAAAABnAQAAAAAAA2AAAFEgAQAAEAAAABQAAAAAAAADAAAAFQAAAHEgAQAAIAAAAKABAAAQAAACoAEAAA" +
        "AAAAAwAEAwoAEAACAAAAHgAABxIAEAACAAAACgAQAAEAAAA6ABAAAQAAAKcAAIsCgwCAg5kZAHIAEAACAAAACgAQAAIAAAABQAAA" +
        "AAAAAEZyEAABAAAAVAAAB0IAEAACAAAACgAQAAAAAAAqABAAAgAAACYAAAgA0AAAQgAQAAIAAAAaABAAAgAAACoAEAACAAAAHgAA" +
        "BxIAEAACAAAAOgAQAAAAAAAKABAAAgAAADYAAASCABAAAgAAAAogAgAwAAABUAAABxIAEAADAAAAOgAQAAIAAAAqABAAAgAAAAMA" +
        "BAMKABAAAwAAAE4AAAgSABAAAwAAAADQAAA6ABAAAgAAABoAEAACAAAAIwAACiIAEAADAAAACgAQgEEAAAADAAAAGgAQAAIAAAA6" +
        "ABAAAgAAAB4AAAdCABAAAwAAABoAEAAAAAAACgAQAAMAAACnAACLAiMAgIOZGQBCABAAAwAAACoAEAADAAAAAUAAAAAAAAAGcBAA" +
        "AwAAACMAAAkSABAAAwAAAAoAEAADAAAAGgAQAAIAAAAKABAAAgAAAB4AAAcSABAAAwAAABoAEAADAAAACgAQAAMAAAAjAAAJQgAQ" +
        "AAMAAAAqABAAAwAAABoAEAACAAAACgAQAAIAAAAeAAAHIgAQAAMAAAAaABAAAwAAACoAEAADAAAApwAAiwIjAICDmRkAIgAQAAMA" +
        "AAAaABAAAwAAAAFAAAAAAAAABnAQAAIAAACoAAAJEuARAAAAAAAKABAAAwAAAAFAAAAAAAAAGgAQAAMAAAAeAAAHggAQAAIAAAA6" +
        "ABAAAgAAAAFAAABAAAAAFgAAAR4AAAcSABAAAQAAAAoAEAABAAAAAUAAAAEAAAAWAAABFQAAASAAAAYiABAAAAAAAAogAgABQAAA" +
        "AAAAACcAAAdCABAAAAAAABoAEAABAAAAAUAAAP////8BAAAHIgAQAAAAAAAqABAAAAAAABoAEAAAAAAAHwAEAxoAEAAAAAAAVgAA" +
        "BSIAEAAAAAAACgAQAAAAAAA3AAAJEgAQAAAAAAAqABAAAQAAABoAEAAAAAAACgAQAAAAAAAeAAAHIgAQAAAAAAA6ABAAAAAAABoA" +
        "EAABAAAAqAAACRLgEQAAAAAAGgAQAAAAAAABQAAAAAAAAAoAEAAAAAAAFQAAAT4AAAE=");

    // Precompiled SM 5.0 DXBC (2368 bytes)
    private static readonly byte[] _FallbackPbrInstancedIndirectVs = Convert.FromBase64String(
        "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");

    /// <summary>Instanced Fallback PBR vertex shader consuming cb2 FallbackInstanceData[256] via SV_InstanceID (vs_4_0).</summary>
    internal static byte[] FallbackPbrInstancedVs => _FallbackPbrInstancedVs;

    /// <summary>Indirect GPU-culled instanced Fallback PBR vertex shader reading StructuredBuffer&lt;FallbackInstanceData&gt; via visible instance indirection (vs_5_0).</summary>
    internal static byte[] FallbackPbrInstancedIndirectVs => _FallbackPbrInstancedIndirectVs;

    /// <summary>Conservative NPOT Reversed-Z Min-Z / Forward-Z Max-Z Hi-Z pyramid builder compute shader (cs_5_0).</summary>
    internal static byte[] HiZBuildCs => _HiZBuildCs;

    /// <summary>Two-pass frustum + conservative 2x2 Hi-Z occlusion culling compute shader writing indirect args and visible indices (cs_5_0).</summary>
    internal static byte[] FrustumHiZCullCs => _FrustumHiZCullCs;

    /// <summary>GPU compaction compute shader repacking surviving Unity instanced constant buffer elements without DXBC modification (cs_5_0).</summary>
    internal static byte[] CompactUnityInstancedCbCs => _CompactUnityInstancedCbCs;

    /// <summary>Instanced Fallback ShadowCaster vertex shader consuming cb1 InstanceObjectToWorld[511] via SV_InstanceID (vs_4_0).</summary>
    internal static byte[] ShadowCasterInstancedVs => _ShadowCasterInstancedVs;

    /// <summary>Rotates and scales an HDRI sky cubemap face into linear HDR space (ps_4_0).</summary>
    internal static byte[] HdrpSkyCopyPs => _HdrpSkyCopyPs;

    /// <summary>Renders all 6 cubemap faces side-by-side into a compact 2D strip for L2 SH integration (ps_4_0).</summary>
    internal static byte[] HdrpSkyStripPs => _HdrpSkyStripPs;

    /// <summary>Renders the HDRP volume sky cubemap or solid HDR clear color as a Reversed-Z backdrop (ps_4_0).</summary>
    internal static byte[] HdrpSkyBackdropPs => _HdrpSkyBackdropPs;

    /// <summary>Applies accumulated HDRP DistortionVectors onto scene color with bleed-guard (ps_4_0).</summary>
    internal static byte[] HdrpApplyDistortionPs => _HdrpApplyDistortionPs;

    /// <summary>Computes half-resolution HDRP screen-space ambient occlusion (inverse AO) from scene depth (ps_4_0).</summary>
    internal static byte[] HdrpSsaoPs => _HdrpSsaoPs;

    /// <summary>Applies a 5-tap depth-aware bilateral blur to half-resolution HDRP SSAO (ps_4_0).</summary>
    internal static byte[] HdrpSsaoBlurPs => _HdrpSsaoBlurPs;

    /// <summary>Meters exposure and per-pixel weight at 128x128 (ps_4_0).</summary>
    internal static byte[] HdrpAutoExpDown128Ps => _HdrpAutoExpDown128Ps;

    /// <summary>Accumulates weighted EV100 or a 128-bin exposure histogram (ps_4_0).</summary>
    internal static byte[] HdrpAutoExpReducePs => _HdrpAutoExpReducePs;

    /// <summary>Resolves exposure percentiles and temporal adaptation (ps_4_0).</summary>
    internal static byte[] HdrpAutoExpResolvePs => _HdrpAutoExpResolvePs;

    /// <summary>Prefilters HDR scene color with Karis average and quadratic threshold for HDRP Bloom (ps_4_0).</summary>
    internal static byte[] HdrpBloomPrefilterPs => _HdrpBloomPrefilterPs;

    /// <summary>Downsamples HDRP Bloom mip chain with 13-tap box filter (ps_4_0).</summary>
    internal static byte[] HdrpBloomDownsamplePs => _HdrpBloomDownsamplePs;

    /// <summary>Upsamples HDRP Bloom mip chain with 3x3 tent filter and scatter blend (ps_4_0).</summary>
    internal static byte[] HdrpBloomUpsamplePs => _HdrpBloomUpsamplePs;

    /// <summary>Applies HDRP Auto-Exposure ratio, energy-conserving Bloom combine, Vignette, ColorAdjustments, and Neutral/ACES/None tonemapping (ps_4_0).</summary>
    internal static byte[] HdrpTonemapResolvePs => _HdrpTonemapResolvePs;

    /// <summary>Wraps a precompiled built-in DXBC blob as a <see cref="ShaderPreviewStage"/>.</summary>
    internal static ShaderPreviewStage CreateStage(byte[] bytecode) => new(bytecode, [], []);

    /// <summary>Wraps a precompiled built-in compute DXBC blob as a <see cref="ShaderPreviewComputeKernel"/>.</summary>
    internal static ShaderPreviewComputeKernel CreateComputeKernel(string name, byte[] bytecode, uint threadsX, uint threadsY = 1, uint threadsZ = 1) =>
        new("SceneRendererBuiltin", name, CreateStage(bytecode), threadsX, threadsY, threadsZ, []);

    /// <summary>All 13 embedded SM 4.0 DXBC shader blobs with stage metadata.</summary>
    internal static IReadOnlyList<BuiltinDxbcShaderInfo> AllShaders { get; } =
    [
        new(nameof(FallbackPbrVs), ShaderPreviewProgramKind.Vertex, _FallbackPbrVs),
        new(nameof(FallbackPbrPs), ShaderPreviewProgramKind.Pixel, _FallbackPbrPs),
        new(nameof(ShadowCasterOpaqueVs), ShaderPreviewProgramKind.Vertex, _ShadowCasterOpaqueVs),
        new(nameof(ShadowCasterOpaquePs), ShaderPreviewProgramKind.Pixel, _ShadowCasterOpaquePs),
        new(nameof(ShadowCasterAlphaClipPs), ShaderPreviewProgramKind.Pixel, _ShadowCasterAlphaClipPs),
        new(nameof(FullscreenVs), ShaderPreviewProgramKind.Vertex, _FullscreenVs),
        new(nameof(AcesTonemapResolvePs), ShaderPreviewProgramKind.Pixel, _AcesTonemapResolvePs),
        new(nameof(BuiltinGammaMergePs), ShaderPreviewProgramKind.Pixel, _BuiltinGammaMergePs),
        new(nameof(BuiltinGammaTransparentMergePs), ShaderPreviewProgramKind.Pixel, _BuiltinGammaTransparentMergePs),
        new(nameof(ScreenSpaceShadowCollectPs), ShaderPreviewProgramKind.Pixel, _ScreenSpaceShadowCollectPs),
        new(nameof(CubemapPrefilterVs), ShaderPreviewProgramKind.Vertex, _CubemapPrefilterVs),
        new(nameof(CubemapPrefilterPs), ShaderPreviewProgramKind.Pixel, _CubemapPrefilterPs),
        new(nameof(ReflectionProbeAtlasPs), ShaderPreviewProgramKind.Pixel, ReflectionProbeAtlasPs)
    ];

    /// <summary>All 9 paired VS+PS built-in graphics pipelines with matching vertex layouts.</summary>
    internal static IReadOnlyList<BuiltinDxbcPipelineInfo> AllPipelines { get; } =
    [
        new("FallbackPbr", _FallbackPbrVs, _FallbackPbrPs, FallbackPbrVertexAttributes, ShaderPreviewRenderer.VertexStride, DepthOnly: false),
        new("ShadowCasterOpaque", _ShadowCasterOpaqueVs, _ShadowCasterOpaquePs, ShadowCasterVertexAttributes, ShaderPreviewRenderer.VertexStride, DepthOnly: true),
        new("ShadowCasterAlphaClip", _ShadowCasterOpaqueVs, _ShadowCasterAlphaClipPs, ShadowCasterVertexAttributes, ShaderPreviewRenderer.VertexStride, DepthOnly: true),
        new("AcesTonemapResolve", _FullscreenVs, _AcesTonemapResolvePs, FullscreenVertexAttributes, 0, DepthOnly: false),
        new("BuiltinGammaMerge", _FullscreenVs, _BuiltinGammaMergePs, FullscreenVertexAttributes, 0, DepthOnly: false),
        new("BuiltinGammaTransparentMerge", _FullscreenVs, _BuiltinGammaTransparentMergePs, FullscreenVertexAttributes, 0, DepthOnly: false),
        new("ScreenSpaceShadowCollect", _FullscreenVs, _ScreenSpaceShadowCollectPs, FullscreenVertexAttributes, 0, DepthOnly: false),
        new("CubemapPrefilter", _CubemapPrefilterVs, _CubemapPrefilterPs, FullscreenVertexAttributes, 0, DepthOnly: false),
        new("ReflectionProbeAtlas", _FullscreenVs, ReflectionProbeAtlasPs, FullscreenVertexAttributes, 0, DepthOnly: false)
    ];

    // --- Canonical HLSL SM 4.0 reference sources matching the precompiled DXBC bytecode above ---

    internal const string FallbackPbrHlslSource = """
static const float PI = 3.14159265359;
static const float INV_PI = 0.31830988618;

static const uint FLAG_ALPHA_CLIP      = 1u << 0;
static const uint FLAG_HAS_NORMAL      = 1u << 1;
static const uint FLAG_HAS_MASK        = 1u << 2;
static const uint FLAG_HAS_EMISSION    = 1u << 3;
static const uint FLAG_HAS_LIGHTMAP    = 1u << 4;
static const uint FLAG_UNLIT           = 1u << 5;
static const uint FLAG_TOON            = 1u << 6;
static const uint FLAG_RECEIVE_SHADOWS = 1u << 7;
static const uint FLAG_WATER           = 1u << 8;
static const uint FLAG_HAS_DIR_LM      = 1u << 9;
static const uint FLAG_HAS_SHADOWMASK  = 1u << 10;
static const uint FLAG_FOG_LINEAR      = 1u << 11;
static const uint FLAG_FOG_EXP         = 1u << 12;
static const uint FLAG_FOG_EXP2        = 1u << 13;
static const uint FLAG_DOUBLE_SIDED    = 1u << 14;
static const uint FLAG_USE_VERTEX_COLOR = 1u << 15;
static const uint FLAG_BUILTIN_STANDARD = 1u << 16;
static const uint FLAG_SPECULAR_WORKFLOW = 1u << 17;
static const uint FLAG_NORMAL_DXT5NM = 1u << 18;
static const uint FLAG_NORMAL_OBJECT_SPACE = 1u << 19;
static const uint FLAG_NORMAL_FLIP_GREEN = 1u << 20;
static const uint FLAG_SMOOTHNESS_FROM_ALBEDO = 1u << 21;
static const uint FLAG_HAS_DETAIL_ALBEDO = 1u << 22;
static const uint FLAG_HAS_DETAIL_NORMAL = 1u << 23;
static const uint FLAG_HAS_HEIGHT = 1u << 24;
static const uint FLAG_HAS_CLEAR_COAT = 1u << 25;
static const uint FLAG_HAS_ANISOTROPY = 1u << 26;
static const uint FLAG_HAS_TRANSMISSION = 1u << 27;
static const uint FLAG_HAS_SUBSURFACE = 1u << 28;
static const uint FLAG_DETAIL_USES_UV1 = 1u << 29;
static const uint FLAG_BASE_USES_UV1 = 1u << 30;
static const uint FLAG_LIGHTMAP_RGBM = 1u << 31;

static const uint EXT_FLAG_HAS_NORMAL_ST         = 1u << 0;
static const uint EXT_FLAG_HAS_MASK_ST           = 1u << 1;
static const uint EXT_FLAG_HAS_EMISSION_ST       = 1u << 2;
static const uint EXT_FLAG_HAS_DETAIL_ST         = 1u << 3;
static const uint EXT_FLAG_HAS_HEIGHT_ST         = 1u << 4;
static const uint EXT_FLAG_HAS_METALLIC_REMAP    = 1u << 5;
static const uint EXT_FLAG_HAS_AO_REMAP          = 1u << 6;
static const uint EXT_FLAG_HAS_SMOOTHNESS_REMAP  = 1u << 7;
static const uint EXT_FLAG_HAS_DETAIL_SCALES     = 1u << 8;
static const uint EXT_FLAG_CUSTOM_NORMAL_SAMPLER = 1u << 9;
static const uint EXT_FLAG_CUSTOM_MASK_SAMPLER   = 1u << 10;
static const uint EXT_FLAG_CUSTOM_EMIS_SAMPLER   = 1u << 11;
static const uint EXT_FLAG_DETAIL_NORMAL_DXT5NM  = 1u << 12;
static const uint EXT_FLAG_DETAIL_NORMAL_FLIP_G  = 1u << 13;

cbuffer SceneFrameCb : register(b0)
{
    row_major float4x4 ViewProj;
    float4 CameraPos;
    float4 MainLightDir;
    float4 MainLightColor;
    float4 MainLightShadowParams;
    row_major float4x4 MainLightWorldToShadow;
    float4 MainLightShadowmapSize;
    float4 FogParams;
    float4 FogColor;
    float4 SHAr;
    float4 SHAg;
    float4 SHAb;
    float4 SHBr;
    float4 SHBg;
    float4 SHBb;
    float4 SHC;
    float4 SpecCubeHdr;
    int4   AdditionalLightCount;
    float4 AdditionalLightPos[16];
    float4 AdditionalLightColor[16];
    float4 AdditionalLightAtten[16];
    float4 AdditionalLightSpotDir[16];
};

cbuffer FallbackObjectCb : register(b1)
{
    row_major float4x4 ObjectToWorld;
    row_major float4x4 WorldToObject;
    float4 WorldTransformParams;
    float4 LightmapST;
    float4 BaseColor;
    float4 EmissionColor;
    float4 UvScaleOffset;
    float4 PbrParams;
    float  AlphaCutoff;
    uint   MaskMode;
    uint   SurfaceFlags;
    float  LightmapHdrScale;
};

cbuffer FallbackExtendedCb : register(b7)
{
    float4 NormalUvScaleOffset;
    float4 MaskUvScaleOffset;
    float4 EmissionUvScaleOffset;
    float4 DetailUvScaleOffset;
    float4 HeightUvScaleOffset;
    float4 MetallicAoRemap;
    float4 SmoothnessDetailParams;
    float4 SpecularColorAndParallax;
    float4 CoatAnisoTransmission;
    float4 SubsurfaceColorAndMask;
    float  Ior;
    float  HeightScale;
    uint   ExtendedFlags;
    uint   ExtendedReserved0;
};

cbuffer FallbackCascadeCb : register(b8)
{
    row_major float4x4 CascadeWorldToShadow[4];
    float4 CascadeSplitSpheres[4];
    float4 CascadeSplitSqRadii;
    float4 CascadeBorders;
    float4 CascadeParams;   // (cascadeCount, softFilterMode [0=hard, 1=9-tap, 2=5x5 tent], fadeScale, fadeBias)
    float4 ExtraLightsMeta; // (extraLightCount, builtInAtten, 0, 0)
};

#ifndef HDRP_LIT
cbuffer FallbackProbeCb : register(b9)
{
    float4 SpecCube0BoxMin;   // xyz = boxMin0, w = hasProbe0 (1/0)
    float4 SpecCube0BoxMax;   // xyz = boxMax0, w = blendDist0
    float4 SpecCube0ProbePos; // xyz = probePos0, w = boxProj0 (1/0)
    float4 SpecCube0Rotation; // xyzw = worldToLocalRot0 quaternion
    float4 SpecCube0Hdr;      // x = scale, y = exp, z = maxMip0, w = alphaScale
    float4 SpecCube1BoxMin;   // xyz = boxMin1, w = hasProbe1 (1/0)
    float4 SpecCube1BoxMax;   // xyz = boxMax1, w = blendDist1
    float4 SpecCube1ProbePos; // xyz = probePos1, w = boxProj1 (1/0)
    float4 SpecCube1Rotation; // xyzw = worldToLocalRot1 quaternion
    float4 SpecCube1Hdr;      // x = scale, y = exp, z = maxMip1, w = alphaScale
    float4 SkySpecCubeHdr;    // x = scale, y = exp, z = skyMaxMip, w = alphaScale
    float4 ProbeBlendParams;  // x = w0 or blendWeight0, y = w1 or importanceSign, z = hasSkyCube (1/0), w = mode (0=anchor, 1=equal, 2=p0>p1, 3=p1>p0)
    float4 FogForwardAndMode; // xyz = camera forward LH (len 0 -> radial), w = useRadialFog (1=radial, 0=planar)
};
#endif

#ifndef HDRP_LIT
struct FallbackExtraLight
{
    float4 posRange;   // xyz = pos (w=1) or dir toward light (w=0)
    float4 colorType;  // rgb = linear color * intensity, w = type (0=dir, 1=point, 2=spot)
    float4 attenFlags; // (invRangeSq, 1, spotAngleScale, spotAngleOffset)
    float4 spotDir;    // xyz = -forwardLH, w = 0
    uint4  masks;      // x = cullingMask, y = renderingLayerMask, z = flags (bit0=subtractive), w = 0
};
StructuredBuffer<FallbackExtraLight> ExtraLights : register(t41);
#endif

Texture2D    BaseMap            : register(t0);
Texture2D    NormalMap          : register(t1);
Texture2D    MaskMap            : register(t2);
Texture2D    EmissionMap        : register(t3);
Texture2D    MainLightShadowmap : register(t4);
TextureCube  SpecCube0          : register(t5);
Texture2D    LightmapTex        : register(t6);
Texture2D    LightmapDirTex     : register(t7);
Texture2D    ShadowMaskTex      : register(t8);
Texture2D    DetailAlbedoMap    : register(t38);
Texture2D    DetailNormalMap    : register(t39);
Texture2D    HeightMap          : register(t40);
#ifndef HDRP_LIT
TextureCube  SpecCube1          : register(t42);
TextureCube  SkySpecCube        : register(t43);
#endif
#ifdef HDRP_LIT
Texture2D    PreIntegratedFGD   : register(t9);
Texture2D    HdrpReflection     : register(t11);
#ifdef HDRP_APV
Texture3D ApvL0  : register(t16);
Texture3D ApvL1X : register(t17);
Texture3D ApvL1Y : register(t18);
Texture3D ApvL1Z : register(t19);
cbuffer HdrpLitApvCb : register(b5)
{
    float4 ApvMinAndScale;
    float4 ApvInvSize;
    float4 ApvHalfTexel;
};
#endif
#if defined(HDRP_PROBE_BLEND) || defined(HDRP_LIT_SCREEN)
Texture2D    HdrpSecondReflection : register(t12);

// Same layout and tile masks as the HDRP deferred pass.
struct HdrpLitLight
{
    float4 positionRange;
    float4 colorLayers;
    float4 forwardAngleScale;
    float4 attenuation;
    float4 shadowTintDimmer;
    float4 shadowMeta;
    float4 rightIesCut;
    float4 upCookieMode;
    float4 size;
    float4 cookieScaleOffset;
};
StructuredBuffer<HdrpLitLight> HdrpLights : register(t20);
StructuredBuffer<uint> HdrpLightTileMasks : register(t21);

struct HdrpProbeVolume
{
    float4 centerAndShape;
    float4 right;
    float4 up;
    float4 forward;
    float4 inversePositiveBlend;
    float4 inverseNegativeBlend;
    float4 capturePosAndProxy;
    float4 proxyExtAndMinDist;
    float4 probeMipsAndFlags;
};

cbuffer HdrpProbeBlendCb : register(b4)
{
    HdrpProbeVolume FirstProbe;
    HdrpProbeVolume SecondProbe;
};

float ProbeInfluence(HdrpProbeVolume probe, float3 position)
{
    float3 delta = position - probe.centerAndShape.xyz;
    float w;
    if (probe.centerAndShape.w > 0.0)
        w = smoothstep(0.0, 1.0, (probe.right.w - length(delta)) * probe.inversePositiveBlend.x);
    else
    {
        float3 local = float3(dot(delta, probe.right.xyz), dot(delta, probe.up.xyz), dot(delta, probe.forward.xyz));
        float3 extent = float3(probe.right.w, probe.up.w, probe.forward.w);
        float3 fade = min((extent - local) * probe.inversePositiveBlend.xyz,
                          (extent + local) * probe.inverseNegativeBlend.xyz);
        w = smoothstep(0.0, 1.0, min(fade.x, min(fade.y, fade.z)));
    }
    float probeWeight = probe.probeMipsAndFlags.w >= 0.0 ? saturate(probe.probeMipsAndFlags.w) : 1.0;
    return w * probeWeight;
}

float3 ProjectHdrpProbeDir(HdrpProbeVolume probe, float3 posWS, float3 R, float iblPr, out float effPr, out bool validHit)
{
    effPr = iblPr;
    validHit = true;
    uint proxyShape = (uint)(probe.capturePosAndProxy.w + 0.5);
    if (proxyShape >= 2u)
        return R;

    float3 dPos = posWS - probe.centerAndShape.xyz;
    float3 localPos = float3(dot(dPos, probe.right.xyz), dot(dPos, probe.up.xyz), dot(dPos, probe.forward.xyz));
    float3 localR = float3(dot(R, probe.right.xyz), dot(R, probe.up.xyz), dot(R, probe.forward.xyz));
    float3 proxyExt = max(probe.proxyExtAndMinDist.xyz, 1e-3);
    float minProjDist = max(probe.proxyExtAndMinDist.w, 0.0);
    float projDist = minProjDist;
    float3 sampleDir = R;

    if (proxyShape == 0u)
    {
        float3 safeR = float3(
            abs(localR.x) < 1e-6 ? (localR.x < 0.0 ? -1e-6 : 1e-6) : localR.x,
            abs(localR.y) < 1e-6 ? (localR.y < 0.0 ? -1e-6 : 1e-6) : localR.y,
            abs(localR.z) < 1e-6 ? (localR.z < 0.0 ? -1e-6 : 1e-6) : localR.z);
        float3 tPos = max((proxyExt - localPos) / safeR, (-proxyExt - localPos) / safeR);
        projDist = max(minProjDist, min(tPos.x, min(tPos.y, tPos.z)));
        sampleDir = (posWS + projDist * R) - probe.capturePosAndProxy.xyz;
    }
    else
    {
        float b = dot(localR, localPos);
        float c = dot(localPos, localPos) - proxyExt.x * proxyExt.x;
        float disc = b * b - c;
        if (disc < 0.0)
        {
            validHit = false;
            return R;
        }
        float tSphere = -b + sqrt(disc);
        if (tSphere <= 0.0)
        {
            validHit = false;
            return R;
        }
        projDist = max(minProjDist, tSphere);
        sampleDir = (posWS + projDist * R) - probe.capturePosAndProxy.xyz;
    }

    if (probe.probeMipsAndFlags.z > 0.5)
    {
        float dirLen = max(length(sampleDir), 1e-4);
        effPr = lerp(clamp(projDist / dirLen * iblPr, 0.0, iblPr), iblPr, iblPr);
    }
    return sampleDir;
}
#endif
#endif

#ifdef HDRP_LIT_SCREEN
Texture2D HdrpPlanar : register(t37);
Texture2DArray<float> HdrpOcclusion : register(t13);
Texture2D<float> HdrpDepth : register(t14);
Texture2D<float4> HdrpExposure : register(t15);
cbuffer HdrpLitScreenCb : register(b3)
{
    row_major float4x4 RelativeViewProj;
    float4 ProjectionZ;
    float4 ContactRay;
    float4 ContactRange;
    float4 ContactParams;
    float4 ScreenSize;
    float4 ViewForward;
    float4 HeightFog;
    float4 FogRadiance;
    float4 ExposureScale;
    row_major float4x4 MirroredViewProj;
    float4 PlaneOrigin;
    float4 PlaneNormal;
    float4 PlaneRight;
    float4 PlaneForward;
    float4 PlaneBlend;
};

float SunTransmittance(float height, float sunY)
{
    float h = height - HeightFog.x;
    float column = max(-h, 0.0) + HeightFog.z * exp(-max(h, 0.0) * HeightFog.y);
    return exp(-HeightFog.w * column / max(sunY, 0.001));
}

float HeightFogTransmittance(float3 relativePos)
{
    float distance = length(relativePos);
    float cosZenith = relativePos.y / max(distance, 1e-5);
    float absY = max(abs(cosZenith), 0.001);
    distance = min(distance, FogRadiance.w);
    float minY = min(0.0, distance * cosZenith);
    float uniformLength = clamp((HeightFog.x - minY) / absY, 0.0, distance);
    float density = exp(-max(minY - HeightFog.x, 0.0) * HeightFog.y);
    float integrated = uniformLength + density * HeightFog.z / absY *
        (1.0 - exp(-(distance - uniformLength) * absY * HeightFog.y));
    return exp(-HeightFog.w * integrated);
}

float ContactVisibility(float3 relativePos, float3 sunDir, float2 pixel)
{
    float depth = dot(relativePos, -ViewForward.xyz);
    if (depth <= ContactRange.x || depth >= ContactRange.y)
        return 1.0;

    float distance = ContactRay.x * max(0.5, depth * ContactRay.z);
    float3 start = relativePos * (1.0 - ContactRay.w);
    float4 clipStart = mul(float4(start, 1.0), RelativeViewProj);
    float4 clipEnd = mul(float4(start + sunDir * distance, 1.0), RelativeViewProj);
    if (min(clipStart.w, clipEnd.w) <= 1e-5)
        return 1.0;
    float4 offset = clipStart + ProjectionZ * distance;
    float3 ndc = clipStart.xyz / clipStart.w;
    float3 delta = clipEnd.xyz / clipEnd.w - ndc;
    float stepSize = rcp(ContactParams.y);
    float thickness = abs(offset.z / max(offset.w, 1e-5) - ndc.z) * ContactParams.x * max(stepSize, 0.07);
    float jitter = frac(52.9829189 * frac(dot(floor(pixel), float2(0.06711056, 0.00583715))));
    float t = (0.5 + jitter) * stepSize;
    [loop]
    for (int i = 0; i < (int)ContactParams.y; ++i, t += stepSize)
    {
        float3 sampleNdc = ndc + t * delta;
        if (any(abs(sampleNdc.xy) >= 1.0) || sampleNdc.z <= 0.0)
            break;
        float2 uv = sampleNdc.xy * float2(0.5, -0.5) + 0.5;
        float dz = HdrpDepth.Load(int3(int2(uv * ScreenSize.xy), 0)).r - sampleNdc.z;
        if (dz > 0.0 && dz < 2.0 * thickness)
        {
            float2 edge = max(6.0 * abs(sampleNdc.xy) - 5.0, 0.0);
            float fade = saturate(1.0 - dot(edge, edge));
            fade *= saturate((depth - ContactRange.x) * ContactRange.w);
            fade *= saturate((ContactRange.y - depth) * ContactRange.z);
            return 1.0 - ContactRay.y * fade;
        }
    }
    return 1.0;
}
#endif

SamplerState           LinearSampler       : register(s0);
SamplerComparisonState ShadowCmpSampler    : register(s1);
SamplerState           LinearClampSampler  : register(s2);
SamplerState           NormalSampler       : register(s3);
SamplerState           MaskSampler         : register(s4);
SamplerState           EmissionSampler     : register(s5);
SamplerState           DetailAlbedoSampler : register(s6);
SamplerState           DetailNormalSampler : register(s7);
SamplerState           HeightSampler       : register(s8);

struct VsIn
{
    float4 posOS     : POSITION;
    float4 normalOS  : NORMAL;
    float4 tangentOS : TANGENT;
    float4 color     : COLOR;
    float4 uv0       : TEXCOORD0;
    float4 uv1       : TEXCOORD1;
    float4 blendWeights : BLENDWEIGHT;
    uint4  blendIndices : BLENDINDICES;
};

struct VsOut
{
    float4 posCS     : SV_Position;
    float3 posWS     : TEXCOORD0;
    float3 normalWS  : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float4 color     : TEXCOORD3;
    float4 uvs       : TEXCOORD4;
};

VsOut FallbackPbrVs(VsIn input)
{
    VsOut o;
    float4 posWS = mul(float4(input.posOS.xyz, 1.0), ObjectToWorld);

    // Row-vector normal transform: n_row * (M^-1)^T == M^-1 * n_col
    float3 nWS = mul((float3x3)WorldToObject, input.normalOS.xyz);
    float nLenSq = dot(nWS, nWS);
    o.normalWS = (nLenSq > 1e-8) ? (nWS * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);

    o.posCS = mul(posWS, ViewProj);
    o.posWS = posWS.xyz;

    float3 tWS = mul(input.tangentOS.xyz, (float3x3)ObjectToWorld);
    float tLenSq = dot(tWS, tWS);
    o.tangentWS = float4((tLenSq > 1e-8) ? (tWS * rsqrt(tLenSq)) : float3(0.0, 0.0, 0.0), input.tangentOS.w);

    o.color = input.color;
    o.uvs = float4(
        input.uv0.xy * UvScaleOffset.xy + UvScaleOffset.zw,
        input.uv1.xy * LightmapST.xy + LightmapST.zw);
    return o;
}

float3 EvaluateAmbientSH(float3 normalWS, float3 positionWS)
{
    float4 n = float4(normalWS, 1.0);
    float3 x1;
    x1.r = dot(SHAr, n);
    x1.g = dot(SHAg, n);
    x1.b = dot(SHAb, n);

#ifdef HDRP_APV
    float3 p = (positionWS - ApvMinAndScale.xyz) * ApvInvSize.xyz;
    float3 edge = saturate(p);
    float weight = saturate(1.0 - 4.0 * length(p - edge));
    // Grid bounds are probe centers. Match AdaptiveProbeVolumeData.TryEvaluateSh.
    float3 uvw = lerp(ApvHalfTexel.xyz, 1.0 - ApvHalfTexel.xyz, edge);
    float3 sh = ApvL0.SampleLevel(LinearClampSampler, uvw, 0).rgb;
    sh += ApvL1X.SampleLevel(LinearClampSampler, uvw, 0).rgb * normalWS.x;
    sh += ApvL1Y.SampleLevel(LinearClampSampler, uvw, 0).rgb * normalWS.y;
    sh += ApvL1Z.SampleLevel(LinearClampSampler, uvw, 0).rgb * normalWS.z;
    x1 = lerp(x1, sh * ApvMinAndScale.w, weight);
#endif

    float4 vB = n.xyzz * n.yzzx;
    float3 x2;
    x2.r = dot(SHBr, vB);
    x2.g = dot(SHBg, vB);
    x2.b = dot(SHBb, vB);

    float vC = n.x * n.x - n.y * n.y;
    float3 x3 = SHC.rgb * vC;
    return max(x1 + x2 + x3, float3(0.0, 0.0, 0.0));
}

float3 PerturbNormalCotangent(float3 N, float3 dp1, float3 dp2, float2 duv1, float2 duv2, float3 tsNormal)
{
    float3 dp2perp = cross(dp2, N);
    float3 dp1perp = cross(N, dp1);
    float3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    float3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float invMax = rsqrt(max(max(dot(T, T), dot(B, B)), 1e-10));
    float3 n = T * (tsNormal.x * invMax) + B * (tsNormal.y * invMax) + N * tsNormal.z;
    float nLenSq = dot(n, n);
    return (nLenSq > 1e-8) ? (n * rsqrt(nLenSq)) : N;
}

float SampleShadow9TapTent(float3 shadowCoord, float2 texelSize, bool soft)
{
    if (shadowCoord.x < 0.0 || shadowCoord.x > 1.0 ||
        shadowCoord.y < 0.0 || shadowCoord.y > 1.0 ||
        shadowCoord.z <= 0.0 || shadowCoord.z >= 1.0)
    {
        return 1.0;
    }

    if (!soft)
    {
        return MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy, shadowCoord.z);
    }

    float s = 0.0;
    s += 1.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2(-texelSize.x, -texelSize.y), shadowCoord.z);
    s += 2.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2(         0.0, -texelSize.y), shadowCoord.z);
    s += 1.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2( texelSize.x, -texelSize.y), shadowCoord.z);
    s += 2.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2(-texelSize.x,          0.0), shadowCoord.z);
    s += 4.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy,                                       shadowCoord.z);
    s += 2.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2( texelSize.x,          0.0), shadowCoord.z);
    s += 1.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2(-texelSize.x,  texelSize.y), shadowCoord.z);
    s += 2.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2(         0.0,  texelSize.y), shadowCoord.z);
    s += 1.0 * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, shadowCoord.xy + float2( texelSize.x,  texelSize.y), shadowCoord.z);
    return s * (1.0 / 16.0);
}

float SampleShadow5x5Tent(float3 shadowCoord, float2 texelSize, bool soft, float4 uvBounds)
{
    if (shadowCoord.x < uvBounds.x - 0.5 * texelSize.x || shadowCoord.x > uvBounds.z + 0.5 * texelSize.x ||
        shadowCoord.y < uvBounds.y - 0.5 * texelSize.y || shadowCoord.y > uvBounds.w + 0.5 * texelSize.y ||
        shadowCoord.z <= 0.0 || shadowCoord.z >= 1.0)
    {
        return 1.0;
    }

    if (!soft)
    {
        return MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, clamp(shadowCoord.xy, uvBounds.xy, uvBounds.zw), shadowCoord.z);
    }

    static const float w[5] = { 1.0, 4.0, 6.0, 4.0, 1.0 };
    float s = 0.0;
    [unroll]
    for (int y = -2; y <= 2; y++)
    {
        float wy = w[y + 2];
        [unroll]
        for (int x = -2; x <= 2; x++)
        {
            float2 tapUv = clamp(shadowCoord.xy + float2((float)x * texelSize.x, (float)y * texelSize.y), uvBounds.xy, uvBounds.zw);
            s += (wy * w[x + 2]) * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, tapUv, shadowCoord.z);
        }
    }
    return s * (1.0 / 256.0);
}

float4 ComputeCascadeTileBounds(int cascadeIndex, int cascadeCount, float2 texelSize)
{
    uint cols = (cascadeCount >= 2) ? 2u : 1u;
    uint rows = (cascadeCount >= 3) ? 2u : 1u;
    uint idx = (uint)max(0, cascadeIndex);
    float fCols = (float)cols;
    float fRows = (float)rows;
    float col = (float)(idx % cols);
    float row = (float)(idx / cols);
    float2 tileMin = float2(col / fCols, row / fRows);
    float2 tileMax = float2((col + 1.0) / fCols, (row + 1.0) / fRows);
    float2 halfTexel = 0.5 * texelSize;
    return float4(tileMin + halfTexel, tileMax - halfTexel);
}

float SampleCascadeShadow(float3 posWS, float2 texelSize, bool soft, out float shadowFade)
{
    shadowFade = 1.0;
    float result = 1.0;
    int count = (int)CascadeParams.x;
    if (count <= 1)
    {
        float3 delta = posWS - CameraPos.xyz;
        shadowFade = saturate(dot(delta, delta) * MainLightShadowParams.z + MainLightShadowParams.w);
        float4 shadowH = mul(float4(posWS, 1.0), MainLightWorldToShadow);
        float3 shadowCoord = shadowH.xyz / max(abs(shadowH.w), 1e-6);
        float4 fullBounds = float4(0.5 * texelSize, 1.0 - 0.5 * texelSize);
        result = SampleShadow5x5Tent(shadowCoord, texelSize, soft, fullBounds);
    }
    else
    {
        count = min(count, 4);
        int selected = -1;
        float ratioSq = 0.0;
        [unroll]
        for (int c = 0; c < 4; c++)
        {
            if (c < count && selected < 0)
            {
                float3 delta = posWS - CascadeSplitSpheres[c].xyz;
                float distSq = dot(delta, delta);
                float radSq = CascadeSplitSqRadii[c];
                if (radSq > 1e-6 && distSq <= radSq)
                {
                    selected = c;
                    ratioSq = distSq / radSq;
                }
            }
        }

        if (selected >= 0)
        {
            float3 camDelta = posWS - CameraPos.xyz;
            shadowFade = saturate(dot(camDelta, camDelta) * CascadeParams.z + CascadeParams.w);
            float4 h0 = mul(float4(posWS, 1.0), CascadeWorldToShadow[selected]);
            float3 sc0 = h0.xyz / max(abs(h0.w), 1e-6);
            float s0 = SampleShadow5x5Tent(sc0, texelSize, soft, ComputeCascadeTileBounds(selected, count, texelSize));

            float border = CascadeBorders[selected];
            if (border > 1e-4 && selected + 1 < count)
            {
                float t = saturate((ratioSq - (1.0 - border)) / border);
                if (t > 0.0)
                {
                    float4 h1 = mul(float4(posWS, 1.0), CascadeWorldToShadow[selected + 1]);
                    float3 sc1 = h1.xyz / max(abs(h1.w), 1e-6);
                    float s1 = SampleShadow5x5Tent(sc1, texelSize, soft, ComputeCascadeTileBounds(selected + 1, count, texelSize));
                    s0 = lerp(s0, s1, t);
                }
            }
            result = s0;
        }
    }
    return result;
}

float Pow5(float x)
{
    float x2 = x * x;
    return x2 * x2 * x;
}

float3 FallbackSrgbToLinear(float3 srgb)
{
    float3 c = max(srgb, float3(0.0, 0.0, 0.0));
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, float3(0.0, 0.0, 0.0)), 2.4);
    return (c <= 0.04045) ? lo : hi;
}

float3 EvaluateDirectPbr(float3 N, float3 V, float3 L, float3 lightColor, float3 diffuseColor, float3 f0,
                         float perceptualRoughness, float roughness, float NdotV, float3 energy)
{
    float NdotL = saturate(dot(N, L));
    if (NdotL <= 0.0)
    {
        return float3(0.0, 0.0, 0.0);
    }

    float3 H = L + V;
    float hLenSq = dot(H, H);
    float a2 = roughness * roughness;
#ifdef HDRP_LIT
    H *= rsqrt(max(hLenSq, 1e-8));
    float nh = saturate(dot(N, H));
    float lh = saturate(dot(L, H));
    float3 fresnel = lerp(f0, 1.0, Pow5(1.0 - lh));
    float d = 1.0 + nh * (nh * a2 - nh);
    float lambdaV = NdotL * sqrt(NdotV * NdotV * (1.0 - a2) + a2);
    float lambdaL = NdotV * sqrt(NdotL * NdotL * (1.0 - a2) + a2);
    float dv = 0.5 * a2 / max(d * d * (lambdaV + lambdaL), 1.17549435e-38);
    float scatter = perceptualRoughness * (1.0 + dot(L, V)) - 0.5;
    float diffuse = (1.0 + scatter * Pow5(1.0 - NdotL)) * (1.0 + scatter * Pow5(1.0 - NdotV)) / 1.03571;
    return (diffuseColor * diffuse + fresnel * dv * energy) * lightColor * (NdotL * INV_PI);
#else
    if ((SurfaceFlags & FLAG_BUILTIN_STANDARD) != 0u)
    {
        // Unity Standard (BRDF1, linear): Disney diffuse and Smith's joint GGX approximation.
        H *= rsqrt(max(hLenSq, 0.001));
        float lh = saturate(dot(L, H));
        float nh = saturate(dot(N, H));
        float scatter = 2.0 * perceptualRoughness * lh * lh - 0.5;
        float diffuse = (1.0 + scatter * Pow5(1.0 - NdotL)) * (1.0 + scatter * Pow5(1.0 - NdotV));
        float d = 1.0 + nh * (nh * a2 - nh);
        float distribution = a2 / (d * d + 1e-7);
        float visibility = 0.5 / (2.0 * NdotL * NdotV * (1.0 - roughness) + roughness * (NdotL + NdotV) + 1e-5);
        float3 fresnel = lerp(f0, 1.0, Pow5(1.0 - lh));
        return (diffuseColor * diffuse + fresnel * (distribution * visibility)) * lightColor * NdotL;
    }
    H = (hLenSq > 1e-8) ? (H * rsqrt(hLenSq)) : N;

    float NdotH = saturate(dot(N, H));
    float HdotV = saturate(dot(H, V));

    // PI-normalized GGX NDF matching Unity URP LightingPhysicallyBased (lightColor already absorbs PI)
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / max(denom * denom, 1e-5);

    // Height-correlated Smith-GGX visibility term V = G / (4 * NdotL * NdotV)
    float lambdaV = NdotL * sqrt(NdotV * NdotV * (1.0 - a2) + a2);
    float lambdaL = NdotV * sqrt(NdotL * NdotL * (1.0 - a2) + a2);
    float Vis = 0.5 / max(lambdaV + lambdaL, 1e-5);

    // Fresnel Schlick
    float oneMinusHdotV = 1.0 - HdotV;
    float fresnelPow = oneMinusHdotV * oneMinusHdotV;
    fresnelPow = fresnelPow * fresnelPow * oneMinusHdotV;
    float3 F = f0 + (1.0 - f0) * fresnelPow;

    // Unity URP direct diffuse is PI-normalized (no / PI); (1 - F) matches kDielectricSpec.a (0.96) at normal incidence.
    float3 kd = (1.0 - F) * diffuseColor;
    float3 spec = D * Vis * F;
    return (kd + spec) * lightColor * NdotL;
#endif
}

#ifndef HDRP_LIT
float3 EvaluateDirectPbrExtended(
    float3 N, float3 T, float3 B, float3 V, float3 L, float3 lightColor,
    float3 albedo, float3 diffuseColor, float3 f0,
    float perceptualRoughness, float roughness, float NdotV, float metallic,
    bool hasAniso, float anisoAt, float anisoAb,
    bool hasCoat, float coatMask, float coatRoughness,
    bool hasTrans, float transmission, float dielectricF0,
    bool hasSss, float sssMask, float3 sssColor)
{
    float3 result = float3(0.0, 0.0, 0.0);
    float rawNdotL = dot(N, L);
    float NdotL = saturate(rawNdotL);

    if (NdotL > 0.0)
    {
        float3 H = L + V;
        float hLenSq = dot(H, H);
        H = (hLenSq > 1e-8) ? (H * rsqrt(hLenSq)) : N;
        float NdotH = saturate(dot(N, H));
        float HdotV = saturate(dot(H, V));

        float3 baseLight;
        if (hasAniso)
        {
            float TdotH = dot(T, H);
            float BdotH = dot(B, H);
            float TdotV = dot(T, V);
            float BdotV = dot(B, V);
            float TdotL = dot(T, L);
            float BdotL = dot(B, L);
            float a2ab = anisoAt * anisoAb;
            float3 vVec = float3(anisoAb * TdotH, anisoAt * BdotH, a2ab * NdotH);
            float v2 = dot(vVec, vVec);
            float w2 = a2ab / max(v2, 1e-6);
            float D = a2ab * w2 * w2;
            float lambdaV = NdotL * length(float3(anisoAt * TdotV, anisoAb * BdotV, NdotV));
            float lambdaL = NdotV * length(float3(anisoAt * TdotL, anisoAb * BdotL, NdotL));
            float Vis = 0.5 / max(lambdaV + lambdaL, 1e-5);
            float3 F = f0 + (1.0 - f0) * Pow5(1.0 - HdotV);
            baseLight = ((1.0 - F) * diffuseColor + D * Vis * F) * lightColor * NdotL;
        }
        else
        {
            baseLight = EvaluateDirectPbr(N, V, L, lightColor, diffuseColor, f0, perceptualRoughness, roughness, NdotV, 1.0);
        }

        if (hasCoat && coatMask > 0.0)
        {
            float coatA = max(coatRoughness * coatRoughness, 0.002);
            float coatA2 = coatA * coatA;
            float coatDenom = NdotH * NdotH * (coatA2 - 1.0) + 1.0;
            float coatD = coatA2 / max(coatDenom * coatDenom, 1e-5);
            float coatLambdaV = NdotL * sqrt(NdotV * NdotV * (1.0 - coatA2) + coatA2);
            float coatLambdaL = NdotV * sqrt(NdotL * NdotL * (1.0 - coatA2) + coatA2);
            float coatVis = 0.5 / max(coatLambdaV + coatLambdaL, 1e-5);
            float coatF = coatMask * (0.04 + 0.96 * Pow5(1.0 - HdotV));
            baseLight = baseLight * (1.0 - coatF) + (coatD * coatVis * coatF) * lightColor * NdotL;
        }
        result += baseLight;
    }

    if (hasTrans && transmission > 0.0)
    {
        float backNdotL = saturate(-rawNdotL);
        float transWeight = transmission * (1.0 - metallic);
        float fIorV = dielectricF0 + (1.0 - dielectricF0) * Pow5(1.0 - NdotV);
        result += albedo * (transWeight * (1.0 - fIorV) * backNdotL) * lightColor;
    }

    if (hasSss && sssMask > 0.0)
    {
        float wrappedNdotL = saturate((rawNdotL + 0.5) / 1.5);
        float extraWrap = max(wrappedNdotL - NdotL, 0.0);
        float3 backDir = L + N * 0.35;
        float bdLenSq = dot(backDir, backDir);
        backDir = (bdLenSq > 1e-8) ? (backDir * rsqrt(bdLenSq)) : L;
        float backScatter = pow(saturate(dot(V, -backDir)), 3.0) * 0.5;
        result += albedo * sssColor * (sssMask * (extraWrap * 0.5 + backScatter)) * lightColor;
    }

    return result;
}
#endif

float3 ApplyFog(float3 color, float3 posWS)
{
    bool fogLinear = (SurfaceFlags & FLAG_FOG_LINEAR) != 0u;
    bool fogExp    = (SurfaceFlags & FLAG_FOG_EXP) != 0u;
    bool fogExp2   = (SurfaceFlags & FLAG_FOG_EXP2) != 0u;
    if (!fogLinear && !fogExp && !fogExp2)
    {
        return color;
    }

    float3 delta = posWS - CameraPos.xyz;
#ifndef HDRP_LIT
    float viewDist = (dot(FogForwardAndMode.xyz, FogForwardAndMode.xyz) > 0.25 && FogForwardAndMode.w < 0.5)
        ? max(dot(delta, FogForwardAndMode.xyz), 0.0)
        : length(delta);
#else
    float viewDist = length(delta);
#endif
    float fogFactor = 1.0;
    if (fogLinear)
    {
        fogFactor = saturate(viewDist * FogParams.z + FogParams.w);
    }
    else if (fogExp)
    {
        fogFactor = saturate(exp2(-FogParams.y * viewDist));
    }
    else
    {
        float f = FogParams.x * viewDist;
        fogFactor = saturate(exp2(-(f * f)));
    }
    return lerp(FogColor.rgb, color, fogFactor);
}

#ifdef HDRP_LIT
#ifdef HDRP_LIT_SCREEN
float3 EvaluatePlanar(float3 environment, float3 position, float3 N, float roughness)
{
    float3 delta = position - PlaneOrigin.xyz;
    float3 span = float3(PlaneRight.w, PlaneForward.w, PlaneOrigin.w);
    float3 edge = span - abs(float3(dot(delta, PlaneRight.xyz), dot(delta, PlaneForward.xyz), dot(delta, PlaneNormal.xyz)));
    if (any(edge < 0.0) || dot(N, PlaneNormal.xyz) <= 0.0)
        return environment;

    float4 clip = mul(float4(position, 1.0), MirroredViewProj);
    if (clip.w <= 0.0 || any(abs(clip.xy) >= clip.w))
        return environment;
    float2 uv = clip.xy / clip.w * float2(0.5, -0.5) + 0.5;
    float mip = 0.0;
    if (roughness > 0.0)
    {
        // HDRP fits a cone to each GGX roughness level. Project its footprint at
        // the reflected surface so objects touching the plane stay in focus.
        float lod = roughness * (1.7 - 0.7 * roughness) * 6.0;
        float cone = lod < 1.0 ? 0.04 * lod : lod < 2.0 ? 0.04 + 0.08 * (lod - 1.0)
            : lod < 3.0 ? 0.12 + 0.28 * (lod - 2.0) : lod < 4.0 ? 0.4 + 0.5 * (lod - 3.0) : min(1.2, 0.9 + 0.3 * (lod - 4.0));
        float reflectedDepth = HdrpPlanar.SampleLevel(LinearClampSampler, uv, lod).a;
        float footprint;
        if (ExposureScale.w != 0.0)
        {
            float invDistance = (reflectedDepth - ExposureScale.y / ExposureScale.w) / ExposureScale.z;
            footprint = atan(tan(cone) * saturate(1.0 - clip.w * invDistance)) / PlaneBlend.w;
        }
        else
        {
            float separation = abs((reflectedDepth - clip.z) / ExposureScale.y);
            footprint = tan(cone) * separation / (2.0 * tan(PlaneBlend.w * 0.5));
        }
        float bias = lod > 3.0 ? 2.0 * (1.0 - lod / 6.0) : 0.0;
        mip = max(0.0, log2(max(1.0, footprint * PlaneBlend.z * 0.5)) + bias);
    }
    float3 radiance = HdrpPlanar.SampleLevel(LinearClampSampler, uv, mip).rgb;
    float weight = PlaneBlend.y;
    if (PlaneBlend.x > 0.0)
        weight *= smoothstep(0.0, PlaneBlend.x, min(edge.x, min(edge.y, edge.z)));
    return lerp(environment, radiance * PlaneNormal.w, weight);
}
#endif

float3 SampleHdrpEnvironment(VsOut input, float3 R, float3 N, float NdotV, float perceptualRoughness)
{
    float p2 = perceptualRoughness * perceptualRoughness;
    float a = 1.0 - p2;
    float dominant = (sqrt(a) + p2) * saturate(a * a + a * NdotV * NdotV);
    R = normalize(lerp(lerp(N, R, dominant), R, smoothstep(0.0, 1.0, p2 * p2)));
    float lod = perceptualRoughness * (1.7 - 0.7 * perceptualRoughness);
    float4 envSample = float4(0.0, 0.0, 0.0, 1.0);
    if (SpecCubeHdr.z != 0.0)
    {
#if defined(HDRP_PROBE_BLEND) || defined(HDRP_LIT_SCREEN)
        float firstMaxMip = max(FirstProbe.probeMipsAndFlags.x, 0.0);
        float skyMaxMip = max(FirstProbe.probeMipsAndFlags.y, 0.0);
        float effPr0 = perceptualRoughness;
        bool validHit0 = true;
        float3 dir0 = ProjectHdrpProbeDir(FirstProbe, input.posWS, R, perceptualRoughness, effPr0, validHit0);
        float dir0Len = length(dir0);
        float3 nDir0 = dir0Len > 1e-6 ? (dir0 / dir0Len) : R;
        float lod0 = effPr0 * (1.7 - 0.7 * effPr0);
        float mip0 = lod0 * firstMaxMip;
        float2 oct0 = nDir0.xy / (abs(nDir0.x) + abs(nDir0.y) + abs(nDir0.z));
        if (nDir0.z < 0.0)
            oct0 = (1.0 - abs(oct0.yx)) * float2(oct0.x >= 0.0 ? 1.0 : -1.0, oct0.y >= 0.0 ? 1.0 : -1.0);
        float padding = abs(SpecCubeHdr.z) * exp2(max(mip0 - 3.0, 0.0));
        float2 probeUv = 0.5 + 0.5 * oct0 * (1.0 - padding);

        bool spatial = SpecCubeHdr.z < 0.0;
        float2 weights = float2(validHit0 ? 1.0 : 0.0, 0.0);
        if (spatial && validHit0)
            weights.x = ProbeInfluence(FirstProbe, input.posWS);

        float3 firstRad = validHit0
            ? max(HdrpReflection.SampleLevel(LinearClampSampler, probeUv, mip0).rgb, 0.0) * SpecCubeHdr.x
            : 0.0;
        float3 secondRad = 0.0;
        if (SpecCubeHdr.w > 0.0)
        {
            float effPr1 = perceptualRoughness;
            bool validHit1 = true;
            float3 dir1 = ProjectHdrpProbeDir(SecondProbe, input.posWS, R, perceptualRoughness, effPr1, validHit1);
            if (validHit1)
            {
                float dir1Len = length(dir1);
                float3 nDir1 = dir1Len > 1e-6 ? (dir1 / dir1Len) : R;
                float lod1 = effPr1 * (1.7 - 0.7 * effPr1);
                float mip1 = lod1 * max(SecondProbe.probeMipsAndFlags.x, 0.0);
                float2 oct1 = nDir1.xy / (abs(nDir1.x) + abs(nDir1.y) + abs(nDir1.z));
                if (nDir1.z < 0.0)
                    oct1 = (1.0 - abs(oct1.yx)) * float2(oct1.x >= 0.0 ? 1.0 : -1.0, oct1.y >= 0.0 ? 1.0 : -1.0);
                float padding1 = SpecCubeHdr.w * exp2(max(mip1 - 3.0, 0.0));
                float2 uv1 = 0.5 + 0.5 * oct1 * (1.0 - padding1);
                secondRad = max(HdrpSecondReflection.SampleLevel(LinearClampSampler, uv1, mip1).rgb, 0.0) * SpecCubeHdr.y;
                weights.y = 1.0;
                if (spatial)
                {
                    weights.y = ProbeInfluence(SecondProbe, input.posWS);
                }
            }
        }
        if (spatial)
        {
            if (FirstProbe.inversePositiveBlend.w > SecondProbe.inversePositiveBlend.w)
                weights.y = min(weights.y, 1.0 - weights.x);
            else if (FirstProbe.inversePositiveBlend.w < SecondProbe.inversePositiveBlend.w)
                weights.x = min(weights.x, 1.0 - weights.y);
            else
                weights /= max(1.0, weights.x + weights.y);
        }
        envSample.rgb = firstRad * weights.x + secondRad * weights.y;
        float skyWeight = saturate(1.0 - weights.x - weights.y) * FirstProbe.inverseNegativeBlend.w;
        if ((spatial || !validHit0) && skyWeight > 0.0)
            envSample.rgb += max(SpecCube0.SampleLevel(LinearClampSampler, R, lod * skyMaxMip).rgb, 0.0) * skyWeight;
#else
        float mip = lod * 6.0;
        float2 oct = R.xy / (abs(R.x) + abs(R.y) + abs(R.z));
        if (R.z < 0.0)
            oct = (1.0 - abs(oct.yx)) * float2(oct.x >= 0.0 ? 1.0 : -1.0, oct.y >= 0.0 ? 1.0 : -1.0);
        float padding = abs(SpecCubeHdr.z) * exp2(max(mip - 3.0, 0.0));
        float2 probeUv = 0.5 + 0.5 * oct * (1.0 - padding);
        envSample = HdrpReflection.SampleLevel(LinearClampSampler, probeUv, mip);
        envSample.rgb *= SpecCubeHdr.x;
#endif
    }
    else
    {
        float fallbackSkyMip = 5.0;
#if defined(HDRP_PROBE_BLEND) || defined(HDRP_LIT_SCREEN)
        if (FirstProbe.probeMipsAndFlags.y >= 0.0)
            fallbackSkyMip = FirstProbe.probeMipsAndFlags.y;
#endif
        envSample = SpecCube0.SampleLevel(LinearClampSampler, R, lod * fallbackSkyMip);
    }
    float hdrMul = max(SpecCubeHdr.x, 0.0);
    if (SpecCubeHdr.z != 0.0)
        hdrMul = 1.0;
    else if (SpecCubeHdr.y > 1e-4)
        hdrMul *= pow(max(envSample.a, 1e-4), SpecCubeHdr.y);
    float3 reflected = max(envSample.rgb, 0.0) * hdrMul;
#ifdef HDRP_LIT_SCREEN
    if (PlaneBlend.y > 0.0)
        reflected = EvaluatePlanar(reflected, input.posWS, N, perceptualRoughness);
#endif
    return reflected;
}
#endif

#ifndef HDRP_LIT
float3 RotateByQuatFallback(float3 v, float4 q)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float3 RotateByInvQuatFallback(float3 v, float4 q)
{
    return RotateByQuatFallback(v, float4(-q.xyz, q.w));
}

float3 BoxProjectFallbackDir(float3 posWS, float3 R, float4 boxMin, float4 boxMax, float4 probePos, float4 worldToLocalRot)
{
    if (probePos.w < 0.5)
        return R;
    float3 boxCenter = 0.5 * (boxMin.xyz + boxMax.xyz);
    float3 localPos = RotateByQuatFallback(posWS - boxCenter, worldToLocalRot) + boxCenter;
    float3 localR = RotateByQuatFallback(R, worldToLocalRot);
    float3 safeR = float3(
        abs(localR.x) < 1e-6 ? (localR.x < 0.0 ? -1e-6 : 1e-6) : localR.x,
        abs(localR.y) < 1e-6 ? (localR.y < 0.0 ? -1e-6 : 1e-6) : localR.y,
        abs(localR.z) < 1e-6 ? (localR.z < 0.0 ? -1e-6 : 1e-6) : localR.z);
    float3 tMax = (boxMax.xyz - localPos) / safeR;
    float3 tMin = (boxMin.xyz - localPos) / safeR;
    float3 tPos = max(tMax, tMin);
    float dist = max(min(tPos.x, min(tPos.y, tPos.z)), 0.0);
    float3 hitLocal = localPos + localR * dist;
    float3 hitWS = RotateByInvQuatFallback(hitLocal - boxCenter, worldToLocalRot) + boxCenter;
    return hitWS - probePos.xyz;
}

float ProbeBoxWeightFallback(float3 posWS, float4 boxMin, float4 boxMax, float4 worldToLocalRot)
{
    float3 boxCenter = 0.5 * (boxMin.xyz + boxMax.xyz);
    float3 localPos = RotateByQuatFallback(posWS - boxCenter, worldToLocalRot) + boxCenter;
    float blendDist = max(boxMax.w, 1e-4);
    float3 halfExt = 0.5 * abs(boxMax.xyz - boxMin.xyz);
    float3 d = max(abs(localPos - boxCenter) - halfExt, 0.0);
    float outside = max(d.x, max(d.y, d.z));
    float w = saturate(1.0 - outside / blendDist);
    return w * w * (3.0 - 2.0 * w);
}

float3 DecodeHdrEnvFallback(float4 sampleColor, float4 hdr)
{
    float alpha = max(hdr.w * (sampleColor.a - 1.0) + 1.0, 0.0);
    float expTerm = (hdr.y > 0.0) ? (alpha > 0.0 ? pow(alpha, hdr.y) : 0.0) : 1.0;
    return max(sampleColor.rgb, 0.0) * (max(hdr.x, 0.0) * expTerm);
}

float3 SampleDualFallbackEnvironment(float3 posWS, float3 R, float iblPr, bool builtIn)
{
    float lod = iblPr * (1.7 - 0.7 * iblPr);
    bool hasProbe0 = SpecCube0BoxMin.w > 0.5;
    bool hasProbe1 = SpecCube1BoxMin.w > 0.5;
    bool hasSky = ProbeBlendParams.z > 0.5;
    float3 accum = float3(0.0, 0.0, 0.0);

    if (!hasProbe0 && !hasProbe1 && !hasSky)
    {
        float mip = lod * (SpecCube0Hdr.z > 0.0 ? SpecCube0Hdr.z : (builtIn ? 6.0 : 5.0));
        float4 envSample = SpecCube0.SampleLevel(LinearClampSampler, R, mip);
        float hdrMul = max(SpecCubeHdr.x, 0.0);
        if (SpecCubeHdr.y > 1e-4)
            hdrMul *= pow(max(envSample.a, 1e-4), SpecCubeHdr.y);
        accum = max(envSample.rgb, 0.0) * hdrMul;
    }
    else
    {
        float totalW = 0.0;
        bool perPixelW = ProbeBlendParams.w > 0.5;

        if (hasProbe0 || hasProbe1)
        {
            float w0 = hasProbe0 ? (perPixelW ? ProbeBoxWeightFallback(posWS, SpecCube0BoxMin, SpecCube0BoxMax, SpecCube0Rotation) : saturate(ProbeBlendParams.x)) : 0.0;
            float w1 = hasProbe1 ? (perPixelW ? ProbeBoxWeightFallback(posWS, SpecCube1BoxMin, SpecCube1BoxMax, SpecCube1Rotation) : saturate(ProbeBlendParams.y)) : 0.0;
            if (perPixelW && hasProbe0 && hasProbe1)
            {
                if (ProbeBlendParams.w > 2.5)
                    w0 = min(w0, max(0.0, 1.0 - w1));
                else if (ProbeBlendParams.w > 1.5)
                    w1 = min(w1, max(0.0, 1.0 - w0));
                else
                {
                    float sumW = w0 + w1;
                    if (sumW > 1.0)
                    {
                        w0 /= sumW;
                        w1 /= sumW;
                    }
                }
            }
            if (w0 > 1e-4)
            {
                float3 dir0 = BoxProjectFallbackDir(posWS, R, SpecCube0BoxMin, SpecCube0BoxMax, SpecCube0ProbePos, SpecCube0Rotation);
                float mip0 = lod * max(SpecCube0Hdr.z, 0.0);
                accum += DecodeHdrEnvFallback(SpecCube0.SampleLevel(LinearClampSampler, dir0, mip0), SpecCube0Hdr) * w0;
                totalW += w0;
            }
            if (w1 > 1e-4)
            {
                float3 dir1 = BoxProjectFallbackDir(posWS, R, SpecCube1BoxMin, SpecCube1BoxMax, SpecCube1ProbePos, SpecCube1Rotation);
                float mip1 = lod * max(SpecCube1Hdr.z, 0.0);
                accum += DecodeHdrEnvFallback(SpecCube1.SampleLevel(LinearClampSampler, dir1, mip1), SpecCube1Hdr) * w1;
                totalW += w1;
            }
        }

        float skyW = saturate(1.0 - totalW);
        if (hasSky && skyW > 1e-4)
        {
            float skyMip = lod * max(SkySpecCubeHdr.z, 0.0);
            accum += DecodeHdrEnvFallback(SkySpecCube.SampleLevel(LinearClampSampler, R, skyMip), SkySpecCubeHdr) * skyW;
        }
    }
    return accum;
}
#endif

#ifdef HDRP_ADVANCED
#include "HdrpLitMaterial.hlsl"
#elif defined(HDRP_LIT) && (defined(HDRP_PROBE_BLEND) || defined(HDRP_LIT_SCREEN))
#include "HdrpLitBrdf.hlsl"
#endif

float4 FallbackPbrPs(VsOut input, bool isFrontFace : SV_IsFrontFace
#ifdef HDRP_SUBSURFACE
    , out float4 scatterLight : SV_Target1
    , out float4 scatterData : SV_Target2
#endif
#ifdef HDRP_LIT_SCREEN
#ifdef HDRP_SUBSURFACE
    , out float4 reflectionNormal : SV_Target3
    , out float3 reflectionResponse : SV_Target4
    , out float3 reflectionEnvironment : SV_Target5
#else
    , out float4 reflectionNormal : SV_Target1
    , out float3 reflectionResponse : SV_Target2
    , out float3 reflectionEnvironment : SV_Target3
#endif
#endif
) : SV_Target0
{
    float2 uv = input.uvs.xy;
    float2 uvLm = input.uvs.zw;

    bool baseUsesUv1 = (SurfaceFlags & FLAG_BASE_USES_UV1) != 0u;
    bool detailUsesUv1 = (SurfaceFlags & FLAG_DETAIL_USES_UV1) != 0u;
    float2 safeUvSt = float2(
        abs(UvScaleOffset.x) > 1e-6 ? UvScaleOffset.x : 1.0,
        abs(UvScaleOffset.y) > 1e-6 ? UvScaleOffset.y : 1.0);
    float2 rawUv0 = (abs(UvScaleOffset.x) > 1e-6 && abs(UvScaleOffset.y) > 1e-6)
        ? ((input.uvs.xy - UvScaleOffset.zw) / safeUvSt)
        : input.uvs.xy;
    float2 safeLmSt = float2(
        abs(LightmapST.x) > 1e-6 ? LightmapST.x : 1.0,
        abs(LightmapST.y) > 1e-6 ? LightmapST.y : 1.0);
    float2 rawUv1 = (abs(LightmapST.x) > 1e-6 && abs(LightmapST.y) > 1e-6)
        ? ((input.uvs.zw - LightmapST.zw) / safeLmSt)
        : input.uvs.zw;
    float2 baseRawUv = baseUsesUv1 ? rawUv1 : rawUv0;
    uv = baseUsesUv1 ? (baseRawUv * UvScaleOffset.xy + UvScaleOffset.zw) : input.uvs.xy;

    // Precompute screen-space gradients outside dynamic branches
    float2 uvDx = ddx(uv);
    float2 uvDy = ddy(uv);
    float2 lmDx = ddx(uvLm);
    float2 lmDy = ddy(uvLm);
    float3 dp1  = ddx(input.posWS);
    float3 dp2  = ddy(input.posWS);

    float2 raw0Dx = ddx(rawUv0);
    float2 raw0Dy = ddy(rawUv0);
    float2 raw1Dx = ddx(rawUv1);
    float2 raw1Dy = ddy(rawUv1);
    float2 baseRawDx = baseUsesUv1 ? raw1Dx : raw0Dx;
    float2 baseRawDy = baseUsesUv1 ? raw1Dy : raw0Dy;

    float2 normalUv = ((ExtendedFlags & EXT_FLAG_HAS_NORMAL_ST) != 0u)
        ? (baseRawUv * NormalUvScaleOffset.xy + NormalUvScaleOffset.zw) : uv;
    float2 normalDx = ((ExtendedFlags & EXT_FLAG_HAS_NORMAL_ST) != 0u)
        ? (baseRawDx * NormalUvScaleOffset.xy) : uvDx;
    float2 normalDy = ((ExtendedFlags & EXT_FLAG_HAS_NORMAL_ST) != 0u)
        ? (baseRawDy * NormalUvScaleOffset.xy) : uvDy;

    float2 maskUv = ((ExtendedFlags & EXT_FLAG_HAS_MASK_ST) != 0u)
        ? (baseRawUv * MaskUvScaleOffset.xy + MaskUvScaleOffset.zw) : uv;
    float2 maskDx = ((ExtendedFlags & EXT_FLAG_HAS_MASK_ST) != 0u)
        ? (baseRawDx * MaskUvScaleOffset.xy) : uvDx;
    float2 maskDy = ((ExtendedFlags & EXT_FLAG_HAS_MASK_ST) != 0u)
        ? (baseRawDy * MaskUvScaleOffset.xy) : uvDy;

    float2 emissionUv = ((ExtendedFlags & EXT_FLAG_HAS_EMISSION_ST) != 0u)
        ? (baseRawUv * EmissionUvScaleOffset.xy + EmissionUvScaleOffset.zw) : uv;
    float2 emissionDx = ((ExtendedFlags & EXT_FLAG_HAS_EMISSION_ST) != 0u)
        ? (baseRawDx * EmissionUvScaleOffset.xy) : uvDx;
    float2 emissionDy = ((ExtendedFlags & EXT_FLAG_HAS_EMISSION_ST) != 0u)
        ? (baseRawDy * EmissionUvScaleOffset.xy) : uvDy;

    float2 detailRawUv = detailUsesUv1 ? rawUv1 : rawUv0;
    float2 detailRawDx = detailUsesUv1 ? raw1Dx : raw0Dx;
    float2 detailRawDy = detailUsesUv1 ? raw1Dy : raw0Dy;
    float2 detailUv = ((ExtendedFlags & EXT_FLAG_HAS_DETAIL_ST) != 0u)
        ? (detailRawUv * DetailUvScaleOffset.xy + DetailUvScaleOffset.zw) : detailRawUv;
    float2 detailDx = ((ExtendedFlags & EXT_FLAG_HAS_DETAIL_ST) != 0u)
        ? (detailRawDx * DetailUvScaleOffset.xy) : detailRawDx;
    float2 detailDy = ((ExtendedFlags & EXT_FLAG_HAS_DETAIL_ST) != 0u)
        ? (detailRawDy * DetailUvScaleOffset.xy) : detailRawDy;

    float2 heightUv = ((ExtendedFlags & EXT_FLAG_HAS_HEIGHT_ST) != 0u)
        ? (baseRawUv * HeightUvScaleOffset.xy + HeightUvScaleOffset.zw) : uv;
    float2 heightDx = ((ExtendedFlags & EXT_FLAG_HAS_HEIGHT_ST) != 0u)
        ? (baseRawDx * HeightUvScaleOffset.xy) : uvDx;
    float2 heightDy = ((ExtendedFlags & EXT_FLAG_HAS_HEIGHT_ST) != 0u)
        ? (baseRawDy * HeightUvScaleOffset.xy) : uvDy;

    float3 toCam = CameraPos.xyz - input.posWS;
    float camDistSq = dot(toCam, toCam);
    float3 V = (camDistSq > 1e-8) ? (toCam * rsqrt(camDistSq)) : float3(0.0, 0.0, 1.0);

    float nLenSq = dot(input.normalWS, input.normalWS);
    float3 geomN = (nLenSq > 1e-8) ? (input.normalWS * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);
    if (((SurfaceFlags & FLAG_DOUBLE_SIDED) != 0u) && !isFrontFace)
    {
        geomN = -geomN;
    }

    float3 frameT;
    float3 frameB;
    float3 projT = input.tangentWS.xyz - geomN * dot(geomN, input.tangentWS.xyz);
    float projTLenSq = dot(projT, projT);
    if (projTLenSq > 1e-5)
    {
        frameT = projT * rsqrt(projTLenSq);
        float tSign = (input.tangentWS.w < 0.0) ? -1.0 : 1.0;
        float mSign = (WorldTransformParams.w < 0.0) ? -1.0 : 1.0;
        frameB = cross(geomN, frameT) * (tSign * mSign);
    }
    else
    {
        float3 dp2perp = cross(dp2, geomN);
        float3 dp1perp = cross(geomN, dp1);
        float3 cT = dp2perp * uvDx.x + dp1perp * uvDy.x;
        float3 cB = dp2perp * uvDx.y + dp1perp * uvDy.y;
        float invMax = rsqrt(max(max(dot(cT, cT), dot(cB, cB)), 1e-10));
        frameT = cT * invMax;
        frameB = cB * invMax;
    }

    float effectiveParallax = (SpecularColorAndParallax.w > 1e-5) ? SpecularColorAndParallax.w : HeightScale;
    if ((SurfaceFlags & FLAG_HAS_HEIGHT) != 0u && effectiveParallax > 1e-5)
    {
        float h = HeightMap.SampleGrad(HeightSampler, heightUv, heightDx, heightDy).r;
        float2 viewTS = float2(dot(V, frameT), dot(V, frameB));
        float2 parallaxOffset = (h - 0.5) * effectiveParallax * (viewTS / (saturate(dot(V, geomN)) + 0.42));
        uv += parallaxOffset;
        normalUv += parallaxOffset;
        maskUv += parallaxOffset;
        emissionUv += parallaxOffset;
        detailUv += parallaxOffset;
    }

    float4 baseTex = BaseMap.SampleGrad(LinearSampler, uv, uvDx, uvDy);
    float4 vertexColor = ((SurfaceFlags & FLAG_USE_VERTEX_COLOR) != 0u) ? input.color : float4(1.0, 1.0, 1.0, 1.0);
    float3 albedo = max(baseTex.rgb * BaseColor.rgb * vertexColor.rgb, float3(0.0, 0.0, 0.0));
    float alpha = saturate(baseTex.a * BaseColor.a * vertexColor.a);

#ifndef HDRP_ADVANCED
    if ((SurfaceFlags & FLAG_ALPHA_CLIP) != 0u)
    {
        clip(alpha - AlphaCutoff);
    }
#endif

    float3 emission = max(EmissionColor.rgb, float3(0.0, 0.0, 0.0)) * max(EmissionColor.w, 0.0);
    if ((SurfaceFlags & FLAG_HAS_EMISSION) != 0u)
    {
        float3 emTex = max(EmissionMap.SampleGrad(EmissionSampler, emissionUv, emissionDx, emissionDy).rgb, float3(0.0, 0.0, 0.0));
        float emSum = emission.r + emission.g + emission.b;
        emission = (emSum > 1e-5) ? (emission * emTex) : emTex;
    }
#ifdef HDRP_ADVANCED
    float liveInvExp = 1.0;
#ifdef HDRP_LIT_SCREEN
    if (ExposureScale.x > 0.0)
    {
        float liveExp = HdrpExposure.Load(int3(0, 0, 0)).x * ExposureScale.x;
        if (liveExp > 1e-6)
            liveInvExp = rcp(liveExp);
    }
#endif
    emission = ResolveHdrpLitEmission(emission, liveInvExp);
#endif

    if ((SurfaceFlags & FLAG_UNLIT) != 0u)
    {
        float3 unlitHdr = albedo + emission;
#ifdef HDRP_SUBSURFACE
        scatterLight = float4(0.0, 0.0, 0.0, input.posCS.z);
        scatterData = float4(0.0, 0.0, 0.0, 0.0);
#endif
#ifdef HDRP_LIT_SCREEN
        if (FogRadiance.w > 0.0)
            unlitHdr = lerp(FogRadiance.rgb, unlitHdr, HeightFogTransmittance(input.posWS - CameraPos.xyz));
        if (ExposureScale.x > 0.0)
            unlitHdr *= HdrpExposure.Load(int3(0, 0, 0)).x * ExposureScale.x;
        reflectionNormal = float4(0.0, 0.0, 0.0, 0.0);
        reflectionResponse = float3(0.0, 0.0, 0.0);
        reflectionEnvironment = float3(0.0, 0.0, 0.0);
#else
        unlitHdr = ApplyFog(unlitHdr, input.posWS);
#endif
        return float4(max(unlitHdr, float3(0.0, 0.0, 0.0)), alpha);
    }

    float3 N = geomN;
    float3 baseTS = float3(0.0, 0.0, 1.0);
    bool usedObjectSpaceNormal = false;

    if ((SurfaceFlags & FLAG_HAS_NORMAL) != 0u
#ifdef HDRP_ADVANCED
        && HdrpFeatures.z == 0.0
#endif
        )
    {
        float4 ns = NormalMap.SampleGrad(NormalSampler, normalUv, normalDx, normalDy);
        float normalScale = PbrParams.z;
        bool flipGreen = (SurfaceFlags & FLAG_NORMAL_FLIP_GREEN) != 0u;
        if ((SurfaceFlags & FLAG_NORMAL_OBJECT_SPACE) != 0u)
        {
            usedObjectSpaceNormal = true;
            float3 osN = ns.xyz * 2.0 - 1.0;
            float osLenSq = dot(osN, osN);
            osN = (osLenSq > 1e-8) ? (osN * rsqrt(osLenSq)) : float3(0.0, 0.0, 1.0);
            float3 wN = mul((float3x3)WorldToObject, osN);
            float wLenSq = dot(wN, wN);
            wN = (wLenSq > 1e-8) ? (wN * rsqrt(wLenSq)) : geomN;
            if (((SurfaceFlags & FLAG_DOUBLE_SIDED) != 0u) && !isFrontFace) wN = -wN;
            float3 blended = lerp(geomN, wN, saturate(abs(normalScale)));
            float bLenSq = dot(blended, blended);
            N = (bLenSq > 1e-8) ? (blended * rsqrt(bLenSq)) : geomN;
        }
        else
        {
            bool isDxt5nm = (SurfaceFlags & FLAG_NORMAL_DXT5NM) != 0u;
            float2 nxy = (isDxt5nm ? float2(ns.a, ns.g) : ns.rg) * 2.0 - 1.0;
            if (flipGreen) nxy.y = -nxy.y;
            nxy *= normalScale;
            float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));
            baseTS = normalize(float3(nxy, max(nz, 1e-3)));
            float3 perturbed = frameT * baseTS.x + frameB * baseTS.y + geomN * baseTS.z;
            float pLenSq = dot(perturbed, perturbed);
            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : geomN;
        }
    }

    float metallic = saturate(PbrParams.x);
    float smoothness = saturate(PbrParams.y);
    float ao = 1.0;
    float detailMask = 1.0;
    bool isSpecWorkflow = (SurfaceFlags & FLAG_SPECULAR_WORKFLOW) != 0u;
    float3 specColor = isSpecWorkflow
        ? max(SpecularColorAndParallax.rgb, float3(0.0, 0.0, 0.0))
        : float3(0.04, 0.04, 0.04);
    if ((SurfaceFlags & FLAG_HAS_MASK) != 0u)
    {
        float4 mask = MaskMap.SampleGrad(MaskSampler, maskUv, maskDx, maskDy);
        if (MaskMode == 1u)
        {
            // Standard / URP MetallicGlossMap: R = Metallic, A = Smoothness
            metallic = saturate(mask.r);
            smoothness = saturate(mask.a);
        }
        else if (MaskMode == 2u)
        {
            // HDRP / URP MaskMap: R = Metallic, G = AO, B = DetailMask, A = Smoothness
            metallic = saturate(mask.r);
            ao = saturate(mask.g);
            detailMask = saturate(mask.b);
            smoothness = saturate(mask.a);
        }
        else if (MaskMode == 3u)
        {
            // glTF / Roughness-Metallic: G = Roughness, B = Metallic
            smoothness = saturate(1.0 - mask.g);
            metallic = saturate(mask.b);
        }
        else if (MaskMode == 4u)
        {
            // Occlusion / Roughness-AO: G = AO
            ao = saturate(mask.g);
        }
        else if (MaskMode == 5u)
        {
            // ORM / RMAO: R = AO, G = Roughness, B = Metallic
            ao = saturate(mask.r);
            smoothness = saturate(1.0 - mask.g);
            metallic = saturate(mask.b);
        }
        else if (MaskMode == 6u)
        {
            // Unity SpecGloss: RGB = Specular (sRGB encoded in linear mask slot), A = Smoothness
            specColor = max(FallbackSrgbToLinear(mask.rgb), float3(0.0, 0.0, 0.0));
            smoothness = saturate(mask.a);
            isSpecWorkflow = true;
        }
        else if (MaskMode == 7u)
        {
            // RMA: R = Roughness, G = Metallic, B = AO
            smoothness = saturate(1.0 - mask.r);
            metallic = saturate(mask.g);
            ao = saturate(mask.b);
        }
        else if (MaskMode == 8u)
        {
            // MRAO: R = Metallic, G = Roughness, B = AO
            metallic = saturate(mask.r);
            smoothness = saturate(1.0 - mask.g);
            ao = saturate(mask.b);
        }
        else if (MaskMode == 9u)
        {
            // Albedo alpha smoothness
            smoothness = saturate(baseTex.a);
        }
    }
#ifdef HDRP_ADVANCED
    if (HdrpFeatures.z > 0.0)
        BlendHdrpLayers(input, uv, uvDx, uvDy, dp1, dp2, albedo, alpha, metallic, smoothness, ao, N);
    if ((SurfaceFlags & FLAG_ALPHA_CLIP) != 0u)
        clip(alpha - AlphaCutoff);
#endif
    if ((SurfaceFlags & FLAG_SMOOTHNESS_FROM_ALBEDO) != 0u)
        smoothness = saturate(baseTex.a);
#ifdef HDRP_ADVANCED
    if (HdrpFeatures.z == 0.0)
    {
        if ((ExtendedFlags & EXT_FLAG_HAS_METALLIC_REMAP) != 0u)
            metallic = saturate(lerp(MetallicAoRemap.x, MetallicAoRemap.y, metallic));
        if ((ExtendedFlags & EXT_FLAG_HAS_AO_REMAP) != 0u)
            ao = saturate(lerp(MetallicAoRemap.z, MetallicAoRemap.w, ao));
        if ((ExtendedFlags & EXT_FLAG_HAS_SMOOTHNESS_REMAP) != 0u)
            smoothness = saturate(lerp(SmoothnessDetailParams.x, SmoothnessDetailParams.y, smoothness));
    }
#else
    if ((ExtendedFlags & EXT_FLAG_HAS_METALLIC_REMAP) != 0u)
        metallic = saturate(lerp(MetallicAoRemap.x, MetallicAoRemap.y, metallic));
    if ((ExtendedFlags & EXT_FLAG_HAS_AO_REMAP) != 0u)
        ao = saturate(lerp(MetallicAoRemap.z, MetallicAoRemap.w, ao));
    if ((ExtendedFlags & EXT_FLAG_HAS_SMOOTHNESS_REMAP) != 0u)
        smoothness = saturate(lerp(SmoothnessDetailParams.x, SmoothnessDetailParams.y, smoothness));
#endif
    ao = lerp(1.0, ao, saturate(PbrParams.w));
    float detailAlbedoScale = ((ExtendedFlags & EXT_FLAG_HAS_DETAIL_SCALES) != 0u) ? SmoothnessDetailParams.z : 1.0;
    float detailNormalScale = ((ExtendedFlags & EXT_FLAG_HAS_DETAIL_SCALES) != 0u) ? SmoothnessDetailParams.w : 1.0;
    if ((SurfaceFlags & FLAG_HAS_DETAIL_ALBEDO) != 0u)
    {
        float3 detailTex = max(DetailAlbedoMap.SampleGrad(DetailAlbedoSampler, detailUv, detailDx, detailDy).rgb, float3(0.0, 0.0, 0.0));
        albedo *= lerp(float3(1.0, 1.0, 1.0), detailTex * 2.0, saturate(detailMask * detailAlbedoScale));
    }
    if ((SurfaceFlags & FLAG_HAS_DETAIL_NORMAL) != 0u)
    {
        float4 dns = DetailNormalMap.SampleGrad(DetailNormalSampler, detailUv, detailDx, detailDy);
        float2 dnxy = (((ExtendedFlags & EXT_FLAG_DETAIL_NORMAL_DXT5NM) != 0u) ? float2(dns.a, dns.g) : dns.rg) * 2.0 - 1.0;
        if ((ExtendedFlags & EXT_FLAG_DETAIL_NORMAL_FLIP_G) != 0u) dnxy.y = -dnxy.y;
        dnxy *= (detailNormalScale * detailMask);
        float dnz = sqrt(saturate(1.0 - dot(dnxy, dnxy)));
        float3 detailTS = normalize(float3(dnxy, max(dnz, 1e-3)));
        if (usedObjectSpaceNormal)
        {
            float3 dT = frameT - N * dot(N, frameT);
            float dTLenSq = dot(dT, dT);
            dT = (dTLenSq > 1e-6) ? (dT * rsqrt(dTLenSq)) : frameT;
            float3 dB = cross(N, dT);
            float3 perturbed = dT * detailTS.x + dB * detailTS.y + N * detailTS.z;
            float pLenSq = dot(perturbed, perturbed);
            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : N;
        }
        else
        {
            float3 rnmT = baseTS + float3(0.0, 0.0, 1.0);
            float3 rnmU = float3(-detailTS.xy, detailTS.z);
            float3 rnm = rnmT * (dot(rnmT, rnmU) / max(rnmT.z, 1e-4)) - rnmU;
            float rLenSq = dot(rnm, rnm);
            float3 blendedTS = (rLenSq > 1e-8) ? (rnm * rsqrt(rLenSq)) : baseTS;
            float3 perturbed = frameT * blendedTS.x + frameB * blendedTS.y + geomN * blendedTS.z;
            float pLenSq = dot(perturbed, perturbed);
            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : N;
        }
    }

#ifdef HDRP_LIT
    const bool isWater = false;
    float perceptualRoughness = 1.0 - smoothness;
    float roughness = perceptualRoughness * perceptualRoughness;
    float NdotV = max(saturate(dot(N, V)), 1e-4);
#else
    bool isWater = (SurfaceFlags & FLAG_WATER) != 0u;
    if (isWater)
    {
        metallic = 0.0;
        smoothness = max(smoothness, 0.88);
    }

    bool builtIn = (SurfaceFlags & FLAG_BUILTIN_STANDARD) != 0u;
    float perceptualRoughness = max(1.0 - smoothness, builtIn ? 0.0 : 0.04);
    float roughness = max(perceptualRoughness * perceptualRoughness, 0.002);
    float a2 = roughness * roughness;
    float NdotV = builtIn ? abs(dot(N, V)) : max(dot(N, V), 1e-4);
#endif

    uint objLayerMask = asuint(WorldTransformParams.x);
    uint objFlags = asuint(WorldTransformParams.y);
    bool lightLayersActive = (objFlags & 16u) != 0u;
    int occCh = (int)(objFlags & 7u) - 1;
    bool subtractiveDedup = (objFlags & 8u) != 0u;
    uint objLayer = (objFlags >> 5) & 31u;
    bool mainExcluded = (objFlags & 1024u) != 0u;

    // Main directional light & shadow attenuation
    float3 mainL = MainLightDir.xyz;
    float mainLLenSq = dot(mainL, mainL);
    mainL = (mainLLenSq > 1e-8) ? (mainL * rsqrt(mainLLenSq)) : float3(0.0, 1.0, 0.0);
    float3 mainColor = mainExcluded ? float3(0.0, 0.0, 0.0) : max(MainLightColor.rgb, float3(0.0, 0.0, 0.0));

    float mainShadow = 1.0;
    float shadowFade = saturate(camDistSq * MainLightShadowParams.z + MainLightShadowParams.w);
    float shadowStrength = saturate(MainLightShadowParams.x);
    bool hasRealtimeShadow = ((SurfaceFlags & FLAG_RECEIVE_SHADOWS) != 0u) && (shadowStrength > 1e-4) && !mainExcluded;
    if (hasRealtimeShadow)
    {
        float rawShadow = SampleCascadeShadow(input.posWS, MainLightShadowmapSize.xy, MainLightShadowParams.y > 0.5, shadowFade);
        mainShadow = lerp(1.0, rawShadow, shadowStrength);
        mainShadow = lerp(mainShadow, 1.0, shadowFade);
    }
#if !defined(HDRP_LAYERED) || !defined(HDRP_APV)
    if ((SurfaceFlags & FLAG_HAS_SHADOWMASK) != 0u && occCh >= 0)
    {
        float4 bakedMaskSample = ShadowMaskTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);
        float bakedShadow = (occCh == 1) ? bakedMaskSample.g : ((occCh == 2) ? bakedMaskSample.b : ((occCh == 3) ? bakedMaskSample.a : bakedMaskSample.r));
        float bakedAtten = lerp(1.0, bakedShadow, shadowStrength);
        mainShadow = hasRealtimeShadow ? lerp(min(mainShadow, bakedAtten), bakedAtten, shadowFade) : bakedAtten;
    }

    // Indirect diffuse GI: baked Lightmap or L2 Ambient SH
    float3 indirectDiffuse;
    if ((SurfaceFlags & FLAG_HAS_LIGHTMAP) != 0u)
    {
        float4 lmSample = LightmapTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);
        float lmScale = (LightmapHdrScale > 1e-5) ? LightmapHdrScale : 1.0;
        if ((SurfaceFlags & FLAG_LIGHTMAP_RGBM) != 0u) lmScale *= pow(max(lmSample.a, 1e-4), 2.2);
        indirectDiffuse = max(lmSample.rgb, float3(0.0, 0.0, 0.0)) * lmScale;
        if ((SurfaceFlags & FLAG_HAS_DIR_LM) != 0u)
        {
            float4 dirTex = LightmapDirTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);
            float3 lmDir = dirTex.xyz * 2.0 - 1.0;
            float halfLambert = dot(N, lmDir) * 0.5 + 0.5;
            indirectDiffuse *= halfLambert / max(dirTex.w, 1e-4);
        }
    }
    else
    {
        indirectDiffuse = EvaluateAmbientSH(N, input.posWS);
    }
#else
    // Layered draws with a baked lightmap select the non-APV pass.
    float3 indirectDiffuse = EvaluateAmbientSH(N, input.posWS);
#endif

#ifndef HDRP_LIT
    // Toon shading path
    if ((SurfaceFlags & FLAG_TOON) != 0u)
    {
        float mainNdotL = dot(N, mainL);
        float cel = smoothstep(0.02, 0.12, mainNdotL) * mainShadow;
        float3 directToon = albedo * mainColor * cel;

        int addCount = clamp(AdditionalLightCount.x, 0, 16);
        [loop]
        for (int i = 0; i < addCount; i++)
        {
            float4 lp = AdditionalLightPos[i];
            float4 lc = AdditionalLightColor[i];
            float4 la = AdditionalLightAtten[i];
            float4 sd = AdditionalLightSpotDir[i];

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float factor = d2 * la.x;
                float sm = saturate(1.0 - factor * factor);
                atten = (sm * sm) / d2;
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }
            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }
            float addCel = smoothstep(0.02, 0.12, dot(N, L));
            directToon += albedo * max(lc.rgb, float3(0.0, 0.0, 0.0)) * (addCel * atten);
        }

        float rim = pow(saturate(1.0 - NdotV), 3.2) * smoothstep(0.0, 0.45, mainNdotL + 0.35) * 0.22;
        float3 toonHdr = (albedo * indirectDiffuse + directToon) * ao + albedo * rim + emission;
        toonHdr = ApplyFog(toonHdr, input.posWS);
        return float4(max(toonHdr, float3(0.0, 0.0, 0.0)), alpha);
    }
#endif

    // Standard GGX Cook-Torrance PBR path
#ifndef HDRP_LIT
    bool hasCoat = (SurfaceFlags & FLAG_HAS_CLEAR_COAT) != 0u && CoatAnisoTransmission.x > 0.0;
    float coatMask = hasCoat ? saturate(CoatAnisoTransmission.x) : 0.0;
    float coatRoughness = hasCoat ? clamp(CoatAnisoTransmission.y, 0.04, 1.0) : 0.15;
    bool hasAniso = (SurfaceFlags & FLAG_HAS_ANISOTROPY) != 0u && abs(CoatAnisoTransmission.z) > 1e-4;
    float aniso = hasAniso ? clamp(CoatAnisoTransmission.z, -1.0, 1.0) : 0.0;
    float anisoAt = max(roughness * (1.0 + aniso), 0.002);
    float anisoAb = max(roughness * (1.0 - aniso), 0.002);
    bool hasTrans = (SurfaceFlags & FLAG_HAS_TRANSMISSION) != 0u && CoatAnisoTransmission.w > 0.0;
    float transmission = hasTrans ? saturate(CoatAnisoTransmission.w) : 0.0;
    float effectiveIor = (Ior > 0.0) ? max(Ior, 1.0) : 1.5;
    float iorRatio = (effectiveIor - 1.0) / (effectiveIor + 1.0);
    float dielectricF0 = (hasTrans && !isSpecWorkflow && !isWater) ? (iorRatio * iorRatio) : (isWater ? 0.02 : 0.04);
    bool hasSss = (SurfaceFlags & FLAG_HAS_SUBSURFACE) != 0u && SubsurfaceColorAndMask.w > 0.0;
    float sssMask = hasSss ? saturate(SubsurfaceColorAndMask.w) : 0.0;
    float3 sssColor = hasSss ? max(SubsurfaceColorAndMask.rgb, float3(0.0, 0.0, 0.0)) : float3(0.0, 0.0, 0.0);
    bool useExtendedDirect = hasAniso || hasCoat || hasTrans || hasSss;
    float3 f0;
    float diffuseWeight;
    if (isSpecWorkflow)
    {
        f0 = specColor;
        diffuseWeight = saturate(1.0 - max(specColor.r, max(specColor.g, specColor.b)));
        metallic = 0.0;
    }
    else
    {
        float3 baseF0 = float3(dielectricF0, dielectricF0, dielectricF0);
        f0 = lerp(baseF0, albedo, metallic);
        diffuseWeight = (1.0 - metallic) * (builtIn ? 0.96 : 1.0);
    }
    float3 energy = 1.0;
    float3 diffuseColor = albedo * diffuseWeight;
    if (hasTrans) diffuseColor *= (1.0 - transmission * (1.0 - metallic));
    if (hasTrans && (SurfaceFlags & FLAG_HAS_LIGHTMAP) == 0u)
        indirectDiffuse = lerp(indirectDiffuse, EvaluateAmbientSH(-N, input.posWS), transmission * (1.0 - metallic));
    if (hasSss && sssMask > 0.0)
        indirectDiffuse += EvaluateAmbientSH(-N, input.posWS) * sssColor * (sssMask * 0.25);
    float3 shadeT = frameT;
    float3 shadeB = frameB;
    if (hasAniso)
    {
        float3 tProj = frameT - N * dot(N, frameT);
        float tLenSq = dot(tProj, tProj);
        if (tLenSq > 1e-6)
        {
            shadeT = tProj * rsqrt(tLenSq);
        }
        else
        {
            float3 refAxis = (abs(N.y) < 0.95) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
            float3 orthoT = cross(refAxis, N);
            float oLenSq = dot(orthoT, orthoT);
            shadeT = (oLenSq > 1e-8) ? (orthoT * rsqrt(oLenSq)) : float3(1.0, 0.0, 0.0);
        }
        float3 rawB = cross(N, shadeT);
        float bLenSq = dot(rawB, rawB);
        shadeB = (bLenSq > 1e-8) ? (rawB * rsqrt(bLenSq)) : float3(0.0, 0.0, 1.0);
    }
#else
    float3 baseF0 = isWater ? float3(0.02, 0.02, 0.02) : float3(0.04, 0.04, 0.04);
    float3 f0 = isSpecWorkflow ? specColor : lerp(baseF0, albedo, metallic);
    float diffuseWeight = isSpecWorkflow ? saturate(1.0 - max(specColor.r, max(specColor.g, specColor.b))) : (1.0 - metallic);
#ifdef HDRP_ADVANCED
    MaterialBSDF mat = BuildHdrpLitMaterial(input, N, V, albedo, isSpecWorkflow ? 0.0 : metallic, perceptualRoughness, NdotV,
        uvDx, uvDy, dp1, dp2);
    if (isSpecWorkflow && (uint)HdrpFeatures.x == 1u)
    {
        mat.f0 = specColor;
        mat.diffuse = albedo * diffuseWeight;
    }
    f0 = mat.f0;
    perceptualRoughness = mat.perceptualRoughness;
    diffuseWeight = isSpecWorkflow ? diffuseWeight : (1.0 - metallic);
#endif
    float2 fgdUv = (float2(sqrt(NdotV), perceptualRoughness) * 63.0 + 0.5) / 64.0;
    float3 fgd = PreIntegratedFGD.SampleLevel(LinearClampSampler, fgdUv, 0.0).rgb;
    float3 energy = 1.0 + f0 * (rcp(fgd.y) - 1.0);
    float3 diffuseColor = albedo * diffuseWeight;
#endif
#ifdef HDRP_ADVANCED
    diffuseColor = mat.diffuse;
#ifndef HDRP_LAYERED
    if (mat.hasTransmission)
    {
        float3 backLighting = (SurfaceFlags & FLAG_HAS_LIGHTMAP) != 0u
            ? indirectDiffuse : EvaluateAmbientSH(-N, input.posWS);
        indirectDiffuse += backLighting * mat.transmittance;
    }
#endif
#endif

#ifdef HDRP_LIT_SCREEN
    if (HeightFog.w > 0.0)
        mainColor *= SunTransmittance(input.posWS.y - CameraPos.y, mainL.y);
    if (ContactParams.z > 0.0 && (SurfaceFlags & FLAG_RECEIVE_SHADOWS) != 0u && dot(N, mainL) > 0.0)
        mainShadow = min(mainShadow, ContactVisibility(input.posWS - CameraPos.xyz, mainL, input.posCS.xy));
#endif
    float3 direct = float3(0.0, 0.0, 0.0);
#ifdef HDRP_SUBSURFACE
    float3 directDiffuse = 0.0;
#endif
    if (dot(mainColor, mainColor) > 1e-8)
    {
        float mainRoughness = roughness;
#ifdef HDRP_LIT
        mainRoughness = max(roughness, MainLightDir.w);
#endif
        uint mainLobes = subtractiveDedup ? 2u : 3u;
#ifdef HDRP_SUBSURFACE
        float3 sunDiffuse;
        direct += DirectLightingBSDF(mat, V, mainL, mainLobes, MainLightDir.w, sunDiffuse) * (mainColor * mainShadow);
        directDiffuse += sunDiffuse * (mainColor * mainShadow);
#elif defined(HDRP_ADVANCED)
        direct += DirectLightingBSDF(mat, V, mainL, mainLobes, MainLightDir.w) * (mainColor * mainShadow);
#elif !defined(HDRP_LIT)
        float3 mainDiffColor = subtractiveDedup ? float3(0.0, 0.0, 0.0) : diffuseColor;
        if (useExtendedDirect)
        {
            direct += EvaluateDirectPbrExtended(
                N, shadeT, shadeB, V, mainL, mainColor * mainShadow,
                albedo, mainDiffColor, f0, perceptualRoughness, mainRoughness, NdotV, metallic,
                hasAniso, anisoAt, anisoAb,
                hasCoat, coatMask, coatRoughness,
                hasTrans, transmission, dielectricF0,
                hasSss, sssMask, sssColor);
        }
        else
        {
            direct += EvaluateDirectPbr(N, V, mainL, mainColor * mainShadow, mainDiffColor, f0, perceptualRoughness, mainRoughness, NdotV, energy);
        }
#else
        float3 mainDiffColor = subtractiveDedup ? float3(0.0, 0.0, 0.0) : diffuseColor;
        direct += EvaluateDirectPbr(N, V, mainL, mainColor * mainShadow, mainDiffColor, f0, perceptualRoughness, mainRoughness, NdotV, energy);
#endif
    }

#if defined(HDRP_PROBE_BLEND) || defined(HDRP_LIT_SCREEN)
    uint2 tile = (uint2)input.posCS.xy / 16;
    uint tileIndex = tile.y * (uint)AdditionalLightCount.z + tile.x;
    float3 relativePosition = input.posWS - CameraPos.xyz;
    bool isLightmappedSurface = (SurfaceFlags & FLAG_HAS_LIGHTMAP) != 0u;
    [loop] for (uint word = 0; word < (uint)AdditionalLightCount.y; word++)
    {
        uint mask = HdrpLightTileMasks[word * (uint)AdditionalLightCount.w + tileIndex];
        [loop] while (mask)
        {
            uint index = word * 32 + firstbitlow(mask);
            mask &= mask - 1;
            HdrpLitLight light = HdrpLights[index];
            uint kind = asuint(light.shadowMeta.y);
            uint attenFlags = asuint(light.attenuation.w);
            uint lobes = attenFlags & 3u;
            if (isLightmappedSurface && (attenFlags & 4u) != 0u)
                continue;
            if (isLightmappedSurface && subtractiveDedup)
                lobes &= ~1u;
            if (lobes == 0u || (lightLayersActive && (asuint(light.colorLayers.w) & objLayerMask) == 0u))
                continue;

            float3 L;
            float attenuation;
            float diffuseScale = 1.0;
            float specularScale = 1.0;
            float lightDist;
            if (kind == 5u || kind == 6u || kind == 7u)
            {
#ifdef HDRP_ADVANCED
                if (!EvalHdrpAreaLightAnalytic(
                    kind, relativePosition, light.positionRange.xyz,
                    light.rightIesCut.xyz, light.upCookieMode.xyz, light.forwardAngleScale.xyz,
                    light.shadowMeta.w, light.positionRange.w, light.attenuation.y, light.size, attenFlags,
                    mat, V, L, attenuation, diffuseScale, specularScale, lightDist))
                    continue;
#else
                MaterialBSDF areaMat = (MaterialBSDF)0;
                areaMat.N = N;
                areaMat.perceptualRoughness = perceptualRoughness;
                if (!EvalHdrpAreaLightAnalytic(
                    kind, relativePosition, light.positionRange.xyz,
                    light.rightIesCut.xyz, light.upCookieMode.xyz, light.forwardAngleScale.xyz,
                    light.shadowMeta.w, light.positionRange.w, light.attenuation.y, light.size, attenFlags,
                    areaMat, V, L, attenuation, diffuseScale, specularScale, lightDist))
                    continue;
#endif
            }
            else
            {
                float2 cookiePosCS;
                if (!EvalHdrpPunctualAttenAndDir(
                    kind, relativePosition, light.positionRange, light.forwardAngleScale.xyz,
                    light.forwardAngleScale.w, light.attenuation.x, light.attenuation.y, light.attenuation.z,
                    light.rightIesCut.xyz, light.rightIesCut.w, light.upCookieMode.xyz, asuint(light.upCookieMode.w),
                    light.shadowMeta.w, attenFlags, L, attenuation, cookiePosCS, lightDist))
                    continue;
            }
            float3 lightColor = light.colorLayers.rgb * (attenuation * MainLightColor.w);
#ifdef HDRP_SUBSURFACE
            MaterialBSDF lightMat = mat;
            lightMat.diffuse *= diffuseScale;
            float3 lightDiffuse;
            float3 specContrib = DirectLightingBSDF(lightMat, V, L, lobes, 0.002, lightDiffuse);
            direct += specContrib * (lightColor * specularScale);
            directDiffuse += lightDiffuse * lightColor;
#elif defined(HDRP_ADVANCED)
            MaterialBSDF lightMat = mat;
            lightMat.diffuse *= diffuseScale;
            if ((lobes & 1u) != 0u)
                direct += DirectLightingBSDF(lightMat, V, L, 1u, 0.002) * lightColor;
            if ((lobes & 2u) != 0u)
                direct += DirectLightingBSDF(lightMat, V, L, 2u, 0.002) * (lightColor * specularScale);
#else
            direct += EvaluateDirectPbr(N, V, L, lightColor,
                (lobes & 1u) ? (diffuseColor * diffuseScale) : 0.0, f0,
                perceptualRoughness, max(roughness, 0.002), NdotV,
                (lobes & 2u) ? (energy * specularScale) : 0.0);
#endif
        }
    }
#elif !defined(HDRP_LIT)
    bool hasExtraBuffer = ExtraLightsMeta.x > 0.5;
    bool isLightmappedStd = (SurfaceFlags & FLAG_HAS_LIGHTMAP) != 0u;
    if (hasExtraBuffer)
    {
        uint extraCount = (uint)ExtraLightsMeta.x;
        uint objLayerBit = 1u << objLayer;
        [loop]
        for (uint i = 0u; i < extraCount; i++)
        {
            FallbackExtraLight el = ExtraLights[i];
            if ((el.masks.x & objLayerBit) == 0u)
                continue;
            if (lightLayersActive && (el.masks.y & objLayerMask) == 0u)
                continue;
            bool elSub = isLightmappedStd && ((el.masks.z & 1u) != 0u);

            float4 lp = el.posRange;
            float4 lc = el.colorType;
            float4 la = el.attenFlags;
            float4 sd = el.spotDir;

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float normD2 = d2 * la.x;
                if (builtIn)
                {
                    atten = (normD2 < 1.0) ? ((1.0 / (1.0 + 25.0 * normD2)) * saturate(1.0 - normD2 * normD2)) : 0.0;
                }
                else
                {
                    float sm = saturate(1.0 - normD2 * normD2);
                    atten = (sm * sm) / d2;
                }
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }

            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }
            if (atten <= 1e-6)
                continue;

            float3 addCol = max(lc.rgb, float3(0.0, 0.0, 0.0)) * atten;
            float3 addDiff = elSub ? float3(0.0, 0.0, 0.0) : diffuseColor;
            if (useExtendedDirect)
            {
                direct += EvaluateDirectPbrExtended(
                    N, shadeT, shadeB, V, L, addCol,
                    albedo, addDiff, f0, perceptualRoughness, roughness, NdotV, metallic,
                    hasAniso, anisoAt, anisoAb,
                    hasCoat, coatMask, coatRoughness,
                    hasTrans, transmission, dielectricF0,
                    hasSss, sssMask, sssColor);
            }
            else
            {
                direct += EvaluateDirectPbr(N, V, L, addCol, addDiff, f0, perceptualRoughness, roughness, NdotV, energy);
            }
        }
    }
    else
    {
        int lightCount = clamp(AdditionalLightCount.x, 0, 16);
        [loop]
        for (int i = 0; i < lightCount; i++)
        {
            float4 lp = AdditionalLightPos[i];
            float4 lc = AdditionalLightColor[i];
            float4 la = AdditionalLightAtten[i];
            float4 sd = AdditionalLightSpotDir[i];

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float normD2 = d2 * la.x;
                if (builtIn)
                {
                    atten = (normD2 < 1.0) ? ((1.0 / (1.0 + 25.0 * normD2)) * saturate(1.0 - normD2 * normD2)) : 0.0;
                }
                else
                {
                    float sm = saturate(1.0 - normD2 * normD2);
                    atten = (sm * sm) / d2;
                }
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }

            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }

            float3 addCol = max(lc.rgb, float3(0.0, 0.0, 0.0)) * atten;
            if (useExtendedDirect)
            {
                direct += EvaluateDirectPbrExtended(
                    N, shadeT, shadeB, V, L, addCol,
                    albedo, diffuseColor, f0, perceptualRoughness, roughness, NdotV, metallic,
                    hasAniso, anisoAt, anisoAb,
                    hasCoat, coatMask, coatRoughness,
                    hasTrans, transmission, dielectricF0,
                    hasSss, sssMask, sssColor);
            }
            else
            {
                direct += EvaluateDirectPbr(N, V, L, addCol, diffuseColor, f0, perceptualRoughness, roughness, NdotV, energy);
            }
        }
    }
#endif

    // Indirect specular IBL from unity_SpecCube0
    float3 R = reflect(-V, N);
#ifdef HDRP_LIT
#ifdef HDRP_ADVANCED
    float3 iblNormal = N;
    float iblRoughness = perceptualRoughness;
    if (mat.hasAniso)
    {
        float3 grain = mat.anisotropy >= 0.0 ? mat.B : mat.T;
        float3 grainNormal = V - grain * dot(V, grain);
        grainNormal *= rsqrt(max(dot(grainNormal, grainNormal), 1e-8));
        float stretch = abs(mat.anisotropy) * saturate(1.5 * sqrt(perceptualRoughness));
        iblNormal = normalize(lerp(N, grainNormal, stretch));
        iblRoughness *= saturate(1.2 - abs(mat.anisotropy));
    }
    float3 envSpec = SampleHdrpEnvironment(input, reflect(-V, iblNormal), N, NdotV, iblRoughness);
#else
    float3 envSpec = SampleHdrpEnvironment(input, R, N, NdotV, perceptualRoughness);
#endif
#else
    float3 iblR = R;
    float iblPr = perceptualRoughness;
    if (hasAniso)
    {
        float3 grain = (aniso >= 0.0) ? shadeB : shadeT;
        float3 grainNormal = V - grain * dot(V, grain);
        float gnLenSq = dot(grainNormal, grainNormal);
        if (gnLenSq > 1e-8)
        {
            grainNormal *= rsqrt(gnLenSq);
            float stretch = abs(aniso) * saturate(1.5 * sqrt(perceptualRoughness));
            iblR = reflect(-V, normalize(lerp(N, grainNormal, stretch)));
            iblPr *= saturate(1.2 - abs(aniso));
        }
    }
    float3 envSpec = SampleDualFallbackEnvironment(input.posWS, iblR, iblPr, builtIn);
#endif

#ifdef HDRP_LIT
    indirectDiffuse *= fgd.z + 0.5;
    float3 specularResponse = lerp(fgd.xxx, fgd.yyy, f0) * energy;
    float3 indirectSpec = specularResponse * envSpec;
#ifdef HDRP_ADVANCED
    if (mat.hasCoat)
    {
        float coatFresnel = mat.coatMask * F_Schlick1(CLEAR_COAT_F0, NdotV);
        float3 coat = SampleHdrpEnvironment(input, R, N, NdotV, 0.0);
        indirectSpec = indirectSpec * Sq(1.0 - coatFresnel) + coat * coatFresnel;
#ifdef HDRP_LIT_SCREEN
        specularResponse = specularResponse * saturate((0.3 - perceptualRoughness) * 5.0) * (1.0 - coatFresnel) + coatFresnel;
        iblNormal = N;
        iblRoughness = 0.1;
#endif
    }
#endif
#else
    float surfaceReduction = 1.0 / (a2 + 1.0);
    float reflectivity = (builtIn || isSpecWorkflow) ? 1.0 - diffuseWeight : max(f0.r, max(f0.g, f0.b));
    float grazingTerm = saturate(smoothness + reflectivity);
    float fresnelIbl = builtIn ? Pow5(1.0 - NdotV) : pow(saturate(1.0 - NdotV), 4.0);
    float3 fIbl = lerp(f0, float3(grazingTerm, grazingTerm, grazingTerm), fresnelIbl);

    float3 indirectSpec = surfaceReduction * fIbl * envSpec;
#endif
#ifdef HDRP_LIT_SCREEN
    if (ContactParams.w >= 0.0)
    {
        float2 uv = input.posCS.xy * ScreenSize.zw;
        float obscurance = saturate(HdrpOcclusion.SampleLevel(LinearClampSampler, float3(uv, 0.0), 0.0).r);
        ao = min(ao, 1.0 - obscurance);
        direct *= 1.0 - obscurance * ContactParams.w;
#ifdef HDRP_SUBSURFACE
        directDiffuse *= 1.0 - obscurance * ContactParams.w;
#endif
    }
#endif
#ifdef HDRP_SUBSURFACE
    float3 hdrColor = indirectSpec * ao + direct + emission;
    float3 irradiance = diffuseColor * indirectDiffuse * ao + directDiffuse;
    float mask = saturate(mat.subsurfaceMask);
    if (mask <= 0.0)
        hdrColor += irradiance;
    float3 tint = HdrpRemap.w > 0.0 ? albedo : sqrt(albedo);
    float tag = HdrpSubsurface.w * 16.0 + max(1.0, round(mask * 15.0));
    scatterData = float4(tint, mask > 0.0 ? tag / 255.0 : 0.0);
    scatterLight = float4(irradiance, input.posCS.z);
#else
    float3 ambient = (diffuseColor * indirectDiffuse + indirectSpec) * ao;
#ifndef HDRP_LIT
    if (hasCoat && coatMask > 0.0)
    {
        float coatFresnelV = coatMask * (0.04 + 0.96 * Pow5(1.0 - NdotV));
        float coatA = max(coatRoughness * coatRoughness, 0.002);
        float3 coatSpec = SampleDualFallbackEnvironment(input.posWS, R, coatRoughness, builtIn);
        float coatSurfaceReduction = 1.0 / (coatA * coatA + 1.0);
        ambient = ambient * (1.0 - coatFresnelV) + (coatSurfaceReduction * coatFresnelV * coatSpec) * ao;
    }
#endif
    float3 hdrColor = ambient + direct + emission;
#endif
    if (isWater)
    {
        float waterFresnel = 0.02 + 0.98 * pow(saturate(1.0 - NdotV), 5.0);
        alpha = saturate(max(alpha, waterFresnel * 0.85));
    }

#ifdef HDRP_LIT_SCREEN
    float transmission = 1.0;
    if (FogRadiance.w > 0.0)
    {
        transmission = HeightFogTransmittance(input.posWS - CameraPos.xyz);
        hdrColor = lerp(FogRadiance.rgb, hdrColor, transmission);
#ifdef HDRP_SUBSURFACE
        scatterLight.rgb *= transmission;
#endif
    }
    if (ExposureScale.x > 0.0)
    {
        float gain = HdrpExposure.Load(int3(0, 0, 0)).x * ExposureScale.x;
        hdrColor *= gain;
        indirectSpec *= gain;
#ifdef HDRP_SUBSURFACE
        scatterLight.rgb *= gain;
#endif
    }
    // Use 12 bits per octahedral coordinate and 8 bits for perceptual smoothness.
#ifdef HDRP_ADVANCED
    N = iblNormal;
    perceptualRoughness = iblRoughness;
#endif
    float2 oct = N.xy / dot(abs(N), float3(1.0, 1.0, 1.0));
    if (N.z < 0.0)
        oct = (1.0 - abs(oct.yx)) * float2(oct.x < 0.0 ? -1.0 : 1.0, oct.y < 0.0 ? -1.0 : 1.0);
    uint2 encoded = (uint2)round((oct * 0.5 + 0.5) * 4095.0);
    reflectionNormal = float4(float3(encoded & 255, (encoded.x >> 8) | ((encoded.y >> 8) << 4)) / 255.0, 1.0 - perceptualRoughness);
    reflectionResponse = specularResponse * (ao * transmission);
    reflectionEnvironment = indirectSpec * (ao * transmission);
#else
    hdrColor = ApplyFog(hdrColor, input.posWS);
#ifdef HDRP_SUBSURFACE
    scatterLight.rgb = ApplyFog(scatterLight.rgb, input.posWS) - ApplyFog(0.0, input.posWS);
#endif
#endif
    return float4(max(hdrColor, float3(0.0, 0.0, 0.0)), alpha);
}
""";

    internal const string ShadowCasterHlslSource = """
cbuffer ShadowCasterCb : register(b0)
{
    row_major float4x4 LightViewProj;
    row_major float4x4 ObjectToWorld;
    float4 ShadowBias;
    float4 LightDir;
    float4 UvScaleOffset;
    float4 Cutoff;
};
Texture2D BaseMap : register(t0);
SamplerState LinearSampler : register(s0);
struct VsIn { float4 posOS:POSITION; float4 normalOS:NORMAL; float4 uv0:TEXCOORD0; };
struct VsOut { float4 posCS:SV_Position; float2 uv:TEXCOORD0; };
VsOut ShadowCasterOpaqueVs(VsIn input)
{
    VsOut o;
    float3 posWS=mul(float4(input.posOS.xyz,1.0),ObjectToWorld).xyz;
    float3 r0=ObjectToWorld[0].xyz;
    float3 r1=ObjectToWorld[1].xyz;
    float3 r2=ObjectToWorld[2].xyz;
    float3 c0=cross(r1,r2);
    float3 c1=cross(r2,r0);
    float3 c2=cross(r0,r1);
    float detSign=(dot(r0,c0)<0.0)?-1.0:1.0;
    float3 nWS=(input.normalOS.x*c0+input.normalOS.y*c1+input.normalOS.z*c2)*detSign;
    float nLenSq=dot(nWS,nWS);
    nWS=(nLenSq>1e-8)?nWS*rsqrt(nLenSq):float3(0,1,0);
    float3 lightDirWS=LightDir.xyz;
    float lLenSq=dot(lightDirWS,lightDirWS);
    lightDirWS=(lLenSq>1e-8)?lightDirWS*rsqrt(lLenSq):float3(0,1,0);
    float invNdotL=1.0-saturate(dot(lightDirWS,nWS));
    posWS += lightDirWS*ShadowBias.x;
    posWS += nWS*(ShadowBias.y*invNdotL);
    o.posCS=mul(float4(posWS,1.0),LightViewProj);
    o.uv=input.uv0.xy*UvScaleOffset.xy+UvScaleOffset.zw;
    return o;
}
void ShadowCasterOpaquePs(VsOut input) {}
void ShadowCasterAlphaClipPs(VsOut input){float alphaScale=(Cutoff.y>0)?Cutoff.y:1; float a=BaseMap.Sample(LinearSampler,input.uv).a*alphaScale; clip(a-Cutoff.x);}
""";

    // URP applies exposure before the LUT. LDR LUTs grade tone-mapped values, HDR LUTs grade scene light.
    private const string UrpCameraColorSource = """
float3 NeutralCurve(float3 x)
{
    return (x * (0.2 * x + 0.24 * 0.29) + 0.272 * 0.02)
         / (x * (0.2 * x + 0.29) + 0.272 * 0.3) - 0.02 / 0.3;
}

float3 Rec709ToAp0(float3 x)
{
    return float3(dot(x, float3(0.439701, 0.382978, 0.177335)),
                  dot(x, float3(0.0897923, 0.813423, 0.0967616)),
                  dot(x, float3(0.017544, 0.111544, 0.870704)));
}

float3 Ap0ToAp1(float3 x)
{
    return float3(dot(x, float3(1.4514393, -0.2365107, -0.2149286)),
                  dot(x, float3(-0.0765538, 1.1762297, -0.0996759)),
                  dot(x, float3(0.0083161, -0.0060324, 0.9977163)));
}

float3 Ap1ToAp0(float3 x)
{
    return float3(dot(x, float3(0.6954522, 0.1406787, 0.1638691)),
                  dot(x, float3(0.0447946, 0.8596711, 0.0955343)),
                  dot(x, float3(-0.0055259, 0.0040252, 1.0015007)));
}

float Ap1Luminance(float3 color)
{
    return dot(color, float3(0.272229, 0.674082, 0.0536895));
}

float3 UrpAcesOutput(float3 ap0)
{
    float low = min(ap0.r, min(ap0.g, ap0.b));
    float high = max(ap0.r, max(ap0.g, ap0.b));
    float sat = (max(high, 0.0001) - max(low, 0.0001)) / max(high, 0.01);
    float chroma = sqrt(max(dot(ap0, ap0 - ap0.gbr), 0.0));
    float yc = (ap0.r + ap0.g + ap0.b + 1.75 * chroma) / 3.0;
    float shape = (sat - 0.4) / 0.2;
    float t = max(1.0 - abs(shape) * 0.5, 0.0);
    float glow = 0.025 * (1.0 + sign(shape) * (1.0 - t * t));
    ap0 *= 1.0 + glow * clamp(0.08 / max(yc, 1e-6) - 0.5, 0.0, 1.0);
    float hue = high == low ? 0.0 : degrees(atan2(1.7320508 * (ap0.g - ap0.b), 2.0 * ap0.r - ap0.g - ap0.b));
    float red = smoothstep(0.0, 1.0, 1.0 - abs(hue) / 67.5);
    ap0.r += red * red * sat * (0.03 - ap0.r) * 0.18;

    float3 ap1 = max(Ap0ToAp1(ap0), 0.0);
    ap1 = 0.96 * ap1 + 0.04 * Ap1Luminance(ap1);
    ap1 = (ap1 * (ap1 + 0.0245786) - 0.000090537)
        / (ap1 * (0.983729 * ap1 + 0.4329510) + 0.238081);
    float y = Ap1Luminance(ap1);
    ap1 *= y > 0.0 ? pow(max(y, 1e-10), -0.0189) : 0.0;
    ap1 = 0.93 * ap1 + 0.07 * Ap1Luminance(ap1);
    return float3(dot(ap1, float3(1.705052, -0.621791, -0.083259)),
                  dot(ap1, float3(-0.130257, 1.140803, -0.010548)),
                  dot(ap1, float3(-0.024003, -0.128969, 1.152972)));
}

float3 UrpLogContrast(float3 color, float contrast)
{
    const float midGray = 0.4135884;
    float3 logC = 0.244161 * 0.30103 * log2(5.555556 * min(color, 58.85666) + 0.047996) + 0.386036;
    logC = midGray + (logC - midGray) * contrast;
    return max((exp2((logC - 0.386036) / (0.244161 * 0.30103)) - 0.047996) / 5.555556, 0.0);
}

float UrpAcesContrast(float x, float contrast)
{
    const float toe = 0.000030517578125;
    x = min(x, 58.85666);
    float cc = (log2(x < toe ? 0.5 * (toe + x) : x) + 9.72) / 17.52;
    cc = 0.4135884 + (cc - 0.4135884) * contrast;
    float decoded = exp2(cc * 17.52 - 9.72);
    return min(decoded < toe ? 2.0 * decoded - toe : decoded, 65504.0);
}

float3 GradeRec709(float3 color, float contrast, float saturation)
{
    if (contrast != 1.0)
        color = UrpLogContrast(color, contrast);
    float luma = dot(color, float3(0.2126729, 0.7151522, 0.0721750));
    return max(luma + saturation * (color - luma), 0.0);
}

float3 ApplyUrpCameraColor(float3 color, float4 settings)
{
    bool hdr = settings.w >= 4.0;
    int mode = int(settings.w) - (hdr ? 3 : 0);
    color = max(color, 0.0) * settings.x;
    // Apply the URP LogC LUT domain limit strictly inside the LogC contrast/grading branches.

    if (mode == 3)
    {
        float3 ap0 = Rec709ToAp0(color);
        if (hdr)
        {
            if (settings.y != 1.0)
                ap0 = float3(UrpAcesContrast(ap0.r, settings.y), UrpAcesContrast(ap0.g, settings.y), UrpAcesContrast(ap0.b, settings.y));
            float3 ap1 = max(Ap0ToAp1(ap0), 0.0);
            float luma = Ap1Luminance(ap1);
            ap0 = Ap1ToAp0(max(luma + settings.z * (ap1 - luma), 0.0));
        }
        color = UrpAcesOutput(ap0);
    }
    else
    {
        if (hdr)
            color = GradeRec709(color, settings.y, settings.z);
        if (mode == 2)
        {
            float whiteScale = 1.0 / NeutralCurve(float3(5.3, 5.3, 5.3)).x;
            color = NeutralCurve(color * whiteScale) * whiteScale;
        }
    }
    if (!hdr)
        color = GradeRec709(clamp(color, 0.0, 1.0), settings.y, settings.z);
    return color;
}
""";

    internal const string FullscreenResolveHlslSource = UrpCameraColorSource + "\n" + """
cbuffer CameraColorCb : register(b0)
{
    float4 CameraColor;
    float4 ResolveOptions;
};
Texture2D    SourceTex     : register(t0);
SamplerState LinearSampler : register(s0);

struct FsVsOut
{
    float4 posCS : SV_Position;
    float2 uv    : TEXCOORD0;
};

FsVsOut FullscreenVs(uint vid : SV_VertexID)
{
    FsVsOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.uv = uv;
    o.posCS = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

float3 AcesToneMap(float3 x)
{
    x = max(x, float3(0.0, 0.0, 0.0));
    float3 num = x * (2.51 * x + 0.03);
    float3 den = max(x * (2.43 * x + 0.59) + 0.14, float3(1e-5, 1e-5, 1e-5));
    return saturate(num / den);
}

float3 LinearToSrgbExtended(float3 linearRgb)
{
    float3 c = max(linearRgb, float3(0.0, 0.0, 0.0));
    float3 lo = 12.92 * c;
    float3 hi = 1.055 * pow(max(c, float3(1e-6, 1e-6, 1e-6)), 1.0 / 2.4) - 0.055;
    return (c <= 0.0031308) ? lo : hi;
}

float3 LinearToSrgb(float3 linearRgb)
{
    return saturate(LinearToSrgbExtended(linearRgb));
}

float3 SrgbToLinear(float3 srgb)
{
    float3 c = max(srgb, float3(0.0, 0.0, 0.0));
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, float3(0.0, 0.0, 0.0)), 2.4);
    return (c <= 0.04045) ? lo : hi;
}

float4 AcesTonemapResolvePs(FsVsOut input) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearSampler, input.uv, 0.0);
    float3 hdr = (src.rgb == src.rgb) ? clamp(src.rgb, float3(0.0, 0.0, 0.0), float3(65504.0, 65504.0, 65504.0)) : float3(0.0, 0.0, 0.0);
    float outAlpha = ResolveOptions.x > 0.5 ? ((src.a == src.a) ? saturate(src.a) : 0.0) : 1.0;
    if (ResolveOptions.y > 0.5)
    {
        return float4(LinearToSrgb(hdr), outAlpha);
    }
    float3 srgb = LinearToSrgb(CameraColor.w == 0.0 ? AcesToneMap(hdr) : ApplyUrpCameraColor(hdr, CameraColor));
    return float4(srgb, outAlpha);
}

float4 BuiltinGammaMergePs(FsVsOut input) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearSampler, input.uv, 0.0);
    float3 rgb = max(src.rgb, float3(0.0, 0.0, 0.0));
    if (src.a <= 0.001 && dot(rgb, rgb) <= 1e-6)
    {
        discard;
    }
    float3 lin = SrgbToLinear(rgb);
    float outAlpha = (src.a > 0.001) ? saturate(src.a) : 1.0;
    return float4(lin, outAlpha);
}

float4 BuiltinGammaTransparentMergePs(FsVsOut input) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearSampler, input.uv, 0.0);
    float a = saturate(src.a);
    float3 rgb = max(src.rgb, float3(0.0, 0.0, 0.0));
    if (a <= 0.001 && dot(rgb, rgb) <= 1e-6)
    {
        discard;
    }
    if (a > 0.0)
    {
        float3 cov = min(rgb, float3(a, a, a));
        float3 excess = rgb - cov;
        float3 linCov = SrgbToLinear(cov / a) * a;
        float3 linExc = SrgbToLinear(excess);
        return float4(linCov + linExc, a);
    }
    return float4(SrgbToLinear(rgb), 0.0);
}

float4 LinearToSrgbCopyPs(FsVsOut input) : SV_Target
{
    float4 src = SourceTex.SampleLevel(LinearSampler, input.uv, 0.0);
    float3 lin = (src.rgb == src.rgb) ? max(src.rgb, float3(0.0, 0.0, 0.0)) : float3(0.0, 0.0, 0.0);
    float a = (src.a == src.a) ? saturate(src.a) : 0.0;
    return float4(LinearToSrgbExtended(lin), a);
}
""";

    internal const string ScreenSpaceShadowHlslSource = """
cbuffer ScreenSpaceShadowCb : register(b0)
{
    row_major float4x4 InvViewProj;
    row_major float4x4 MainLightWorldToShadow;
    row_major float4x4 CascadeWorldToShadow1;
    row_major float4x4 CascadeWorldToShadow2;
    row_major float4x4 CascadeWorldToShadow3;
    float4 CascadeSplitSpheres[4];
    float4 CascadeSplitSqRadii;
    float4 CascadeBorders;
    float4 CameraPos;
    float4 MainLightShadowParams;
    float4 MainLightShadowmapSize;
    float4 CascadeParams;
};

Texture2D<float> DepthTexture       : register(t0);
Texture2D        MainLightShadowmap : register(t1);
SamplerState           PointSampler     : register(s0);
SamplerComparisonState ShadowCmpSampler : register(s1);

struct FsVsOut
{
    float4 posCS : SV_Position;
    float2 uv    : TEXCOORD0;
};

float4 ComputeCascadeTileBounds(int cascadeIndex, int cascadeCount, float2 texelSize)
{
    uint cols = (cascadeCount >= 2) ? 2u : 1u;
    uint rows = (cascadeCount >= 3) ? 2u : 1u;
    uint idx = (uint)max(0, cascadeIndex);
    float fCols = (float)cols;
    float fRows = (float)rows;
    float col = (float)(idx % cols);
    float row = (float)(idx / cols);
    float2 tileMin = float2(col / fCols, row / fRows);
    float2 tileMax = float2((col + 1.0) / fCols, (row + 1.0) / fRows);
    float2 halfTexel = 0.5 * texelSize;
    return float4(tileMin + halfTexel, tileMax - halfTexel);
}

float4 TransformCascade(float3 posWS, int cascadeIndex)
{
    float4 p = float4(posWS, 1.0);
    if (cascadeIndex == 1) return mul(p, CascadeWorldToShadow1);
    if (cascadeIndex == 2) return mul(p, CascadeWorldToShadow2);
    if (cascadeIndex == 3) return mul(p, CascadeWorldToShadow3);
    return mul(p, MainLightWorldToShadow);
}

float SampleShadow5x5Tent(float3 shadowCoord, float2 texelSize, bool soft, float4 uvBounds)
{
    if (shadowCoord.x < uvBounds.x - 0.5 * texelSize.x || shadowCoord.x > uvBounds.z + 0.5 * texelSize.x ||
        shadowCoord.y < uvBounds.y - 0.5 * texelSize.y || shadowCoord.y > uvBounds.w + 0.5 * texelSize.y ||
        shadowCoord.z <= 0.0 || shadowCoord.z >= 1.0)
    {
        return 1.0;
    }

    if (!soft)
    {
        return MainLightShadowmap.SampleCmpLevelZero(
            ShadowCmpSampler, clamp(shadowCoord.xy, uvBounds.xy, uvBounds.zw), shadowCoord.z);
    }

    static const float w[5] = { 1.0, 4.0, 6.0, 4.0, 1.0 };
    float s = 0.0;
    [unroll]
    for (int y = -2; y <= 2; y++)
    {
        float wy = w[y + 2];
        [unroll]
        for (int x = -2; x <= 2; x++)
        {
            float2 tapUv = clamp(
                shadowCoord.xy + float2((float)x * texelSize.x, (float)y * texelSize.y),
                uvBounds.xy, uvBounds.zw);
            s += (wy * w[x + 2]) * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, tapUv, shadowCoord.z);
        }
    }
    return s * (1.0 / 256.0);
}

float4 ScreenSpaceShadowCollectPs(FsVsOut input) : SV_Target
{
    float rawDepth = DepthTexture.SampleLevel(PointSampler, input.uv, 0.0).r;
    if (rawDepth <= 1e-6)
    {
        return float4(1.0, 1.0, 1.0, 1.0);
    }

    float strength = saturate(MainLightShadowParams.x);
    if (strength <= 1e-4)
    {
        return float4(1.0, 1.0, 1.0, 1.0);
    }

    float2 ndc = float2(input.uv.x * 2.0 - 1.0, 1.0 - input.uv.y * 2.0);
    float4 worldH = mul(float4(ndc, rawDepth, 1.0), InvViewProj);
    float invW = (abs(worldH.w) > 1e-6) ? (1.0 / worldH.w) : 1.0;
    float3 posWS = worldH.xyz * invW;

    float2 texelSize = MainLightShadowmapSize.xy;
    bool soft = MainLightShadowParams.y > 0.5;
    int count = (int)CascadeParams.x;
    float rawShadow = 1.0;

    if (count <= 1)
    {
        float4 shadowH = mul(float4(posWS, 1.0), MainLightWorldToShadow);
        float3 shadowCoord = shadowH.xyz / max(abs(shadowH.w), 1e-6);
        float4 fullBounds = float4(0.5 * texelSize, 1.0 - 0.5 * texelSize);
        rawShadow = SampleShadow5x5Tent(shadowCoord, texelSize, soft, fullBounds);
    }
    else
    {
        count = min(count, 4);
        int selected = -1;
        float ratioSq = 0.0;
        [unroll]
        for (int c = 0; c < 4; c++)
        {
            if (c < count && selected < 0)
            {
                float3 cDelta = posWS - CascadeSplitSpheres[c].xyz;
                float distSq = dot(cDelta, cDelta);
                float radSq = CascadeSplitSqRadii[c];
                if (radSq > 1e-6 && distSq <= radSq)
                {
                    selected = c;
                    ratioSq = distSq / radSq;
                }
            }
        }

        if (selected >= 0)
        {
            float4 h0 = TransformCascade(posWS, selected);
            float3 sc0 = h0.xyz / max(abs(h0.w), 1e-6);
            rawShadow = SampleShadow5x5Tent(sc0, texelSize, soft, ComputeCascadeTileBounds(selected, count, texelSize));

            float border = CascadeBorders[selected];
            if (border > 1e-4 && selected + 1 < count)
            {
                float t = saturate((ratioSq - (1.0 - border)) / border);
                if (t > 0.0)
                {
                    float4 h1 = TransformCascade(posWS, selected + 1);
                    float3 sc1 = h1.xyz / max(abs(h1.w), 1e-6);
                    float s1 = SampleShadow5x5Tent(sc1, texelSize, soft, ComputeCascadeTileBounds(selected + 1, count, texelSize));
                    rawShadow = lerp(rawShadow, s1, t);
                }
            }
        }
    }

    float atten = lerp(1.0, rawShadow, strength);

    float3 delta = posWS - CameraPos.xyz;
    float fade = saturate(dot(delta, delta) * MainLightShadowParams.z + MainLightShadowParams.w);
    atten = lerp(atten, 1.0, fade);

    return float4(atten, atten, atten, 1.0);
}
""";

    internal const string ReflectionProbeAtlasHlslSource = """
cbuffer ProbeBlit : register(b0)
{
    float4 Decode;
    float4 MipAndSize;
};
TextureCube Probe : register(t0);
SamplerState LinearClamp : register(s0);

float4 ReflectionProbeAtlasPs(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    // The first and last texel centres coincide with the octahedron's boundaries.
    float2 p = saturate((uv * MipAndSize.y - 0.5) / (MipAndSize.y - 1.0)) * 2.0 - 1.0;
    float3 dir = float3(p, 1.0 - abs(p.x) - abs(p.y));
    float fold = saturate(-dir.z);
    dir.xy += float2(dir.x >= 0 ? -fold : fold, dir.y >= 0 ? -fold : fold);
    float4 sampleColor = Probe.SampleLevel(LinearClamp, normalize(dir), MipAndSize.x);
    float alpha = max(Decode.w * (sampleColor.a - 1.0) + 1.0, 0.0);
    return float4(sampleColor.rgb * (Decode.x * pow(alpha, Decode.y)), 1.0);
}
""";

    internal const string CubemapPrefilterHlslSource = """
static const float PI = 3.14159265359;

cbuffer CubemapPrefilterCb : register(b0)
{
    uint  FaceIndex;   // 0=+X, 1=-X, 2=+Y, 3=-Y, 4=+Z, 5=-Z
    float Roughness;   // [0..1] (<=0.001 = crisp mip 0 pass-through)
    float SourceSize;  // Source cubemap face width in pixels
    uint  SampleCount; // 0 -> default 32
};

TextureCube  SourceCubemap      : register(t0);
SamplerState LinearClampSampler : register(s0);

struct FsVsOut
{
    float4 posCS : SV_Position;
    float2 uv    : TEXCOORD0;
};

FsVsOut CubemapPrefilterVs(uint vid : SV_VertexID)
{
    FsVsOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.uv = uv;
    o.posCS = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

float3 CubemapUvToDir(uint face, float2 uv)
{
    float uc = uv.x * 2.0 - 1.0;
    float vc = 1.0 - uv.y * 2.0;
    float3 dir;
    if (face == 0u)      dir = float3( 1.0,  vc, -uc);
    else if (face == 1u) dir = float3(-1.0,  vc,  uc);
    else if (face == 2u) dir = float3(  uc, 1.0, -vc);
    else if (face == 3u) dir = float3(  uc,-1.0,  vc);
    else if (face == 4u) dir = float3(  uc,  vc, 1.0);
    else                 dir = float3( -uc,  vc,-1.0);
    return normalize(dir);
}

float RadicalInverseVdC(uint bits)
{
    bits = (bits << 16u) | (bits >> 16u);
    bits = ((bits & 0x55555555u) << 1u) | ((bits & 0xAAAAAAAAu) >> 1u);
    bits = ((bits & 0x33333333u) << 2u) | ((bits & 0xCCCCCCCCu) >> 2u);
    bits = ((bits & 0x0F0F0F0Fu) << 4u) | ((bits & 0xF0F0F0F0u) >> 4u);
    bits = ((bits & 0x00FF00FFu) << 8u) | ((bits & 0xFF00FF00u) >> 8u);
    return float(bits) * 2.3283064365386963e-10;
}

float4 CubemapPrefilterPs(FsVsOut input) : SV_Target
{
    float3 N = CubemapUvToDir(FaceIndex, input.uv);
    if (Roughness <= 0.001)
    {
        float3 crisp = max(SourceCubemap.SampleLevel(LinearClampSampler, N, 0.0).rgb, float3(0.0, 0.0, 0.0));
        return float4(crisp, 1.0);
    }

    float3 up = (abs(N.z) < 0.999) ? float3(0.0, 0.0, 1.0) : float3(1.0, 0.0, 0.0);
    float3 T = normalize(cross(up, N));
    float3 B = cross(N, T);

    uint count = (SampleCount == 0u) ? 32u : SampleCount;
    float invCount = 1.0 / float(count);
    float a = clamp(Roughness, 0.01, 1.0);
    a = a * a;
    float a2 = a * a;
    float faceSize = max(SourceSize, 1.0);
    float maxSourceMip = max(0.0, floor(log2(faceSize)));
    float saTexel = 4.0 * PI / (6.0 * faceSize * faceSize);

    float3 acc = float3(0.0, 0.0, 0.0);
    float totalWeight = 0.0;

    [loop]
    for (uint i = 0u; i < count; i++)
    {
        float u1 = (float(i) + 0.5) * invCount;
        float u2 = RadicalInverseVdC(i);

        float phi = 2.0 * PI * u1;
        float cosTheta = sqrt(saturate((1.0 - u2) / max(1.0 + (a2 - 1.0) * u2, 1e-5)));
        float sinTheta = sqrt(saturate(1.0 - cosTheta * cosTheta));

        float3 H = normalize(T * (cos(phi) * sinTheta) + B * (sin(phi) * sinTheta) + N * cosTheta);
        float NdotH = saturate(dot(N, H));
        float3 L = normalize(2.0 * NdotH * H - N);
        float NdotL = saturate(dot(N, L));

        if (NdotL > 0.0)
        {
            float dDenom = NdotH * NdotH * (a2 - 1.0) + 1.0;
            float D = a2 / max(PI * dDenom * dDenom, 1e-5);
            float pdf = max(D * 0.25, 1e-4);
            float saSample = 1.0 / max(float(count) * pdf, 1e-4);
            float mipLevel = clamp(0.5 * log2(saSample / saTexel), 0.0, maxSourceMip);

            float3 sampleColor = max(SourceCubemap.SampleLevel(LinearClampSampler, L, mipLevel).rgb, float3(0.0, 0.0, 0.0));
            acc += sampleColor * NdotL;
            totalWeight += NdotL;
        }
    }

    float3 result = (totalWeight > 1e-4) ? (acc / totalWeight) : max(SourceCubemap.SampleLevel(LinearClampSampler, N, 0.0).rgb, float3(0.0, 0.0, 0.0));
    return float4(result, 1.0);
}
""";
}
