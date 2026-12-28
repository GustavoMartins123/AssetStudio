using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Keywords;

/// <summary>
/// Builds Scene 3D runtime pass keywords (shadows, additional lights / Forward+, reflection probes,
/// decals, SSAO, lightmaps, and fog) by composing pipeline-specific rule modules.
/// </summary>
internal static class Scene3DKeywordPolicy
{
    internal static readonly Scene3DShaderPrepareOptions MinimalScene3DOptions = new(
        EnableShadows: false,
        EnableAdditionalLights: false,
        EnableLightmap: false,
        EnableDirLightmap: false,
        EnableShadowmask: false,
        FogMode: 0);

    internal static bool HasAnySceneRuntimeFeature(Scene3DShaderPrepareOptions options) =>
        options.EnableShadows || options.EnableAdditionalLights || options.EnableLightmap
        || options.EnableDirLightmap || options.EnableShadowmask || options.FogMode != 0
        || options.UrpSettings.HasValue || options.ReflectionProbeCount > 0 || options.AdditionalLightCount > 0;

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildScene3DPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> baseKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options) =>
        BuildScene3DPassKeywords(
            reader,
            pass,
            pipelineKind,
            baseKeywords,
            values,
            options,
            enableDynamicLightmap: false,
            lightmapsMode: -1,
            useShadowmask: options.HasSceneShadowmask,
            mixedLightingMode: -1);

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildScene3DPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> baseKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options,
        bool enableDynamicLightmap,
        int lightmapsMode,
        bool useShadowmask,
        int mixedLightingMode)
    {
        var passDeclared = reader.GetDeclaredKeywords(pass);
        var keywords = new HashSet<string>(baseKeywords, StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);

        ApplyShadowKeywords(pass, pipelineKind, passDeclared, values, options, keywords, allowed);
        bool preferForwardPlus = ApplyAdditionalLightKeywords(pass, pipelineKind, passDeclared, options, keywords, allowed);
        if (pipelineKind == RenderPipelineKind.Urp)
        {
            UrpPipelineRules.ApplyProbesDecalsAndSsaoKeywords(passDeclared, options, preferForwardPlus, keywords, allowed);
        }
        ApplyLightmapKeywords(pipelineKind, passDeclared, options, enableDynamicLightmap, lightmapsMode, useShadowmask, mixedLightingMode, keywords, allowed);
        ApplyFogKeywords(passDeclared, options, keywords, allowed);

        return (keywords, allowed);
    }

    private static void ApplyShadowKeywords(
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> passDeclared,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        bool materialDisablesReceiveShadows = keywords.Contains("_RECEIVE_SHADOWS_OFF")
            || (values.TryGetValue("_ReceiveShadows", out var recv) && recv.X < 0.5f);
        bool enableShadows = options.EnableShadows && !materialDisablesReceiveShadows;

        if (pipelineKind == RenderPipelineKind.Hdrp)
        {
            return;
        }

        if (pipelineKind != RenderPipelineKind.BuiltIn)
        {
            bool isLwrp = LwrpPipelineRules.IsLwrpOptions(options);
            UrpPipelineRules.ApplyScene3DShadowKeywords(
                passDeclared, enableShadows, keywords, allowed, options.UrpSettings, isLwrp, options.UseMainLightShadowCascades);
        }
        else
        {
            if (!enableShadows)
            {
                keywords.Remove("_MAIN_LIGHT_SHADOWS");
                keywords.Remove("_MAIN_LIGHT_SHADOWS_CASCADE");
                keywords.Remove("_MAIN_LIGHT_SHADOWS_SCREEN");
                keywords.Remove("_SHADOWS_SOFT");
                keywords.Remove("_SHADOWS_SOFT_LOW");
                keywords.Remove("_SHADOWS_SOFT_MEDIUM");
                keywords.Remove("_SHADOWS_SOFT_HIGH");
            }
            BuiltInPipelineRules.ApplyScene3DShadowKeywords(pass, passDeclared, enableShadows, keywords, allowed);
        }
    }

    private static bool ApplyAdditionalLightKeywords(
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> passDeclared,
        Scene3DShaderPrepareOptions options,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        // On Built-in ForwardBase, LIGHTMAP_ON and VERTEXLIGHT_ON are mutually exclusive in Unity's multi_compile_fwdbase.
        bool builtInLightmapActive = pipelineKind == RenderPipelineKind.BuiltIn
            && options.EnableLightmap
            && passDeclared.Contains("LIGHTMAP_ON");

        if (pipelineKind == RenderPipelineKind.Hdrp)
        {
            return false;
        }

        bool isLwrp = LwrpPipelineRules.IsLwrpOptions(options);
        bool explicitClustered = !isLwrp && options.UrpSettings is { UsesClusteredLighting: true };
        bool preferForwardPlus = explicitClustered
            && UrpPipelineRules.ShouldPreferForwardPlus(pipelineKind, passDeclared, options);
        if (preferForwardPlus)
        {
            UrpPipelineRules.ApplyForwardPlusKeywords(passDeclared, options.UrpSettings, keywords, allowed);
            return true;
        }

        if (options.EnableAdditionalLights)
        {
            if (pipelineKind != RenderPipelineKind.BuiltIn)
            {
                if (UrpPipelineRules.ShouldPreferForwardPlus(pipelineKind, passDeclared, options))
                {
                    UrpPipelineRules.ApplyForwardPlusKeywords(passDeclared, options.UrpSettings, keywords, allowed);
                    return true;
                }
                UrpPipelineRules.ApplySrpAdditionalLightKeywords(passDeclared, keywords, allowed, options.UrpSettings, isLwrp);
            }
            else
            {
                BuiltInPipelineRules.ApplyScene3DAdditionalLightKeywords(
                    pass, passDeclared, enableAdditionalLights: true, builtInLightmapActive, keywords, allowed);
            }
        }
        else
        {
            keywords.Remove("_ADDITIONAL_LIGHTS");
            keywords.Remove("_ADDITIONAL_LIGHTS_VERTEX");
            keywords.Remove("_FORWARD_PLUS");
            keywords.Remove("_CLUSTER_LIGHT_LOOP");
            keywords.Remove("VERTEXLIGHT_ON");
        }

        return false;
    }

    private static void ApplyLightmapKeywords(
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> passDeclared,
        Scene3DShaderPrepareOptions options,
        bool enableDynamicLightmap,
        int lightmapsMode,
        bool useShadowmask,
        int mixedLightingMode,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        bool dirLightmapAllowed = lightmapsMode != 0 && options.EnableDirLightmap;
        bool hasAnyShadowmaskSignal = options.EnableShadowmask || options.HasSceneShadowmask || useShadowmask;

        if (options.EnableLightmap)
        {
            keywords.Remove("LIGHTMAP_OFF");
            keywords.Remove("DIRLIGHTMAP_OFF");
            if (passDeclared.Contains("LIGHTMAP_ON"))
            {
                keywords.Add("LIGHTMAP_ON");
                allowed.Add("LIGHTMAP_ON");
                if (pipelineKind == RenderPipelineKind.BuiltIn)
                {
                    keywords.Remove("VERTEXLIGHT_ON");
                }
            }
            if (dirLightmapAllowed && passDeclared.Contains("DIRLIGHTMAP_COMBINED"))
            {
                keywords.Add("DIRLIGHTMAP_COMBINED");
                allowed.Add("DIRLIGHTMAP_COMBINED");
            }
            else if (lightmapsMode == 0)
            {
                keywords.Remove("DIRLIGHTMAP_COMBINED");
            }

            // Mixed lighting modes: 0=BakedIndirect, 1=Subtractive, 2=Shadowmask/DistanceShadowmask.
            bool enableShadowmaskKw = mixedLightingMode switch
            {
                0 or 1 => false,
                2 => hasAnyShadowmaskSignal || options.EnableShadowmask,
                _ => options.EnableShadowmask
            };
            bool enableShadowMixingKw = mixedLightingMode switch
            {
                0 => false,
                1 => true,
                2 => hasAnyShadowmaskSignal || options.EnableShadowmask,
                _ => options.EnableShadowmask
            };

            if (enableShadowmaskKw && passDeclared.Contains("SHADOWS_SHADOWMASK"))
            {
                keywords.Add("SHADOWS_SHADOWMASK");
                allowed.Add("SHADOWS_SHADOWMASK");
            }
            else if (mixedLightingMode is 0 or 1)
            {
                keywords.Remove("SHADOWS_SHADOWMASK");
            }

            if (enableShadowMixingKw && passDeclared.Contains("LIGHTMAP_SHADOW_MIXING"))
            {
                keywords.Add("LIGHTMAP_SHADOW_MIXING");
                allowed.Add("LIGHTMAP_SHADOW_MIXING");
            }
            else if (mixedLightingMode == 0)
            {
                keywords.Remove("LIGHTMAP_SHADOW_MIXING");
            }
        }
        else
        {
            keywords.Remove("LIGHTMAP_ON");
            keywords.Remove("DIRLIGHTMAP_COMBINED");
            keywords.Remove("SHADOWS_SHADOWMASK");
            keywords.Remove("LIGHTMAP_SHADOW_MIXING");
            keywords.Add("LIGHTMAP_OFF");
            if (pipelineKind == RenderPipelineKind.BuiltIn)
            {
                keywords.Add("DIRLIGHTMAP_OFF");
            }
        }

        if (enableDynamicLightmap)
        {
            if (passDeclared.Contains("DYNAMICLIGHTMAP_ON"))
            {
                keywords.Add("DYNAMICLIGHTMAP_ON");
                allowed.Add("DYNAMICLIGHTMAP_ON");
            }
            if (dirLightmapAllowed && passDeclared.Contains("DIRLIGHTMAP_COMBINED"))
            {
                keywords.Add("DIRLIGHTMAP_COMBINED");
                allowed.Add("DIRLIGHTMAP_COMBINED");
            }
        }
        else
        {
            keywords.Remove("DYNAMICLIGHTMAP_ON");
        }
    }

    private static void ApplyFogKeywords(
        IReadOnlySet<string> passDeclared,
        Scene3DShaderPrepareOptions options,
        HashSet<string> keywords,
        HashSet<string> allowed)
    {
        keywords.Remove("FOG_LINEAR");
        keywords.Remove("FOG_EXP");
        keywords.Remove("FOG_EXP2");
        string? fogKeyword = ShaderPassFilter.GetFogKeyword(options.FogMode);
        if (fogKeyword != null && passDeclared.Contains(fogKeyword))
        {
            keywords.Add(fogKeyword);
            allowed.Add(fogKeyword);
        }
    }
}
