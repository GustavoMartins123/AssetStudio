using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Textures;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 19 and 20: Creates pipeline structured buffers and assembles the immutable
/// <see cref="ShaderPreviewScene"/> result along with explicit fallback classification and diagnostics.
/// </summary>
internal static class ShaderSceneResultBuilder
{
    internal static ShaderPreviewScene Build(ShaderPreparationContext ctx)
    {
        var structuredBuffers = ctx.PipelineProvider.CreateStructuredBuffers(ctx.Lights, ShaderPreviewService.RenderSize);
        var fallbackNotes = ctx.Diagnostics.ToFallbackNotesArray();
        var variantDiagnostics = ctx.Diagnostics.ToVariantDiagnosticsArray();
        var fallbackKind = fallbackNotes.Length > 0
            ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
            : ShaderPreviewFallbackKind.NativeCompiled;
        var executionMode = ctx.ExecutionMode ?? ResolveExecutionMode(ctx, fallbackKind, variantDiagnostics);
        if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require &&
            (fallbackKind != ShaderPreviewFallbackKind.NativeCompiled ||
             executionMode is ShaderExecutionMode.ApproximateInterpretation or ShaderExecutionMode.UnsupportedFallback))
            throw new System.NotSupportedException("Required translation cannot use a substitute pass. " + string.Join("; ", fallbackNotes));
        string? fallbackReason = fallbackNotes.Length > 0 ? string.Join("; ", fallbackNotes) : null;

        return new ShaderPreviewScene(
            ctx.Reader.Name,
            ctx.Geometry,
            ctx.IsAnimated,
            ctx.Operations,
            ShaderDefaultTextureResolver.DefaultPreviewAmbientLinear,
            ctx.Lights,
            ctx.Values,
            ctx.Textures,
            ctx.UnusedKeywords,
            ctx.LightingPass,
            ctx.ImageEffect,
            ctx.CameraTextures)
        {
            NoiseSettings = ctx.NoiseSettings,
            SerializedShader = ctx.Serialized,
            DepthBlitSamples = ctx.DepthBlitSamples,
            StereoLayout = ctx.CameraTextures.Contains(ImageEffectPreview.MainTexture) ? ctx.CameraPreview?.StereoLayout : null,
            TerrainMesh = ctx.TerrainMesh,
            SampleFontName = ctx.SampleFontName,
            UniversalPipeline = ctx.DetectedPipelineKind == RenderPipelineKind.Urp,
            HdrpSettings = ctx.SceneOptions?.HdrpSettings,
            UrpSettings = ctx.SceneOptions?.UrpSettings,
            HasHeightFogVolumes = ctx.SceneOptions?.HasHeightFogVolumes == true,
            RenderQueue = ctx.RenderQueue,
            PipelineKind = ctx.DetectedPipelineKind,
            PipelineProvider = ctx.PipelineProvider,
            StructuredBuffers = structuredBuffers.Count > 0 ? structuredBuffers : null,
            LinearColorSpace = ctx.LinearColorSpace,
            HdrpDepthDraw = ctx.HdrpDepthDraw,
            HdrpDecalBufferDepthDraw = ctx.HdrpDecalBufferDepthDraw,
            HdrpDecalEmissiveDraw = ctx.HdrpDecalEmissiveDraw,
            HdrpTransparentBackfaceDraw = ctx.HdrpTransparentBackfaceDraw,
            HdrpTransparentDepthPrepassDraw = ctx.HdrpTransparentDepthPrepassDraw,
            HdrpTransparentDepthPostpassDraw = ctx.HdrpTransparentDepthPostpassDraw,
            HdrpMotionVectorsDraw = ctx.HdrpMotionVectorsDraw,
            UrpDepthNormalsDraw = ctx.UrpDepthNormalsDraw,
            UrpDecalEmissiveDraw = ctx.UrpDecalEmissiveDraw,
            IsHdrpDistortionOnly = ctx.IsHdrpDistortionOnly,
            HdrpDistortionDraw = ctx.HdrpDistortionDraw,
            ShadowCasterDraw = ctx.ShadowCasterDraw,
            ForwardAddDraw = ctx.ForwardAddDraw,
            ForwardAddSpotDraw = ctx.ForwardAddSpotDraw,
            ForwardAddDirectionalDraw = ctx.ForwardAddDirectionalDraw,
            DepthNormalsDraw = ctx.DepthNormalsDraw,
            DepthOnlyDraw = ctx.DepthOnlyDraw,
            AdditionalForwardAddDraws = ctx.AdditionalForwardAddDraws is { Count: > 0 } extraAdd ? extraAdd.ToArray() : null,
            TypedAdditionalForwardAddDraws = ctx.TypedAdditionalForwardAddDraws is { Count: > 0 } typedExtraAdd ? typedExtraAdd.ToArray() : null,
            AdditionalShadowCasterDraws = ctx.AdditionalShadowCasterDraws is { Count: > 0 } extraShadow ? extraShadow.ToArray() : null,
            FallbackKind = fallbackKind,
            ExecutionMode = executionMode,
            FallbackReason = fallbackReason,
            FallbackNotes = fallbackNotes,
            PreparationDiagnostics = ctx.Diagnostics.ToDiagnosticsArray(),
            VariantDiagnostics = variantDiagnostics,
            IntValues = ctx.IntValues.Count > 0 ? ctx.IntValues : null
        };
    }

    private static ShaderExecutionMode ResolveExecutionMode(
        ShaderPreparationContext ctx,
        ShaderPreviewFallbackKind fallbackKind,
        ShaderVariantDiagnosticReport[] variantDiagnostics)
    {
        var resolved = ShaderExecutionMode.OriginalNative;
        for (int i = 0; i < variantDiagnostics.Length; i++)
        {
            var mode = variantDiagnostics[i].ExecutionMode;
            if (mode == ShaderExecutionMode.UnsupportedFallback)
            {
                return ShaderExecutionMode.UnsupportedFallback;
            }
            if (mode == ShaderExecutionMode.ApproximateInterpretation)
            {
                resolved = ShaderExecutionMode.ApproximateInterpretation;
            }
            else if ((mode == ShaderExecutionMode.CompatibleTranslation || variantDiagnostics[i].Incompatibilities.Count > 0)
                && resolved == ShaderExecutionMode.OriginalNative)
            {
                resolved = ShaderExecutionMode.CompatibleTranslation;
            }
        }

        if (resolved != ShaderExecutionMode.OriginalNative)
        {
            return resolved;
        }

        if (fallbackKind == ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback)
        {
            return ShaderExecutionMode.CompatibleTranslation;
        }
        if (ctx.Reader.Platform == ShaderCompilerPlatform.Vulkan)
            return GraphicsRouting.Current.Decide(true).Translate
                ? ShaderExecutionMode.CompatibleTranslation : ShaderExecutionMode.OriginalNative;
        if (ctx.Reader.Platform is ShaderCompilerPlatform.D3D12
            or ShaderCompilerPlatform.OpenGLCore or ShaderCompilerPlatform.GLES3Plus
            or ShaderCompilerPlatform.Metal or ShaderCompilerPlatform.WebGPU)
        {
            return ShaderExecutionMode.CompatibleTranslation;
        }
        return ShaderExecutionMode.OriginalNative;
    }
}
