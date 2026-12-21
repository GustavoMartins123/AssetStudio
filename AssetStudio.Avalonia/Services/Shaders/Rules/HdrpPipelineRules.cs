using System;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// High Definition Render Pipeline (HDRP 7-17 / Unity 6) rules: detection signatures,
/// generation/stride mapping, strict keyword policy, and pass constraints.
/// </summary>
internal static class HdrpPipelineRules
{
    internal const bool AllowRelaxedKeywordMatching = false;
    internal const bool AllowSoftUniformFallbacks = false;

    internal static bool IsHdrpPipelineTag(string trimmedTag) =>
        trimmedTag.Equals("HDRenderPipeline", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHdrpProjectHint(string trimmedLabel) =>
        trimmedLabel.Equals("HDRP", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("HDRP ", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("HDRP\u00B7", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.Equals("HDRenderPipeline", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHdrpLightMode(string lightMode) =>
        lightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("DepthForwardOnly", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("TransparentBackface", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHdrpShaderName(string? shaderName) =>
        !string.IsNullOrWhiteSpace(shaderName)
        && (ShaderConversionClassifier.IsHdrpShader(shaderName)
            || shaderName.StartsWith("Hidden/HDRP/", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Hidden/High Definition Render Pipeline/", StringComparison.OrdinalIgnoreCase));

    internal static bool IsHdrpBufferName(string name) => name is
        "ShaderVariablesGlobal" or
        "ShaderVariablesXR" or
        "ShaderVariablesLightList" or
        "ShaderVariablesDebugDisplay" or
        "ShaderVariablesMatrixDefsHDCamera" or
        "ShaderVariablesAtmosphericScattering";

    internal static bool IsHdrpParameterName(string name) => name is
        "_WorldSpaceCameraPos_Internal" or
        "_DeExposureMultiplier" or
        "_IndirectDiffuseMode" or
        "_EnableRecursiveRayTracing" or
        "_DirectionalLightCount" or
        "_PunctualLightCount" or
        "_EnvLightCount";

    internal static int DetectGenerationFromUnityVersion(int[]? unityVersion)
    {
        if (unityVersion is not { Length: > 0 } || unityVersion[0] <= 0)
        {
            return 14;
        }
        int major = unityVersion[0];
        int minor = unityVersion.Length > 1 ? unityVersion[1] : 0;
        if (major >= 6000) return 17;
        if (major >= 2022) return major == 2022 && minor < 2 ? 13 : 14;
        if (major == 2021) return 12;
        if (major == 2020) return minor < 2 ? 8 : 10;
        return 7;
    }

    internal static int DetectGenerationFromStructuredStrides(
        int directionalLightStride,
        int envLightStride = 0,
        int directionalShadowStride = 0,
        int hdShadowStride = 0)
    {
        if (directionalLightStride == HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10
            || envLightStride == HdrpRenderPipelineProvider.EnvLightDataStrideHdrp10)
        {
            return 10;
        }
        if (directionalLightStride == HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17
            || hdShadowStride == HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
        {
            return 17;
        }
        if (directionalShadowStride == HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
        {
            return 14;
        }
        if (directionalLightStride == HdrpRenderPipelineProvider.DirectionalLightDataStride)
        {
            return 12;
        }
        return 0;
    }

    internal static bool IsStrictControlledKeyword(string kw) =>
        kw is "DECALS_OFF" or "DECALS_3RT" or "DECALS_4RT" or "DECAL_SURFACE_GRADIENT"
            or "LIGHT_LAYERS" or "RENDERING_LAYERS"
            or "WRITE_DECAL_BUFFER" or "WRITE_NORMAL_BUFFER" or "WRITE_RENDERING_LAYER" or "WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"
            or "PROBE_VOLUMES_OFF" or "PROBE_VOLUMES_L1" or "PROBE_VOLUMES_L2"
            or "USE_CLUSTERED_LIGHTLIST" or "USE_FPTL_LIGHTLIST"
            or "SCREEN_SPACE_SHADOWS_OFF" or "SCREEN_SPACE_SHADOWS_ON" or "CONTACT_SHADOWS_OFF"
            or "SHADOW_LOW" or "SHADOW_MEDIUM" or "SHADOW_HIGH" or "SHADOW_VERY_HIGH"
            or "DIRECTIONAL_SHADOW_LOW" or "DIRECTIONAL_SHADOW_MEDIUM" or "DIRECTIONAL_SHADOW_HIGH"
            or "PUNCTUAL_SHADOW_LOW" or "PUNCTUAL_SHADOW_MEDIUM" or "PUNCTUAL_SHADOW_HIGH"
            or "AREA_SHADOW_MEDIUM" or "AREA_SHADOW_HIGH"
            or "LIGHTMAP_ON" or "DIRLIGHTMAP_COMBINED" or "DYNAMICLIGHTMAP_ON" or "SHADOWS_SHADOWMASK"
            or "INSTANCING_ON" or "LOD_FADE_CROSSFADE" or "DEBUG_DISPLAY"
            or "_SURFACE_TYPE_TRANSPARENT" or "_ALPHATEST_ON";

    internal static bool IsNonInstancedOrNonShadowPassMode(string lightMode) =>
        lightMode is "DBufferMesh" or "DBufferProjector" or "DistortionVectors";

    internal static bool RequiresDepthPrepassForEqualZTest(LegacyShaderPreviewPass colorPass) =>
        colorPass.State.ZTest == ShaderPreviewDepth.Equal;
}
