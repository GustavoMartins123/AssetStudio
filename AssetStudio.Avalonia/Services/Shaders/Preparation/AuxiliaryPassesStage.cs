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
        PrepareUrpDepthOnly(ctx);
        PrepareHdrpDepthAndDecalBufferDepth(ctx);
        PrepareHdrpTransparentAndMotionVectorPasses(ctx);
        PrepareHdrpDistortion(ctx);
        PrepareBuiltInDepthPasses(ctx);
        PrepareShadowCasterAndForwardAdd(ctx);
    }

    internal static void PreparePostAnimationAuxiliaryInputs(ShaderPreparationContext ctx)
    {
        ctx.ShadowCasterDraw = PrepareOptionalDrawInputs(ctx, ctx.ShadowCasterDraw, "ShadowCasterInputsSkipped", "ShadowCaster");
        ctx.ForwardAddDraw = PrepareOptionalDrawInputs(ctx, ctx.ForwardAddDraw, "ForwardAddInputsSkipped", "ForwardAdd");
        ctx.ForwardAddSpotDraw = PrepareOptionalDrawInputs(ctx, ctx.ForwardAddSpotDraw, "ForwardAddSpotInputsSkipped", "ForwardAdd (Spot)");
        ctx.ForwardAddDirectionalDraw = PrepareOptionalDrawInputs(ctx, ctx.ForwardAddDirectionalDraw, "ForwardAddDirectionalInputsSkipped", "ForwardAdd (Directional)");
        ctx.DepthNormalsDraw = PrepareOptionalDrawInputs(ctx, ctx.DepthNormalsDraw, "DepthNormalsInputsSkipped", "DepthNormals");
        ctx.DepthOnlyDraw = PrepareOptionalDrawInputs(ctx, ctx.DepthOnlyDraw, "DepthOnlyInputsSkipped", "DepthOnly");
        if (ctx.TypedAdditionalForwardAddDraws is { Count: > 0 } typedForwardAdd)
        {
            PrepareOptionalTypedForwardAddListInputs(ctx, typedForwardAdd, "ForwardAddInputsSkipped", "Additional ForwardAdd");
            ctx.AdditionalForwardAddDraws = typedForwardAdd.Count > 0
                ? typedForwardAdd.Select(static entry => entry.Draw).ToList()
                : null;
        }
        else
        {
            PrepareOptionalDrawListInputs(ctx, ctx.AdditionalForwardAddDraws, "ForwardAddInputsSkipped", "Additional ForwardAdd");
        }
        PrepareOptionalDrawListInputs(ctx, ctx.AdditionalShadowCasterDraws, "ShadowCasterInputsSkipped", "Additional ShadowCaster");
    }

    private static ShaderPreviewDraw? PrepareOptionalDrawInputs(
        ShaderPreparationContext ctx,
        ShaderPreviewDraw? draw,
        string diagnosticCode,
        string label)
    {
        if (draw == null)
        {
            return null;
        }

        try
        {
            ResourceAndBindingValidationStage.PrepareInputs(ctx, draw, output: null);
            return ResourceAndBindingValidationStage.EnsureInstancedDrawInputs(ctx, draw, "AuxiliaryPasses");
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                diagnosticCode,
                "AuxiliaryPasses",
                $"Skipped optional {label} pass inputs for '{draw.Pass.PassName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                draw.Pass.PassName);
            return null;
        }
    }

    private static void PrepareOptionalDrawListInputs(
        ShaderPreparationContext ctx,
        List<ShaderPreviewDraw>? draws,
        string diagnosticCode,
        string label)
    {
        if (draws == null || draws.Count == 0)
        {
            return;
        }

        for (int i = draws.Count - 1; i >= 0; i--)
        {
            var prepared = PrepareOptionalDrawInputs(ctx, draws[i], diagnosticCode, label);
            if (prepared == null)
            {
                draws.RemoveAt(i);
            }
            else
            {
                draws[i] = prepared;
            }
        }
    }

    private static void PrepareOptionalTypedForwardAddListInputs(
        ShaderPreparationContext ctx,
        List<BuiltInAdditionalForwardAddDraw>? draws,
        string diagnosticCode,
        string label)
    {
        if (draws == null || draws.Count == 0)
        {
            return;
        }

        for (int i = draws.Count - 1; i >= 0; i--)
        {
            var prepared = PrepareOptionalDrawInputs(ctx, draws[i].Draw, diagnosticCode, label);
            if (prepared == null)
            {
                draws.RemoveAt(i);
            }
            else
            {
                draws[i] = draws[i] with { Draw = prepared };
            }
        }
    }

    private static void AddAdditionalForwardAdd(ShaderPreparationContext ctx, LightType kind, ShaderPreviewDraw draw)
    {
        (ctx.AdditionalForwardAddDraws ??= []).Add(draw);
        (ctx.TypedAdditionalForwardAddDraws ??= []).Add(new BuiltInAdditionalForwardAddDraw(kind, draw));
    }

    private static void PrepareHdrpDecalEmissive(ShaderPreparationContext ctx)
    {
        bool isMeshDecal = !ctx.HdrpDecalProjector && ctx.HdrpColorPass != null && ShaderPassFilter.IsMode(ctx.HdrpColorPass, "DBufferMesh");
        if ((!ctx.HdrpDecalProjector && !isMeshDecal)
            || !ctx.Values.TryGetValue("_AffectEmission", out var affectEmission)
            || affectEmission.X == 0f)
        {
            return;
        }

        var emissiveDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && (isMeshDecal
                ? ShaderPassFilter.IsMode(p.Pass, "DecalMeshForwardEmissive")
                : (ShaderPassFilter.IsMode(p.Pass, "DecalProjectorForwardEmissive") || ShaderPassFilter.IsMode(p.Pass, "DecalMeshForwardEmissive")))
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
            || LwrpPipelineRules.IsLwrpOptions(ctx.SceneOptions)
            || ShaderPassFilter.IsMode(ctx.UrpDecalPass, "DecalProjectorForwardEmissive")
            || ShaderPassFilter.IsMode(ctx.UrpDecalPass, "DecalMeshForwardEmissive")
            || ctx.SceneOptions?.UrpSettings is { DecalTechnique: 2 }
            || (ctx.Values.TryGetValue("_AffectEmission", out var urpAffectEmission) && urpAffectEmission.X == 0f))
        {
            return;
        }

        var emissiveDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && (ShaderPassFilter.IsMode(p.Pass, "DecalProjectorForwardEmissive") || ShaderPassFilter.IsMode(p.Pass, "DecalMeshForwardEmissive"))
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
            bool isLwrp = LwrpPipelineRules.IsLwrpOptions(ctx.SceneOptions);
            var dnKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
            var dnAllowed = new HashSet<string>(StringComparer.Ordinal);
            var dnDeclared = ShaderPassFilter.WithReaderLock(depthNormalsDef.Reader, () => depthNormalsDef.Reader.GetDeclaredKeywords(depthNormalsDef.Pass));
            if (!isLwrp && (urpPrepassSettings.DecalLayers || urpPrepassSettings.LightLayers) && dnDeclared.Contains("_WRITE_RENDERING_LAYERS"))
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

    private static void PrepareUrpDepthOnly(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.UrpDecalProjector || ctx.ForceLinearSkybox
            || ctx.PipelineProvider.Kind != RenderPipelineKind.Urp
            || ctx.SceneOptions == null
            || ctx.RenderQueue > 2500
            || ctx.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles))
        {
            return;
        }

        var depthOnlyDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && ShaderPassFilter.IsMode(p.Pass, "DepthOnly")
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (depthOnlyDef.Pass == null)
        {
            return;
        }

        try
        {
            bool isLwrp = LwrpPipelineRules.IsLwrpOptions(ctx.SceneOptions);
            var doKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
            doKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
            doKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
            var doAllowed = new HashSet<string>(StringComparer.Ordinal);
            var doDeclared = ShaderPassFilter.WithReaderLock(depthOnlyDef.Reader, () => depthOnlyDef.Reader.GetDeclaredKeywords(depthOnlyDef.Pass));
            if (!isLwrp
                && ctx.SceneOptions.UrpSettings is { } urpSettings
                && (urpSettings.DecalLayers || urpSettings.LightLayers)
                && doDeclared.Contains("_WRITE_RENDERING_LAYERS"))
            {
                doKeywords.Add("_WRITE_RENDERING_LAYERS");
                doAllowed.Add("_WRITE_RENDERING_LAYERS");
            }
            var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
            var doPass = ShaderPassFilter.WithReaderLock(depthOnlyDef.Reader, () =>
                VariantPairMatcher.PrepareUniversalPassBestMatch(depthOnlyDef.Reader, depthOnlyDef.Sub, depthOnlyDef.Pass, doKeywords, ctx.Values, doAllowed, predicate));
            if (!predicate(doPass))
            {
                return;
            }
            var instancedDoPass = VariantSelectionStage.MaterialAllowsInstancing(ctx.Material, ctx.EnabledKeywords, ctx.Values)
                ? InstancedVariantSelector.TryPrepareInstancedPassVariant(
                    depthOnlyDef.Reader, depthOnlyDef.Sub, depthOnlyDef.Pass, doPass, ctx.Values, predicate,
                    CompatibilityAndFallbackStage.IsSceneCompatiblePass)
                : null;
            ctx.DepthOnlyDraw = new ShaderPreviewDraw(doPass, ctx.Lights[0]) { InstancedPass = instancedDoPass };
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                "UrpDepthOnlySkipped",
                "AuxiliaryPasses",
                $"Skipped optional URP DepthOnly pass '{depthOnlyDef.Pass.DisplayName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                depthOnlyDef.Pass.DisplayName);
            ctx.DepthOnlyDraw = null;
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

    private static void PrepareHdrpTransparentAndMotionVectorPasses(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.IsHdrpDistortionOnly
            || ctx.PipelineProvider.Kind != RenderPipelineKind.Hdrp
            || ctx.SceneOptions?.ScenePipeline != RenderPipelineKind.Hdrp)
        {
            return;
        }

        bool isTransparent = ctx.RenderQueue > 2500 || ctx.EnabledKeywords.Contains("_SURFACE_TYPE_TRANSPARENT");
        if (isTransparent)
        {
            ctx.HdrpTransparentBackfaceDraw = TryPrepareOptionalHdrpAuxiliaryPass(ctx, "TransparentBackface", "_TransparentBackfaceEnable", requireFlagIfPresent: true, "HdrpTransparentBackface");
            ctx.HdrpTransparentDepthPrepassDraw = TryPrepareOptionalHdrpAuxiliaryPass(ctx, "TransparentDepthPrepass", "_TransparentDepthPrepassEnable", requireFlagIfPresent: true, "HdrpTransparentDepthPrepass");
            ctx.HdrpTransparentDepthPostpassDraw = TryPrepareOptionalHdrpAuxiliaryPass(ctx, "TransparentDepthPostpass", "_TransparentDepthPostpassEnable", requireFlagIfPresent: true, "HdrpTransparentDepthPostpass");
        }

        ctx.HdrpMotionVectorsDraw = TryPrepareOptionalHdrpAuxiliaryPass(ctx, "MotionVectors", enableProperty: null, requireFlagIfPresent: false, "HdrpMotionVectors");

        if (ctx.HdrpColorPass is { LightMode: not ("DBufferMesh" or "DBufferProjector") }
            && ctx.HdrpDepthDraw == null
            && !isTransparent)
        {
            bool preferForwardDepth = ctx.HdrpColorPass.LightMode.Equals("ForwardOnly", StringComparison.OrdinalIgnoreCase);
            string primaryDepthMode = preferForwardDepth ? "DepthForwardOnly" : "DepthOnly";
            string fallbackDepthMode = preferForwardDepth ? "DepthOnly" : "DepthForwardOnly";
            var depthDef = FindDepthPass(ctx, primaryDepthMode);
            if (depthDef.Pass == null)
            {
                depthDef = FindDepthPass(ctx, fallbackDepthMode);
            }
            if (depthDef.Pass != null)
            {
                ctx.HdrpDepthDraw = TryPrepareOptionalHdrpAuxiliaryPass(ctx, depthDef.Pass.LightMode, enableProperty: null, requireFlagIfPresent: false, "HdrpDepthPass");
            }
        }
    }

    private static ShaderPreviewDraw? TryPrepareOptionalHdrpAuxiliaryPass(
        ShaderPreparationContext ctx,
        string lightMode,
        string? enableProperty,
        bool requireFlagIfPresent,
        string diagnosticPrefix)
    {
        if (requireFlagIfPresent
            && enableProperty != null
            && ctx.Values.TryGetValue(enableProperty, out var flag)
            && flag.X < 0.5f)
        {
            return null;
        }

        var passDef = ctx.Passes.FirstOrDefault(p => p.Pass.Type == PassType.Normal && p.Pass.HasGraphicsProgram
            && ShaderPassFilter.IsMode(p.Pass, lightMode)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.Name)
            && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, p.Pass.LightMode));
        if (passDef.Pass == null)
        {
            return null;
        }

        try
        {
            var pass = ShaderPassFilter.WithReaderLock(passDef.Reader, () => HdrpRenderPipelineProvider.PreparePass(
                passDef.Reader, passDef.Sub, passDef.Pass, ctx.EnabledKeywords, ctx.Values, ctx.EffectivePassPredicate,
                ctx.SceneOptions?.HdrpSettings, ctx.SceneOptions, ctx.RenderQueue));
            var draw = new ShaderPreviewDraw(pass, ctx.Lights[0]);
            ResourceAndBindingValidationStage.PrepareInputs(ctx, draw, output: null);
            ctx.Diagnostics.RecordDiagnostic(
                $"{diagnosticPrefix}Prepared",
                "AuxiliaryPasses",
                $"Prepared HDRP {lightMode} pass '{passDef.Pass.DisplayName}'.",
                ShaderPreparationDiagnosticSeverity.Info,
                passDef.Pass.DisplayName);
            return draw;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidDataException or InvalidOperationException)
        {
            ctx.Diagnostics.RecordDiagnostic(
                $"{diagnosticPrefix}Skipped",
                "AuxiliaryPasses",
                $"Skipped optional HDRP {lightMode} pass '{passDef.Pass.DisplayName}': {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                passDef.Pass.DisplayName);
            return null;
        }
    }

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

    private static void PrepareBuiltInDepthPasses(ShaderPreparationContext ctx)
    {
        if (ctx.HdrpDecalProjector || ctx.UrpDecalProjector || ctx.ForceLinearSkybox || !ctx.IsBuiltInPipeline || ctx.SceneOptions == null
            || ctx.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles))
        {
            return;
        }

        ctx.DepthOnlyDraw = TryPrepareBuiltInDepthPass(ctx, ["DepthOnly"], "BuiltInDepthOnlySkipped");
        ctx.DepthNormalsDraw = TryPrepareBuiltInDepthPass(ctx, ["DepthNormals", "DepthNormalsOnly"], "BuiltInDepthNormalsSkipped");
    }

    private static ShaderPreviewDraw? TryPrepareBuiltInDepthPass(
        ShaderPreparationContext ctx,
        string[] lightModes,
        string diagnosticCode)
    {
        var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
        var passes = ctx.Passes;
        for (int i = 0; i < passes.Length; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal
                || !definition.HasGraphicsProgram
                || !lightModes.Any(mode => ShaderPassFilter.IsMode(definition, mode))
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.Name)
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.LightMode))
            {
                continue;
            }

            try
            {
                var depthKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
                depthKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
                depthKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
                var pass = ShaderPassFilter.WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, depthKeywords, ctx.Values, ctx.PipelineProvider.AllowRelaxedKeywordMatching,
                    allowedRuntimeKeywords: null, predicate));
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
                    diagnosticCode,
                    "AuxiliaryPasses",
                    $"Skipped optional Built-in depth pass '{definition.DisplayName}': {error.Message}",
                    ShaderPreparationDiagnosticSeverity.Info,
                    definition.DisplayName);
            }
        }

        return null;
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
            if (ctx.PipelineProvider.Kind == RenderPipelineKind.Hdrp)
            {
                if (ctx.HdrpColorPass is not null && HdrpPipelineRules.IsNonInstancedOrNonShadowPassMode(ctx.HdrpColorPass.LightMode))
                {
                    ctx.ShadowCasterDraw = null;
                }
                else
                {
                    PrepareHdrpShadowCasterDraws(ctx);
                }
            }
            else
            {
                PrepareShadowCasterDraws(ctx);
            }
        }

        if (ctx.IsBuiltInPipeline && ctx.SceneOptions.EnableAdditionalLights && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, "ForwardAdd"))
        {
            PrepareBuiltInForwardAddDraws(ctx);
        }
    }

    private static void PrepareHdrpShadowCasterDraws(ShaderPreparationContext ctx)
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
                var draw = new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedPass };
                if (ctx.ShadowCasterDraw == null)
                {
                    ctx.ShadowCasterDraw = draw;
                }
                else
                {
                    (ctx.AdditionalShadowCasterDraws ??= []).Add(draw);
                }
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
    }

    private static void PrepareShadowCasterDraws(ShaderPreparationContext ctx)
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
                var draw = new ShaderPreviewDraw(pass, ctx.Lights[0]) { InstancedPass = instancedPass };
                if (ctx.ShadowCasterDraw == null)
                {
                    ctx.ShadowCasterDraw = draw;
                }
                else
                {
                    (ctx.AdditionalShadowCasterDraws ??= []).Add(draw);
                }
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
    }

    private static void PrepareBuiltInForwardAddDraws(ShaderPreparationContext ctx)
    {
        var predicate = ctx.EffectivePassPredicate ?? CompatibilityAndFallbackStage.IsSceneCompatiblePass;
        var passes = ctx.Passes;
        var options = ctx.SceneOptions!;
        string? fogKeyword = ShaderPassFilter.GetFogKeyword(options.FogMode);

        for (int i = 0; i < passes.Length; i++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            var (owner, ownerSub, definition) = passes[i];
            if (definition.Type != PassType.Normal
                || !definition.HasGraphicsProgram
                || !ShaderPassFilter.IsMode(definition, "ForwardAdd")
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.Name)
                || ShaderPassFilter.IsShaderPassDisabled(ctx.Material, definition.LightMode))
            {
                continue;
            }

            var passDeclared = ShaderPassFilter.WithReaderLock(owner, () => new HashSet<string>(owner.GetKeywords(definition), StringComparer.Ordinal));
            bool hasPoint = passDeclared.Contains("POINT");
            bool hasSpot = passDeclared.Contains("SPOT");
            bool hasSpotCookie = passDeclared.Contains("SPOT_COOKIE");
            bool hasDirectional = passDeclared.Contains("DIRECTIONAL");

            if (hasPoint)
            {
                var pointDraw = TryPrepareSingleForwardAddVariant(ctx, owner, ownerSub, definition, passDeclared, "POINT", fogKeyword, predicate);
                if (pointDraw != null)
                {
                    if (ctx.ForwardAddDraw == null)
                    {
                        ctx.ForwardAddDraw = pointDraw;
                    }
                    else
                    {
                        AddAdditionalForwardAdd(ctx, LightType.Point, pointDraw);
                    }
                }
            }

            if (hasSpot || hasSpotCookie)
            {
                ShaderPreviewDraw? spotDraw = null;
                if (hasSpot)
                {
                    spotDraw = TryPrepareSingleForwardAddVariant(ctx, owner, ownerSub, definition, passDeclared, "SPOT", fogKeyword, predicate);
                }
                if (spotDraw == null && hasSpotCookie)
                {
                    spotDraw = TryPrepareSingleForwardAddVariant(ctx, owner, ownerSub, definition, passDeclared, "SPOT_COOKIE", fogKeyword, predicate);
                }
                if (spotDraw != null)
                {
                    if (ctx.ForwardAddSpotDraw == null)
                    {
                        ctx.ForwardAddSpotDraw = spotDraw;
                    }
                    else
                    {
                        AddAdditionalForwardAdd(ctx, LightType.Spot, spotDraw);
                    }
                }
            }

            if (hasDirectional)
            {
                var dirDraw = TryPrepareSingleForwardAddVariant(ctx, owner, ownerSub, definition, passDeclared, "DIRECTIONAL", fogKeyword, predicate);
                if (dirDraw != null)
                {
                    if (ctx.ForwardAddDirectionalDraw == null)
                    {
                        ctx.ForwardAddDirectionalDraw = dirDraw;
                    }
                    else
                    {
                        AddAdditionalForwardAdd(ctx, LightType.Directional, dirDraw);
                    }
                }
            }

            if (!hasPoint && !hasSpot && !hasSpotCookie && !hasDirectional)
            {
                var genericDraw = TryPrepareSingleForwardAddVariant(ctx, owner, ownerSub, definition, passDeclared, lightKeyword: null, fogKeyword, predicate);
                if (genericDraw != null)
                {
                    if (ctx.ForwardAddDraw == null)
                    {
                        ctx.ForwardAddDraw = genericDraw;
                    }
                    else
                    {
                        AddAdditionalForwardAdd(ctx, LightType.Point, genericDraw);
                    }
                }
            }
        }
    }

    private static ShaderPreviewDraw? TryPrepareSingleForwardAddVariant(
        ShaderPreparationContext ctx,
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        HashSet<string> passDeclared,
        string? lightKeyword,
        string? fogKeyword,
        Func<LegacyShaderPreviewPass, bool> predicate)
    {
        try
        {
            var addKeywords = new HashSet<string>(ctx.EnabledKeywords, StringComparer.Ordinal);
            addKeywords.ExceptWith(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords);
            addKeywords.ExceptWith(RenderPipelineKeywordMatcher.LightmapKeywords);
            addKeywords.Remove("DIRECTIONAL");
            addKeywords.Remove("DIRECTIONAL_COOKIE");
            addKeywords.Remove("POINT");
            addKeywords.Remove("POINT_COOKIE");
            addKeywords.Remove("SPOT");
            addKeywords.Remove("SPOT_COOKIE");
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
            if (lightKeyword != null)
            {
                addKeywords.Add(lightKeyword);
                allowed.Add(lightKeyword);
            }

            if (fogKeyword != null && passDeclared.Contains(fogKeyword))
            {
                addKeywords.Add(fogKeyword);
                allowed.Add(fogKeyword);
            }

            var pass = ShaderPassFilter.WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                owner, ownerSub, definition, addKeywords, ctx.Values, ctx.PipelineProvider.AllowRelaxedKeywordMatching, allowed, predicate));

            if (!predicate(pass))
            {
                return null;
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
                $"Skipped optional Built-in ForwardAdd pass '{definition.DisplayName}' ({lightKeyword ?? "default"}): {error.Message}",
                ShaderPreparationDiagnosticSeverity.Info,
                definition.DisplayName);
            return null;
        }
    }
}
