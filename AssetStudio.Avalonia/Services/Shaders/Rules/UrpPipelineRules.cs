using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Universal Render Pipeline (URP 7-17 / Unity 6) rules: detection signatures, keyword policy,
/// camera texture classification, Forward+/Deferred/2D/Decal/DepthNormals/SSAO Scene 3D rules.
/// </summary>
internal static class UrpPipelineRules
{
    internal const string CameraOpaqueTexture = "_CameraOpaqueTexture";
    internal const string CameraColorTexture = "_CameraColorTexture";
    internal const string CameraDepthTexture = "_CameraDepthTexture";

    internal static readonly string[] UniversalColorModes =
    [
        "SRPDefaultUnlit",
        "Always",
        "UniversalForward",
        "UniversalForwardOnly"
    ];

    internal static readonly FrozenSet<string> SevereUnsupportedUniversalKeywordSet = new[]
    {
        "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "UNITY_SINGLE_PASS_STEREO",
        "DEBUG_DISPLAY", "EDITOR_VISUALIZATION"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> UnsupportedUniversalKeywordSet = new[]
    {
        "INSTANCING_ON", "DOTS_INSTANCING_ON", "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON", "UNITY_SINGLE_PASS_STEREO",
        "_FORWARD_PLUS", "_CLUSTER_LIGHT_LOOP", "_ADDITIONAL_LIGHTS_VERTEX",
        "PROBE_VOLUMES_L1", "PROBE_VOLUMES_L2",
        "_LIGHT_LAYERS", "_DBUFFER_MRT1", "_DBUFFER_MRT2", "_DBUFFER_MRT3",
        "_DECAL_LAYERS", "_SCREEN_SPACE_OCCLUSION",
        "_LIGHT_COOKIES", "_WRITE_RENDERING_LAYERS",
        "_SPOT", "_POINT",
        "_MAIN_LIGHT_SHADOWS", "_MAIN_LIGHT_SHADOWS_CASCADE", "_MAIN_LIGHT_SHADOWS_SCREEN",
        "_ADDITIONAL_LIGHT_SHADOWS", "_SHADOWS_SOFT", "_SHADOWS_SOFT_LOW", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_HIGH",
        "LIGHTMAP_SHADOW_MIXING", "SHADOWS_SHADOWMASK", "USE_LEGACY_LIGHTMAPS",
        "DEBUG_DISPLAY", "EDITOR_VISUALIZATION",
        "FOG_LINEAR", "FOG_EXP", "FOG_EXP2", "LOD_FADE_CROSSFADE",
        "EVALUATE_SH_MIXED", "EVALUATE_SH_VERTEX", "_RENDER_PASS_ENABLED",
        "_CASTING_PUNCTUAL_LIGHT_SHADOW",
        "_GBUFFER_NORMALS_OCT",
        "REFLECTION_PROBE_ROTATION", "REFLECTION_PROBE_BLENDING", "REFLECTION_PROBE_BOX_PROJECTION",
        "_REFLECTION_PROBE_BLENDING", "_REFLECTION_PROBE_BOX_PROJECTION", "_REFLECTION_PROBE_ATLAS"
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsSevereUnsupportedUniversalKeyword(string keyword) =>
        SevereUnsupportedUniversalKeywordSet.Contains(keyword);

    internal static bool IsDisfavoredUniversalKeyword(string keyword) =>
        UnsupportedUniversalKeywordSet.Contains(keyword)
        || RenderPipelineKeywordMatcher.IsDisfavoredRuntimeKeyword(keyword);

    internal static bool IsCameraDepthInput(string name) =>
        name is CameraDepthTexture or "_DepthTexture" or "_CameraDepthAttachment";

    internal static bool IsCameraColorInput(
        string name,
        IReadOnlyDictionary<string, UnityTexEnv> textureSlots,
        ShaderPreviewReader reader) =>
        name is CameraOpaqueTexture or CameraColorTexture or "_GrabTexture" or "_ColorPyramidTexture"
        || (!textureSlots.ContainsKey(name) && !reader.TextureDefaults.ContainsKey(name)
            && (name.Contains("Opaque", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Refraction", StringComparison.OrdinalIgnoreCase)
                || name.Contains("PlaneReflection", StringComparison.OrdinalIgnoreCase)));

    internal static bool IsUrpPipelineTag(string trimmedTag) =>
        trimmedTag.Equals("UniversalPipeline", StringComparison.OrdinalIgnoreCase)
        || LwrpPipelineRules.IsLwrpPipelineTag(trimmedTag);

    internal static bool IsUrpProjectHint(string trimmedLabel) =>
        trimmedLabel.Equals("URP", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("URP ", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.StartsWith("URP\u00B7", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.Equals("Universal", StringComparison.OrdinalIgnoreCase)
        || trimmedLabel.Equals("UniversalPipeline", StringComparison.OrdinalIgnoreCase)
        || LwrpPipelineRules.IsLwrpProjectHint(trimmedLabel);

    internal static bool IsUrpLightMode(string lightMode) =>
        lightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("UniversalGBuffer", StringComparison.OrdinalIgnoreCase)
        || LwrpPipelineRules.IsLwrpLightMode(lightMode)
        || lightMode.Equals("Universal2D", StringComparison.OrdinalIgnoreCase);

    internal static bool IsUrpShaderName(string? shaderName) =>
        !string.IsNullOrWhiteSpace(shaderName)
        && (ShaderConversionClassifier.IsUrpShader(shaderName)
            || shaderName.StartsWith("Hidden/Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase)
            || LwrpPipelineRules.IsLwrpShaderName(shaderName));

    internal static bool IsExclusiveUrpBufferName(string name) => name is
        "MainLightShadows" or
        "LightShadows" or
        "AdditionalLights" or
        "ForwardPlus";

    internal static bool IsExclusiveUrpParameterName(string name) => name is
        "_MainLightPosition" or
        "_MainLightColor" or
        "_MainLightShadowParams" or
        "_MainLightShadowmapSize" or
        "_MainLightWorldToShadow" or
        "_MainLightOcclusionProbes" or
        "_MainLightOcclusionProbesChannel" or
        "_MainLightLayerMask" or
        "_AdditionalLightsCount" or
        "_AdditionalLightsPosition" or
        "_AdditionalLightsColor" or
        "_AdditionalLightsAttenuation" or
        "_AdditionalLightsSpotDir" or
        "_AdditionalLightsOcclusionProbes" or
        "_AdditionalLightsLayerMasks" or
        "_AdditionalShadowParams" or
        "_ScaledScreenParams" or
        "_FPParams0" or
        "_FPParams1" or
        "_FPParams2" or
        "urp_ZBins" or
        "URP_ZBins" or
        "urp_Tiles" or
        "LightShadows";

    internal static void ApplyScene3DShadowKeywords(
        IReadOnlySet<string> passDeclared,
        bool enableShadows,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (enableShadows)
        {
            keywords.Remove("_MAIN_LIGHT_SHADOWS_OFF");
            keywords.Remove("SHADOWS_OFF");
            if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS");
                allowed.Add("_MAIN_LIGHT_SHADOWS");
                if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
                {
                    allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                }
            }
            else if (passDeclared.Contains("_MAIN_LIGHT_SHADOWS_CASCADE"))
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
                allowed.Add("_MAIN_LIGHT_SHADOWS_CASCADE");
            }

            string[] preferredSoft = ["_SHADOWS_SOFT", "_SHADOWS_SOFT_MEDIUM", "_SHADOWS_SOFT_LOW"];
            bool pickedSoft = false;
            foreach (string softKw in preferredSoft)
            {
                if (passDeclared.Contains(softKw))
                {
                    allowed.Add(softKw);
                    if (!pickedSoft)
                    {
                        keywords.Add(softKw);
                        pickedSoft = true;
                    }
                }
            }
            if (passDeclared.Contains("_SHADOWS_SOFT_HIGH"))
            {
                allowed.Add("_SHADOWS_SOFT_HIGH");
            }
        }
        else
        {
            keywords.Remove("_MAIN_LIGHT_SHADOWS");
            keywords.Remove("_MAIN_LIGHT_SHADOWS_CASCADE");
            keywords.Remove("_MAIN_LIGHT_SHADOWS_SCREEN");
            keywords.Remove("_SHADOWS_SOFT");
            keywords.Remove("_SHADOWS_SOFT_LOW");
            keywords.Remove("_SHADOWS_SOFT_MEDIUM");
            keywords.Remove("_SHADOWS_SOFT_HIGH");
            keywords.Remove("SHADOWS_SCREEN");
            keywords.Add("_MAIN_LIGHT_SHADOWS_OFF");
            keywords.Add("SHADOWS_OFF");
        }
    }

    internal static bool IsDeferredPath(Scene3DUrpRendererSettings? urpSettings) =>
        urpSettings is { IsDeferred: true };

    internal static bool IsDeferredPlusPath(Scene3DUrpRendererSettings? urpSettings) =>
        urpSettings is { IsDeferredPlus: true };

    internal static bool UsesClusteredLighting(Scene3DUrpRendererSettings? urpSettings) =>
        urpSettings is { UsesClusteredLighting: true };

    internal static bool ShouldPreferForwardPlus(
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> passDeclared,
        Scene3DShaderPrepareOptions options)
    {
        if (pipelineKind != RenderPipelineKind.Urp)
        {
            return false;
        }
        bool shaderHasForwardPlus = passDeclared.Contains("_CLUSTER_LIGHT_LOOP") || passDeclared.Contains("_FORWARD_PLUS");
        if (!shaderHasForwardPlus)
        {
            return false;
        }
        return options.UrpSettings is { UsesClusteredLighting: true }
            || options.AdditionalLightCount > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights
            || options.ReflectionProbeCount > 2;
    }

    internal static void ApplyForwardPlusKeywords(
        IReadOnlySet<string> passDeclared,
        Scene3DUrpRendererSettings? urpSettings,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        keywords.Remove("_ADDITIONAL_LIGHTS");
        keywords.Remove("_ADDITIONAL_LIGHTS_VERTEX");
        if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
        {
            keywords.Add("_CLUSTER_LIGHT_LOOP");
            allowed.Add("_CLUSTER_LIGHT_LOOP");
        }
        if (passDeclared.Contains("_FORWARD_PLUS"))
        {
            allowed.Add("_FORWARD_PLUS");
            if (!passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
            {
                keywords.Add("_FORWARD_PLUS");
            }
        }
        if (passDeclared.Contains("_REFLECTION_PROBE_ATLAS"))
        {
            keywords.Add("_REFLECTION_PROBE_ATLAS");
            allowed.Add("_REFLECTION_PROBE_ATLAS");
        }
        if (urpSettings?.ReflectionProbeBlending ?? true)
        {
            EnableIfDeclared(passDeclared, "_REFLECTION_PROBE_BLENDING", keywords, allowed);
            EnableIfDeclared(passDeclared, "REFLECTION_PROBE_BLENDING", keywords, allowed);
        }
        if (urpSettings?.ReflectionProbeBoxProjection ?? true)
        {
            EnableIfDeclared(passDeclared, "_REFLECTION_PROBE_BOX_PROJECTION", keywords, allowed);
            EnableIfDeclared(passDeclared, "REFLECTION_PROBE_BOX_PROJECTION", keywords, allowed);
        }
        EnableIfDeclared(passDeclared, "REFLECTION_PROBE_ROTATION", keywords, allowed);
    }

    internal static void ApplySrpAdditionalLightKeywords(
        IReadOnlySet<string> passDeclared,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (passDeclared.Contains("_FORWARD_PLUS"))
        {
            allowed.Add("_FORWARD_PLUS");
        }
        if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
        {
            allowed.Add("_CLUSTER_LIGHT_LOOP");
        }

        if (passDeclared.Contains("_ADDITIONAL_LIGHTS"))
        {
            keywords.Add("_ADDITIONAL_LIGHTS");
            allowed.Add("_ADDITIONAL_LIGHTS");
        }
        else if (passDeclared.Contains("_CLUSTER_LIGHT_LOOP"))
        {
            keywords.Add("_CLUSTER_LIGHT_LOOP");
            if (passDeclared.Contains("_REFLECTION_PROBE_ATLAS"))
            {
                keywords.Add("_REFLECTION_PROBE_ATLAS");
                allowed.Add("_REFLECTION_PROBE_ATLAS");
            }
        }
        else if (passDeclared.Contains("_FORWARD_PLUS"))
        {
            keywords.Add("_FORWARD_PLUS");
        }
        else if (passDeclared.Contains("_ADDITIONAL_LIGHTS_VERTEX"))
        {
            keywords.Add("_ADDITIONAL_LIGHTS_VERTEX");
            allowed.Add("_ADDITIONAL_LIGHTS_VERTEX");
        }
    }

    internal static void ApplyProbesDecalsAndSsaoKeywords(
        IReadOnlySet<string> passDeclared,
        Scene3DShaderPrepareOptions options,
        bool preferForwardPlus,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        var urpSettings = options.UrpSettings;
        if (!preferForwardPlus && (urpSettings.HasValue || options.ReflectionProbeCount > 0))
        {
            bool enableBlending = (urpSettings?.ReflectionProbeBlending ?? true)
                && (options.ReflectionProbeCount >= 2 || (urpSettings is { ReflectionProbeBlending: true } && options.ReflectionProbeCount != 1));
            bool enableBoxProj = (urpSettings?.ReflectionProbeBoxProjection ?? true)
                && (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeBoxProjection: true });
            if (enableBlending)
            {
                EnableIfDeclared(passDeclared, "_REFLECTION_PROBE_BLENDING", keywords, allowed);
                EnableIfDeclared(passDeclared, "REFLECTION_PROBE_BLENDING", keywords, allowed);
            }
            if (enableBoxProj)
            {
                EnableIfDeclared(passDeclared, "_REFLECTION_PROBE_BOX_PROJECTION", keywords, allowed);
                EnableIfDeclared(passDeclared, "REFLECTION_PROBE_BOX_PROJECTION", keywords, allowed);
            }
            if (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeAtlas: true })
            {
                EnableIfDeclared(passDeclared, "REFLECTION_PROBE_ROTATION", keywords, allowed);
            }
            if (urpSettings is { ReflectionProbeAtlas: true })
            {
                EnableIfDeclared(passDeclared, "_REFLECTION_PROBE_ATLAS", keywords, allowed);
            }
        }

        keywords.Remove("_DBUFFER_MRT1");
        keywords.Remove("_DBUFFER_MRT2");
        keywords.Remove("_DBUFFER_MRT3");
        keywords.Remove("_DECAL_LAYERS");
        keywords.Remove("_WRITE_RENDERING_LAYERS");
        if (urpSettings is { DecalTechnique: 1 } dBufferUrp)
        {
            string mrtKeyword = dBufferUrp.DBufferSurfaceData switch
            {
                1 => "_DBUFFER_MRT2",
                2 => "_DBUFFER_MRT3",
                _ => "_DBUFFER_MRT1"
            };
            EnableIfDeclared(passDeclared, mrtKeyword, keywords, allowed);
            if (dBufferUrp.DecalLayers)
            {
                EnableIfDeclared(passDeclared, "_DECAL_LAYERS", keywords, allowed);
                EnableIfDeclared(passDeclared, "_WRITE_RENDERING_LAYERS", keywords, allowed);
            }
        }
        else if (urpSettings is { DecalTechnique: 2, DecalLayers: true })
        {
            EnableIfDeclared(passDeclared, "_WRITE_RENDERING_LAYERS", keywords, allowed);
        }

        if (urpSettings is { SsaoEnabled: true })
        {
            EnableIfDeclared(passDeclared, "_SCREEN_SPACE_OCCLUSION", keywords, allowed);
        }
        else
        {
            keywords.Remove("_SCREEN_SPACE_OCCLUSION");
        }
    }

    private static void EnableIfDeclared(
        IReadOnlySet<string> passDeclared,
        string keyword,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (passDeclared.Contains(keyword))
        {
            keywords.Add(keyword);
            allowed.Add(keyword);
        }
    }
}
