using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 6 and 8: Main color-pass iteration, subprogram/variant selection across HDRP/URP/Built-in/CustomSRP,
/// Scene 3D fallback cascade with explicit degradation diagnostics, and instanced pass variant pairing.
/// </summary>
internal static class VariantSelectionStage
{
    internal static bool MaterialAllowsInstancing(
        Material? material,
        IReadOnlySet<string> enabledKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values) =>
        material == null
        || material.m_EnableInstancingVariants
        || enabledKeywords.Contains("INSTANCING_ON")
        || (values.TryGetValue("_EnableInstancing", out var enableInstancing) && enableInstancing.X > 0.5f);

    internal static void Execute(ShaderPreparationContext ctx)
    {
        long startTicks = Stopwatch.GetTimestamp();
        try
        {
            ExecuteCore(ctx);
        }
        finally
        {
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.VariantSelection,
                Stopwatch.GetTimestamp() - startTicks);
        }
    }

    private static void ExecuteCore(ShaderPreparationContext ctx)
    {
        var operations = new List<ShaderPreviewOperation>();
        List<string>? srpPassErrors = null;
        bool primaryUniversalForwardFailed = false;

        var passes = ctx.Passes;
        var cameraPreview = ctx.CameraPreview;
        var pipelineProvider = ctx.PipelineProvider;
        var enabledPassDefinitions = ctx.EnabledPassDefinitions;
        var lightingPass = ctx.LightingPass;
        var lights = ctx.Lights;
        var sceneOptions = ctx.SceneOptions;
        var material = ctx.Material;
        var values = ctx.Values;
        var enabled = ctx.EnabledKeywords;
        var effectivePassPredicate = ctx.EffectivePassPredicate;

        for (int passIndex = 0; passIndex < passes.Length; passIndex++)
        {
            ctx.CancellationToken.ThrowIfCancellationRequested();
            if (cameraPreview != null && !cameraPreview.PassIndices.Contains(passIndex))
            {
                continue;
            }

            var (owner, ownerSub, definition) = passes[passIndex];
            if (definition.Type == PassType.Grab)
            {
                operations.Add(new ShaderPreviewGrab(definition.Name, definition.CaptureOnce));
                continue;
            }

            bool isColorPass = ctx.HdrpColorPass != null ? ReferenceEquals(definition, ctx.HdrpColorPass)
                : ctx.UrpDecalPass != null ? ReferenceEquals(definition, ctx.UrpDecalPass)
                : ctx.Rendering2D ? ReferenceEquals(definition, ctx.Renderer2DPass)
                : ShaderPassFilter.WithReaderLock(owner, () =>
                    pipelineProvider is UrpRenderPipelineProvider urp
                        ? urp.IsColorPass(owner, definition, enabledPassDefinitions, lightingPass, lights.Count,
                            sceneOptions?.UrpSettings, ctx.UrpTransparent)
                        : pipelineProvider.IsColorPass(owner, definition, enabledPassDefinitions, lightingPass, lights.Count));

            if (!isColorPass
                || ShaderPassFilter.IsShaderPassDisabled(material, definition.Name)
                || ShaderPassFilter.IsShaderPassDisabled(material, definition.LightMode))
            {
                continue;
            }

            bool additive = ctx.IsBuiltInPipeline && ShaderPassFilter.IsMode(definition, "ForwardAdd");
            try
            {
                IReadOnlySet<string> basePassKeywords = ctx.Serialized && ctx.IsBuiltInPipeline
                    ? UnityChanToonPreview.PassKeywords(owner, definition, values, enabled)
                    : enabled;

                LegacyShaderPreviewPass pass;
                if (ctx.HdrpColorPass != null)
                {
                    pass = ShaderPassFilter.WithReaderLock(owner, () => ctx.HdrpDecalProjector
                        ? HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings)
                        : HdrpRenderPipelineProvider.PreparePass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings, sceneOptions, ctx.RenderQueue));
                }
                else if (ctx.UrpDecalPass != null)
                {
                    var (decalKw, decalAllowed) = ShaderPassFilter.WithReaderLock(owner, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(owner, definition, basePassKeywords, sceneOptions?.UrpSettings));
                    pass = ShaderPassFilter.WithReaderLock(owner, () =>
                        VariantPairMatcher.PrepareUniversalPassBestMatch(owner, ownerSub, definition, decalKw, values, decalAllowed, effectivePassPredicate));
                }
                else
                {
                    pass = PrepareColorPassWithFallback(
                        owner, ownerSub, definition, pipelineProvider, basePassKeywords, values,
                        ctx.ForceLinearSkybox ? null : sceneOptions,
                        ctx.ForceLinearSkybox ? null : effectivePassPredicate,
                        out bool usedFallbackVariant,
                        out string? degradationReason);
                    if (usedFallbackVariant)
                    {
                        string note = string.IsNullOrWhiteSpace(degradationReason)
                            ? $"Degraded color pass '{definition.DisplayName}' to minimal/relaxed Scene 3D variant"
                            : $"Degraded color pass '{definition.DisplayName}' to minimal/relaxed Scene 3D variant ({degradationReason})";
                        ctx.Diagnostics.RecordFallbackNote(note);
                        ctx.Diagnostics.RecordDiagnostic(
                            "ColorPassDegraded",
                            "VariantSelection",
                            note,
                            ShaderPreparationDiagnosticSeverity.Warning,
                            definition.DisplayName);
                    }
                }

                if (additive)
                {
                    for (int i = 1; i < lights.Count; i++)
                    {
                        operations.Add(new ShaderPreviewDraw(pass, lights[i]));
                    }
                }
                else
                {
                    LegacyShaderPreviewPass? instancedPass = null;
                    bool eligibleForInstancing = sceneOptions != null
                        && !ctx.ForceLinearSkybox
                        && !ctx.HdrpDecalProjector
                        && !ctx.UrpDecalProjector
                        && ctx.RenderQueue <= 2500
                        && ctx.Geometry is ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                        && sceneOptions.TerrainLayers == null
                        && MaterialAllowsInstancing(material, enabled, values)
                        && !InstancedVariantSelector.IsPassTransparentForInstancing(pass, values, ctx.RenderQueue)
                        && (ctx.HdrpColorPass == null || !HdrpPipelineRules.IsNonInstancedOrNonShadowPassMode(ctx.HdrpColorPass.LightMode));
                    if (eligibleForInstancing)
                    {
                        instancedPass = InstancedVariantSelector.TryPrepareInstancedPassVariant(
                            owner, ownerSub, definition, pass, values, effectivePassPredicate,
                            CompatibilityAndFallbackStage.IsSceneCompatiblePass);
                    }

                    var draw = new ShaderPreviewDraw(pass, lights[0], ctx.Geometry == ShaderPreviewGeometry.Skybox ? GetSkyboxSide(pass) : -1)
                    {
                        InstancedPass = instancedPass
                    };
                    if (ctx.GuiShader && SerializedGuiShaderPreview.IsRoundedRect(ctx.Reader.Name))
                    {
                        draw = draw with { VectorArrays = SerializedGuiShaderPreview.RoundedRectArrays };
                    }
                    operations.Add(draw);
                }
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                if (!ctx.IsBuiltInPipeline)
                {
                    srpPassErrors ??= [];
                    srpPassErrors.Add($"{owner.Name} · {definition.DisplayName}. {error.Message}");
                    if (ShaderPassFilter.IsPrimaryUniversalForwardMode(definition.LightMode))
                    {
                        primaryUniversalForwardFailed = true;
                    }
                    continue;
                }
                throw new NotSupportedException($"{owner.Name} · {definition.DisplayName}. {error.Message}", error);
            }
        }

        ctx.Operations = operations;
        ctx.SrpPassErrors = srpPassErrors;
        ctx.PrimaryUniversalForwardFailed = primaryUniversalForwardFailed;
        var drawList = new List<ShaderPreviewDraw>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is ShaderPreviewDraw preparedDraw)
            {
                drawList.Add(preparedDraw);
            }
        }
        ctx.PreparedDraws = drawList.Count == 0 ? [] : drawList.ToArray();
    }

    internal static LegacyShaderPreviewPass PrepareColorPassWithFallback(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        IRenderPipelineProvider pipelineProvider,
        IReadOnlySet<string> basePassKeywords,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Scene3DShaderPrepareOptions? sceneOptions,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        out bool usedFallbackVariant,
        out string? degradationReason)
    {
        usedFallbackVariant = false;
        degradationReason = null;
        isPassCompatible ??= sceneOptions != null ? CompatibilityAndFallbackStage.IsSceneCompatiblePass : null;
        IReadOnlySet<string> primaryKeywords = basePassKeywords;
        IReadOnlySet<string>? primaryAllowed = null;
        if (sceneOptions != null)
        {
            var (scenePassKeywords, sceneAllowed) = ShaderPassFilter.WithReaderLock(owner, () =>
                Scene3DKeywordPolicy.BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, sceneOptions));
            primaryKeywords = scenePassKeywords;
            primaryAllowed = sceneAllowed;
        }

        if (pipelineProvider.Kind == RenderPipelineKind.Urp)
        {
            return PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);
        }

        LegacyShaderPreviewPass? firstCompiled = null;
        string? firstIncompatibilityReason = null;
        Exception? firstError = null;
        try
        {
            var prepared = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);
            if (isPassCompatible == null || isPassCompatible(prepared))
            {
                return prepared;
            }
            firstCompiled = prepared;
            firstIncompatibilityReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(prepared);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
        {
            firstError = ex;
        }

        // Graceful Scene 3D fallback: if the feature-rich Scene 3D variant failed compilation or scene compatibility,
        // retry with minimal/base Scene 3D keywords (no shadows, lightmap, fog, or additional lights).
        if (sceneOptions != null && Scene3DKeywordPolicy.HasAnySceneRuntimeFeature(sceneOptions))
        {
            try
            {
                var (minimalKeywords, minimalAllowed) = ShaderPassFilter.WithReaderLock(owner, () =>
                    Scene3DKeywordPolicy.BuildScene3DPassKeywords(owner, definition, pipelineProvider.Kind, basePassKeywords, values, Scene3DKeywordPolicy.MinimalScene3DOptions));
                var minimalPass = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, minimalKeywords, values, minimalAllowed, isPassCompatible);
                if (isPassCompatible == null || isPassCompatible(minimalPass))
                {
                    usedFallbackVariant = true;
                    degradationReason = firstIncompatibilityReason ?? firstError?.Message;
                    return minimalPass;
                }
                if (firstCompiled == null)
                {
                    firstCompiled = minimalPass;
                    firstIncompatibilityReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(minimalPass);
                }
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
                var basePass = ShaderPassFilter.WithReaderLock(owner, () => RenderPipelineKeywordMatcher.PreparePassBestMatch(
                    owner, ownerSub, definition, basePassKeywords, values, allowRelaxed: true, allowedRuntimeKeywords: null, isPassCompatible: isPassCompatible));
                if (isPassCompatible == null || isPassCompatible(basePass))
                {
                    usedFallbackVariant = true;
                    degradationReason = firstIncompatibilityReason ?? firstError?.Message;
                    return basePass;
                }
                if (firstCompiled == null)
                {
                    firstCompiled = basePass;
                    firstIncompatibilityReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(basePass);
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                firstError ??= ex;
            }
        }

        if (firstCompiled != null)
        {
            usedFallbackVariant = true;
            degradationReason = firstIncompatibilityReason ?? CompatibilityAndFallbackStage.DescribePassIncompatibility(firstCompiled);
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
        ShaderPassFilter.WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
            ? VariantPairMatcher.PrepareUniversalPassBestMatch(owner, ownerSub, definition, passKeywords, values, allowedRuntimeKeywords, isPassCompatible)
            : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                owner, ownerSub, definition, passKeywords, values, pipelineProvider.AllowRelaxedKeywordMatching, allowedRuntimeKeywords, isPassCompatible));

    private static int GetSkyboxSide(LegacyShaderPreviewPass pass)
    {
        ReadOnlySpan<string> faces = ["_FrontTex", "_BackTex", "_LeftTex", "_RightTex", "_UpTex", "_DownTex"];
        var textures = pass.Fragment.Textures;
        for (int f = 0; f < faces.Length; f++)
        {
            string face = faces[f];
            for (int t = 0; t < textures.Length; t++)
            {
                if (textures[t].Name == face)
                {
                    return f;
                }
            }
        }
        return -1;
    }
}
