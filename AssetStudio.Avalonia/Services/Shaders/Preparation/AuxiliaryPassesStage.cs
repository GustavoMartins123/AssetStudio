using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Auxiliary pass selection and preparation: DecalEmissive (HDRP &amp; URP), URP DepthNormals,
/// HDRP Depth / DecalBufferDepth / DistortionVectors, ShadowCaster, and Built-in ForwardAdd.
/// Every skipped optional pass emits a structured non-fatal <see cref="ShaderPreparationDiagnostic"/>
/// without degrading <see cref="ShaderPreviewScene.FallbackKind"/>.
/// </summary>
internal static class AuxiliaryPassesStage
{
    internal static void PreparePreAnimationAuxiliaryPasses(ShaderPreparationContext ctx)
    {
        ctx.IsHdrpDistortionOnly = ctx.HdrpColorPass != null && ShaderPassFilter.IsMode(ctx.HdrpColorPass, "DistortionVectors");
        ctx.HdrpDistortionDraw = ctx.IsHdrpDistortionOnly && ctx.PreparedDraws.Length > 0 ? ctx.PreparedDraws[0] : null;

        PrepareHdrpDecalEmissive(ctx);
        PrepareUrpDecalEmissive(ctx);
        PrepareUrpDepthNormals(ctx);
        PrepareHdrpDepthAndDecalBufferDepth(ctx);
        PrepareHdrpDistortion(ctx);
        PrepareShadowCasterAndForwardAdd(ctx);
    }

    internal static void PreparePostAnimationAuxiliaryInputs(ShaderPreparationContext ctx)
    {
        if (ctx.ShadowCasterDraw != null)
        {
            try
            {
                ResourceAndBindingValidationStage.PrepareInputs(ctx, ctx.ShadowCasterDraw, output: null);
                ctx.ShadowCasterDraw = ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, ctx.ShadowCasterDraw, "AuxiliaryPasses");
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                ctx.Diagnostics.RecordDiagnostic(
                    "ShadowCasterInputsSkipped",
                    "AuxiliaryPasses",
                    $"Skipped optional ShadowCaster pass inputs for '{ctx.ShadowCasterDraw.Pass.PassName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    ctx.ShadowCasterDraw.Pass.PassName);
                ctx.ShadowCasterDraw = null;
            }
        }

        if (ctx.ForwardAddDraw != null)
        {
            try
            {
                ResourceAndBindingValidationStage.PrepareInputs(ctx, ctx.ForwardAddDraw, output: null);
                ctx.ForwardAddDraw = ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, ctx.ForwardAddDraw, "AuxiliaryPasses");
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                ctx.Diagnostics.RecordDiagnostic(
                    "ForwardAddInputsSkipped",
                    "AuxiliaryPasses",
                    $"Skipped optional ForwardAdd pass inputs for '{ctx.ForwardAddDraw.Pass.PassName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    ctx.ForwardAddDraw.Pass.PassName);
                ctx.ForwardAddDraw = null;
            }
        }
    }

    private static void PrepareHdrpDecalEmissive(ShaderPreparationContext ctx)
    {
        if (!ctx.HdrpDecalProjector || !ctx.Values.TryGetValue("_AffectEmission", out var affectEmission) || affectEmission.X == 0f)
        {
            return;
        }

        var emissiveDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && ShaderPassFilter.IsMode(p.Pass, "DecalProjectorForwardEmissive")
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (emissiveDef.Pass == null)
        {
            return;
        }

        var emissivePass = ShaderPassFilter.WithReaderLock(emissiveDef.Reader, () =>
            HdrpRenderPipelineProvider.PrepareDecalProjectorEmissivePass(
                emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, ctx.EnabledKeywords, ctx.Values, ctx.EffectivePassPredicate, ctx.SceneOptions?.HdrpSettings));
        var emissiveDraw = new ShaderPreviewDraw(emissivePass, ctx.Lights[0]);
        ResourceAndBindingValidationStage.PrepareInputs(ctx, emissiveDraw, output: null);
        ctx.HdrpDecalEmissiveDraw = emissiveDraw;
    }

