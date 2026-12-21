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
            UrpDepthNormalsDraw = ctx.UrpDepthNormalsDraw,
            UrpDecalEmissiveDraw = ctx.UrpDecalEmissiveDraw,
            IsHdrpDistortionOnly = ctx.IsHdrpDistortionOnly,
            HdrpDistortionDraw = ctx.HdrpDistortionDraw,
            ShadowCasterDraw = ctx.ShadowCasterDraw,
            ForwardAddDraw = ctx.ForwardAddDraw,
            FallbackKind = ctx.Diagnostics.HasFallbackNotes
                ? ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback
                : ShaderPreviewFallbackKind.NativeCompiled,
            FallbackNotes = ctx.Diagnostics.ToFallbackNotesArray(),
            PreparationDiagnostics = ctx.Diagnostics.ToDiagnosticsArray()
        };
    }
}
