using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using Matrix = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal sealed class HdrpRenderPipelineProvider : IRenderPipelineProvider
{
    internal static HdrpRenderPipelineProvider Instance { get; } = new();

    // HDRP's directional light builder converts the apparent diameter in degrees to a GGX roughness.
    internal static float DirectionalMinRoughness(float angularDiameter)
    {
        float size = 1.15f * (0.0315f * angularDiameter + 0.4f);
        float maxSmoothness = Math.Clamp(1.35f / (1f + size * size) - 0.11f, 0f, 1f);
        float perceptualRoughness = 1f - maxSmoothness;
        return perceptualRoughness * perceptualRoughness;
    }

    public RenderPipelineKind Kind => RenderPipelineKind.Hdrp;
    public string DisplayName => "High Definition Render Pipeline";
    public int Priority => 0;
    public bool AllowRelaxedKeywordMatching => false;
    public bool AllowSoftUniformFallbacks => false;

    public bool CanHandle(ShaderPreviewReader reader, ShaderPreviewSubShader subShader) =>
        RenderPipelineDetector.Detect(subShader, reader.Name) == Kind;

    public ShaderPreviewSubShader? SelectSubShader(ShaderPreviewReader reader, string? shadowFilter)
    {
        var first = reader.SubShaders.FirstOrDefault(HasExecutablePass);
        return first != null && CanHandle(reader, first) ? first : null;
    }

    internal ShaderPreviewSubShader? SelectSceneSubShader(ShaderPreviewReader reader) =>
        reader.SubShaders.FirstOrDefault(sub => RenderPipelineDetector.Detect(sub, reader.Name) switch
        {
            RenderPipelineKind.Hdrp => HasExecutablePass(sub),
            RenderPipelineKind.BuiltIn => sub.Passes.Any(IsDefaultUnlit),
            _ => false
        });

    private static bool HasExecutablePass(ShaderPreviewSubShader sub) =>
        sub.Passes.Any(pass => pass.Type == PassType.Use || pass.HasGraphicsProgram);

    internal static ShaderPreviewPassDefinition SelectColorPass(string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes, IReadOnlyDictionary<string, NumericsVector4> values, int renderQueue,
        Scene3DHdrpFrameSettings? frame = null)
    {
        if (passes.FirstOrDefault(pass => IsMode(pass, "DBufferMesh")) is { } decal)
        {
            if (frame is not { Decals: true }) throw new NotSupportedException($"'{shaderName}' requires an active HDRP decal buffer.");
            if (values.TryGetValue("_AffectEmission", out var emission) && emission.X != 0
                && !passes.Any(pass => IsMode(pass, "DecalMeshForwardEmissive")))
                throw new NotSupportedException($"'{shaderName}' requires the HDRP emissive decal pass.");
            return decal;
        }
        bool opaque = values.TryGetValue("_SurfaceType", out var surface) ? surface.X == 0 : renderQueue <= 2500;
        var forwardOnly = passes.FirstOrDefault(pass => IsMode(pass, "ForwardOnly"));
        var gbuffer = opaque ? passes.FirstOrDefault(pass => IsMode(pass, "GBuffer")) : null;
        if (opaque && gbuffer != null && forwardOnly != null)
        {
            int mode = frame?.SupportedLitShaderMode ?? 2;
            if (mode == 1)
            {
                return gbuffer;
            }
            return forwardOnly;
        }
        if (forwardOnly != null)
        {
            return forwardOnly;
        }
        if (gbuffer != null)
        {
            return gbuffer;
        }
        return passes.FirstOrDefault(pass => IsMode(pass, "Forward"))
            ?? passes.FirstOrDefault(IsDefaultUnlit)
            ?? passes.FirstOrDefault(pass => IsMode(pass, "DistortionVectors"))
            ?? throw new NotSupportedException($"'{shaderName}' has no executable HDRP forward color pass.");
    }

    internal static ShaderPreviewPassDefinition? FindDecalMeshEmissivePass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "DecalMeshForwardEmissive"));

    internal static ShaderPreviewPassDefinition? FindDistortionVectorsPass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "DistortionVectors"));

    internal static ShaderPreviewPassDefinition SelectDecalProjectorPass(
        string shaderName,
        IReadOnlyList<ShaderPreviewPassDefinition> passes,
        Scene3DHdrpFrameSettings? frame = null)
    {
        if (frame is { Decals: false } or { DecalBufferCount: 0 })
            throw new NotSupportedException($"'{shaderName}' requires an active HDRP decal buffer.");
        return passes.FirstOrDefault(pass => IsMode(pass, "DBufferProjector"))
            ?? throw new NotSupportedException($"'{shaderName}' has no executable HDRP DBufferProjector pass.");
    }

    internal static ShaderPreviewPassDefinition? FindDecalProjectorEmissivePass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "DecalProjectorForwardEmissive"));

    internal static ShaderPreviewPassDefinition? FindShadowCasterPass(IReadOnlyList<ShaderPreviewPassDefinition> passes) =>
        passes.FirstOrDefault(pass => IsMode(pass, "ShadowCaster"));

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.Type == PassType.Normal && pass.HasGraphicsProgram && pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultUnlit(ShaderPreviewPassDefinition pass) =>
        pass.Type == PassType.Normal && pass.HasGraphicsProgram &&
        (!pass.HasLightModeTag || pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase));

    public bool IsColorPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass,
        IReadOnlyList<ShaderPreviewPassDefinition> allPasses, BuiltInLightingPass lightingPass, int lightCount) =>
        IsMode(pass, "GBuffer") || IsMode(pass, "Forward") || IsMode(pass, "ForwardOnly")
        || IsDefaultUnlit(pass) || IsMode(pass, "DistortionVectors");

    internal const int DirectionalLightDataStrideHdrp10 = 244;
    internal const int DirectionalLightDataStride = 236;
    internal const int DirectionalLightDataStrideHdrp17 = 176;
    internal const int PunctualLightDataStrideHdrp10 = 224;
    internal const int PunctualLightDataStride = 224;
    internal const int EnvLightDataStrideHdrp10 = 240;
    internal const int EnvLightDataStride = 288;
    internal const int DecalDataStride = 240;
    internal const int DirectionalShadowDataStrideHdrp10 = 96;
    internal const int DirectionalShadowDataStride = 96;
    internal const int DirectionalShadowDataStrideHdrp12 = 96;
    internal const int DirectionalShadowDataStrideHdrp14 = 104;
    internal const int HdShadowDataStrideHdrp10 = 208;
    internal const int HdShadowDataStride = 208;
    internal const int HdShadowDataStrideHdrp17 = 240;

    internal static int DetectGenerationFromUnityVersion(int[]? unityVersion) =>
        HdrpPipelineRules.DetectGenerationFromUnityVersion(unityVersion);

    internal static (int Major, int Minor) DetectDetailedGenerationFromUnityVersion(int[]? unityVersion) =>
        LegacySrpStrippedDecoders.DetectDetailedHdrpGeneration(unityVersion);

    internal static bool TryDecodeStrippedCapabilities(
        ReadOnlySpan<byte> pipelineBody,
        int[]? unityVersion,
        out LegacyHdrpRenderPipelineSettings settings,
        out LegacyHdrpFrameSettingsData? cameraFrameSettings) =>
        LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(pipelineBody, unityVersion, out settings, out cameraFrameSettings);

    internal static int DetectGenerationFromStructuredStrides(
        int directionalLightStride,
        int envLightStride = 0,
        int directionalShadowStride = 0,
        int hdShadowStride = 0) =>
        HdrpPipelineRules.DetectGenerationFromStructuredStrides(
            directionalLightStride, envLightStride, directionalShadowStride, hdShadowStride);
    internal const int HdrpLightTypeDirectional = 0;
    internal const int HdrpLightTypePoint = 1;
    internal const int HdrpLightTypeSpot = 2;
    internal const int HdrpLightTypePyramidSpot = 3;
    internal const int HdrpLightTypeBoxSpot = 4;
    internal const int HdrpLightTypeTube = 5;
    internal const int HdrpLightTypeRectangle = 6;
    internal const int HdrpLightTypeDisc = 7;

    private static readonly NumericsVector4 NeutralDiffusionShapeParamsAndMaxScatterDist = new(16777216f, 16777216f, 16777216f, 0f);
    private static readonly NumericsVector4 NeutralDiffusionTransmissionTintAndFresnel0 = new(0f, 0f, 0f, 0.04f);
    private static readonly NumericsVector4 NeutralDiffusionWorldScaleAndThicknessRemap = new(1f, 0f, 0f, 1f);
    private static readonly NumericsVector4 NeutralDiffusionDualLobeAndDiffusePower = new(1f, 1f, 0f, 0f);
    internal const int MaxDiffusionProfiles = 16;

    internal static int PackDiffusionProfiles(
        IReadOnlyList<Scene3DHdrpDiffusionProfile>? profiles,
        Span<NumericsVector4> shapeParamsAndMaxScatterDists,
        Span<NumericsVector4> transmissionTintsAndFresnel0,
        Span<NumericsVector4> worldScalesAndThicknessRemaps,
        Span<NumericsVector4> dualLobeAndDiffusePower,
        Span<uint> hashTable,
        out uint texturingModeFlags,
        out uint transmissionFlags)
    {
        for (int i = 0; i < MaxDiffusionProfiles; i++)
        {
            shapeParamsAndMaxScatterDists[i] = NeutralDiffusionShapeParamsAndMaxScatterDist;
            transmissionTintsAndFresnel0[i] = NeutralDiffusionTransmissionTintAndFresnel0;
            worldScalesAndThicknessRemaps[i] = NeutralDiffusionWorldScaleAndThicknessRemap;
            dualLobeAndDiffusePower[i] = NeutralDiffusionDualLobeAndDiffusePower;
            hashTable[i] = 0u;
        }

        texturingModeFlags = 0u;
        transmissionFlags = 0u;

        if (profiles == null || profiles.Count == 0)
        {
            return 1;
        }

        int slot = 1;
        for (int i = 0; i < profiles.Count && slot < MaxDiffusionProfiles; i++)
        {
            var p = profiles[i];
            if (p.Hash == 0u)
            {
                continue;
            }

            float mult = float.IsFinite(p.ScatteringDistanceMultiplier) ? MathF.Max(p.ScatteringDistanceMultiplier, 0f) : 1f;
            var sd = new NumericsVector3(
                float.IsFinite(p.ScatteringDistance.X) ? MathF.Max(p.ScatteringDistance.X, 0f) : 0f,
                float.IsFinite(p.ScatteringDistance.Y) ? MathF.Max(p.ScatteringDistance.Y, 0f) : 0f,
                float.IsFinite(p.ScatteringDistance.Z) ? MathF.Max(p.ScatteringDistance.Z, 0f) : 0f) * mult;
            float maxSd = MathF.Max(sd.X, MathF.Max(sd.Y, sd.Z));
            var shape = new NumericsVector3(
                sd.X > 1e-7f ? MathF.Min(16777216f, 1f / sd.X) : 16777216f,
                sd.Y > 1e-7f ? MathF.Min(16777216f, 1f / sd.Y) : 16777216f,
                sd.Z > 1e-7f ? MathF.Min(16777216f, 1f / sd.Z) : 16777216f);

            // Exact 99.7% Burley CDF quantile: 1 - 0.25*exp(-u) - 0.75*exp(-u/3) = 0.997 => u = 16.577613.
            float filterRadius = maxSd * 16.577613f;
            float worldScale = float.IsFinite(p.WorldScale) ? MathF.Max(p.WorldScale, 0.001f) : 1f;
            float tMax = float.IsFinite(p.ThicknessRemap.Y) ? MathF.Max(p.ThicknessRemap.Y, 0f) : 5f;
            float tMin = float.IsFinite(p.ThicknessRemap.X) ? Math.Clamp(p.ThicknessRemap.X, 0f, tMax) : 0f;
            float ior = float.IsFinite(p.Ior) ? Math.Clamp(p.Ior, 1f, 2f) : 1.4f;
            float f0 = (ior - 1f) / (ior + 1f);
            f0 *= f0;

            var tint = new NumericsVector3(
                float.IsFinite(p.TransmissionTintLinear.X) ? MathF.Max(p.TransmissionTintLinear.X, 0f) : 0f,
                float.IsFinite(p.TransmissionTintLinear.Y) ? MathF.Max(p.TransmissionTintLinear.Y, 0f) : 0f,
                float.IsFinite(p.TransmissionTintLinear.Z) ? MathF.Max(p.TransmissionTintLinear.Z, 0f) : 0f) * 0.25f;

            shapeParamsAndMaxScatterDists[slot] = new NumericsVector4(shape, maxSd);
            transmissionTintsAndFresnel0[slot] = new NumericsVector4(tint, f0);
            worldScalesAndThicknessRemaps[slot] = new NumericsVector4(worldScale, filterRadius, tMin, tMax - tMin);
            float smA = float.IsFinite(p.SmoothnessMultiplierA) ? MathF.Max(p.SmoothnessMultiplierA, 0f) : 1f;
            float smB = float.IsFinite(p.SmoothnessMultiplierB) ? MathF.Max(p.SmoothnessMultiplierB, 0f) : 1f;
            float lobeMix = float.IsFinite(p.LobeMix) ? Math.Clamp(p.LobeMix, 0f, 1f) : 0.5f;
            float diffPow = float.IsFinite(p.DiffuseShadingPower) ? MathF.Max(p.DiffuseShadingPower, 0f) : 1f;
            dualLobeAndDiffusePower[slot] = new NumericsVector4(smA, smB, lobeMix, diffPow);
            hashTable[slot] = p.Hash;
            if (p.TexturingMode != 0u) texturingModeFlags |= 1u << slot;
            if (p.TransmissionMode != 0u) transmissionFlags |= 1u << slot;
            slot++;
        }

        return slot;
    }

    internal static void PackDiffusionProfileBorders(
        IReadOnlyList<Scene3DHdrpDiffusionProfile>? profiles,
        Span<NumericsVector4> borderAttenuationColors)
    {
        for (int i = 0; i < borderAttenuationColors.Length; i++)
        {
            borderAttenuationColors[i] = NumericsVector4.One;
        }
        if (profiles == null || profiles.Count == 0)
        {
            return;
        }
        int slot = 1;
        for (int i = 0; i < profiles.Count && slot < borderAttenuationColors.Length; i++)
        {
            var p = profiles[i];
            if (p.Hash == 0u)
            {
                continue;
            }
            var b = p.BorderAttenuationColor;
            borderAttenuationColors[slot] = new NumericsVector4(
                float.IsFinite(b.X) ? Math.Clamp(b.X, 0f, 1f) : 1f,
                float.IsFinite(b.Y) ? Math.Clamp(b.Y, 0f, 1f) : 1f,
                float.IsFinite(b.Z) ? Math.Clamp(b.Z, 0f, 1f) : 1f,
                1f);
            slot++;
        }
    }

    internal readonly record struct HdrpFogShaderParams(
        bool Enabled,
        int ColorMode,
        NumericsVector4 FogColor,
        NumericsVector4 MipFogParameters,
        NumericsVector4 HeightFogBaseScattering,
        float HeightFogBaseExtinction,
        float HeightFogBaseHeightRWS,
        NumericsVector4 HeightFogExponents,
        float MaxFogDistance);

    internal static HdrpFogShaderParams ComputeHdrpFogShaderParams(
        in EvaluatedHdrpFog fog,
        bool fogEnabled,
        float eyeY)
    {
        if (!fogEnabled || !fog.Enabled)
        {
            return new HdrpFogShaderParams(
                Enabled: false,
                ColorMode: 0,
                FogColor: default,
                MipFogParameters: default,
                HeightFogBaseScattering: default,
                HeightFogBaseExtinction: 0f,
                HeightFogBaseHeightRWS: 0f,
                HeightFogExponents: new NumericsVector4(1f, 1f, 0f, 0f),
                MaxFogDistance: 5000f);
        }

        float mfp = float.IsFinite(fog.MeanFreePath) ? MathF.Max(fog.MeanFreePath, 0.05f) : 400f;
        float extinction = 1f / mfp;
        float baseH = float.IsFinite(fog.BaseHeight) ? fog.BaseHeight : 0f;
        float maxH = float.IsFinite(fog.MaximumHeight) ? fog.MaximumHeight : 50f;
        float layerDepth = MathF.Max(0.01f, maxH - baseH);
        float scaleHeight = layerDepth * 0.144765f; // 1 / ln(1000)
        float invScaleHeight = 1f / scaleHeight;
        float baseHeightRWS = baseH - (float.IsFinite(eyeY) ? eyeY : 0f);
        float maxDist = float.IsFinite(fog.MaxFogDistance) ? MathF.Max(fog.MaxFogDistance, 1f) : 5000f;
        int colorMode = fog.ColorMode == 1 ? 1 : 0;
        var col = colorMode == 1 ? fog.TintLinear : fog.ColorLinear;
        col = new NumericsVector3(
            float.IsFinite(col.X) ? MathF.Max(col.X, 0f) : 0f,
            float.IsFinite(col.Y) ? MathF.Max(col.Y, 0f) : 0f,
            float.IsFinite(col.Z) ? MathF.Max(col.Z, 0f) : 0f);
        float mipNear = float.IsFinite(fog.MipFogNear) ? MathF.Max(fog.MipFogNear, 0f) : 0f;
        float mipFar = float.IsFinite(fog.MipFogFar) ? MathF.Max(fog.MipFogFar, mipNear + 1e-4f) : MathF.Max(1000f, mipNear + 1e-4f);
        float mipMax = float.IsFinite(fog.MipFogMaxMip) ? Math.Clamp(fog.MipFogMaxMip, 0f, 1f) : 0.5f;

        var albedo = new NumericsVector3(
            float.IsFinite(fog.AlbedoLinear.X) ? MathF.Max(fog.AlbedoLinear.X, 0f) : 1f,
            float.IsFinite(fog.AlbedoLinear.Y) ? MathF.Max(fog.AlbedoLinear.Y, 0f) : 1f,
            float.IsFinite(fog.AlbedoLinear.Z) ? MathF.Max(fog.AlbedoLinear.Z, 0f) : 1f);

        return new HdrpFogShaderParams(
            Enabled: true,
            ColorMode: colorMode,
            FogColor: new NumericsVector4(col, 0f),
            MipFogParameters: new NumericsVector4(mipNear, mipFar, mipMax, 0f),
            HeightFogBaseScattering: new NumericsVector4(extinction * albedo.X, extinction * albedo.Y, extinction * albedo.Z, 0f),
            HeightFogBaseExtinction: extinction,
            HeightFogBaseHeightRWS: baseHeightRWS,
            HeightFogExponents: new NumericsVector4(invScaleHeight, scaleHeight, 0f, 0f),
            MaxFogDistance: maxDist);
    }

    internal const string CascadeShadowAtlasSizeUniform = "_CascadeShadowAtlasSize";
    internal const string ShadowAtlasSizeUniform = "_ShadowAtlasSize";
    internal const string CascadeShadowCountUniform = "_CascadeShadowCount";
    internal const string DirectionalShadowIndexUniform = "_DirectionalShadowIndex";
    internal const string EnableDecalLayersUniform = "_EnableDecalLayers";
    internal const string NormalToWorldUniform = "_NormalToWorld";
    internal const string DecalLayerMaskFromDecalUniform = "_DecalLayerMaskFromDecal";
    internal const string DecalPrepassTextureName = "_DecalPrepassTexture";

    private const int InvalidScreenSpaceShadowIndex = 0xFF;
    // Finite sentinel matching PackConstantsInto's rendering/decal layer mask expansion to 0xFFFFFFFF for int/uint params.
    private static readonly float AllDecalLayersMaskFloat = BitConverter.UInt32BitsToSingle(0x3FFFFFFFu);

    private static readonly string[] HdrpShadowQualityKeywords = ["SHADOW_MEDIUM", "SHADOW_LOW", "SHADOW_HIGH", "SHADOW_VERY_HIGH"];
    private static readonly string[] HdrpDirectionalShadowQualityKeywords = ["DIRECTIONAL_SHADOW_MEDIUM", "DIRECTIONAL_SHADOW_LOW", "DIRECTIONAL_SHADOW_HIGH"];
    private static readonly string[] HdrpPunctualShadowQualityKeywords = ["PUNCTUAL_SHADOW_MEDIUM", "PUNCTUAL_SHADOW_LOW", "PUNCTUAL_SHADOW_HIGH"];
    private static readonly string[] HdrpAreaShadowQualityKeywords = ["AREA_SHADOW_MEDIUM", "AREA_SHADOW_HIGH"];
    private static readonly string[] HdrpMaskMapKeywords = ["_MASKMAP", "_MASKMAP0", "_MASKMAP1", "_MASKMAP2", "_MASKMAP3"];
    private static readonly string[] HdrpDetailMapKeywords = ["_DETAIL_MAP", "_DETAIL_MAP0", "_DETAIL_MAP1", "_DETAIL_MAP2", "_DETAIL_MAP3"];
    private static readonly string[] HdrpNormalMapTangentSpaceKeywords =
        ["_NORMALMAP_TANGENT_SPACE", "_NORMALMAP_TANGENT_SPACE0", "_NORMALMAP_TANGENT_SPACE1", "_NORMALMAP_TANGENT_SPACE2", "_NORMALMAP_TANGENT_SPACE3"];
    private static readonly string[][] HdrpShadingOnlyStripGroups =
    [
        HdrpMaskMapKeywords,
        HdrpDetailMapKeywords,
        HdrpNormalMapTangentSpaceKeywords,
        [.. HdrpMaskMapKeywords, .. HdrpDetailMapKeywords],
        [.. HdrpMaskMapKeywords, .. HdrpNormalMapTangentSpaceKeywords],
        [.. HdrpDetailMapKeywords, .. HdrpNormalMapTangentSpaceKeywords],
        [.. HdrpMaskMapKeywords, .. HdrpDetailMapKeywords, .. HdrpNormalMapTangentSpaceKeywords]
    ];
    private static readonly string[] HdrpInstancingStripKeywords =
        ["INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON"];
    private static readonly string[] HdrpShadowCasterStripKeywords =
    [
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "LIGHT_LAYERS", "RENDERING_LAYERS", "DECALS_OFF", "DECALS_3RT", "DECALS_4RT", "DECAL_SURFACE_GRADIENT",
        "WRITE_DECAL_BUFFER", "WRITE_NORMAL_BUFFER", "WRITE_RENDERING_LAYER", "WRITE_DECAL_BUFFER_AND_RENDERING_LAYER",
        "PROBE_VOLUMES_OFF", "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
        "SHADOW_LOW", "SHADOW_MEDIUM", "SHADOW_HIGH", "SHADOW_VERY_HIGH",
        "DIRECTIONAL_SHADOW_LOW", "DIRECTIONAL_SHADOW_MEDIUM", "DIRECTIONAL_SHADOW_HIGH",
        "PUNCTUAL_SHADOW_LOW", "PUNCTUAL_SHADOW_MEDIUM", "PUNCTUAL_SHADOW_HIGH",
        "AREA_SHADOW_MEDIUM", "AREA_SHADOW_HIGH",
        "SCREEN_SPACE_SHADOWS_OFF", "SCREEN_SPACE_SHADOWS_ON",
        "CONTACT_SHADOWS_OFF", "LIGHTMAP_BICUBIC_SAMPLING",
        "MINIMAL_GBUFFER", "MULTI_BOUNCE_INDIRECT", "TRANSPARENT_COLOR_SHADOW",
        "USE_CLUSTERED_LIGHTLIST", "USE_FPTL_LIGHTLIST",
        "SHADOWS_OFF", "SHADOWS_DEPTH", "SHADOWS_CUBE", "SHADOWS_SCREEN",
        "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2",
        "DIRECTIONAL", "POINT", "SPOT",
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHTS",
        "LIGHTMAP_OFF", "DIRLIGHTMAP_OFF", "DYNAMICLIGHTMAP_OFF"
    ];
    private static readonly Dictionary<string, ShaderPreviewStructuredBufferData> EmptyForwardStructuredBuffers = new(StringComparer.Ordinal)
    {
        ["g_vLightListCluster"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_vLayeredOffsetsBuffer"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_logBaseBuffer"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["g_vLightListTile"] = new(sizeof(uint), new byte[sizeof(uint)]),
        ["_LightDatas"] = new(PunctualLightDataStride, new byte[PunctualLightDataStride]),
        ["_EnvLightDatas"] = new(EnvLightDataStride, new byte[EnvLightDataStride]),
        ["_DecalDatas"] = new(DecalDataStride, new byte[DecalDataStride]),
        ["_HDShadowDatas"] = new(HdShadowDataStride, new byte[HdShadowDataStride]),
        ["_HDDirectionalShadowData"] = new(DirectionalShadowDataStride, new byte[DirectionalShadowDataStride]),
        ["_AmbientProbeData"] = new(16, new byte[16 * 7]),
        ["_WaterCameraHeightBuffer"] = new(4, new byte[4]),
        ["_WaterLine"] = new(4, new byte[4]),
        ["_WaterSurfaceProfiles"] = new(112, new byte[112]),
        ["_SkyPrecomputedDirections"] = new(12, new byte[12]),
        ["_AntiLeakData"] = new(4, new byte[4]),
        ["_APVResIndex"] = new(4, new byte[4]),
        ["_APVResCellIndices"] = new(12, new byte[12])
    };

    internal static LegacyShaderPreviewPass PreparePass(ShaderPreviewReader reader, ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass, IReadOnlySet<string> materialKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, Scene3DHdrpFrameSettings? frame = null,
        Scene3DShaderPrepareOptions? sceneOptions = null, int renderQueue = 2000) =>
        PreparePass(reader, sub, pass, materialKeywords, values, compatible, frame, sceneOptions, renderQueue, out _);

    internal static LegacyShaderPreviewPass PreparePass(ShaderPreviewReader reader, ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass, IReadOnlySet<string> materialKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, Scene3DHdrpFrameSettings? frame,
        Scene3DShaderPrepareOptions? sceneOptions, int renderQueue, out ShaderVariantDiagnosticReport? fallbackReport)
    {
        fallbackReport = null;
        var declared = reader.GetDeclaredKeywords(pass);
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        bool isForward = pass.LightMode.Equals("Forward", StringComparison.OrdinalIgnoreCase);
        bool isForwardOnly = pass.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
        bool isDepthOnly = pass.LightMode.Equals("DepthOnly", StringComparison.OrdinalIgnoreCase)
            || pass.LightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase);
        bool isDecalMesh = pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase);
        bool isDecalProjector = pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
        bool isDecalEmissive = pass.LightMode.Equals("DecalProjectorForwardEmissive", StringComparison.OrdinalIgnoreCase)
            || pass.LightMode.Equals("DecalMeshForwardEmissive", StringComparison.OrdinalIgnoreCase);
        bool isDecalPass = isDecalMesh || isDecalProjector || isDecalEmissive;
        bool isDistortionVectors = pass.LightMode.Equals("DistortionVectors", StringComparison.OrdinalIgnoreCase);

        if (!isDecalEmissive && !isDistortionVectors)
        {
            if (frame is { } settings)
            {
                if (settings.LightLayers)
                {
                    if (declared.Contains("LIGHT_LAYERS")) active.Add("LIGHT_LAYERS");
                    if (declared.Contains("RENDERING_LAYERS")) active.Add("RENDERING_LAYERS");
                }
                if (settings.DecalSurfaceGradient && declared.Contains("DECAL_SURFACE_GRADIENT"))
                {
                    active.Add("DECAL_SURFACE_GRADIENT");
                }
                active.Add(settings.DecalBufferCount switch
                {
                    0 => "DECALS_OFF", 3 => "DECALS_3RT", 4 => "DECALS_4RT",
                    _ => throw new NotSupportedException($"Invalid HDRP DBuffer layout ({settings.DecalBufferCount} targets).")
                });
            }
            else
            {
                bool threeTargets = declared.Contains("DECALS_3RT");
                bool fourTargets = declared.Contains("DECALS_4RT");
                if (declared.Contains("DECALS_OFF")) active.Add("DECALS_OFF");
                else if (threeTargets && fourTargets)
                    throw new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires the active DBuffer layout.");
                else if (threeTargets || fourTargets)
                    active.Add(threeTargets ? "DECALS_3RT" : "DECALS_4RT");
            }
        }

        bool transparent = active.Contains("_SURFACE_TYPE_TRANSPARENT")
            || (values.TryGetValue("_SurfaceType", out var surface) && surface.X != 0)
            || renderQueue > 2500;
        if (isForward || isForwardOnly)
        {
            AddFirstDeclared(active, declared, HdrpShadowQualityKeywords);
            AddFirstDeclared(active, declared, HdrpDirectionalShadowQualityKeywords);
            AddFirstDeclared(active, declared, HdrpPunctualShadowQualityKeywords);
            AddFirstDeclared(active, declared, HdrpAreaShadowQualityKeywords);
            active.Remove("SCREEN_SPACE_SHADOWS_ON");
            active.Remove("SCREEN_SPACE_SHADOWS_OFF");
        }

        // Default-off multi_compile HDRP keywords baked into custom/Shader Graph variants when no active mode is saved on the material.
        ShaderGraphRules.ApplyDefaultOffBlendAndRefractionKeywords(declared, active);
        ShaderGraphRules.AddStageInvariantCustomKeywords(reader, pass, active, HdrpPipelineRules.IsStrictControlledKeyword);

        string?[] probeVolumeCandidates = BuildProbeVolumeCandidates(declared, active);
        string?[] lightListCandidates = BuildLightListCandidates(declared, isForward, isForwardOnly, transparent);
        string?[] screenSpaceShadowCandidates = BuildScreenSpaceShadowCandidates(declared, isForward || isForwardOnly);
        string?[] contactShadowCandidates = BuildContactShadowCandidates(declared, isForward || isForwardOnly);
        string?[] depthWriteCandidates = BuildDepthWriteCandidates(declared, isDepthOnly, active);
        string[][] lightmapCandidates = BuildLightmapCandidates(declared, sceneOptions, isDepthOnly || isDecalPass || isDistortionVectors);

        Exception? firstError = null;
        foreach (string? probeVolume in probeVolumeCandidates)
        {
            foreach (string? lightList in lightListCandidates)
            {
                foreach (string? ssShadow in screenSpaceShadowCandidates)
                {
                    foreach (string? contactShadow in contactShadowCandidates)
                    {
                        foreach (string? depthWrite in depthWriteCandidates)
                        {
                            foreach (string[] lmCombo in lightmapCandidates)
                            {
                                var candidate = new HashSet<string>(active, StringComparer.Ordinal);
                                if (probeVolume != null) candidate.Add(probeVolume);
                                if (lightList != null) candidate.Add(lightList);
                                if (ssShadow != null) candidate.Add(ssShadow);
                                if (contactShadow != null) candidate.Add(contactShadow);
                                if (depthWrite != null) candidate.Add(depthWrite);
                                for (int i = 0; i < lmCombo.Length; i++) candidate.Add(lmCombo[i]);

                                if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out var prepared, out var error))
                                {
                                    return prepared!;
                                }
                                firstError ??= error;
                            }
                        }
                    }
                }
            }
        }

        // HDRP 10/12/14/17 player builds may strip the default shadow quality tier (e.g., SHADOW_MEDIUM)
        // while keeping SHADOW_LOW / SHADOW_HIGH. Retry alternate declared shadow tiers on Forward passes.
        if (isForward || isForwardOnly)
        {
            var altTiers = HdrpShadowQualityKeywords
                .Where(kw => declared.Contains(kw) && !active.Contains(kw))
                .ToArray();
            if (altTiers.Length > 0)
            {
                foreach (string altTier in altTiers)
                {
                    var altBase = new HashSet<string>(active, StringComparer.Ordinal);
                    altBase.ExceptWith(HdrpShadowQualityKeywords);
                    altBase.Add(altTier);
                    foreach (string? probeVolume in probeVolumeCandidates)
                    {
                        foreach (string? lightList in lightListCandidates)
                        {
                            foreach (string? ssShadow in screenSpaceShadowCandidates)
                            {
                                foreach (string? contactShadow in contactShadowCandidates)
                                {
                                    foreach (string[] lmCombo in lightmapCandidates)
                                    {
                                        var candidate = new HashSet<string>(altBase, StringComparer.Ordinal);
                                        if (probeVolume != null) candidate.Add(probeVolume);
                                        if (lightList != null) candidate.Add(lightList);
                                        if (ssShadow != null) candidate.Add(ssShadow);
                                        if (contactShadow != null) candidate.Add(contactShadow);
                                        for (int i = 0; i < lmCombo.Length; i++) candidate.Add(lmCombo[i]);

                                        if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out var prepared, out _))
                                        {
                                            return prepared!;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // DepthOnly/DepthForwardOnly without WRITE_NORMAL_BUFFER does not sample smoothness mask, detail, or tangent normal maps;
        // Unity player builds strip those shading-only keywords from depth-only variants even when GBuffer enables them.
        if (isDepthOnly && !active.Contains("WRITE_NORMAL_BUFFER"))
        {
            var depthBase = new HashSet<string>(active, StringComparer.Ordinal);
            if (probeVolumeCandidates.Length > 0 && probeVolumeCandidates[0] != null)
            {
                depthBase.Add(probeVolumeCandidates[0]!);
            }
            for (int i = 0; i < HdrpShadingOnlyStripGroups.Length; i++)
            {
                if (TryPrepareWithoutKeywords(reader, sub, pass, depthBase, depthWriteCandidates, values, compatible, HdrpShadingOnlyStripGroups[i], out var stripped))
                {
                    return stripped!;
                }
            }
        }

        // Strict HDRP-frame-settings-preserving fallback for stripped player builds and custom/Shader Graph color passes
        // (e.g., builds where non-LOD_FADE_CROSSFADE variants were stripped, or an optional custom toggle was uncompiled).
        // Decal projector/mesh, depth prepass (WRITE_DECAL_BUFFER), distortion passes, and unrequested lightmap variants remain strictly exact.
        var fallbackIncompatibilities = new List<ShaderVariantIncompatibility>();
        var fallbackNotes = new List<string>();
        if (!isDecalPass && !isDepthOnly && !isDistortionVectors
            && TryPrepareStrictHdrpFallback(reader, sub, pass, active, declared, frame, sceneOptions, isDepthOnly, isDecalPass, isDistortionVectors, values, compatible, out var fallbackPrepared, out fallbackReport, fallbackIncompatibilities, fallbackNotes))
        {
            return fallbackPrepared!;
        }

        string detail = fallbackNotes.Count > 0 ? $" ({string.Join("; ", fallbackNotes)})" : string.Empty;
        throw firstError ?? new NotSupportedException($"HDRP pass '{pass.DisplayName}' has no matching D3D11 variant.{detail}");
    }

    private static bool IsStrictHdrpControlledKeyword(string kw) =>
        HdrpPipelineRules.IsStrictControlledKeyword(kw);

    private static bool TryPrepareStrictHdrpFallback(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> active,
        IReadOnlySet<string> declared,
        Scene3DHdrpFrameSettings? frame,
        Scene3DShaderPrepareOptions? sceneOptions,
        bool isDepthOnly,
        bool isDecalPass,
        bool isDistortionVectors,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        out LegacyShaderPreviewPass? result,
        out ShaderVariantDiagnosticReport? diagnosticReport,
        List<ShaderVariantIncompatibility>? incompatibilities = null,
        List<string>? notes = null)
    {
        result = null;
        diagnosticReport = null;
        var index = PassVariantIndex.GetOrCreate(reader, pass);
        if (index.VertexVariants.Length == 0 || index.PixelVariants.Length == 0)
        {
            incompatibilities?.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                pass.DisplayName,
                Stage: index.VertexVariants.Length == 0 ? "Vertex" : "Pixel",
                Detail: $"HDRP pass '{pass.DisplayName}' has no compiled {(index.VertexVariants.Length == 0 ? "vertex" : "pixel")} variants."));
            notes?.Add($"No compiled vertex/pixel variants in pass '{pass.DisplayName}'");
            return false;
        }

        int kwCount = index.Keywords.Length;
        string? requiredDecal = null;
        if (!isDecalPass && !isDistortionVectors)
        {
            if (frame is { } settings)
            {
                requiredDecal = settings.DecalBufferCount switch
                {
                    0 => "DECALS_OFF",
                    3 => "DECALS_3RT",
                    4 => "DECALS_4RT",
                    _ => null
                };
            }
            else if (declared.Contains("DECALS_OFF"))
            {
                requiredDecal = "DECALS_OFF";
            }
        }

        bool requireLightLayers = frame is { LightLayers: true } && !isDecalPass && !isDistortionVectors;
        bool forbidLightLayers = frame is { LightLayers: false } && !isDecalPass && !isDistortionVectors;
        bool requireSurfaceGrad = frame is { DecalSurfaceGradient: true } && !isDecalPass && !isDistortionVectors;
        bool forbidSurfaceGrad = frame is { DecalSurfaceGradient: false } && !isDecalPass && !isDistortionVectors;
        bool wantTransparent = active.Contains("_SURFACE_TYPE_TRANSPARENT");
        bool wantAlphaTest = active.Contains("_ALPHATEST_ON");
        bool allowLightmap = sceneOptions is { EnableLightmap: true } || active.Contains("LIGHTMAP_ON");
        bool allowDirLightmap = allowLightmap && (sceneOptions is { EnableDirLightmap: true } || active.Contains("DIRLIGHTMAP_COMBINED"));
        bool allowDynamicLightmap = active.Contains("DYNAMICLIGHTMAP_ON");
        bool requireWriteDecalOnly = active.Contains("WRITE_DECAL_BUFFER");
        bool requireWriteDecalAndLayer = active.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER");
        bool requireWriteNormal = active.Contains("WRITE_NORMAL_BUFFER");

        var isDesired = new bool[kwCount];
        var isForbidden = new bool[kwCount];
        var isRequiredVs = new bool[kwCount];
        var isRequiredPs = new bool[kwCount];
        var isStrippedRuntime = new bool[kwCount];

        for (int id = 0; id < kwCount; id++)
        {
            string kw = index.Keywords[id];
            isDesired[id] = active.Contains(kw);
            if (index.IsSevereIncompatible[id] || kw == "DEBUG_DISPLAY")
            {
                isForbidden[id] = true;
                continue;
            }
            if (requiredDecal != null && kw is "DECALS_OFF" or "DECALS_3RT" or "DECALS_4RT")
            {
                if (kw == requiredDecal)
                {
                    isRequiredVs[id] = index.InVertex[id];
                    isRequiredPs[id] = index.InPixel[id];
                }
                else
                {
                    isForbidden[id] = true;
                }
            }
            else if (kw == "LIGHT_LAYERS")
            {
                if (requireLightLayers) { isRequiredVs[id] = index.InVertex[id]; isRequiredPs[id] = index.InPixel[id]; }
                else if (forbidLightLayers) isForbidden[id] = true;
            }
            else if (kw == "RENDERING_LAYERS")
            {
                if (requireLightLayers) { isRequiredVs[id] = index.InVertex[id]; isRequiredPs[id] = index.InPixel[id]; }
                else if (forbidLightLayers) isForbidden[id] = true;
            }
            else if (kw == "DECAL_SURFACE_GRADIENT")
            {
                if (requireSurfaceGrad) { isRequiredVs[id] = index.InVertex[id]; isRequiredPs[id] = index.InPixel[id]; }
                else if (forbidSurfaceGrad) isForbidden[id] = true;
            }
            else if (kw == "_SURFACE_TYPE_TRANSPARENT")
            {
                if (wantTransparent) { isRequiredVs[id] = index.InVertex[id]; isRequiredPs[id] = index.InPixel[id]; }
                else isForbidden[id] = true;
            }
            else if (kw == "_ALPHATEST_ON")
            {
                if (wantAlphaTest) { isRequiredVs[id] = index.InVertex[id]; isRequiredPs[id] = index.InPixel[id]; }
                else isForbidden[id] = true;
            }
            else if (kw == "WRITE_DECAL_BUFFER" && requireWriteDecalOnly)
            {
                isRequiredVs[id] = index.InVertex[id];
                isRequiredPs[id] = index.InPixel[id];
            }
            else if (kw == "WRITE_DECAL_BUFFER_AND_RENDERING_LAYER" && requireWriteDecalAndLayer)
            {
                isRequiredVs[id] = index.InVertex[id];
                isRequiredPs[id] = index.InPixel[id];
            }
            else if (kw == "WRITE_NORMAL_BUFFER" && requireWriteNormal)
            {
                isRequiredVs[id] = index.InVertex[id];
                isRequiredPs[id] = index.InPixel[id];
            }
            else if (kw == "LIGHTMAP_ON")
            {
                if (!allowLightmap) isForbidden[id] = true;
                else isStrippedRuntime[id] = true;
            }
            else if (kw == "DIRLIGHTMAP_COMBINED")
            {
                if (!allowDirLightmap) isForbidden[id] = true;
                else isStrippedRuntime[id] = true;
            }
            else if (kw == "DYNAMICLIGHTMAP_ON")
            {
                if (!allowDynamicLightmap) isForbidden[id] = true;
                else isStrippedRuntime[id] = true;
            }
            else if (kw is "LOD_FADE_CROSSFADE" or "SHADOWS_SHADOWMASK" or "INSTANCING_ON"
                or "PROBE_VOLUMES_OFF" or "PROBE_VOLUMES_L1" or "PROBE_VOLUMES_L2"
                or "FOG_LINEAR" or "FOG_EXP" or "FOG_EXP2" or "SHADOW_LOW" or "SHADOW_MEDIUM" or "SHADOW_HIGH" or "SHADOW_VERY_HIGH"
                or "USE_CLUSTERED_LIGHTLIST" or "USE_FPTL_LIGHTLIST" or "SCREEN_SPACE_SHADOWS_OFF" or "CONTACT_SHADOWS_OFF")
            {
                isStrippedRuntime[id] = true;
            }
        }

        int reqVsCount = 0, reqPsCount = 0;
        for (int id = 0; id < kwCount; id++)
        {
            if (isRequiredVs[id]) reqVsCount++;
            if (isRequiredPs[id]) reqPsCount++;
        }

        int ScoreStage(int[] ids, bool isVertex)
        {
            int reqMatched = 0;
            int score = 0;
            for (int i = 0; i < ids.Length; i++)
            {
                int id = ids[i];
                if (isForbidden[id]) return int.MinValue;
                if (isVertex ? isRequiredVs[id] : isRequiredPs[id]) reqMatched++;
                if (isDesired[id]) score += 100;
                else if (isStrippedRuntime[id]) score -= 8;
                else if (isDepthOnly && index.Keywords[id] is "WRITE_DECAL_BUFFER" or "WRITE_RENDERING_LAYER" or "WRITE_DECAL_BUFFER_AND_RENDERING_LAYER") score -= 6;
                else score -= 40;
            }
            if (reqMatched != (isVertex ? reqVsCount : reqPsCount))
                return int.MinValue;
            return score;
        }

        var vsScores = new int[index.VertexVariants.Length];
        for (int vi = 0; vi < index.VertexVariants.Length; vi++)
            vsScores[vi] = ScoreStage(index.VertexVariants[vi].KeywordIds, isVertex: true);

        // Pick best compatible (VS, PS) pair per shared keyword bucket.
        var bestVsByBucket = new int[index.BucketCount];
        Array.Fill(bestVsByBucket, -1);
        for (int b = 0; b < index.BucketCount; b++)
        {
            int bestVi = -1;
            int bestScore = int.MinValue;
            var vis = index.VertexIndicesByBucket[b];
            for (int i = 0; i < vis.Length; i++)
            {
                int vi = vis[i];
                if (vsScores[vi] > bestScore)
                {
                    bestScore = vsScores[vi];
                    bestVi = vi;
                }
            }
            bestVsByBucket[b] = bestVi;
        }

        var candidates = new List<(int Score, int Pi, int Vi)>(8);
        for (int pi = 0; pi < index.PixelVariants.Length; pi++)
        {
            int bucket = index.PixelVariants[pi].SharedBucketId;
            if (bucket < 0) continue;
            int vi = bestVsByBucket[bucket];
            if (vi < 0) continue;
            int psScore = ScoreStage(index.PixelVariants[pi].KeywordIds, isVertex: false);
            if (psScore == int.MinValue) continue;
            int totalScore = psScore + vsScores[vi];
            if (candidates.Count < 8)
            {
                candidates.Add((totalScore, pi, vi));
            }
            else
            {
                int minIdx = 0;
                for (int c = 1; c < candidates.Count; c++)
                    if (candidates[c].Score < candidates[minIdx].Score) minIdx = c;
                if (totalScore > candidates[minIdx].Score)
                    candidates[minIdx] = (totalScore, pi, vi);
            }
        }

        candidates.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        for (int i = 0; i < candidates.Count; i++)
        {
            var chosen = index.MaterializeUnion(candidates[i].Pi, candidates[i].Vi);
            if (TryPrepareExact(reader, sub, pass, chosen, values, compatible, out var prepared, out var candidateError))
            {
                result = prepared;
                var dropped = new List<string>();
                foreach (string kw in active)
                {
                    if (!chosen.Contains(kw))
                    {
                        dropped.Add(kw);
                    }
                }
                dropped.Sort(StringComparer.Ordinal);
                string reason = dropped.Count > 0
                    ? $"HDRP pass '{pass.DisplayName}' selected strict fallback variant dropping keywords [{string.Join(", ", dropped)}]"
                    : $"HDRP pass '{pass.DisplayName}' selected strict fallback variant";
                notes?.Add(reason);
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    pass.DisplayName,
                    Stage: "Graphics",
                    Detail: reason));

                int subIndex = -1;
                for (int s = 0; s < reader.SubShaders.Count; s++)
                {
                    if (ReferenceEquals(reader.SubShaders[s], sub))
                    {
                        subIndex = s;
                        break;
                    }
                }
                long reqs = 0L;
                var locals = new HashSet<string>(StringComparer.Ordinal);
                var globals = new HashSet<string>(StringComparer.Ordinal);
                foreach (var st in prepared!.Stages)
                {
                    reqs |= st.ShaderRequirements;
                    for (int l = 0; l < st.LocalKeywords.Length; l++) locals.Add(st.LocalKeywords[l]);
                    for (int g = 0; g < st.GlobalKeywords.Length; g++) globals.Add(st.GlobalKeywords[g]);
                }
                diagnosticReport = new ShaderVariantDiagnosticReport(
                    ShaderName: reader.Name,
                    SubShaderIndex: subIndex,
                    PassName: pass.Name,
                    LightMode: pass.LightMode,
                    ExecutionMode: ShaderExecutionMode.CompatibleTranslation,
                    SourceIrFormat: reader.Platform == ShaderCompilerPlatform.Vulkan ? "SPIR-V" : "DXBC",
                    TargetBackend: AssetStudio.Avalonia.Services.Shaders.Preparation.CompatibilityAndFallbackStage.ResolveTargetBackendLabel(reader.Platform),
                    MatchedKeywords: prepared.Keywords,
                    LocalKeywords: locals.Count == 0 ? Array.Empty<string>() : locals.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                    GlobalKeywords: globals.Count == 0 ? Array.Empty<string>() : globals.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                    DroppedKeywords: dropped,
                    ShaderRequirements: reqs,
                    Platform: reader.Platform.ToString(),
                    Incompatibilities: incompatibilities != null ? new List<ShaderVariantIncompatibility>(incompatibilities) : Array.Empty<ShaderVariantIncompatibility>(),
                    Notes: notes != null ? new List<string>(notes) : [reason]);
                return true;
            }
            if (candidateError != null)
            {
                string kwText = chosen.Count > 0 ? string.Join(", ", chosen) : "<none>";
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                    pass.DisplayName,
                    Stage: "Graphics",
                    Detail: $"Candidate [{kwText}] failed: {candidateError.Message}"));
                notes?.Add($"Candidate [{kwText}] failed: {candidateError.Message}");
            }
        }

        if (candidates.Count == 0)
        {
            incompatibilities?.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                pass.DisplayName,
                Stage: "Graphics",
                Detail: $"No HDRP variant satisfied frame-settings constraints (decals={requiredDecal ?? "any"}, transparent={wantTransparent}, alphaTest={wantAlphaTest})."));
            notes?.Add($"No HDRP variant matched constraints for pass '{pass.DisplayName}'");
        }

        return false;
    }

    internal static LegacyShaderPreviewPass? TryPrepareInstancedPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        LegacyShaderPreviewPass basePass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible) =>
        ShaderPreviewService.TryPrepareInstancedPassVariant(reader, sub, pass, basePass, values, compatible);

    internal static LegacyShaderPreviewPass PrepareShadowCasterPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible)
    {
        var declared = reader.GetDeclaredKeywords(pass);
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);
        active.ExceptWith(HdrpShadowCasterStripKeywords);

        ShaderGraphRules.ApplyDefaultOffBlendAndRefractionKeywords(declared, active);
        ShaderGraphRules.AddStageInvariantCustomKeywords(reader, pass, active, HdrpPipelineRules.IsStrictControlledKeyword);

        string?[] trailingCandidates = declared.Contains("SHADOWS_SHADOWMASK")
            ? [null, "SHADOWS_SHADOWMASK"]
            : [null];

        Exception? firstError = null;
        foreach (string? trailing in trailingCandidates)
        {
            var candidate = trailing == null ? active : new HashSet<string>(active, StringComparer.Ordinal) { trailing };
            if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out var prepared, out var error))
            {
                return prepared!;
            }
            firstError ??= error;
        }

        // Unity player builds strip shading-only keywords (_MASKMAP*, _DETAIL_MAP*, _NORMALMAP_TANGENT_SPACE*)
        // from ShadowCaster passes even when GBuffer/Forward enables them.
        for (int i = 0; i < HdrpShadingOnlyStripGroups.Length; i++)
        {
            if (TryPrepareWithoutKeywords(reader, sub, pass, active, trailingCandidates, values, compatible, HdrpShadingOnlyStripGroups[i], out var stripped))
            {
                return stripped!;
            }
        }

        throw firstError ?? new NotSupportedException($"HDRP ShadowCaster pass '{pass.DisplayName}' has no matching D3D11 variant.");
    }

    internal static LegacyShaderPreviewPass PrepareDecalProjectorPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null) =>
        PrepareDecalProjectorPass(reader, sub, pass, materialKeywords, values, compatible, frame, out _);

    internal static LegacyShaderPreviewPass PrepareDecalProjectorPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame,
        out ShaderVariantDiagnosticReport? fallbackReport)
    {
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);

        return PreparePass(reader, sub, pass, active, values, compatible, frame, sceneOptions: null, renderQueue: 2000, out fallbackReport);
    }

    internal static LegacyShaderPreviewPass PrepareDecalProjectorEmissivePass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null) =>
        PrepareDecalProjectorPass(reader, sub, pass, materialKeywords, values, compatible, frame);

    internal static LegacyShaderPreviewPass? TryPrepareDecalBufferDepthPass(
        ShaderPreviewReader reader,
        ShaderPreviewSubShader sub,
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> materialKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible,
        Scene3DHdrpFrameSettings? frame = null,
        Scene3DShaderPrepareOptions? sceneOptions = null,
        int renderQueue = 2000)
    {
        const string decalOnly = "WRITE_DECAL_BUFFER";
        const string decalAndLayer = "WRITE_DECAL_BUFFER_AND_RENDERING_LAYER";
        var declared = reader.GetDeclaredKeywords(pass);
        bool hasDecalOnly = declared.Contains(decalOnly);
        bool hasDecalAndLayer = declared.Contains(decalAndLayer);
        if (!hasDecalOnly && !hasDecalAndLayer)
        {
            return null;
        }

        string writeKeyword = hasDecalAndLayer && (!hasDecalOnly || frame is { LightLayers: true })
            ? decalAndLayer
            : decalOnly;
        var active = new HashSet<string>(materialKeywords, StringComparer.Ordinal);
        active.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
        active.ExceptWith(HdrpInstancingStripKeywords);
        active.Add(writeKeyword);

        var prepared = PreparePass(reader, sub, pass, active, values, compatible, frame, sceneOptions, renderQueue);
        if (!prepared.Keywords.Contains(writeKeyword))
        {
            throw new NotSupportedException($"HDRP depth pass '{pass.DisplayName}' has no matching D3D11 variant with '{writeKeyword}'.");
        }
        return prepared;
    }

    private static bool TryPrepareWithoutKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader sub, ShaderPreviewPassDefinition pass,
        HashSet<string> active, string?[] depthWriteCandidates, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, string[] stripKeywords, out LegacyShaderPreviewPass? result)
    {
        var stripped = new HashSet<string>(active, StringComparer.Ordinal);
        bool removedAny = false;
        foreach (string kw in stripKeywords)
        {
            removedAny |= stripped.Remove(kw);
        }
        if (removedAny)
        {
            foreach (string? depthWrite in depthWriteCandidates)
            {
                var candidate = depthWrite == null ? stripped : new HashSet<string>(stripped, StringComparer.Ordinal) { depthWrite };
                if (TryPrepareExact(reader, sub, pass, candidate, values, compatible, out result, out _))
                {
                    return true;
                }
            }
        }
        result = null;
        return false;
    }

    private static bool TryPrepareExact(ShaderPreviewReader reader, ShaderPreviewSubShader sub, ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> keywords, IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? compatible, out LegacyShaderPreviewPass? result, out Exception? error)
    {
        try
        {
            var prepared = reader.PreparePass(sub, pass, keywords, values);
            if (compatible != null && !compatible(prepared))
            {
                result = null;
                error = new NotSupportedException($"HDRP pass '{pass.DisplayName}' requires unsupported GPU features.");
                return false;
            }
            result = prepared;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            result = null;
            error = ex;
            return false;
        }
    }

    private static void AddFirstDeclared(HashSet<string> active, IReadOnlySet<string> declared, string[] candidates)
    {
        foreach (string kw in candidates)
        {
            if (declared.Contains(kw))
            {
                active.Add(kw);
                return;
            }
        }
    }

    private static string?[] BuildLightListCandidates(IReadOnlySet<string> declared, bool isForward, bool isForwardOnly, bool transparent)
    {
        if (!(isForward || isForwardOnly)) return [null];
        bool hasClustered = declared.Contains("USE_CLUSTERED_LIGHTLIST");
        bool hasFptl = declared.Contains("USE_FPTL_LIGHTLIST");
        if (isForward || transparent)
        {
            if (hasClustered && hasFptl) return ["USE_CLUSTERED_LIGHTLIST", "USE_FPTL_LIGHTLIST"];
            if (hasClustered) return ["USE_CLUSTERED_LIGHTLIST"];
            if (hasFptl) return ["USE_FPTL_LIGHTLIST"];
            return [null];
        }
        if (hasFptl && hasClustered) return ["USE_FPTL_LIGHTLIST", "USE_CLUSTERED_LIGHTLIST"];
        if (hasFptl) return ["USE_FPTL_LIGHTLIST"];
        if (hasClustered) return ["USE_CLUSTERED_LIGHTLIST"];
        return [null];
    }

    private static string?[] BuildProbeVolumeCandidates(IReadOnlySet<string> declared, IReadOnlySet<string> active)
    {
        if (active.Contains("PROBE_VOLUMES_OFF") || active.Contains("PROBE_VOLUMES_L1") || active.Contains("PROBE_VOLUMES_L2"))
        {
            return [null];
        }
        var list = new List<string?>(3);
        if (declared.Contains("PROBE_VOLUMES_OFF"))
        {
            list.Add("PROBE_VOLUMES_OFF");
        }
        else
        {
            list.Add(null);
        }
        if (declared.Contains("PROBE_VOLUMES_L1")) list.Add("PROBE_VOLUMES_L1");
        if (declared.Contains("PROBE_VOLUMES_L2")) list.Add("PROBE_VOLUMES_L2");
        return list.Count > 0 ? list.ToArray() : [null];
    }

    private static string?[] BuildDepthWriteCandidates(IReadOnlySet<string> declared, bool isDepthOnly, IReadOnlySet<string> active)
    {
        if (!isDepthOnly
            || active.Contains("WRITE_DECAL_BUFFER")
            || active.Contains("WRITE_RENDERING_LAYER")
            || active.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"))
        {
            return [null];
        }

        var list = new List<string?>(4) { null };
        if (declared.Contains("WRITE_DECAL_BUFFER")) list.Add("WRITE_DECAL_BUFFER");
        if (declared.Contains("WRITE_RENDERING_LAYER")) list.Add("WRITE_RENDERING_LAYER");
        if (declared.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER")) list.Add("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER");
        return list.ToArray();
    }

    private static string?[] BuildScreenSpaceShadowCandidates(IReadOnlySet<string> declared, bool isForwardPass)
    {
        if (!isForwardPass) return [null];
        bool hasOff = declared.Contains("SCREEN_SPACE_SHADOWS_OFF");
        bool hasOn = declared.Contains("SCREEN_SPACE_SHADOWS_ON");
        if (hasOff && hasOn) return ["SCREEN_SPACE_SHADOWS_OFF", "SCREEN_SPACE_SHADOWS_ON"];
        if (hasOff) return ["SCREEN_SPACE_SHADOWS_OFF"];
        if (hasOn) return ["SCREEN_SPACE_SHADOWS_ON"];
        return [null];
    }

    private static string?[] BuildContactShadowCandidates(IReadOnlySet<string> declared, bool isForwardPass) =>
        isForwardPass && declared.Contains("CONTACT_SHADOWS_OFF")
            ? [null, "CONTACT_SHADOWS_OFF"]
            : [null];

    private static string[][] BuildLightmapCandidates(IReadOnlySet<string> declared, Scene3DShaderPrepareOptions? options, bool skipLightmaps)
    {
        if (skipLightmaps) return [[]];

        bool hasSm = declared.Contains("SHADOWS_SHADOWMASK");
        if (options == null)
        {
            return hasSm ? [[], ["SHADOWS_SHADOWMASK"]] : [[]];
        }

        bool allowLm = options.EnableLightmap && declared.Contains("LIGHTMAP_ON");
        bool allowDir = allowLm && options.EnableDirLightmap && declared.Contains("DIRLIGHTMAP_COMBINED");
        bool allowSm = (options.EnableShadowmask || options.HasSceneShadowmask) && hasSm;
        bool hasMixing = declared.Contains("LIGHTMAP_SHADOW_MIXING");
        bool allowMixing = hasMixing && (options.EnableShadowmask || options.HasSceneShadowmask);

        var combos = new List<string[]>(10);
        if (allowLm)
        {
            if (allowDir && allowSm && allowMixing) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK", "LIGHTMAP_SHADOW_MIXING"]);
            if (allowSm && allowMixing) combos.Add(["LIGHTMAP_ON", "SHADOWS_SHADOWMASK", "LIGHTMAP_SHADOW_MIXING"]);
            if (allowDir && allowSm) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK"]);
            if (allowSm) combos.Add(["LIGHTMAP_ON", "SHADOWS_SHADOWMASK"]);
            if (allowDir && allowMixing) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "LIGHTMAP_SHADOW_MIXING"]);
            if (allowDir) combos.Add(["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"]);
            combos.Add(["LIGHTMAP_ON"]);
            if (allowSm) combos.Add(["SHADOWS_SHADOWMASK"]);
            combos.Add([]);
            // Distance Shadowmask builds strip non-shadowmask variants globally; unity_ShadowMask defaults to white.
            if (hasSm && !allowSm) combos.Add(["SHADOWS_SHADOWMASK"]);
        }
        else if (hasSm)
        {
            // Additive sub-scenes without local lightmaps may still use player builds that stripped non-shadowmask variants.
            combos.Add([]);
            combos.Add(["SHADOWS_SHADOWMASK"]);
        }
        else
        {
            combos.Add([]);
        }

        return combos.ToArray();
    }

    public void ConfigureInitialValues(ShaderPreviewReader reader, ShaderPreviewSubShader subShader,
        Material? material, Dictionary<string, NumericsVector4> values)
    {
        values.TryAdd("_ProbeExposureScale", NumericsVector4.One);
        values.TryAdd("_ExposureMultiplier", NumericsVector4.One);
        values.TryAdd("_IndirectDiffuseLightingMultiplier", NumericsVector4.One);
    }

    public void ConfigureKeywords(ShaderPreviewReader reader, ShaderPreviewSubShader subShader, Material? material,
        HashSet<string> enabledKeywords, IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots)
    {
        if (reader.Name.Equals("HDRP/LayeredLit", StringComparison.Ordinal) && values.TryGetValue("_LayerCount", out var layerCount))
        {
            int count = (int)MathF.Round(layerCount.X);
            enabledKeywords.Remove("_LAYEREDLIT_3_LAYERS");
            enabledKeywords.Remove("_LAYEREDLIT_4_LAYERS");
            if (count == 3) enabledKeywords.Add("_LAYEREDLIT_3_LAYERS");
            else if (count == 4) enabledKeywords.Add("_LAYEREDLIT_4_LAYERS");
        }
    }

    public ShaderPreviewTexture? TryProvideDefaultTexture(string name, ShaderPreviewTextureDimension dimension,
        NumericsVector3 ambientLinear, bool reversedZ) => (name, dimension) switch
    {
        ("_ExposureTexture" or "_PrevExposureTexture", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateExposureTexture(),
        ("_PreIntegratedFGD_GGXDisneyDiffuse", ShaderPreviewTextureDimension.Texture2D) => HdrpDeferredLighting.PreintegratedFgd,
        ("_PreIntegratedFGD_CharlieAndFabric", ShaderPreviewTextureDimension.Texture2D) => HdrpDeferredLighting.PreintegratedCharlieFgd,
        ("unity_ProbeVolumeSH" or "_VBufferLighting"
            or "_APVResL0_L1Rx" or "_APVResL1G_L1Ry" or "_APVResL1B_L1Rz"
            or "_APVResValidity" or "_SkyOcclusionTexL0L1" or "_SkyShadingDirectionIndicesTex"
            or "_AirSingleScatteringTexture" or "_AerosolSingleScatteringTexture" or "_MultipleScatteringTexture",
            ShaderPreviewTextureDimension.Texture3D) => SoftUniformDefaults.CreateSolid3D([0, 0, 0, 0]),
        ("_AtmosphericScatteringLUT", ShaderPreviewTextureDimension.Texture3D) => SoftUniformDefaults.CreateSolid3D([0, 0, 0, 255]),
        ("_DitherMaskLOD", ShaderPreviewTextureDimension.Texture3D) => SoftUniformDefaults.DitherMaskLod.Value,
        ("_DBufferTexture0" or "_DBufferTexture2" or "_ReflectionAtlas", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 255], 1),
        ("_DBufferTexture3" or "_ScreenSpaceShadowsTexture", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([255, 255, 255, 255], 1),
        ("_DBufferTexture1", ShaderPreviewTextureDimension.Texture2DArray) => SoftUniformDefaults.CreateSolid2DArray([128, 128, 128, 255], 1),
        ("_ColorPyramidTexture", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateLinearSolid2D(ambientLinear),
        ("_ColorPyramidTexture", ShaderPreviewTextureDimension.Texture2DArray) => SoftUniformDefaults.CreateSolid2DArray([128, 128, 128, 255], 1),
        // HDRP stores inverse AO (indirectAmbientOcclusion = 1.0 - tex.x), so 0.0 is unoccluded.
        ("_AmbientOcclusionTexture" or "_ContactShadowTexture" or "_IndirectDiffuseTexture" or "_SsrLightingTexture"
            or DecalPrepassTextureName or "_StencilTexture" or "_RefractiveDepthBuffer" or "_WaterGBufferTexture3",
            ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 0], 1),
        ("_LtcData", ShaderPreviewTextureDimension.Texture2DArray) => HdrpLtcLut.Texture,
        ("_CookieAtlas" or "unity_ShadowMask" or "_VolumetricCloudsShadowsTexture", ShaderPreviewTextureDimension.Texture2D)
            => SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]),
        ("_DecalAtlas2D" or "_Env2DTextures", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 0]),
        ("unity_Lightmap", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]),
        ("unity_LightmapInd", ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateSolid2D([128, 128, 255, 128]),
        ("_CameraDepthTexture", ShaderPreviewTextureDimension.Texture2D)
            => SoftUniformDefaults.CreateSolid2D(reversedZ ? [0, 0, 0, 0] : [255, 255, 255, 255]),
        ("_CameraDepthTexture", ShaderPreviewTextureDimension.Texture2DArray)
            => SoftUniformDefaults.CreateSolid2DArray(reversedZ ? [0, 0, 0, 0] : [255, 255, 255, 255], 1),
        ("_ShadowmapAtlas" or "_CachedShadowmapAtlas" or "_ShadowmapCascadeAtlas" or "_ShadowmapAreaAtlas" or "_CachedAreaLightShadowmapAtlas",
            ShaderPreviewTextureDimension.Texture2D) => SoftUniformDefaults.CreateShadowTexture(reversedZ),
        ("_SkyTexture" or "_EnvCubemapTextures", ShaderPreviewTextureDimension.TextureCubeArray)
            => SoftUniformDefaults.CreateSolidCubeArray([0, 0, 0, 255], 1),
        ("_SkyTexture", ShaderPreviewTextureDimension.Cube) => SoftUniformDefaults.CreateSolidCube([0, 0, 0, 255]),
        _ => null
    };

    internal static void WriteDirectionalLightData(
        Span<byte> dest,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        uint lightLayers,
        bool affectDiffuse,
        bool affectSpecular,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1,
        int cookieMode = 0,
        NumericsVector4 cookieScaleOffset = default,
        NumericsVector3? rightLH = null,
        NumericsVector3? upLH = null,
        float lightDimmer = 1f,
        bool nonLightMappedOnly = false,
        int contactShadowIndex = -1)
    {
        if (dest.Length == DirectionalLightDataStrideHdrp10)
        {
            WriteDirectionalLightDataHdrp10(
                dest, forwardLH, linearColorIntensity, lightLayers, affectDiffuse, affectSpecular,
                shadowIndex, shadowTintLinear, shadowDimmer, penumbraTint, shadowMaskChannel,
                cookieMode, cookieScaleOffset, rightLH, upLH, lightDimmer,
                nonLightMappedOnly: nonLightMappedOnly, contactShadowIndex: contactShadowIndex);
            return;
        }
        if (dest.Length == DirectionalLightDataStrideHdrp17)
        {
            WriteDirectionalLightDataHdrp17(
                dest, forwardLH, linearColorIntensity, lightLayers, affectDiffuse, affectSpecular,
                shadowIndex, shadowTintLinear, shadowDimmer, penumbraTint, shadowMaskChannel,
                cookieMode, cookieScaleOffset, rightLH, upLH, lightDimmer,
                nonLightMappedOnly: nonLightMappedOnly, contactShadowIndex: contactShadowIndex);
            return;
        }

        dest[..DirectionalLightDataStride].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var computedRight, out var computedUp);
        var right = rightLH ?? computedRight;
        var up = upLH ?? computedUp;

        // Exact HDRP 12/14 DirectionalLightData layout (236 bytes, PackingRules.Exact):
        //   0: positionRWS (12), 12: lightLayers (4), 16: lightDimmer (4), 20: volumetricLightDimmer (4),
        //  24: forward (12), 36: cookieMode (4), 40: cookieScaleOffset (16), 56: right (12), 68: shadowIndex (4),
        //  72: up (12), 84: contactShadowIndex (4), 88: color (12), 100: contactShadowMask (4),
        // 104: shadowTint (12), 116: shadowDimmer (4), 120: volumetricShadowDimmer (4), 124: nonLightMappedOnly (4),
        // 128: minRoughness (4), 132: screenSpaceShadowIndex (4), 136: shadowMaskSelector (16),
        // 152: diffuseDimmer (4), 156: specularDimmer (4), 160: penumbraTint (4), 164: isRayTracedContactShadow (4),
        // 168: distanceFromCamera (4).
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], lightDimmer);
        MemoryMarshal.Write(dest[24..], in forward);
        BinaryPrimitives.WriteInt32LittleEndian(dest[36..], cookieMode);
        MemoryMarshal.Write(dest[40..], in cookieScaleOffset);
        MemoryMarshal.Write(dest[56..], in right);
        BinaryPrimitives.WriteInt32LittleEndian(dest[68..], shadowIndex);
        MemoryMarshal.Write(dest[72..], in up);
        BinaryPrimitives.WriteInt32LittleEndian(dest[84..], contactShadowIndex);
        MemoryMarshal.Write(dest[88..], in linearColorIntensity);
        if (contactShadowIndex >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest[100..], 1u << (contactShadowIndex & 31));
        }
        MemoryMarshal.Write(dest[104..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[116..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[124..], nonLightMappedOnly ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[128..], 0.002f);
        BinaryPrimitives.WriteInt32LittleEndian(dest[132..], InvalidScreenSpaceShadowIndex);
        WriteShadowMaskSelector(dest[136..], shadowMaskChannel);
        BinaryPrimitives.WriteSingleLittleEndian(dest[152..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[156..], affectSpecular ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[160..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[168..], -1f);
    }

    internal static void WriteDirectionalLightDataHdrp10(
        Span<byte> dest,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        uint lightLayers,
        bool affectDiffuse,
        bool affectSpecular,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1,
        int cookieMode = 0,
        NumericsVector4 cookieScaleOffset = default,
        NumericsVector3? rightLH = null,
        NumericsVector3? upLH = null,
        float lightDimmer = 1f,
        NumericsVector2 cascadesBorderFadeScaleBias = default,
        bool nonLightMappedOnly = false,
        int contactShadowIndex = -1)
    {
        dest[..DirectionalLightDataStrideHdrp10].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var computedRight, out var computedUp);
        var right = rightLH ?? computedRight;
        var up = upLH ?? computedUp;

        // Exact HDRP 10 (Unity 2020.3) DirectionalLightData layout (244 bytes, PackingRules.Exact):
        //   0..151: identical to HDRP 12/14 (positionRWS..shadowMaskSelector)
        // 152..159: float2 cascadesBorderFadeScaleBias (removed in HDRP 12)
        // 160: diffuseDimmer (4), 164: specularDimmer (4), 168: penumbraTint (4),
        // 172: isRayTracedContactShadow (4), 176: distanceFromCamera (4),
        // 180..243: angularDiameter, flare*, surfaceTint, surfaceTextureScaleOffset.
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], lightDimmer);
        MemoryMarshal.Write(dest[24..], in forward);
        BinaryPrimitives.WriteInt32LittleEndian(dest[36..], cookieMode);
        MemoryMarshal.Write(dest[40..], in cookieScaleOffset);
        MemoryMarshal.Write(dest[56..], in right);
        BinaryPrimitives.WriteInt32LittleEndian(dest[68..], shadowIndex);
        MemoryMarshal.Write(dest[72..], in up);
        BinaryPrimitives.WriteInt32LittleEndian(dest[84..], contactShadowIndex);
        MemoryMarshal.Write(dest[88..], in linearColorIntensity);
        if (contactShadowIndex >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest[100..], 1u << (contactShadowIndex & 31));
        }
        MemoryMarshal.Write(dest[104..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[116..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[124..], nonLightMappedOnly ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[128..], 0.002f);
        BinaryPrimitives.WriteInt32LittleEndian(dest[132..], InvalidScreenSpaceShadowIndex);
        WriteShadowMaskSelector(dest[136..], shadowMaskChannel);
        MemoryMarshal.Write(dest[152..], in cascadesBorderFadeScaleBias);
        BinaryPrimitives.WriteSingleLittleEndian(dest[160..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[164..], affectSpecular ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[168..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[176..], -1f);
    }

    internal static void WriteDirectionalLightDataHdrp17(
        Span<byte> dest,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        uint lightLayers,
        bool affectDiffuse,
        bool affectSpecular,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1,
        int cookieMode = 0,
        NumericsVector4 cookieScaleOffset = default,
        NumericsVector3? rightLH = null,
        NumericsVector3? upLH = null,
        float lightDimmer = 1f,
        bool nonLightMappedOnly = false,
        int contactShadowIndex = -1)
    {
        dest[..DirectionalLightDataStrideHdrp17].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var computedRight, out var computedUp);
        var right = rightLH ?? computedRight;
        var up = upLH ?? computedUp;

        // Exact HDRP 17 DirectionalLightData layout (176 bytes, PackingRules.Exact):
        //   0: positionRWS (12), 12: lightLayers (4), 16: forward (12), 28: cookieMode (4),
        //  32: cookieScaleOffset (16), 48: right (12), 60: shadowIndex (4), 64: up (12),
        //  76: contactShadowIndex (4), 80: color (12), 92: contactShadowMask (4),
        //  96: shadowTint (12), 108: shadowDimmer (4), 112: volumetricShadowDimmer (4), 116: nonLightMappedOnly (4),
        // 120: minRoughness (4), 124: screenSpaceShadowIndex (4), 128: shadowMaskSelector (16),
        // 144: diffuseDimmer (4), 148: specularDimmer (4), 152: lightDimmer (4), 156: volumetricLightDimmer (4),
        // 160: penumbraTint (4), 164: isRayTracedContactShadow (4), 168: angularDiameter (4), 172: distanceFromCamera (4).
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        MemoryMarshal.Write(dest[16..], in forward);
        BinaryPrimitives.WriteInt32LittleEndian(dest[28..], cookieMode);
        MemoryMarshal.Write(dest[32..], in cookieScaleOffset);
        MemoryMarshal.Write(dest[48..], in right);
        BinaryPrimitives.WriteInt32LittleEndian(dest[60..], shadowIndex);
        MemoryMarshal.Write(dest[64..], in up);
        BinaryPrimitives.WriteInt32LittleEndian(dest[76..], contactShadowIndex);
        MemoryMarshal.Write(dest[80..], in linearColorIntensity);
        if (contactShadowIndex >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest[92..], 1u << (contactShadowIndex & 31));
        }
        MemoryMarshal.Write(dest[96..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[108..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[116..], nonLightMappedOnly ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[120..], 0.002f);
        BinaryPrimitives.WriteInt32LittleEndian(dest[124..], InvalidScreenSpaceShadowIndex);
        WriteShadowMaskSelector(dest[128..], shadowMaskChannel);
        BinaryPrimitives.WriteSingleLittleEndian(dest[144..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[148..], affectSpecular ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[152..], lightDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[160..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[172..], -1f);
    }

    internal static void WritePunctualLightData(
        Span<byte> dest,
        int lightType,
        NumericsVector3 positionRWS,
        NumericsVector3 forwardLH,
        NumericsVector3 linearColorIntensity,
        float range,
        uint lightLayers = 255u,
        float angleScale = 0f,
        float angleOffset = 1f,
        float rangeAttenuationScale = 0f,
        float rangeAttenuationBias = 1f,
        float radiusSq = 0f,
        bool affectDiffuse = true,
        bool affectSpecular = true,
        int shadowIndex = -1,
        NumericsVector3 shadowTintLinear = default,
        float shadowDimmer = 0f,
        float penumbraTint = 0f,
        int shadowMaskChannel = -1,
        float lightDimmer = 1f,
        NumericsVector3? rightLH = null,
        NumericsVector3? upLH = null,
        NumericsVector4? size = null,
        int cookieMode = 0,
        NumericsVector4 cookieScaleOffset = default,
        float iesCut = 1f,
        float boxLightSafeExtent = 1f,
        bool nonLightMappedOnly = false,
        int contactShadowIndex = -1)
    {
        dest[..PunctualLightDataStride].Clear();
        ComputeLightBasis(forwardLH, out var forward, out var computedRight, out var computedUp);
        var right = rightLH ?? computedRight;
        var up = upLH ?? computedUp;
        float effectiveScale = rangeAttenuationScale > 0f
            ? rangeAttenuationScale
            : (range > 1e-6f ? MathF.Sqrt(MathF.Max(0f, rangeAttenuationBias)) / (range * range) : 0f);

        // Exact HDRP 12/14/17 LightData layout (224 bytes, PackingRules.Exact):
        //   0: positionRWS (12), 12: lightLayers (4), 16: lightDimmer (4), 20: volumetricLightDimmer (4),
        //  24: angleScale (4), 28: angleOffset (4), 32: forward (12), 44: iesCut (4), 48: lightType (4),
        //  52: right (12), 64: penumbraTint (4), 68: range (4), 72: cookieMode (4), 76: shadowIndex (4),
        //  80: up (12), 92: rangeAttenuationScale (4), 96: color (12), 108: rangeAttenuationBias (4),
        // 112: cookieScaleOffset (16), 128: shadowTint (12), 140: shadowDimmer (4),
        // 144: volumetricShadowDimmer (4), 148: nonLightMappedOnly (4), 152: minRoughness (4),
        // 156: screenSpaceShadowIndex (4), 160: shadowMaskSelector (16),
        // 176: size (16; punctual x = radiusSq; area xy = width/height, z = cosBarnDoor, w = barnDoorLen),
        // 192: contactShadowMask (4), 196: diffuseDimmer (4), 200: specularDimmer (4),
        // 216: isRayTracedContactShadow (4), 220: boxLightSafeExtent (4).
        MemoryMarshal.Write(dest[0..], in positionRWS);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[12..], lightLayers);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..], lightDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[24..], angleScale);
        BinaryPrimitives.WriteSingleLittleEndian(dest[28..], angleOffset);
        MemoryMarshal.Write(dest[32..], in forward);
        BinaryPrimitives.WriteSingleLittleEndian(dest[44..], iesCut);
        BinaryPrimitives.WriteInt32LittleEndian(dest[48..], lightType);
        MemoryMarshal.Write(dest[52..], in right);
        BinaryPrimitives.WriteSingleLittleEndian(dest[64..], penumbraTint);
        BinaryPrimitives.WriteSingleLittleEndian(dest[68..], range);
        BinaryPrimitives.WriteInt32LittleEndian(dest[72..], cookieMode);
        BinaryPrimitives.WriteInt32LittleEndian(dest[76..], shadowIndex);
        MemoryMarshal.Write(dest[80..], in up);
        BinaryPrimitives.WriteSingleLittleEndian(dest[92..], effectiveScale);
        MemoryMarshal.Write(dest[96..], in linearColorIntensity);
        BinaryPrimitives.WriteSingleLittleEndian(dest[108..], rangeAttenuationBias);
        MemoryMarshal.Write(dest[112..], in cookieScaleOffset);
        MemoryMarshal.Write(dest[128..], in shadowTintLinear);
        BinaryPrimitives.WriteSingleLittleEndian(dest[140..], shadowDimmer);
        BinaryPrimitives.WriteSingleLittleEndian(dest[148..], nonLightMappedOnly ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[152..], 0.002f);
        WriteShadowMaskSelector(dest[160..], shadowMaskChannel);
        if (size.HasValue)
        {
            var packedSize = size.Value;
            MemoryMarshal.Write(dest[176..], in packedSize);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest[176..], radiusSq);
        }
        if (contactShadowIndex >= 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dest[192..], 1u << (contactShadowIndex & 31));
        }
        BinaryPrimitives.WriteSingleLittleEndian(dest[196..], affectDiffuse ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[200..], affectSpecular ? 1f : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dest[220..], boxLightSafeExtent);
    }

    internal static void WriteDirectionalShadowData(
        Span<byte> dest,
        ReadOnlySpan<NumericsVector4> sphereCascades,
        NumericsVector3 cascadeDirection,
        int cascadeCount,
        NumericsVector4 cascadeBorders,
        float fadeScale = 0f,
        float fadeBias = 0f)
    {
        bool isHdrp14OrNewer = dest.Length >= DirectionalShadowDataStrideHdrp14;
        dest[..(isHdrp14OrNewer ? DirectionalShadowDataStrideHdrp14 : DirectionalShadowDataStrideHdrp12)].Clear();

        // Exact HDRP HDDirectionalShadowData layout (96B in HDRP 12; 104B in HDRP 14/17):
        //    0..63: sphereCascades[4] (centerRWS.xyz, radiusSq)
        //   64..75: cascadeDirection (light forward)
        //   76..79: cascadeCount (stored as float, ftoi'd in shader)
        //   80..95: cascadeBorders (cascadeShadowBorder0..3)
        //   96..99: fadeScale (HDRP 14/17)
        // 100..103: fadeBias  (HDRP 14/17)
        int count = Math.Min(4, sphereCascades.Length);
        for (int i = 0; i < count; i++)
        {
            var sphere = sphereCascades[i];
            MemoryMarshal.Write(dest[(i * 16)..], in sphere);
        }
        MemoryMarshal.Write(dest[64..], in cascadeDirection);
        BinaryPrimitives.WriteSingleLittleEndian(dest[76..], Math.Clamp(cascadeCount, 0, 4));
        MemoryMarshal.Write(dest[80..], in cascadeBorders);
        if (isHdrp14OrNewer)
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest[96..], fadeScale);
            BinaryPrimitives.WriteSingleLittleEndian(dest[100..], fadeBias);
        }
    }

    internal static void WriteHdShadowData(
        Span<byte> dest,
        NumericsVector3 rotRow0,
        NumericsVector3 rotRow1,
        NumericsVector3 rotRow2,
        NumericsVector3 pos,
        NumericsVector4 proj,
        NumericsVector2 atlasOffset,
        float worldTexelSize,
        float normalBias,
        NumericsVector2 shadowMapSize,
        NumericsVector3 cacheTranslationDelta = default,
        float isInCachedAtlas = 0f,
        NumericsVector4 zBufferParam = default,
        Matrix shadowToWorld = default,
        NumericsVector4 shadowFilterParams0 = default,
        NumericsVector4 dirLightPCSSParams0 = default,
        NumericsVector4 dirLightPCSSParams1 = default)
    {
        bool isHdrp17 = dest.Length >= HdShadowDataStrideHdrp17;
        dest[..(isHdrp17 ? HdShadowDataStrideHdrp17 : HdShadowDataStride)].Clear();

        // Exact HDRP HDShadowData layout (208B in HDRP 12/14; 240B in HDRP 17):
        //    0..35: row-major float3x3 rot (row0 @0, row1 @12, row2 @24)
        //   36..47: float3 pos (ortho: view translation; perspective: camera-relative light world pos)
        //   48..63: float4 proj (P00, P11, P22, P23; proj.y opposite D3D11 RT M22 sign)
        //   64..71: float2 atlasOffset (normalized UV tile origin)
        //   72..75: float worldTexelSize
        //   76..79: float normalBias
        //   80..95: float4 zBufferParam
        //  96..103: float2 shadowMapSize (tile size in texels)
        // 104..111: reserved padding for 16-byte alignment
        // 112..127: float4 shadowFilterParams0
        // HDRP 12/14 (208B): 128..139 cacheTranslationDelta, 140..143 isInCachedAtlas, 144..207 shadowToWorld
        // HDRP 17    (240B): 128..143 dirLightPCSSParams0, 144..159 dirLightPCSSParams1,
        //                    160..171 cacheTranslationDelta, 172..175 isInCachedAtlas, 176..239 shadowToWorld
        MemoryMarshal.Write(dest[0..], in rotRow0);
        MemoryMarshal.Write(dest[12..], in rotRow1);
        MemoryMarshal.Write(dest[24..], in rotRow2);
        MemoryMarshal.Write(dest[36..], in pos);
        MemoryMarshal.Write(dest[48..], in proj);
        MemoryMarshal.Write(dest[64..], in atlasOffset);
        BinaryPrimitives.WriteSingleLittleEndian(dest[72..], worldTexelSize);
        BinaryPrimitives.WriteSingleLittleEndian(dest[76..], normalBias);
        MemoryMarshal.Write(dest[80..], in zBufferParam);
        MemoryMarshal.Write(dest[96..], in shadowMapSize);
        MemoryMarshal.Write(dest[112..], in shadowFilterParams0);
        if (isHdrp17)
        {
            MemoryMarshal.Write(dest[128..], in dirLightPCSSParams0);
            MemoryMarshal.Write(dest[144..], in dirLightPCSSParams1);
            MemoryMarshal.Write(dest[160..], in cacheTranslationDelta);
            BinaryPrimitives.WriteSingleLittleEndian(dest[172..], isInCachedAtlas);
            MemoryMarshal.Write(dest[176..], in shadowToWorld);
        }
        else
        {
            MemoryMarshal.Write(dest[128..], in cacheTranslationDelta);
            BinaryPrimitives.WriteSingleLittleEndian(dest[140..], isInCachedAtlas);
            MemoryMarshal.Write(dest[144..], in shadowToWorld);
        }
    }

    private static void ComputeLightBasis(NumericsVector3 forwardLH, out NumericsVector3 forward, out NumericsVector3 right, out NumericsVector3 up)
    {
        float lenSq = forwardLH.LengthSquared();
        forward = lenSq > 1e-12f ? forwardLH / MathF.Sqrt(lenSq) : new NumericsVector3(0f, -1f, 0f);
        var refUp = MathF.Abs(forward.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitZ;
        right = NumericsVector3.Normalize(NumericsVector3.Cross(refUp, forward));
        up = NumericsVector3.Normalize(NumericsVector3.Cross(forward, right));
    }

    private static void WriteShadowMaskSelector(Span<byte> dest, int shadowMaskChannel)
    {
        if ((uint)shadowMaskChannel < 4u)
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest[(shadowMaskChannel * 4)..], 1f);
        }
        else
        {
            BinaryPrimitives.WriteSingleLittleEndian(dest, -1f);
        }
    }

    public IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> CreateStructuredBuffers(
        IReadOnlyList<ShaderPreviewLight> lights, int renderSize)
    {
        var buffers = new Dictionary<string, ShaderPreviewStructuredBufferData>(EmptyForwardStructuredBuffers, StringComparer.Ordinal);
        int count = Math.Max(1, lights.Count);
        var dirBytes = new byte[count * DirectionalLightDataStride];
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            WriteDirectionalLightData(
                dirBytes.AsSpan(i * DirectionalLightDataStride, DirectionalLightDataStride),
                forwardLH: -l.Direction,
                linearColorIntensity: l.Color,
                lightLayers: 255u,
                affectDiffuse: true,
                affectSpecular: true);
        }
        buffers["_DirectionalLightDatas"] = new(DirectionalLightDataStride, dirBytes);
        return new ReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>(buffers);
    }

    public bool TryResolveMatrix(string name, int arraySize, int element, in PipelineUniformContext ctx, out Matrix value)
    {
        value = default;
        if (arraySize != 1)
        {
            if ((name is "_PlanarCaptureVP" or "_PlanarCaptureVPWL" && arraySize == 16 && (uint)element < 16u)
                || (name == "_Env2DCaptureVP" && arraySize == 32 && (uint)element < 32u))
            {
                value = Matrix.Identity;
                return true;
            }
            return false;
        }
        // HDRP's vertex shader subtracts the absolute camera position from unity_ObjectToWorld itself.
        var view = HdrpDeferredLighting.RelativeView(ctx.View);
        switch (name)
        {
            case "_ViewMatrix":
            case "_CameraViewMatrix": value = view; return true;
            case "_InvViewMatrix": return Matrix.Invert(view, out value);
            case "_ProjMatrix": value = ctx.Projection; return true;
            case "_InvProjMatrix": return Matrix.Invert(ctx.Projection, out value);
            case "_ViewProjMatrix":
            case "_CameraViewProjMatrix": value = view * ctx.Projection; return true;
            case "_NonJitteredViewProjMatrix":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value)) return true;
                value = view * ctx.Projection;
                return true;
            case "unity_MatrixPrevVP":
            case "_PrevViewProjMatrix":
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue(name, out value)
                    || ctx.Draw.Matrices.TryGetValue("unity_MatrixPrevVP", out value)
                    || ctx.Draw.Matrices.TryGetValue("_PrevViewProjMatrix", out value)))
                {
                    return true;
                }
                value = view * ctx.Projection;
                return true;
            case "_InvViewProjMatrix": return Matrix.Invert(view * ctx.Projection, out value);
            case "_NonJitteredInvViewProjMatrix":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value)) return true;
                return Matrix.Invert(view * ctx.Projection, out value);
            case "_PrevInvViewProjMatrix":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value)) return true;
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue("unity_MatrixPrevVP", out var prevVp)
                    || ctx.Draw.Matrices.TryGetValue("_PrevViewProjMatrix", out prevVp)))
                {
                    return Matrix.Invert(prevVp, out value);
                }
                return Matrix.Invert(view * ctx.Projection, out value);
            case "unity_MatrixPreviousM":
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue(name, out value)
                    || ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out value)))
                {
                    return true;
                }
                value = Matrix.Identity;
                return true;
            case "unity_MatrixPreviousMI":
                if (ctx.Draw.Matrices != null && (ctx.Draw.Matrices.TryGetValue(name, out value)
                    || ctx.Draw.Matrices.TryGetValue("unity_WorldToObject", out value)))
                {
                    return true;
                }
                value = Matrix.Identity;
                return true;
            case "_UnderWaterSurfaceTransform_Inverse":
                if (ctx.Draw.Matrices != null && ctx.Draw.Matrices.TryGetValue(name, out value)) return true;
                value = Matrix.Identity;
                return true;
            case "glstate_matrix_transpose_modelview0":
            case "unity_MatrixT_MV":
            {
                var model = ctx.Draw.Matrices != null
                    && (ctx.Draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                        || ctx.Draw.Matrices.TryGetValue("_Object2World", out m))
                    ? m
                    : Matrix.Identity;
                value = Matrix.Transpose(model * view);
                return true;
            }
            case NormalToWorldUniform: value = Matrix.Identity; return true;
            default: return false;
        }
    }

    public bool TryResolveVector(string name, int arraySize, int element, in PipelineUniformContext ctx, out NumericsVector4 value)
    {
        value = default;
        if (arraySize != 1)
        {
            if (name is "_FrustumPlanes" or "_ShadowFrustumPlanes" && arraySize == 6 && (uint)element < 6u)
            {
                var vp = HdrpDeferredLighting.RelativeView(ctx.View) * ctx.Projection;
                value = ExtractFrustumPlane(in vp, element, ctx.Projection.M33 >= 0f && ctx.Projection.M43 > 0f);
                return true;
            }
            if (arraySize == 16 && (uint)element < 16u)
            {
                switch (name)
                {
                    case "_ShapeParamsAndMaxScatterDists":
                        value = NeutralDiffusionShapeParamsAndMaxScatterDist;
                        return true;
                    case "_TransmissionTintsAndFresnel0":
                        value = NeutralDiffusionTransmissionTintAndFresnel0;
                        return true;
                    case "_WorldScalesAndFilterRadiiAndThicknessRemaps":
                        value = NeutralDiffusionWorldScaleAndThicknessRemap;
                        return true;
                    case "_DualLobeAndDiffusePower":
                        value = NeutralDiffusionDualLobeAndDiffusePower;
                        return true;
                    case "_DiffusionProfileHashTable":
                    case "_BorderAttenuationColor":
                    case "_PlanarScaleOffset":
                    case "_PlanarScaleOffsetWL":
                        return true;
                }
            }
            if (name == "_ProbeVolumeAmbientProbeFallbackPackedCoeffs" && arraySize == 7 && (uint)element < 7u)
            {
                return true;
            }
            if ((name is "_CubeScaleOffset" or "_CubeScaleOffsetWL" && arraySize == 128 && (uint)element < 128u)
                || (name is "_Env2DCaptureForward" or "_Env2DAtlasScaleOffset" && arraySize == 32 && (uint)element < 32u))
            {
                return true;
            }
            return false;
        }
        switch (name)
        {
            // A standalone material is on the default layer. Scene draws overwrite this with their renderer mask.
            case "unity_RenderingLayer": value = new(BitConverter.UInt32BitsToSingle(1), 0, 0, 0); return true;
            case DecalLayerMaskFromDecalUniform: value = new(AllDecalLayersMaskFloat, 0, 0, 0); return true;
            case "unity_LODFade": value = NumericsVector4.One; return true;
            case "_ShadowBias": return true;
            case "_LightDirection": value = new(ctx.Draw.Light.Direction, 0); return true;
            case "_ProjectionParams":
            {
                var proj = ctx.Projection;
                var (projNear, projFar) = ShaderPreviewRenderer.ResolveProjectionNearFar(in proj);
                value = new(-1f, projNear, projFar, 1f / MathF.Max(projFar, 1e-5f));
                return true;
            }
            case "_InvProjParams": value = ComputeInvProjParams(ctx.Projection); return true;
            case "_ProbeExposureScale": value = NumericsVector4.One; return true;
            case "unity_LightmapST":
            case "unity_DynamicLightmapST":
            case "unity_Lightmap_HDR":
            case "_ScreenCoordScaleBias":
            case "_CookieAtlasData":
            case "_PlanarAtlasData":
            case "_ReflectionAtlasCubeData":
            case "_ReflectionAtlasPlanarData": value = new(1, 1, 0, 0); return true;
            case "unity_MotionVectorsParams": return true;
            case "_WorldSpaceCameraPos_Internal": value = new(ctx.Eye, 1); return true;
            case "_ViewForward": value = HdrpDeferredLighting.ViewForward(ctx.View, ctx.Projection); return true;
            case "unity_OrthoParams": value = PipelineUniformContext.OrthographicParameters(ctx.Projection); return true;
            case "_ScreenSize":
            case "_PostProcessScreenSize":
            case "_CoarseStencilBufferSize": value = new(ctx.Width, ctx.Height, 1f / ctx.Width, 1f / ctx.Height); return true;
            case "_RTHandleScale":
            case "_RTHandleScaleHistory":
            case "_RTHandlePostProcessScale":
            case "_RTHandlePostProcessScaleHistory":
            case "_DynamicResolutionFullscreenScale":
            case "_ScreenSizeOverride":
            case "_ColorPyramidUvScaleAndLimitCurrentFrame":
            case "_ColorPyramidUvScaleAndLimitPrevFrame":
            case "_GlobalMipBiasPow2":
            case "_DeExposureMultiplier":
            case "_OffScreenDownsampleFactor":
            case "_GlobalTessellationFactorMultiplier":
            case "_IndirectDiffuseLightingMultiplier":
            case "_ReflectionLightingMultiplier":
            case "_DirectionalTransmissionMultiplier":
            case "_SpecularOcclusionBlend":
            case "_VBufferViewportSize":
            case "_VBufferLightingViewportScale":
            case "_VBufferLightingViewportLimit":
            case "_VBufferSliceCount":
            case "_VBufferRcpSliceCount":
            case "_VBufferRcpInstancedViewCount":
            case "_VBufferLastSliceDist":
            case "_ShadowAtlasSize":
            case "_CascadeShadowAtlasSize":
            case "_AreaShadowAtlasSize":
            case "_CachedShadowAtlasSize":
            case "_CachedAreaShadowAtlasSize":
            case "_CookieAtlasSize":
            case "g_fClustScale":
            case "_XRViewCount":
            case "_HorizonTint":
            case "_ZenithTint":
            case "_IntensityMultiplier":
            case "_ColorSaturation":
            case "_AlphaSaturation":
            case "_AlphaMultiplier":
            case "_VolumetricCloudsShadowScale":
            case "_VolumetricCloudsFallBackValue":
            case "_UnderWaterCausticsTilingFactor":
            case "_UnderWaterCausticsRegionSize":
            case "_PoolDim_MinBrickSize":
            case "_RcpPoolDim_XY":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = NumericsVector4.One;
                return true;
            case "_CelestialLightExposure":
            case "_ProbeVolumeAtlasResolutionAndSliceCount":
            case "_ProbeVolumeAtlasResolutionAndSliceCountInverse":
            case "_ProbeVolumeAtlasOctahedralDepthResolutionAndInverse": value = NumericsVector4.One; return true;
            case "_DecalAtlasResolution": value = new(1, 1, 0, 0); return true;
            case "_BoundsSS": value = new(0f, 0f, -1f, 1f); return true;
            case "_UpDirectionY": value = new(1f, 0f, 0f, 0f); return true;
            case "_UnderWaterSurfaceIndex":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new(-1f, 0f, 0f, 0f);
                return true;
            case "_TimeParameters":
            case "_LastTimeParameters": value = new(ctx.Time, MathF.Sin(ctx.Time), MathF.Cos(ctx.Time), 0); return true;
            case "_IndirectDiffuseLightingLayers":
            case "_ReflectionLightingLayers":
            case "_DirectionalLightLayerMask":
            case "_ProbeVolumeLayerMask": value = new(255, 0, 0, 0); return true;
            case "_DirectionalLightCount":
            case "_WorldDirectionalLightCount": value = new(ctx.Scene.Lights.Count, 0, 0, 0); return true;
            case "_DirectionalShadowIndex": value = new(-1, 0, 0, 0); return true;
            case "_HdrpGeneration":
                value = new(ctx.Scene.HdrpSettings is { HdrpGeneration: > 0 } hs ? hs.HdrpGeneration : 14, 0, 0, 0);
                return true;
            case "_EnableLightLayers":
            case "_EnableRenderingLayers": value = ctx.Scene.HdrpSettings is { LightLayers: true } ? new(1, 0, 0, 0) : default; return true;
            case "_DiffusionProfileCount": value = new(1, 0, 0, 0); return true;
            case "_NumTileFtplX": value = new((ctx.Width + 15) / 16, 0, 0, 0); return true;
            case "_NumTileFtplY": value = new((ctx.Height + 15) / 16, 0, 0, 0); return true;
            case "_NumTileClusteredX": value = new((ctx.Width + 31) / 32, 0, 0, 0); return true;
            case "_NumTileClusteredY": value = new((ctx.Height + 31) / 32, 0, 0, 0); return true;
            case "g_fClustBase": value = new(2f, 0, 0, 0); return true;
            case "g_fNearPlane":
            {
                var proj = ctx.Projection;
                var (projNear, _) = ShaderPreviewRenderer.ResolveProjectionNearFar(in proj);
                value = new(projNear, 0, 0, 0);
                return true;
            }
            case "g_fFarPlane":
            {
                var proj = ctx.Projection;
                var (_, projFar) = ShaderPreviewRenderer.ResolveProjectionNearFar(in proj);
                value = new(projFar, 0, 0, 0);
                return true;
            }
            case "g_iLog2NumClusters": value = new(5, 0, 0, 0); return true;
            case "_PlanetaryRadius": value = new(6378100f, 0, 0, 0); return true;
            case "_RcpPlanetaryRadius": value = new(1f / 6378100f, 0, 0, 0); return true;
            case "_AtmosphericDepth": value = new(100000f, 0, 0, 0); return true;
            case "_RcpAtmosphericDepth": value = new(1f / 100000f, 0, 0, 0); return true;
            case "_AtmosphericRadius": value = new(6478100f, 0, 0, 0); return true;
            case "_AerosolAnisotropy": value = new(0.8f, 0, 0, 0); return true;
            case "_AirDensityFalloff": value = new(1f / 8000f, 0, 0, 0); return true;
            case "_AirScaleHeight": value = new(8000f, 0, 0, 0); return true;
            case "_AerosolDensityFalloff": value = new(1f / 1200f, 0, 0, 0); return true;
            case "_AerosolScaleHeight": value = new(1200f, 0, 0, 0); return true;
            case "_PlanetCenterPosition": value = new(0, -6378100f, 0, 0); return true;
            case "_PlanetCenterRadius": value = new(0, -6378100f, 0, 6378100f); return true;
            case "_PlanetUpAltitude": value = new(0, 1f, 0, 0); return true;
            case "_GroundAlbedo_PlanetRadius": value = new(0, 0, 0, 6378100f); return true;
            case "_OzoneScaleOffset": value = new(2f / 30000f, -2f * 10000f / 30000f - 1f, 0f, 0f); return true;
            case "_OzoneLayerStart": value = new(6388100f, 0f, 0f, 0f); return true;
            case "_OzoneLayerEnd": value = new(6418100f, 0f, 0f, 0f); return true;
            case "_MinLoadedCellInEntries_IndirectionEntryDim":
            case "_MaxLoadedCellInEntries_RcpIndirectionEntryDim":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new(0f, 0f, 0f, 1f);
                return true;
            case "_EntryCount_X_XY_LeakReduction":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                value = new(1f, 1f, 1f, 0f);
                return true;
            case "_EnableProbeVolumes":
            case "_ProbeVolumeCount":
            case "_TaaFrameInfo":
            case "_TaaJitterStrength":
            case "_PrevCamPosRWS_Internal":
            case "_EnableWater":
            case "_WaterAmbientProbe":
            case "_UnderWaterScatteringExtinction":
            case "_UnderWaterUpHeight":
            case "_UnderWaterCausticsIntensity":
            case "_UnderWaterCausticsPlaneBlendDistance":
            case "_UnderWaterCausticsMaxLOD":
            case "_UnderWaterCausticsShadowIntensity":
            case "_WaterFoamParameters":
            case "_WaterWaveParameters":
            case "_WaterRefractionParameters":
            case "_MinEntryPos_Noise":
            case "_Biases_NormalizationClamp":
            case "_FrameIndex_Weights":
                if (ctx.Draw.TryGetVector(name, 1, 0, out value) || ctx.Scene.Values.TryGetValue(name, out value))
                {
                    return true;
                }
                return true;
            case "_EnableRecursiveRayTracing":
            case "_IndirectDiffuseMode":
            case "_GlobalMipBias":
            case "_OffScreenRendering":
            case "_ReflectionsMode":
            case "_ReplaceDiffuseForIndirect":
            case "_EnableDecals":
            case "_EnableDecalLayers":
            case "_DecalCount":
            case "_FogEnabled":
            case "_PBRFogEnabled":
            case "_EnableVolumetricFog":
            case "_MaxFogDistance":
            case "_FogColor":
            case "_FogColorMode":
            case "_MipFogParameters":
            case "_HeightFogBaseScattering":
            case "_HeightFogBaseExtinction":
            case "_HeightFogBaseHeight":
            case "_GlobalFogAnisotropy":
            case "_VolumetricFilteringEnabled":
            case "_HeightFogExponents":
            case "_FogDirectionalOnly":
            case "_FogGIDimmer":
            case "_VBufferDistanceEncodingParams":
            case "_VBufferDistanceDecodingParams":
            case "_PunctualLightCount":
            case "_AreaLightCount":
            case "_EnvLightCount":
            case "_WorldPunctualLightCount":
            case "_WorldAreaLightCount":
            case "_WorldEnvLightCount":
            case "_EnvLightSkyEnabled":
            case "_CascadeShadowCount":
            case "_EnableSkyReflection":
            case "_EnableSSRefraction":
            case "_SSRefractionInvScreenWeightDistance":
            case "_ColorPyramidLodCount":
            case "_ContactShadowOpacity":
            case "_AmbientOcclusionParam":
            case "_MicroShadowOpacity":
            case "_SlopeScaleDepthBias":
            case "g_isLogBaseBufferEnabled":
            case "_EnvSliceSize":
            case "_EnableSubsurfaceScattering":
            case "_TexturingModeFlags":
            case "_TransmissionFlags":
            case "_FrameCount":
            case "_EnableRayTracedReflections":
            case "_RaytracingFrameIndex":
            case "_TransparentCameraOnlyMotionVectors":
            case "_AerosolPhasePartConstant":
            case "_AirSeaLevelExtinction":
            case "_AirSeaLevelScattering":
            case "_AerosolSeaLevelScattering":
            case "_GroundAlbedo":
            case "_AerosolSeaLevelExtinction":
            case "_HorizonZenithShiftPower":
            case "_HorizonZenithShiftScale":
            case "_OzoneSeaLevelExtinction":
            case "_CelestialLightCount":
            case "_CelestialBodyCount":
            case "_VolumetricCloudsBottomAltitude":
            case "_UpDirectionX":
            case "_BufferStride":
            case "_CustomOutputForCustomPass":
            case "_PreRefractionPass":
            case "_SpecularFade":
            case "_EnableComputeThickness":
            case "_RayTracingCheckerIndex":
            case "_VolumetricCloudsShadowOriginToggle":
            case "_Offset_LayerCount":
            case "_ContactShadowDirectionalOnly":
            case "_ContactShadowHalfResolution":
            case "_GlobalPadding0":
            case "_GlobalPadding1":
            case "_ProbeVolumeLeakMitigationMode":
            case "_ProbeVolumeBilateralFilterWeightMin":
            case "_ProbeVolumeBilateralFilterWeight":
            case "_Pad0":
            case "_Pad1":
            case "_Pad2":
            case "_Pad4":
            case "_Pad5":
            case "_Pad7":
            case "_Pad9":
            case "_UnusedPadding0":
            case "_UnusedPadding1":
            case "_UnusedPadding2": return true;
            default: return false;
        }
    }

    private static NumericsVector4 ComputeInvProjParams(in Matrix proj)
    {
        if (MathF.Abs(proj.M11) < 1e-8f || MathF.Abs(proj.M22) < 1e-8f || MathF.Abs(proj.M43) < 1e-8f)
        {
            return new NumericsVector4(0f, 0f, 1f, 0f);
        }
        float invP23 = 1f / proj.M43;
        float x = (proj.M13 / proj.M11) * invP23;
        float y = (proj.M23 / proj.M22) * invP23;
        float z = invP23;
        float w = proj.M33 * invP23;
        return new NumericsVector4(x * 2f, y * 2f, z, w - x - y);
    }

    private static NumericsVector4 ExtractFrustumPlane(in Matrix vp, int index, bool reversedZ)
    {
        var col0 = new NumericsVector4(vp.M11, vp.M21, vp.M31, vp.M41);
        var col1 = new NumericsVector4(vp.M12, vp.M22, vp.M32, vp.M42);
        var col2 = new NumericsVector4(vp.M13, vp.M23, vp.M33, vp.M43);
        var col3 = new NumericsVector4(vp.M14, vp.M24, vp.M34, vp.M44);

        var plane = index switch
        {
            0 => col3 + col0,                    // Left
            1 => col3 - col0,                    // Right
            2 => col3 + col1,                    // Bottom
            3 => col3 - col1,                    // Top
            4 => reversedZ ? col3 - col2 : col2, // Near
            5 => reversedZ ? col2 : col3 - col2, // Far
            _ => default
        };
        float len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-8f ? plane / len : default;
    }

    public IReadOnlyList<ShaderPreviewOperation> PostProcessOperations(ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader, IReadOnlyList<ShaderPreviewOperation> operations, IReadOnlyList<ShaderPreviewLight> lights,
        Dictionary<string, NumericsVector4> values, Dictionary<string, ShaderPreviewTexture> textures, int renderSize)
    {
        var resolved = HdrpDeferredLighting.AddResolve(operations, lights[0], renderSize);
        List<ShaderPreviewOperation>? rewritten = null;
        for (int i = 0; i < resolved.Count; i++)
        {
            if (resolved[i] is ShaderPreviewDraw draw && TryBuildStrideAdaptedBuffers(draw, lights, out var adapted))
            {
                if (rewritten == null)
                {
                    rewritten = new List<ShaderPreviewOperation>(resolved.Count);
                    for (int k = 0; k < i; k++) rewritten.Add(resolved[k]);
                }
                rewritten.Add(draw with { StructuredBuffers = adapted });
            }
            else if (rewritten != null)
            {
                rewritten.Add(resolved[i]);
            }
        }
        return rewritten ?? resolved;
    }

    private static bool TryBuildStrideAdaptedBuffers(
        ShaderPreviewDraw draw,
        IReadOnlyList<ShaderPreviewLight> lights,
        out IReadOnlyDictionary<string, ShaderPreviewStructuredBufferData> adapted)
    {
        Dictionary<string, ShaderPreviewStructuredBufferData>? updated = null;
        foreach (var stage in draw.Pass.Stages)
        {
            foreach (var binding in stage.StructuredBuffers)
            {
                if (binding.Name == "_DirectionalLightDatas"
                    && TryReadDxbcStructuredStride(stage.Bytecode, binding.Slot, out int dirStride)
                    && (dirStride == DirectionalLightDataStrideHdrp17 || dirStride == DirectionalLightDataStrideHdrp10))
                {
                    updated ??= draw.StructuredBuffers != null
                        ? new Dictionary<string, ShaderPreviewStructuredBufferData>(draw.StructuredBuffers, StringComparer.Ordinal)
                        : new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
                    int count = Math.Max(1, lights.Count);
                    var dirBytes = new byte[count * dirStride];
                    for (int i = 0; i < lights.Count; i++)
                    {
                        var l = lights[i];
                        WriteDirectionalLightData(
                            dirBytes.AsSpan(i * dirStride, dirStride),
                            forwardLH: -l.Direction,
                            linearColorIntensity: l.Color,
                            lightLayers: 255u,
                            affectDiffuse: true,
                            affectSpecular: true);
                    }
                    updated["_DirectionalLightDatas"] = new(dirStride, dirBytes);
                }
                else if (binding.Name == "_EnvLightDatas"
                    && TryReadDxbcStructuredStride(stage.Bytecode, binding.Slot, out int envStride)
                    && envStride == EnvLightDataStrideHdrp10)
                {
                    updated ??= draw.StructuredBuffers != null
                        ? new Dictionary<string, ShaderPreviewStructuredBufferData>(draw.StructuredBuffers, StringComparer.Ordinal)
                        : new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
                    updated["_EnvLightDatas"] = new(EnvLightDataStrideHdrp10, new byte[EnvLightDataStrideHdrp10]);
                }
                else if (binding.Name == "_HDDirectionalShadowData"
                    && TryReadDxbcStructuredStride(stage.Bytecode, binding.Slot, out int dirShadowStride)
                    && dirShadowStride == DirectionalShadowDataStrideHdrp14)
                {
                    updated ??= draw.StructuredBuffers != null
                        ? new Dictionary<string, ShaderPreviewStructuredBufferData>(draw.StructuredBuffers, StringComparer.Ordinal)
                        : new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
                    updated["_HDDirectionalShadowData"] = new(DirectionalShadowDataStrideHdrp14, new byte[DirectionalShadowDataStrideHdrp14]);
                }
                else if (binding.Name == "_HDShadowDatas"
                    && TryReadDxbcStructuredStride(stage.Bytecode, binding.Slot, out int shadowStride)
                    && shadowStride == HdShadowDataStrideHdrp17)
                {
                    updated ??= draw.StructuredBuffers != null
                        ? new Dictionary<string, ShaderPreviewStructuredBufferData>(draw.StructuredBuffers, StringComparer.Ordinal)
                        : new Dictionary<string, ShaderPreviewStructuredBufferData>(StringComparer.Ordinal);
                    updated["_HDShadowDatas"] = new(HdShadowDataStrideHdrp17, new byte[HdShadowDataStrideHdrp17]);
                }
            }
        }

        if (updated != null)
        {
            adapted = new ReadOnlyDictionary<string, ShaderPreviewStructuredBufferData>(updated);
            return true;
        }

        adapted = default!;
        return false;
    }

    internal static bool TryReadDxbcStructuredStride(byte[] bytecode, int targetSlot, out int stride) =>
        DxbcBytecodeInspector.TryReadStructuredBufferStride(bytecode, targetSlot, out stride);
}