    private static void PrepareUrpDecalEmissive(ShaderPreparationContext ctx)
    {
        if (!ctx.UrpDecalProjector || ctx.UrpDecalPass == null
            || ShaderPassFilter.IsMode(ctx.UrpDecalPass, "DecalProjectorForwardEmissive")
            || ctx.SceneOptions?.UrpSettings is { DecalTechnique: 2 }
            || (ctx.Values.TryGetValue("_AffectEmission", out var urpAffectEmission) && urpAffectEmission.X == 0f))
        {
            return;
        }

        var emissiveDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && ShaderPassFilter.IsMode(p.Pass, "DecalProjectorForwardEmissive")
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (emissiveDef.Pass == null)
        {
            return;
        }

        try
        {
            var (emissiveKw, emissiveAllowed) = ShaderPassFilter.WithReaderLock(emissiveDef.Reader, () =>
                UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(emissiveDef.Reader, emissiveDef.Pass, ctx.EnabledKeywords, ctx.SceneOptions?.UrpSettings));
            var emissivePass = ShaderPassFilter.WithReaderLock(emissiveDef.Reader, () =>
                VariantPairMatcher.PrepareUniversalPassBestMatch(emissiveDef.Reader, emissiveDef.Sub, emissiveDef.Pass, emissiveKw, ctx.Values, emissiveAllowed, ctx.EffectivePassPredicate));
            var candidateEmissive = new ShaderPreviewDraw(emissivePass, ctx.Lights[0]);
            ResourceAndBindingValidationStage.PrepareInputs(ctx, candidateEmissive, output: null);
            ctx.UrpDecalEmissiveDraw = candidateEmissive;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                "UrpDecalEmissiveSkipped",
                "AuxiliaryPasses",
                $"Skipped optional URP DecalProjectorForwardEmissive pass '{emissiveDef.Pass.DisplayName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                emissiveDef.Pass.DisplayName);
            ctx.UrpDecalEmissiveDraw = null;
        }
    }

    private static void PrepareUrpDepthNormals(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.UrpDecalProjector || ctx.ForceLinearSkybox
            || ctx.PipelineProvider.Kind != RenderPipelineKind.Urp
            || ctx.SceneOptions?.UrpSettings is not { RequiresDepthNormalsPrepass: true } urpPrepassSettings
            || ctx.RenderQueue > 2500)
        {
            return;
        }

        var depthNormalsDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && (ShaderPassFilter.IsMode(p.Pass, "DepthNormals") || ShaderPassFilter.IsMode(p.Pass, "DepthNormalsOnly"))
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (depthNormalsDef.Pass == null)
        {
            return;
        }

