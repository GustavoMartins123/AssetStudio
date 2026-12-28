using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.Shaders.Keywords;

namespace AssetStudio.Avalonia.Services.Shaders.Rules;

/// <summary>
/// Built-in Render Pipeline rules: LightMode classification, Unity 5.3/5.4 legacy rules,
/// deferred-only detection, Scene 3D keyword policy, and reserved engine uniform classification.
/// </summary>
internal static class BuiltInPipelineRules
{
    internal static readonly string[] BasePreviewKeywords =
    [
        "DIRECTIONAL",
        "SHADOWS_OFF",
        "LIGHTMAP_OFF",
        "DIRLIGHTMAP_OFF",
        "DYNAMICLIGHTMAP_OFF"
    ];

    internal static readonly string[] DefaultPreviewKeywords =
    [
        .. BasePreviewKeywords,
        "SOFTPARTICLES_OFF"
    ];

    internal static readonly string[] SurfaceModeKeywords =
    [
        "_ALPHATEST_ON",
        "_ALPHABLEND_ON",
        "_ALPHAPREMULTIPLY_ON",
        "_ALPHAMODULATE_ON"
    ];

    internal static bool IsBuiltInPipelineTag(string trimmedTag) =>
        trimmedTag.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase)
        || trimmedTag.Equals("BuiltInPipeline", StringComparison.OrdinalIgnoreCase)
        || trimmedTag.Equals("BuiltInRenderPipeline", StringComparison.OrdinalIgnoreCase);

    internal static bool IsBuiltInProjectHint(string trimmedLabel) =>
        trimmedLabel.Equals("Built-in", StringComparison.OrdinalIgnoreCase)
        || IsBuiltInPipelineTag(trimmedLabel);

    internal static bool HasBuiltInLightingLightMode(ShaderPreviewSubShader subShader)
    {
        foreach (var pass in subShader.Passes)
        {
            if (pass.Type != PassType.Normal || !pass.HasLightModeTag)
            {
                continue;
            }
            if (pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase)
                || pass.LightMode.Equals("ForwardAdd", StringComparison.OrdinalIgnoreCase)
                || pass.LightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase)
                || pass.LightMode.Equals("PrepassBase", StringComparison.OrdinalIgnoreCase)
                || pass.LightMode.Equals("PrepassFinal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsBuiltInLightingLightMode(string lightMode) =>
        lightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("ForwardAdd", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("PrepassBase", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("PrepassFinal", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("Vertex", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("VertexLM", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("VertexLMRGBM", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase);

    internal static bool IsReservedEngineGlobal(string name) =>
        name is "_Time" or "_SinTime" or "_CosTime"
            or "_WorldSpaceCameraPos" or "_WorldSpaceLightPos0" or "_LightColor0"
            or "_Object2World" or "_World2Object"
            or "_ProjectionParams" or "_ScreenParams" or "_ZBufferParams"
            or "_LightShadowData" or "_LightSplitsNear" or "_LightSplitsFar"
            or "_LightMatrix0" or "_LightPositionRange" or "_LightProjectionParams"
            or "_WorldToCamera" or "_CameraToWorld" or "_World2Shadow"
            or "_MainLightPosition" or "_MainLightColor" or "_AdditionalLightsCount"
            or "_SubtractiveShadowColor" or "_GlossyEnvironmentColor"
            or "_Color" or "_EmissionColor"
        || name.StartsWith("_MainLight", StringComparison.Ordinal)
        || name.StartsWith("_AdditionalLight", StringComparison.Ordinal)
        || name.StartsWith("_CascadeShadow", StringComparison.Ordinal)
        || name.StartsWith("_Camera", StringComparison.Ordinal)
        || name.StartsWith("_WorldSpace", StringComparison.Ordinal);

    internal static bool IsDeferredOnlySubShader(ShaderPreviewSubShader subShader)
    {
        bool hasStandardColor = subShader.Passes.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram &&
            (ShaderPassFilter.IsMode(p, "ForwardBase") || ShaderPassFilter.IsMode(p, "Always") || ShaderPassFilter.IsMode(p, "Vertex")
             || ShaderPassFilter.IsMode(p, "PrepassFinal") || ShaderPassFilter.IsMode(p, "VertexLMRGBM") || ShaderPassFilter.IsMode(p, "VertexLM")));
        return !hasStandardColor
            && subShader.Passes.Any(p => p.Type == PassType.Normal && p.HasGraphicsProgram && ShaderPassFilter.IsMode(p, "Deferred"));
    }

    internal static void ApplyScene3DShadowKeywords(
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> passDeclared,
        bool enableShadows,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (enableShadows)
        {
            if (ShaderPassFilter.IsMode(pass, "ForwardBase") && passDeclared.Contains("SHADOWS_SCREEN"))
            {
                keywords.Remove("SHADOWS_OFF");
                keywords.Add("SHADOWS_SCREEN");
                allowed.Add("SHADOWS_SCREEN");
            }
        }
        else
        {
            keywords.Remove("SHADOWS_SCREEN");
            keywords.Add("SHADOWS_OFF");
        }
    }

    internal static void ApplyScene3DAdditionalLightKeywords(
        ShaderPreviewPassDefinition pass,
        IReadOnlySet<string> passDeclared,
        bool enableAdditionalLights,
        bool lightmapActive,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (!enableAdditionalLights || lightmapActive)
        {
            keywords.Remove("VERTEXLIGHT_ON");
            return;
        }

        if (ShaderPassFilter.IsMode(pass, "ForwardBase") && passDeclared.Contains("VERTEXLIGHT_ON"))
        {
            keywords.Add("VERTEXLIGHT_ON");
            allowed.Add("VERTEXLIGHT_ON");
        }
    }

    internal static void ApplySoftParticleKeywords(
        IReadOnlySet<string> passDeclared,
        bool softParticlesEnabled,
        bool depthTextureAvailable,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        if (softParticlesEnabled && depthTextureAvailable)
        {
            keywords.Remove("SOFTPARTICLES_OFF");
            if (passDeclared.Contains("SOFTPARTICLES_ON"))
            {
                keywords.Add("SOFTPARTICLES_ON");
                allowed.Add("SOFTPARTICLES_ON");
            }
            return;
        }

        keywords.Remove("SOFTPARTICLES_ON");
        if (passDeclared.Count == 0 || passDeclared.Contains("SOFTPARTICLES_OFF"))
        {
            keywords.Add("SOFTPARTICLES_OFF");
        }
    }
}
