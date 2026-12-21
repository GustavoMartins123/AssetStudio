using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Reflection;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stages 17 and 18: Pass compatibility evaluation, compatibility failure diagnostics,
/// zero-usable-pass and secondary-unlit-only fail-closed gates, and active animation detection.
/// </summary>
internal static class CompatibilityAndFallbackStage
{
    internal static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    internal static string DescribePassIncompatibility(LegacyShaderPreviewPass pass)
    {
        if ((pass.Hull != null) != (pass.Domain != null))
        {
            return $"pass '{pass.PassName}' has an incomplete hull/domain tessellation stage pair";
        }

        for (int i = 0; i < pass.Keywords.Count; i++)
        {
            string kw = pass.Keywords[i];
            if (RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains(kw))
            {
                return $"pass '{pass.PassName}' requires unsupported variant keyword '{kw}'";
            }
        }

        if (!D3D11ShaderPreviewRenderer.IsSceneCompatiblePass(pass))
        {
            string kwList = pass.Keywords.Count > 0 ? string.Join(", ", pass.Keywords) : "<none>";
            return $"pass '{pass.PassName}' uses unsupported Scene 3D variant features (keywords: [{kwList}])";
        }

        string fallbackKeywords = pass.Keywords.Count > 0 ? string.Join(", ", pass.Keywords) : "<none>";
        return $"pass '{pass.PassName}' did not satisfy scene compatibility predicate (keywords: [{fallbackKeywords}])";
    }

    internal static void ValidatePreparedColorPasses(ShaderPreparationContext ctx)
    {
        if (ctx.PreparedDraws.Length == 0
            || (ctx.PrimaryUniversalForwardFailed
                && ctx.SrpPassErrors is { Count: > 0 }
                && ctx.PreparedDraws.All(ShaderPassFilter.IsSecondarySrpDefaultUnlit)))
        {
            string message = ctx.SrpPassErrors is { Count: > 0 }
                ? $"'{ctx.Reader.Name}' has no usable {ctx.PipelineProvider.DisplayName} pass. {string.Join(" ", ctx.SrpPassErrors)}"
                : $"'{ctx.Reader.Name}' has no D3D11 pass for the {ctx.PipelineProvider.DisplayName} preview scene.";
            throw new NotSupportedException(message);
        }
    }

    internal static void ComputeAnimationFlag(ShaderPreparationContext ctx)
    {
        // Order invariant: intentionally evaluated BEFORE shadowCasterDraw and forwardAddDraw
        // input preparation and excludes shadow/add passes so static meshes stay static.
        var imageEffect = ctx.ImageEffect;
        ctx.IsAnimated = ImageEffectPreview.HasAnimatedInput(imageEffect)
            || imageEffect is ImageEffectPass.SunShafts or ImageEffectPass.Noise
                or ImageEffectPass.SkinDeformation or ImageEffectPass.PostProcessingGrain
            || MotionPreview.UsesHistory(imageEffect)
            || ctx.Geometry == ShaderPreviewGeometry.Particles
            || DxbcBytecodeInspector.HasAnimatedOperations(ctx.Operations)
            || (ctx.HdrpDecalEmissiveDraw != null && DxbcBytecodeInspector.HasAnimatedOperations([ctx.HdrpDecalEmissiveDraw]))
            || (ctx.UrpDecalEmissiveDraw != null && DxbcBytecodeInspector.HasAnimatedOperations([ctx.UrpDecalEmissiveDraw]))
            || (ctx.HdrpDistortionDraw != null && !ctx.IsHdrpDistortionOnly && DxbcBytecodeInspector.HasAnimatedOperations([ctx.HdrpDistortionDraw]));
    }
}