        try
        {
            var dnKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
            var dnAllowed = new HashSet<string>(StringComparer.Ordinal);
            var dnDeclared = ShaderPassFilter.WithReaderLock(depthNormalsDef.Reader, () => depthNormalsDef.Reader.GetDeclaredKeywords(depthNormalsDef.Pass));
            if (urpPrepassSettings.DecalLayers && dnDeclared.Contains("_WRITE_RENDERING_LAYERS"))
            {
                dnKeywords.Add("_WRITE_RENDERING_LAYERS");
                dnAllowed.Add("_WRITE_RENDERING_LAYERS");
            }
            var dnPass = ShaderPassFilter.WithReaderLock(depthNormalsDef.Reader, () =>
                VariantPairMatcher.PrepareUniversalPassBestMatch(depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnKeywords, ctx.Values, dnAllowed, ctx.EffectivePassPredicate));
            var instancedDnPass = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values)
                ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                    depthNormalsDef.Reader, depthNormalsDef.Sub, depthNormalsDef.Pass, dnPass, ctx.Values, ctx.EffectivePassPredicate,
                    CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                : null;
            var candidateDn = new ShaderPreviewDraw(dnPass, ctx.Lights[0]) { InstancedPass = instancedDnPass };
            ResourceAndBindingValidationStage.PrepareInputs(ctx, candidateDn, output: null);
            ctx.UrpDepthNormalsDraw = ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, candidateDn, "AuxiliaryPasses");
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                "UrpDepthNormalsSkipped",
                "AuxiliaryPasses",
                $"Skipped optional URP DepthNormals pass '{depthNormalsDef.Pass.DisplayName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                depthNormalsDef.Pass.DisplayName);
            ctx.UrpDepthNormalsDraw = null;
        }
    }

    private static void PrepareHdrpDepthAndDecalBufferDepth(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.IsHdrpDistortionOnly
            || ctx.SceneOptions?.ScenePipeline != RenderPipelineKind.Hdrp
            || ctx.HdrpColorPass is not { LightMode: not ("DBufferMesh" or "DBufferProjector") }
            || ctx.RenderQueue > 2500)
        {
            return;
        }

        var color = ctx.PreparedDraws[0].Pass;
        bool needsDepth = HdrpPipelineRules.RequiresDepthPrepassForEqualZTest(color);
        if (!needsDepth && ctx.SceneOptions.HdrpSettings is not { Decals: true })
        {
            return;
        }

        bool isForwardOnly = color.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
        string depthMode = isForwardOnly ? "DepthForwardOnly" : "DepthOnly";
        var depth = FindDepthPass(ctx, depthMode);
        if (depth.Pass == null && isForwardOnly)
        {
            depth = FindDepthPass(ctx, "DepthOnly");
        }

        if (depth.Pass != null)
        {
            var pass = ShaderPassFilter.WithReaderLock(depth.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                depth.Reader, depth.Sub, depth.Pass, ctx.EnabledKeywords, ctx.Values, ctx.EffectivePassPredicate,
                ctx.SceneOptions.HdrpSettings, ctx.SceneOptions, ctx.RenderQueue));
            bool allowInstancing = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values);
            var instancedDepthPass = allowInstancing
                ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                    depth.Reader, depth.Sub, depth.Pass, pass, ctx.Values, ctx.EffectivePassPredicate,
                    CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                : null;
            var hdrpDepthDraw = new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedDepthPass };
            ResourceAndBindingValidationStage.PrepareInputs(ctx, hdrpDepthDraw, output: null);
            hdrpDepthDraw = ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, hdrpDepthDraw, "AuxiliaryPasses");
            ctx.HdrpDepthDraw = hdrpDepthDraw;

            if (ctx.SceneOptions.HdrpSettings is { Decals: true })
            {
                if (pass.Keywords.Contains("WRITE_DECAL_BUFFER") || pass.Keywords.Contains("WRITE_DECAL_BUFFER_AND_RENDERING_LAYER"))
                {
                    ctx.HdrpDecalBufferDepthDraw = hdrpDepthDraw;
                }
                else
                {
                    var decalDepthPass = ShaderPassFilter.WithReaderLock(depth.Reader, () =>
                        HdrpRenderPipelineProvider.TryPrepareDecalBufferDepthPass(
                            depth.Reader, depth.Sub, depth.Pass, ctx.EnabledKeywords, ctx.Values, ctx.EffectivePassPredicate,
                            ctx.SceneOptions.HdrpSettings, ctx.SceneOptions, ctx.RenderQueue));
                    if (decalDepthPass != null)
                    {
                        var instancedDecalDepthPass = allowInstancing
                            ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                                depth.Reader, depth.Sub, depth.Pass, decalDepthPass, ctx.Values, ctx.EffectivePassPredicate,
                                CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                            : null;
                        var candidateDecalDepth = new ShaderPreviewDraw(decalDepthPass, ctx.Lights[0]) { InstancedPass = instancedDecalDepthPass };
                        try
                        {
                            ResourceAndBindingValidationStage.PrepareInputs(ctx, candidateDecalDepth, output: null);
                            ctx.HdrpDecalBufferDepthDraw = ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, candidateDecalDepth, "AuxiliaryPasses");
                        }
                        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
                        {
                            ctx.Diagnostics.RecordDiagnostic(
                                "HdrpDecalBufferDepthSkipped",
                                "AuxiliaryPasses",
                                $"Skipped optional HDRP decal-buffer depth pass '{decalDepthPass.PassName}': {error.Message}",
                                ShaderPreparationDiagnosticSeverity.Info,
                                decalDepthPass.PassName);
                            ctx.HdrpDecalBufferDepthDraw = null;
                        }
                    }
                }
            }
        }
        else if (needsDepth)
        {
            throw new NotSupportedException($"HDRP pass '{color.PassName}' tests for equal depth and requires '{depthMode}'.");
        }
    }

    private static (ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass) FindDepthPass(
        ShaderPreparationContext ctx,
        string mode) =>
        ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && p.Pass.LightMode.Equals(mode, StringComparison.OrdinalIgnoreCase)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));

    private static void PrepareHdrpDistortion(ShaderPreparationContext ctx)
    {
        bool hasDistortionEnable = ctx.Values.TryGetValue("_DistortionEnable", out var distortionEnable);
        bool hasDistortionEnabled = ctx.Values.TryGetValue("_DistortionEnabled", out var distortionEnabled);
        if (ctx.HdrpDecalProjector || ctx.IsHdrpDistortionOnly
            || ctx.PipelineProvider.Kind != RenderPipelineKind.Hdrp
            || ctx.SceneOptions?.ScenePipeline != RenderPipelineKind.Hdrp
            || (hasDistortionEnable && distortionEnable.X == 0f)
            || (hasDistortionEnabled && distortionEnabled.X == 0f)
            || (!hasDistortionEnable && !hasDistortionEnabled
                && ctx.RenderQueue <= 2500
                && !ctx.EnabledKeywords.Contains("_SURFACE_TYPE_TRANSPARENT")))
        {
            return;
        }

        var distortionDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && ShaderPassFilter.IsMode(p.Pass, "DistortionVectors")
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (distortionDef.Pass == null)
        {
            return;
        }

        try
        {
            var distortionPass = ShaderPassFilter.WithReaderLock(distortionDef.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                distortionDef.Reader, distortionDef.Sub, distortionDef.Pass, ctx.EnabledKeywords, ctx.Values, ctx.EffectivePassPredicate,
                ctx.SceneOptions.HdrpSettings, ctx.SceneOptions, ctx.RenderQueue));
            var candidateDistortion = new ShaderPreviewDraw(distortionPass, ctx.Lights[0]);
            ResourceAndBindingValidationStage.PrepareInputs(ctx, candidateDistortion, output: null);
            ctx.HdrpDistortionDraw = candidateDistortion;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                "HdrpDistortionSkipped",
                "AuxiliaryPasses",
                $"Skipped optional HDRP DistortionVectors pass '{distortionDef.Pass.DisplayName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                distortionDef.Pass.DisplayName);
            ctx.HdrpDistortionDraw = null;
        }
    }

    private static void PrepareShadowCasterAndForwardAdd(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.UrpDecalProjector || ctx.SceneOptions == null || ctx.ForceLinearSkybox
            || ctx.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles))
        {
            return;
        }

        if (!ShaderPassFilter.IsShaderPassDisabled(ctx.Material, "ShadowCaster"))
        {
            ctx.ShadowCasterDraw = ctx.PipelineProvider.Kind == RenderPipelineKind.Hdrp
                ? (ctx.HdrpColorPass is not null && HdrpPipelineRules.IsNonInstancedOrNonShadowPassMode(ctx.HdrpColorPass.LightMode)
                    ? null
                    : TryPrepareHdrpShadowCasterDraw(ctx))
                : TryPrepareShadowCasterDraw(ctx);
        }

        if (ctx.IsBuiltInPipeline && ctx.SceneOptions.EnableAdditionalLights && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, "ForwardAdd"))
        {
            ctx.ForwardAddDraw = TryPrepareBuiltInForwardAddDraw(ctx);
        }
    }

    private static ShaderPreviewDraw? TryPrepareHdrpShadowCasterDraw(ShaderPreparationContext ctx)
    {
        var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
        var passes = ctx.Passes;
        for (int i = 0; i < passes.Length; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal
                || !definition.HasGraphicsProgram
                || !ShaderPassFilter.IsMode(definition, "ShadowCaster")
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.Name)
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.LightMode))
            {
                continue;
            }

            try
            {
                var pass = ShaderPassFilter.WithReaderLock(owner, () => HdrpRenderPipelineProvider.PrepareShadowCasterPass(
                    owner, ownerSub, definition, ctx.EnabledKeywords, ctx.Values, predicate));
                if (!predicate(pass))
                {
                    continue;
                }
                var instancedPass = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values)
                    ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                        owner, ownerSub, definition, pass, ctx.Values, predicate, CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                    : null;
                return new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                ctx.Diagnostics.RecordDiagnostic(
                    "ShadowCasterPassSkipped",
                    "AuxiliaryPasses",
                    $"Skipped optional HDRP ShadowCaster pass '{definition.DisplayName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    definition.DisplayName);
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareShadowCasterDraw(ShaderPreparationContext ctx)
    {
        var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
        var passes = ctx.Passes;
        for (int i = 0; i < passes.Length; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (!ShaderPassFilter.WithReaderLock(owner, () => ShaderPassFilter.IsShadowCasterPass(owner, definition)))
            {
                continue;
            }

            try
            {
                var shadowKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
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
                if (ctx.PipelineProvider.Kind == RenderPipelineKind.BuiltIn)
                {
                    shadowKeywords.Add("SHADOWS_DEPTH");
                    allowed.Add("SHADOWS_DEPTH");
                }

                var pass = ShaderPassFilter.WithReaderLock(owner, () => ctx.PipelineProvider.Kind == RenderPipelineKind.Urp
                    ? VariantPairMatcher.PrepareUniversalPassBestMatch(owner, ownerSub, definition, shadowKeywords, ctx.Values, allowed, predicate)
                    : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                        owner, ownerSub, definition, shadowKeywords, ctx.Values, allowRelaxed: true, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values)
                    ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                        owner, ownerSub, definition, pass, ctx.Values, predicate, CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                    : null;
                return new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                ctx.Diagnostics.RecordDiagnostic(
                    "ShadowCasterPassSkipped",
                    "AuxiliaryPasses",
                    $"Skipped optional ShadowCaster pass '{definition.DisplayName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    definition.DisplayName);
            }
        }

        return null;
    }

    private static ShaderPreviewDraw? TryPrepareBuiltInForwardAddDraw(ShaderPreparationContext ctx)
    {
        var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
        var passes = ctx.Passes;
        var options = ctx.SceneOptions!;
        for (int i = 0; i < passes.Length; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal || !definition.HasGraphicsProgram || !ShaderPassFilter.IsMode(definition, "ForwardAdd"))
            {
                continue;
            }

            try
            {
                var passDeclared = ShaderPassFilter.WithReaderLock(owner, () => new HashSet<string>(owner.GetKeywords(definition), StringComparer.Ordinal));
                var addKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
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

                string? fogKeyword = ShaderPassFilter.GetFogKeyword(options.FogMode);
                if (fogKeyword != null && passDeclared.Contains(fogKeyword))
                {
                    addKeywords.Add(fogKeyword);
                    allowed.Add(fogKeyword);
                }

                var pass = ShaderPassFilter.WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, addKeywords, ctx.Values, ctx.PipelineProvider.AllowRelaxedKeywordMatching, allowed, predicate));

                if (!predicate(pass))
                {
                    continue;
                }

                var instancedPass = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values)
                    ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                        owner, ownerSub, definition, pass, ctx.Values, predicate, CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                    : null;
                return new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedPass };
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                ctx.Diagnostics.RecordDiagnostic(
                    "ForwardAddPassSkipped",
                    "AuxiliaryPasses",
                    $"Skipped optional Built-in ForwardAdd pass '{definition.DisplayName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    definition.DisplayName);
            }
        }

        return null;
    }
}
