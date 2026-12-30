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
                    ShaderVariantDiagnosticReport? hdrpFallbackReport = null;
                    pass = ShaderPassFilter.WithReaderLock(owner, () => ctx.HdrpDecalProjector
                        ? HdrpRenderPipelineProvider.PrepareDecalProjectorPass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings, out hdrpFallbackReport)
                        : HdrpRenderPipelineProvider.PreparePass(
                            owner, ownerSub, definition, basePassKeywords, values, effectivePassPredicate, sceneOptions?.HdrpSettings, sceneOptions, ctx.RenderQueue, out hdrpFallbackReport));
                    if (hdrpFallbackReport != null)
                    {
                        ctx.Diagnostics.RecordVariantReport(hdrpFallbackReport);
                        string hdrpNote = hdrpFallbackReport.Notes.Count > 0
                            ? string.Join("; ", hdrpFallbackReport.Notes)
                            : $"HDRP pass '{definition.DisplayName}' used strict fallback variant";
                        ctx.Diagnostics.RecordFallbackNote(hdrpNote);
                        ctx.Diagnostics.RecordDiagnostic(
                            "HdrpStrictFallback",
                            "VariantSelection",
                            hdrpNote,
                            ShaderPreparationDiagnosticSeverity.Warning,
                            definition.DisplayName);
                        foreach (var inc in hdrpFallbackReport.Incompatibilities)
                        {
                            ctx.Diagnostics.RecordIncompatibility(inc);
                        }
                    }
                    else
                    {
                        ctx.Diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                            owner, ownerSub, definition, pass, ShaderExecutionMode.OriginalNative,
                            CompatibilityAndFallbackStage.ResolveTargetBackendLabel(owner.Platform),
                            basePassKeywords, Array.Empty<ShaderVariantIncompatibility>(), Array.Empty<string>()));
                    }
                }
                else if (ctx.UrpDecalPass != null)
                {
                    var (decalKw, decalAllowed) = ShaderPassFilter.WithReaderLock(owner, () =>
                        UrpRenderPipelineProvider.BuildDecalProjectorPassKeywords(owner, definition, basePassKeywords, sceneOptions?.UrpSettings));
                    pass = ShaderPassFilter.WithReaderLock(owner, () =>
                        VariantPairMatcher.PrepareUniversalPassBestMatch(owner, ownerSub, definition, decalKw, values, decalAllowed, effectivePassPredicate));
                    RecordUrpMatchDiagnostics(ctx, owner, ownerSub, definition, pass, decalKw);
                }
                else
                {
                    var attemptIncompatibilities = new List<ShaderVariantIncompatibility>();
                    pass = PrepareColorPassWithFallback(
                        owner, ownerSub, definition, pipelineProvider, basePassKeywords, values,
                        ctx.ForceLinearSkybox ? null : sceneOptions,
                        ctx.ForceLinearSkybox ? null : effectivePassPredicate,
                        out bool usedFallbackVariant,
                        out string? degradationReason,
                        attemptIncompatibilities);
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
                        for (int i = 0; i < attemptIncompatibilities.Count; i++)
                        {
                            ctx.Diagnostics.RecordIncompatibility(attemptIncompatibilities[i]);
                        }
                        ctx.Diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                            owner, ownerSub, definition, pass, ShaderExecutionMode.CompatibleTranslation,
                            CompatibilityAndFallbackStage.ResolveTargetBackendLabel(owner.Platform),
                            basePassKeywords, attemptIncompatibilities, [note]));
                    }
                    else if (pipelineProvider.Kind == RenderPipelineKind.Urp)
                    {
                        RecordUrpMatchDiagnostics(ctx, owner, ownerSub, definition, pass, basePassKeywords);
                    }
                    else
                    {
                        ctx.Diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                            owner, ownerSub, definition, pass, ShaderExecutionMode.OriginalNative,
                            CompatibilityAndFallbackStage.ResolveTargetBackendLabel(owner.Platform),
                            basePassKeywords, attemptIncompatibilities, Array.Empty<string>()));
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
                        && (ctx.HdrpColorPass == null || !HdrpPipelineRules.IsNonInstancedOrNonShadowPassMode(ctx.HdrpColorPass.LightMode))
                        && !pass.LightMode.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase);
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
                string passErr = $"{owner.Name} · {definition.DisplayName}. {error.Message}";
                var incomp = new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    definition.DisplayName,
                    Stage: "Graphics",
                    Detail: error.Message);
                ctx.Diagnostics.RecordIncompatibility(incomp);
                ctx.Diagnostics.RecordDiagnostic(
                    "ColorPassFailed",
                    "VariantSelection",
                    passErr,
                    ShaderPreparationDiagnosticSeverity.Warning,
                    definition.DisplayName);
                ctx.Diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
                    owner, ownerSub, definition, compiledPass: null, ShaderExecutionMode.UnsupportedFallback,
                    CompatibilityAndFallbackStage.ResolveTargetBackendLabel(owner.Platform),
                    ctx.EnabledKeywords, [incomp], [passErr]));
                if (!ctx.IsBuiltInPipeline)
                {
                    srpPassErrors ??= [];
                    srpPassErrors.Add(passErr);
                    if (ShaderPassFilter.IsPrimaryUniversalForwardMode(definition.LightMode))
                    {
                        primaryUniversalForwardFailed = true;
                    }
                    continue;
                }
                throw new NotSupportedException(passErr, error);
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
        out string? degradationReason) =>
        PrepareColorPassWithFallback(
            owner, ownerSub, definition, pipelineProvider, basePassKeywords, values, sceneOptions, isPassCompatible,
            out usedFallbackVariant, out degradationReason, incompatibilities: null);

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
        out string? degradationReason,
        List<ShaderVariantIncompatibility>? incompatibilities)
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

        LegacyShaderPreviewPass? firstCompiled = null;
        string? firstIncompatibilityReason = null;
        Exception? firstError = null;
        List<string>? attemptReasons = null;
        try
        {
            var prepared = PrepareSingleColorPass(owner, ownerSub, definition, pipelineProvider, primaryKeywords, values, primaryAllowed, isPassCompatible);
            if (isPassCompatible == null || isPassCompatible(prepared))
            {
                return prepared;
            }
            firstCompiled = prepared;
            firstIncompatibilityReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(prepared);
            (attemptReasons ??= []).Add($"primary: {firstIncompatibilityReason}");
            incompatibilities?.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                definition.DisplayName,
                Stage: "Graphics",
                Detail: $"primary variant incompatible: {firstIncompatibilityReason}"));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
        {
            firstError = ex;
            (attemptReasons ??= []).Add($"primary: {ex.Message}");
            incompatibilities?.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                definition.DisplayName,
                Stage: "Graphics",
                Detail: $"primary variant failed: {ex.Message}"));
        }

        if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require)
            throw firstError ?? new NotSupportedException(firstIncompatibilityReason ??
                $"Pass '{definition.DisplayName}' has no exact variant for translation.");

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
                    degradationReason = attemptReasons != null ? string.Join("; ", attemptReasons) : (firstIncompatibilityReason ?? firstError?.Message);
                    return minimalPass;
                }
                string minimalReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(minimalPass);
                (attemptReasons ??= []).Add($"minimal: {minimalReason}");
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                    definition.DisplayName,
                    Stage: "Graphics",
                    Detail: $"minimal variant incompatible: {minimalReason}"));
                if (firstCompiled == null)
                {
                    firstCompiled = minimalPass;
                    firstIncompatibilityReason = minimalReason;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                firstError ??= ex;
                (attemptReasons ??= []).Add($"minimal: {ex.Message}");
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    definition.DisplayName,
                    Stage: "Graphics",
                    Detail: $"minimal variant failed: {ex.Message}"));
            }
        }

        if (sceneOptions != null)
        {
            try
            {
                var basePass = ShaderPassFilter.WithReaderLock(owner, () => pipelineProvider.Kind == RenderPipelineKind.Urp
                    ? VariantPairMatcher.PrepareUniversalPassBestMatch(
                        owner, ownerSub, definition, basePassKeywords, values, allowedRuntimeKeywords: null, isPassCompatible: isPassCompatible)
                    : RenderPipelineKeywordMatcher.PreparePassBestMatch(
                        owner, ownerSub, definition, basePassKeywords, values, allowRelaxed: true, allowedRuntimeKeywords: null, isPassCompatible: isPassCompatible));
                if (isPassCompatible == null || isPassCompatible(basePass))
                {
                    usedFallbackVariant = true;
                    degradationReason = attemptReasons != null ? string.Join("; ", attemptReasons) : (firstIncompatibilityReason ?? firstError?.Message);
                    return basePass;
                }
                string baseReason = CompatibilityAndFallbackStage.DescribePassIncompatibility(basePass);
                (attemptReasons ??= []).Add($"relaxed-base: {baseReason}");
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                    definition.DisplayName,
                    Stage: "Graphics",
                    Detail: $"relaxed-base variant incompatible: {baseReason}"));
                if (firstCompiled == null)
                {
                    firstCompiled = basePass;
                    firstIncompatibilityReason = baseReason;
                }
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException && !ShaderPreviewReader.IsFatalProgramBlobException(ex))
            {
                firstError ??= ex;
                (attemptReasons ??= []).Add($"relaxed-base: {ex.Message}");
                incompatibilities?.Add(new ShaderVariantIncompatibility(
                    ShaderResourceIncompatibilityKind.MissingShaderVariant,
                    definition.DisplayName,
                    Stage: "Graphics",
                    Detail: $"relaxed-base variant failed: {ex.Message}"));
            }
        }

        if (firstCompiled != null)
        {
            usedFallbackVariant = true;
            degradationReason = attemptReasons != null
                ? string.Join("; ", attemptReasons)
                : (firstIncompatibilityReason ?? CompatibilityAndFallbackStage.DescribePassIncompatibility(firstCompiled));
            incompatibilities?.Add(new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.RenderStateIncompatible,
                definition.DisplayName,
                Stage: "Graphics",
                Detail: $"Returned incompatible compiled pass after all retries failed: {degradationReason}"));
            return firstCompiled;
        }

        throw firstError ?? new NotSupportedException($"Pass '{definition.DisplayName}' has no compatible Direct3D 11 variant.");
    }

    private static void RecordUrpMatchDiagnostics(
        ShaderPreparationContext ctx,
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass pass,
        IReadOnlySet<string> requestedKeywords)
    {
        var declared = ShaderPassFilter.WithReaderLock(owner, () => owner.GetDeclaredKeywords(definition));
        var matchedSet = new HashSet<string>(pass.Keywords, StringComparer.Ordinal);
        var droppedDeclared = new List<string>();
        foreach (string kw in requestedKeywords)
        {
            if (declared.Contains(kw) && !matchedSet.Contains(kw))
            {
                droppedDeclared.Add(kw);
            }
        }
        var incompatibilities = new List<ShaderVariantIncompatibility>();
        var notes = new List<string>();
        var mode = ShaderExecutionMode.OriginalNative;
        if (droppedDeclared.Count > 0)
        {
            droppedDeclared.Sort(StringComparer.Ordinal);
            string note = $"URP pass '{definition.DisplayName}' used relaxed match dropping declared keywords [{string.Join(", ", droppedDeclared)}]";
            notes.Add(note);
            var incomp = new ShaderVariantIncompatibility(
                ShaderResourceIncompatibilityKind.MissingShaderVariant,
                definition.DisplayName,
                Stage: "Graphics",
                Detail: note);
            incompatibilities.Add(incomp);
            ctx.Diagnostics.RecordFallbackNote(note);
            ctx.Diagnostics.RecordDiagnostic("UrpRelaxedVariantMatch", "VariantSelection", note, ShaderPreparationDiagnosticSeverity.Warning, definition.DisplayName);
            ctx.Diagnostics.RecordIncompatibility(incomp);
            mode = ShaderExecutionMode.CompatibleTranslation;
        }
        ctx.Diagnostics.RecordVariantReport(CompatibilityAndFallbackStage.BuildVariantDiagnosticReport(
            owner, ownerSub, definition, pass, mode,
            CompatibilityAndFallbackStage.ResolveTargetBackendLabel(owner.Platform), requestedKeywords, incompatibilities, notes));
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
                owner, ownerSub, definition, passKeywords, values,
                pipelineProvider.AllowRelaxedKeywordMatching && GraphicsRouting.Current.Policy != ShaderTranslationPolicy.Require,
                allowedRuntimeKeywords, isPassCompatible));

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
