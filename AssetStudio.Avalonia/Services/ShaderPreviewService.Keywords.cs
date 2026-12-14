using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    private static bool IsPassTransparentForInstancing(
        LegacyShaderPreviewPass pass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        int renderQueue) =>
        renderQueue > 2500
        || pass.State.Blend
        || pass.Keywords.Contains("_SURFACE_TYPE_TRANSPARENT", StringComparer.Ordinal)
        || (values.TryGetValue("_SurfaceType", out var surface) && surface.X != 0f)
        || (values.TryGetValue("_Surface", out var urpSurface) && urpSurface.X != 0f);

    internal static LegacyShaderPreviewPass? TryPrepareInstancedPassVariant(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass basePass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible)
    {
        if (basePass.Hull != null || basePass.Domain != null)
        {
            return null;
        }

        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        if (basePass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return predicate(basePass) && HasSupportedInstancedArrays(basePass) ? basePass : null;
        }

        return WithReaderLock(owner, () =>
        {
            var declared = owner.GetDeclaredKeywords(definition);
            if (!declared.Contains("INSTANCING_ON"))
            {
                return null;
            }

            var candidateKeywords = new HashSet<string>(basePass.Keywords, StringComparer.Ordinal);
            candidateKeywords.Remove("DOTS_INSTANCING_ON");
            candidateKeywords.Remove("PROCEDURAL_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_MULTIVIEW_ON");
            candidateKeywords.Remove("UNITY_SINGLE_PASS_STEREO");
            candidateKeywords.Add("INSTANCING_ON");

            LegacyShaderPreviewPass instancedPass;
            try
            {
                instancedPass = owner.PreparePass(ownerSub, definition, candidateKeywords, values);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                return null;
            }

            if (!instancedPass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal)
                || !predicate(instancedPass)
                || !AreInstancedPassStatesCompatible(basePass, instancedPass)
                || !HaveIdenticalNonInstancingKeywords(basePass.Keywords, instancedPass.Keywords)
                || !HasSupportedInstancedArrays(instancedPass))
            {
                return null;
            }

            return instancedPass;
        });
    }

    internal static bool HasSupportedInstancedArrays(LegacyShaderPreviewPass pass)
    {
        if (!pass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < pass.Keywords.Count; i++)
        {
            if (pass.Keywords[i] is "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON"
                or "STEREO_INSTANCING_ON" or "STEREO_MULTIVIEW_ON" or "UNITY_SINGLE_PASS_STEREO")
            {
                return false;
            }
        }

        var vertexBuffers = pass.Vertex.Buffers;
        for (int b = 0; b < vertexBuffers.Length; b++)
        {
            var arrays = vertexBuffers[b].InstancedArrays;
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                if (arr.MaxInstances < 2 || arr.ElementStride <= 0)
                {
                    continue;
                }
                for (int m = 0; m < arr.Members.Length; m++)
                {
                    var member = arr.Members[m];
                    if (!member.IsMatrix || member.ArraySize != 1)
                    {
                        continue;
                    }
                    TryUnwrapInstancedParameterName(member.Name, out string canonical, out _);
                    if (canonical is "unity_ObjectToWorld" or "_Object2World"
                        or "unity_WorldToObject" or "_World2Object"
                        or "unity_MatrixMVP" or "glstate_matrix_mvp"
                        or "unity_MatrixMV" or "glstate_matrix_modelview0"
                        or "unity_MatrixITMV" or "glstate_matrix_invtrans_modelview0")
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool AreInstancedPassStatesCompatible(LegacyShaderPreviewPass basePass, LegacyShaderPreviewPass instancedPass)
    {
        if (!basePass.LightMode.Equals(instancedPass.LightMode, StringComparison.OrdinalIgnoreCase)
            || basePass.Hull != null || basePass.Domain != null
            || instancedPass.Hull != null || instancedPass.Domain != null
            || (basePass.Geometry == null) != (instancedPass.Geometry == null))
        {
            return false;
        }

        var a = basePass.State;
        var b = instancedPass.State;
        return a.Cull == b.Cull
            && a.ZTest == b.ZTest
            && a.ZWrite == b.ZWrite
            && a.Blend == b.Blend
            && a.Source == b.Source
            && a.Destination == b.Destination
            && a.SourceAlpha == b.SourceAlpha
            && a.DestinationAlpha == b.DestinationAlpha
            && a.ColorMask == b.ColorMask
            && a.AlphaToMask == b.AlphaToMask
            && a.ZClip == b.ZClip
            && a.OffsetFactor == b.OffsetFactor
            && a.OffsetUnits == b.OffsetUnits
            && a.Stencil == b.Stencil;
    }

    private static bool HaveIdenticalNonInstancingKeywords(IReadOnlyList<string> baseKeywords, IReadOnlyList<string> instancedKeywords)
    {
        int baseCount = 0;
        for (int i = 0; i < baseKeywords.Count; i++)
        {
            if (!baseKeywords[i].Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                baseCount++;
            }
        }

        int instCount = 0;
        for (int i = 0; i < instancedKeywords.Count; i++)
        {
            string kw = instancedKeywords[i];
            if (kw.Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                continue;
            }
            instCount++;
            bool found = false;
            for (int j = 0; j < baseKeywords.Count; j++)
            {
                if (baseKeywords[j].Equals(kw, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return false;
            }
        }

        return baseCount == instCount;
    }

    private static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    private static bool HasAnySceneRuntimeFeature(Scene3DShaderPrepareOptions options) =>
        options.EnableShadows || options.EnableAdditionalLights || options.EnableLightmap
        || options.EnableDirLightmap || options.EnableShadowmask || options.FogMode != 0
        || options.UrpSettings.HasValue || options.ReflectionProbeCount > 0 || options.AdditionalLightCount > 0;

    private static readonly Scene3DShaderPrepareOptions MinimalScene3DOptions = new(
        EnableShadows: false,
        EnableAdditionalLights: false,
        EnableLightmap: false,
        EnableDirLightmap: false,
        EnableShadowmask: false,
        FogMode: 0);

    private static LegacyShaderPreviewPass PrepareColorPassWithFallback(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> basePassKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions? sceneOptions,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible = null)
        => PrepareColorPassWithFallback(owner, ownerSub, definition, pipelineProvider, basePassKeywords, values, sceneOptions, isPassCompatible, out _);

    private static LegacyShaderPreviewPass PrepareColorPassWithFallback(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> basePassKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions? sceneOptions,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        out bool usedFallbackVariant)
    {
        usedFallbackVariant = false;
        isPassCompatible ??= sceneOptions != null ? IsSceneCompatiblePass : null;
        IReadOnlySet<string> primaryKeywords = basePassKeywords;
        IReadOnlySet<string>? primaryAllowed = null;
        if (sceneOptions != null)
        {
            var (scenePassKeywords, sceneAllowed) = WithReaderLock(owner, () =>
                BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, sceneOptions));
            primaryKeywords = scenePassKeywords;
            primaryAllowed = sceneAllowed;
        }

        if (pipelineProvider.Kind == RenderPipelineKind.Urp)
            return PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);

        LegacyShaderPreviewPass? firstCompiled = null;
        Exception? firstError = null;
        try
        {
            var prepared = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);
            if (isPassCompatible == null || isPassCompatible(prepared))
            {
                return prepared;
            }
            firstCompiled = prepared;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
        {
            firstError = ex;
        }

        // Graceful Scene 3D fallback: if the feature-rich Scene 3D variant failed compilation or scene compatibility,
        // retry with minimal/base Scene 3D keywords (no shadows, lightmap, fog, or additional lights).
        if (sceneOptions != null && HasAnySceneRuntimeFeature(sceneOptions))
        {
            try
            {
                var (minimalKeywords, minimalAllowed) = WithReaderLock(owner, () =>
                    BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, MinimalScene3DOptions));
                var minimalPass = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, minimalKeywords, values, minimalAllowed, isPassCompatible);
                if (isPassCompatible == null || isPassCompatible(minimalPass))
                {
                    usedFallbackVariant = true;
                    return minimalPass;
                }
                firstCompiled ??= minimalPass;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                firstError ??= ex;
            }
        }

        if (sceneOptions != null && pipelineProvider.Kind != RenderPipelineKind.Urp)
        {
            try
            {
                var basePass = WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, basePassKeywords, values, allowRelaxed: true, allowedRuntimeKeywords: null, isPassCompatible: isPassCompatible));
                if (isPassCompatible == null || isPassCompatible(basePass))
                {
                    usedFallbackVariant = true;
                    return basePass;
                }
                firstCompiled ??= basePass;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                firstError ??= ex;
            }
        }

        if (firstCompiled != null)
        {
            usedFallbackVariant = true;
            return firstCompiled;
        }

        throw firstError ?? new NotSupportedException($"Pass '{definition.DisplayName}' has no compatible Direct3D 11 variant.");
    }

    private static LegacyShaderPreviewPass PrepareSingleColorPass(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> passKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        IReadOnlySet<string>? allowedRuntimeKeywords,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible) =>
        WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
            ? PrepareUniversalPassBestMatch(owner, ownerSub, definition, passKeywords, values, allowedRuntimeKeywords, isPassCompatible)
            : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                owner, ownerSub, definition, passKeywords, values, pipelineProvider.AllowRelaxedKeywordMatching, allowedRuntimeKeywords, isPassCompatible));

    private static bool IsMode(ShaderPreviewPassDefinition pass, string mode) =>
        pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase);

    private static bool IsPrimaryUniversalForwardMode(string lightMode) =>
        lightMode.Equals("UniversalForward", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("UniversalForwardOnly", StringComparison.OrdinalIgnoreCase);

    private static bool IsSecondarySrpDefaultUnlit(ShaderPreviewDraw draw) =>
        draw.Pass.LightMode.Equals("SRPDefaultUnlit", StringComparison.OrdinalIgnoreCase);

    private static bool IsShaderPassDisabled(Material? material, string passName)
    {
        var disabled = material?.disabledShaderPasses;
        if (disabled is null or { Length: 0 })
        {
            return false;
        }
        for (int i = 0; i < disabled.Length; i++)
        {
            if (string.Equals(disabled[i], passName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsShadowCasterPass(ShaderPreviewReader reader, ShaderPreviewPassDefinition pass)
    {
        if (pass.Type != PassType.Normal || !pass.HasGraphicsProgram)
        {
            return false;
        }
        if (IsMode(pass, "ShadowCaster"))
        {
            return true;
        }
        if (IsMode(pass, "Always"))
        {
            bool any = false;
            foreach (var variant in reader.GetVariantKeywords(pass, vertex: true))
            {
                any = true;
                if (!variant.Contains("SHADOWS_DEPTH") && !variant.Contains("SHADOWS_CUBE"))
                {
                    return false;
                }
            }
            return any;
        }
        return false;
    }

    internal static (HashSet<string> Keywords, HashSet<string> AllowedRuntime) BuildScene3DPassKeywords(
        ShaderPreviewReader reader,
        ShaderPreviewPassDefinition pass,
        RenderPipelineKind pipelineKind,
        IReadOnlySet<string> baseKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions options)
    {
        var passDeclared = reader.GetDeclaredKeywords(pass);
        var keywords = new HashSet<string>(baseKeywords, StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);

        bool materialDisablesReceiveShadows = keywords.Contains("_RECEIVE_SHADOWS_OFF")
            || (values.TryGetValue("_ReceiveShadows", out var recv) && recv.X < 0.5f);

        // 1. Shadows
        if (options.EnableShadows && !materialDisablesReceiveShadows)
        {
            if (pipelineKind != RenderPipelineKind.BuiltIn)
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
            else if (IsMode(pass, "ForwardBase") && passDeclared.Contains("SHADOWS_SCREEN"))
            {
                keywords.Remove("SHADOWS_OFF");
                keywords.Add("SHADOWS_SCREEN");
                allowed.Add("SHADOWS_SCREEN");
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
            if (pipelineKind != RenderPipelineKind.BuiltIn)
            {
                keywords.Add("_MAIN_LIGHT_SHADOWS_OFF");
            }
            keywords.Add("SHADOWS_OFF");
        }

        // 2. Additional Lights & URP Forward+ / Cluster Light Loop
        // On Built-in ForwardBase, LIGHTMAP_ON and VERTEXLIGHT_ON are mutually exclusive in Unity's multi_compile_fwdbase.
        bool builtInLightmapActive = pipelineKind == RenderPipelineKind.BuiltIn
            && options.EnableLightmap
            && passDeclared.Contains("LIGHTMAP_ON");

        var urpSettings = pipelineKind == RenderPipelineKind.Urp ? options.UrpSettings : null;
        bool shaderHasForwardPlus = passDeclared.Contains("_CLUSTER_LIGHT_LOOP") || passDeclared.Contains("_FORWARD_PLUS");
        bool preferForwardPlus = pipelineKind == RenderPipelineKind.Urp
            && shaderHasForwardPlus
            && (urpSettings is { RenderingMode: 2 }
                || options.AdditionalLightCount > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights
                || options.ReflectionProbeCount > 2);

        if (preferForwardPlus)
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
            if ((urpSettings?.ReflectionProbeBlending ?? true))
            {
                EnableIfDeclared("_REFLECTION_PROBE_BLENDING");
                EnableIfDeclared("REFLECTION_PROBE_BLENDING");
            }
            if ((urpSettings?.ReflectionProbeBoxProjection ?? true))
            {
                EnableIfDeclared("_REFLECTION_PROBE_BOX_PROJECTION");
                EnableIfDeclared("REFLECTION_PROBE_BOX_PROJECTION");
            }
            EnableIfDeclared("REFLECTION_PROBE_ROTATION");
        }
        else if (options.EnableAdditionalLights)
        {
            if (pipelineKind != RenderPipelineKind.BuiltIn)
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
            else if (builtInLightmapActive)
            {
                keywords.Remove("VERTEXLIGHT_ON");
            }
            else if (IsMode(pass, "ForwardBase") && passDeclared.Contains("VERTEXLIGHT_ON"))
            {
                keywords.Add("VERTEXLIGHT_ON");
                allowed.Add("VERTEXLIGHT_ON");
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

        // 2b. URP Forward Reflection Probe Blending / Box Projection / Atlas, Decals, and SSAO
        if (pipelineKind == RenderPipelineKind.Urp)
        {
            if (!preferForwardPlus && (urpSettings.HasValue || options.ReflectionProbeCount > 0))
            {
                bool enableBlending = (urpSettings?.ReflectionProbeBlending ?? true)
                    && (options.ReflectionProbeCount >= 2 || (urpSettings is { ReflectionProbeBlending: true } && options.ReflectionProbeCount != 1));
                bool enableBoxProj = (urpSettings?.ReflectionProbeBoxProjection ?? true)
                    && (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeBoxProjection: true });
                if (enableBlending)
                {
                    EnableIfDeclared("_REFLECTION_PROBE_BLENDING");
                    EnableIfDeclared("REFLECTION_PROBE_BLENDING");
                }
                if (enableBoxProj)
                {
                    EnableIfDeclared("_REFLECTION_PROBE_BOX_PROJECTION");
                    EnableIfDeclared("REFLECTION_PROBE_BOX_PROJECTION");
                }
                if (options.ReflectionProbeCount > 0 || urpSettings is { ReflectionProbeAtlas: true })
                {
                    EnableIfDeclared("REFLECTION_PROBE_ROTATION");
                }
                if (urpSettings is { ReflectionProbeAtlas: true })
                {
                    EnableIfDeclared("_REFLECTION_PROBE_ATLAS");
                }
            }

            // Decals (DBuffer MRT1/2/3, DecalLayers, WriteRenderingLayers)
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
                EnableIfDeclared(mrtKeyword);
                if (dBufferUrp.DecalLayers)
                {
                    EnableIfDeclared("_DECAL_LAYERS");
                    EnableIfDeclared("_WRITE_RENDERING_LAYERS");
                }
            }
            else if (urpSettings is { DecalTechnique: 2, DecalLayers: true })
            {
                EnableIfDeclared("_WRITE_RENDERING_LAYERS");
            }

            // SSAO
            if (urpSettings is { SsaoEnabled: true })
            {
                EnableIfDeclared("_SCREEN_SPACE_OCCLUSION");
            }
            else
            {
                keywords.Remove("_SCREEN_SPACE_OCCLUSION");
            }
        }

        // 3. Lightmaps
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
            if (options.EnableDirLightmap && passDeclared.Contains("DIRLIGHTMAP_COMBINED"))
            {
                keywords.Add("DIRLIGHTMAP_COMBINED");
                allowed.Add("DIRLIGHTMAP_COMBINED");
            }
            if (options.EnableShadowmask && passDeclared.Contains("SHADOWS_SHADOWMASK"))
            {
                keywords.Add("SHADOWS_SHADOWMASK");
                allowed.Add("SHADOWS_SHADOWMASK");
            }
        }
        else
        {
            keywords.Remove("LIGHTMAP_ON");
            keywords.Remove("DYNAMICLIGHTMAP_ON");
            keywords.Remove("DIRLIGHTMAP_COMBINED");
            keywords.Remove("SHADOWS_SHADOWMASK");
            keywords.Add("LIGHTMAP_OFF");
            if (pipelineKind == RenderPipelineKind.BuiltIn)
            {
                keywords.Add("DIRLIGHTMAP_OFF");
            }
        }

        // 4. Fog
        keywords.Remove("FOG_LINEAR");
        keywords.Remove("FOG_EXP");
        keywords.Remove("FOG_EXP2");
        string? fogKeyword = GetFogKeyword(options.FogMode);
        if (fogKeyword != null && passDeclared.Contains(fogKeyword))
        {
            keywords.Add(fogKeyword);
            allowed.Add(fogKeyword);
        }

        return (keywords, allowed);

        void EnableIfDeclared(string keyword)
        {
            if (passDeclared.Contains(keyword))
            {
                keywords.Add(keyword);
                allowed.Add(keyword);
            }
        }
    }

    private static string? GetFogKeyword(int fogMode) => fogMode switch
    {
        1 => "FOG_LINEAR",
        2 => "FOG_EXP",
        3 => "FOG_EXP2",
        _ => null
    };

    private static ShaderPreviewDraw? TryPrepareHdrpShadowCasterDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        Material? material,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal
                || !definition.HasGraphicsProgram
                || !IsMode(definition, "ShadowCaster")
                || IsShaderPassDisabled(material, definition.Name)
                || IsShaderPassDisabled(material, definition.LightMode))
            {
                continue;
            }

            try
            {
                var pass = WithReaderLock(owner, () => HdrpRenderPipelineProvider.PrepareShadowCasterPass(
                    owner, ownerSub, definition, baseEnabledKeywords, values, predicate));
                if (!predicate(pass))
                {
                    continue;
                }
                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Missing or stripped HDRP ShadowCaster variants skip shadow casting cleanly.
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareShadowCasterDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (!WithReaderLock(owner, () => IsShadowCasterPass(owner, definition)))
            {
                continue;
            }

            try
            {
                var shadowKeywords = new HashSet<string>(baseEnabledKeywords, StringComparer.Ordinal);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
                shadowKeywords.ExceptWith(RenderPipelineKeywordMatcher.EmulatedRuntimeKeywords);
                shadowKeywords.Remove("_CASTING_PUNCTUAL_LIGHT_SHADOW");
                shadowKeywords.Remove("SHADOWS_CUBE");
                shadowKeywords.Remove("SHADOWS_SCREEN");
                shadowKeywords.Remove("SHADOWS_OFF");
                shadowKeywords.Remove("_MAIN_LIGHT_SHADOWS_OFF");
                shadowKeywords.Remove("LIGHTMAP_OFF");
                shadowKeywords.Remove("DIRLIGHTMAP_OFF");
                shadowKeywords.Remove("DYNAMICLIGHTMAP_OFF");
                shadowKeywords.Remove("DIRECTIONAL");
                shadowKeywords.Remove("POINT");
                shadowKeywords.Remove("SPOT");
                shadowKeywords.Remove("_ADDITIONAL_LIGHTS");

                var allowed = new HashSet<string>(StringComparer.Ordinal);
                if (pipelineProvider.Kind == RenderPipelineKind.BuiltIn)
                {
                    shadowKeywords.Add("SHADOWS_DEPTH");
                    allowed.Add("SHADOWS_DEPTH");
                }

                var pass = WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
                    ? PrepareUniversalPassBestMatch(owner, ownerSub, definition, shadowKeywords, values, allowed, predicate)
                    : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                        owner, ownerSub, definition, shadowKeywords, values, allowRelaxed: true, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Missing or stripped ShadowCaster variants cleanly fall back to built-in ShadowCaster in SceneRenderer.
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareBuiltInForwardAddDraw(
        (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)[] passes,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> baseEnabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        ShaderPreviewLight mainLight,
        Scene3DShaderPrepareOptions options,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        CancellationToken cancellationToken)
    {
        var predicate = isPassCompatible ?? IsSceneCompatiblePass;
        for (int i = 0; i < passes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal || !definition.HasGraphicsProgram || !IsMode(definition, "ForwardAdd"))
            {
                continue;
            }

            try
            {
                var passDeclared = WithReaderLock(owner, () => new HashSet<string>(owner.GetKeywords(definition), StringComparer.Ordinal));
                var addKeywords = new HashSet<string>(baseEnabledKeywords, StringComparer.Ordinal);
                addKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
                addKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
                addKeywords.Remove("DIRECTIONAL");
                addKeywords.Remove("SHADOWS_SCREEN");
                addKeywords.Remove("VERTEXLIGHT_ON");
                addKeywords.Remove("LIGHTMAP_OFF");
                addKeywords.Remove("DIRLIGHTMAP_OFF");
                addKeywords.Remove("DYNAMICLIGHTMAP_OFF");
                addKeywords.Remove("FOG_LINEAR");
                addKeywords.Remove("FOG_EXP");
                addKeywords.Remove("FOG_EXP2");
                addKeywords.Add("SHADOWS_OFF");

                var allowed = new HashSet<string>(StringComparer.Ordinal);
                if (passDeclared.Contains("POINT"))
                {
                    addKeywords.Add("POINT");
                    allowed.Add("POINT");
                }
                else if (passDeclared.Contains("SPOT"))
                {
                    addKeywords.Add("SPOT");
                    allowed.Add("SPOT");
                }
                else if (passDeclared.Contains("DIRECTIONAL"))
                {
                    addKeywords.Add("DIRECTIONAL");
                }

                string? fogKeyword = GetFogKeyword(options.FogMode);
                if (fogKeyword != null && passDeclared.Contains(fogKeyword))
                {
                    addKeywords.Add(fogKeyword);
                    allowed.Add(fogKeyword);
                }

                var pass = WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, addKeywords, values, pipelineProvider.AllowRelaxedKeywordMatching, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = TryPrepareInstancedPassVariant(owner, ownerSub, definition, pass, values, predicate);
                return new ShaderPreviewDraw(pass, mainLight) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                // Optional ForwardAdd pass; skip gracefully when unsupported.
            }
        }

        return null;
    }
}
