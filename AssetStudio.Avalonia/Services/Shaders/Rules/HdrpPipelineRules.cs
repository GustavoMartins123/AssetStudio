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
        || lightMode.Equals("TransparentBackface", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("TransparentDepthPrepass", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("TransparentDepthPostpass", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("DecalMeshForwardEmissive", StringComparison.OrdinalIgnoreCase);

    internal static bool IsHdrpCameraResourceInput(string name) =>
        name is "_ColorPyramidTexture"
            or "_CameraDepthTexture"
            or "_DepthTexture"
            or "_NormalBufferTexture"
            or "_CameraMotionVectorsTexture";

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
        if (major >= 7000) return 18;
        if (major >= 6000) return 17;
        if (major >= 2023) return 15;
        if (major == 2022) return minor < 2 ? 13 : 14;
        if (major == 2021) return 12;
        if (major == 2020) return minor < 2 ? 8 : 10;
        return 7;
    }

    internal static (int Major, int Minor) DetectDetailedGenerationFromUnityVersion(int[]? unityVersion)
    {
        if (unityVersion is not { Length: > 0 } || unityVersion[0] <= 0)
        {
            return (14, 0);
        }
        int major = unityVersion[0];
        int minor = unityVersion.Length > 1 ? unityVersion[1] : 0;
        if (major >= 7000) return (18, 0);
        if (major >= 6000)
        {
            if (minor >= 7) return (17, 7);
            if (minor >= 5) return (17, 5);
            if (minor >= 3) return (17, 3);
            if (minor >= 2) return (17, 2);
            if (minor >= 1) return (17, 1);
            return (17, 0);
        }
        if (major >= 2023) return (15, 0);
        if (major == 2022) return minor >= 2 ? (14, 0) : (13, 0);
        if (major == 2021) return minor >= 3 ? (12, 1) : (12, 0);
        if (major == 2020) return minor >= 2 ? (10, 0) : (8, 0);
        if (major == 2019)
        {
            if (minor >= 4) return (7, 7);
            if (minor >= 3) return (7, 0);
            return (6, 9);
        }
        return (5, 0);
    }

    internal static string DetectGenerationLabelFromUnityVersion(int[]? unityVersion)
    {
        var (major, minor) = DetectDetailedGenerationFromUnityVersion(unityVersion);
        return minor > 0 ? $"{major}.{minor}" : major.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
            or "_SURFACE_TYPE_TRANSPARENT" or "_ALPHATEST_ON"
            or "_MATERIAL_FEATURE_SPECULAR_COLOR" or "_MATERIAL_FEATURE_SUBSURFACE_SCATTERING"
            or "_MATERIAL_FEATURE_TRANSMISSION" or "_MATERIAL_FEATURE_ANISOTROPY"
            or "_MATERIAL_FEATURE_CLEAR_COAT" or "_MATERIAL_FEATURE_IRIDESCENCE"
            or "_MASKMAP" or "_DETAIL_MAP" or "_NORMALMAP" or "_NORMALMAP_TANGENT_SPACE"
            or "_EMISSIVE_COLOR_MAP" or "_DOUBLESIDED_ON"
            or "_BLENDMODE_ALPHA" or "_BLENDMODE_ADD" or "_BLENDMODE_PRE_MULTIPLY"
            or "_BLENDMODE_PRESERVE_SPECULAR_LIGHTING"
            or "_REFRACTION_PLANE" or "_REFRACTION_SPHERE" or "_REFRACTION_THIN";

    internal static bool IsNonInstancedOrNonShadowPassMode(string lightMode) =>
        lightMode is "DBufferMesh" or "DBufferProjector" or "DistortionVectors" or "DecalMeshForwardEmissive";

    internal static bool RequiresDepthPrepassForEqualZTest(LegacyShaderPreviewPass colorPass) =>
        colorPass.State.ZTest == ShaderPreviewDepth.Equal;
}
