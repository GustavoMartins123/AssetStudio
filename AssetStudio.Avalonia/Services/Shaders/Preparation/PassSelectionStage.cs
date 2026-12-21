using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 5: Filters disabled material passes, computes effective render queue and surface transparency,
/// and pre-selects exclusive color passes (HDRP color/decal, URP decal projector, URP 2D renderer).
/// </summary>
internal static class PassSelectionStage
{
    internal static void Execute(ShaderPreparationContext ctx)
    {
        var enabledPassDefinitions = ctx.AllPassDefinitions
            .Where(pass => !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, pass.Name)
                && !ShaderPassFilter.IsShaderPassDisabled(ctx.Material, pass.LightMode))
            .ToArray();

        int renderQueue = ShaderPassFilter.ResolveRenderQueue(ctx.Material, ctx.SubShader);
        bool urpTransparent = ctx.PipelineProvider.Kind == RenderPipelineKind.Urp
            && UrpRenderPipelineProvider.IsTransparentSurface(ctx.SubShader, ctx.Material, ctx.Values, renderQueue);

        var hdrpColorPass = ctx.PipelineProvider.Kind == RenderPipelineKind.Hdrp
            ? (ctx.HdrpDecalProjector
                ? HdrpRenderPipelineProvider.SelectDecalProjectorPass(ctx.Reader.Name, enabledPassDefinitions, ctx.SceneOptions?.HdrpSettings)
                : HdrpRenderPipelineProvider.SelectColorPass(ctx.Reader.Name, enabledPassDefinitions, ctx.Values, renderQueue, ctx.SceneOptions?.HdrpSettings))
            : null;

        var urpDecalPass = ctx.UrpDecalProjector && ctx.PipelineProvider.Kind == RenderPipelineKind.Urp
            ? UrpRenderPipelineProvider.SelectDecalProjectorPass(ctx.Reader.Name, enabledPassDefinitions, ctx.SceneOptions?.UrpSettings, ctx.Material)
            : null;

        bool rendering2D = ctx.SceneOptions is { UseUniversalPipeline: true, Use2DRenderer: true }
            && !ctx.UrpDecalProjector
            && ctx.Geometry != ShaderPreviewGeometry.Skybox;

        var renderer2DPass = rendering2D ? UrpRenderPipelineProvider.Select2DPass(enabledPassDefinitions) : null;

        ctx.EnabledPassDefinitions = enabledPassDefinitions;
        ctx.RenderQueue = renderQueue;
        ctx.UrpTransparent = urpTransparent;
        ctx.HdrpColorPass = hdrpColorPass;
        ctx.UrpDecalPass = urpDecalPass;
        ctx.Rendering2D = rendering2D;
        ctx.Renderer2DPass = renderer2DPass;
    }
}
