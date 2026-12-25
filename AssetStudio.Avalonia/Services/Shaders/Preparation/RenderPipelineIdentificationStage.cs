using System;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Rules;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 2: Render pipeline and SubShader identification across HDRP, URP, LWRP, Built-in, and Custom SRP.
/// </summary>
internal static class RenderPipelineIdentificationStage
{
    internal static void Execute(ShaderPreparationContext ctx)
    {
        var reader = ctx.Reader;
        string? shadowFilter = ctx.Serialized
            ? SerializedCameraShaderPreview.ShadowFilter(reader.Name)
            : Unity53ShaderPasses.ShadowFilter(reader.Name);
        var lightingPass = shadowFilter != null
            ? BuiltInLightingPass.CollectShadows
            : reader.Name == "Hidden/Internal-DeferredShading"
                ? BuiltInLightingPass.DeferredLighting
                : BuiltInLightingPass.None;

        ctx.ShadowFilter = shadowFilter;
        ctx.LightingPass = lightingPass;

        var registry = ctx.PipelineRegistry ?? RenderPipelineRegistry.Default;
        IRenderPipelineProvider pipelineProvider;
        ShaderPreviewSubShader subShader;

        RenderPipelineKind? effectiveFallbackHint = ctx.Serialized
            && lightingPass == BuiltInLightingPass.None
            && ctx.CameraPreview == null
            && !ctx.GuiShader
            && !ctx.UiElements
                ? ctx.FallbackPipelineHint
                : null;

        if (ctx.HdrpDecalProjector || ctx.SceneOptions?.ScenePipeline == RenderPipelineKind.Hdrp)
        {
            pipelineProvider = HdrpRenderPipelineProvider.Instance;
            subShader = HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable High Definition Render Pipeline SubShader.");
        }
        else if (ctx.SceneOptions?.UseUniversalPipeline == true)
        {
            pipelineProvider = UrpRenderPipelineProvider.Instance;
            subShader = UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader)
                ?? throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
        }
        else if (ReferenceEquals(registry, RenderPipelineRegistry.Default))
        {
            var readerPipeline = RenderPipelineDetector.Detect(reader, effectiveFallbackHint);
            if (readerPipeline == RenderPipelineKind.Urp)
            {
                // Respect Unity SubShader priority order: when the first executable SubShader is URP
                // (explicit tag/name/LightMode, URP CBuffer signature, or URP project fallback hint),
                // do not let BuiltInRenderPipelineProvider skip past it or reject tagless URP globals.
                var urpSub = UrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? UrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (urpSub != null)
                {
                    pipelineProvider = UrpRenderPipelineProvider.Instance;
                    subShader = urpSub;
                }
                else if (effectiveFallbackHint == RenderPipelineKind.Urp && RenderPipelineDetector.Detect(reader) != RenderPipelineKind.Urp)
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
                else
                {
                    throw new NotSupportedException($"'{reader.Name}' has no executable Universal Render Pipeline SubShader.");
                }
            }
            else if (readerPipeline == RenderPipelineKind.Hdrp)
            {
                var hdrpSub = HdrpRenderPipelineProvider.Instance.SelectSubShader(reader, shadowFilter)
                    ?? HdrpRenderPipelineProvider.Instance.SelectSceneSubShader(reader);
                if (hdrpSub != null)
                {
                    pipelineProvider = HdrpRenderPipelineProvider.Instance;
                    subShader = hdrpSub;
                }
                else
                {
                    pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
                }
            }
            else
            {
                pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
            }
        }
        else
        {
            pipelineProvider = registry.Resolve(reader, shadowFilter, out subShader);
        }

        var detectedPipelineKind = ctx.SceneOptions?.ScenePipeline
            ?? (pipelineProvider.Kind != RenderPipelineKind.BuiltIn
                ? pipelineProvider.Kind
                : RenderPipelineDetector.Detect(subShader, reader.Name));

        ctx.PipelineProvider = pipelineProvider;
        ctx.SubShader = subShader;
        ctx.DetectedPipelineKind = detectedPipelineKind;
        ctx.IsBuiltInPipeline = pipelineProvider.Kind == RenderPipelineKind.BuiltIn;
        ctx.LinearColorSpace = detectedPipelineKind == RenderPipelineKind.Hdrp
            || ctx.ForceLinearSkybox
            || (ctx.SceneOptions?.ProjectLinearColorSpace ?? (detectedPipelineKind != RenderPipelineKind.BuiltIn));
        ctx.IsLwrp = LwrpPipelineRules.IsLwrpSubShader(subShader, reader.Name);
    }
}
