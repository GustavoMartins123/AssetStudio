using System;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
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

    internal static bool HasAnimatedOperationsCached(IReadOnlyList<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw)
            {
                continue;
            }
            if (draw.Billboard.HasValue)
            {
                return true;
            }
            foreach (var stage in draw.Pass.Stages)
            {
                if (HasActiveTimeUniformCached(stage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasActiveTimeUniformCached(ShaderPreviewStage stage)
    {
        Span<DxbcConstantRegisterTarget> inlineTargets = stackalloc DxbcConstantRegisterTarget[16];
        int count = 0;
        List<DxbcConstantRegisterTarget>? overflow = null;

        foreach (var buffer in stage.Buffers)
        {
            bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
            foreach (var parameter in buffer.Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                {
                    if (parameter.Offset < 0)
                    {
                        continue;
                    }
                    bool isBoilerplate = perFrameBoilerplate && parameter.Name is "_TimeParameters" or "unity_DeltaTime";
                    var target = new DxbcConstantRegisterTarget((uint)buffer.Slot, (uint)(parameter.Offset / 16), isBoilerplate);
                    if (overflow != null)
                    {
                        overflow.Add(target);
                    }
                    else if (count < inlineTargets.Length)
                    {
                        inlineTargets[count++] = target;
                    }
                    else
                    {
                        overflow = new List<DxbcConstantRegisterTarget>(inlineTargets.Length * 2);
                        for (int i = 0; i < count; i++)
                        {
                            overflow.Add(inlineTargets[i]);
                        }
                        overflow.Add(target);
                    }
                }
            }
        }

        if (count == 0 && overflow == null)
        {
            return false;
        }

        ReadOnlySpan<DxbcConstantRegisterTarget> targets = overflow != null
            ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(overflow)
            : inlineTargets[..count];

        if (stage.Bytecode != null && DxbcBytecodeInspector.TryGetProgramChunk(stage.Bytecode, out _))
        {
            byte[] bytecode = stage.Bytecode;
            ShaderContentDigest digest = ShaderContentDigest.Compute(bytecode);
            var hub = ShaderArtifactShareHub.Default;
            for (int i = 0; i < targets.Length; i++)
            {
                int slot = (int)targets[i].Slot;
                int register = (int)targets[i].Register;
                if (slot < 0 || register < 0)
                {
                    continue;
                }
                if (hub.GetOrCheckDxbcActiveTime(digest, slot, register, () =>
                {
                    Span<DxbcConstantRegisterTarget> single = stackalloc DxbcConstantRegisterTarget[1];
                    single[0] = new DxbcConstantRegisterTarget((uint)slot, (uint)register, IsPerFrameBoilerplate: false);
                    bool valid = DxbcBytecodeInspector.TryCheckReadsAnyConstantRegister(bytecode, single, out bool readsTarget);
                    return (ShouldCache: valid, Value: valid && readsTarget);
                }))
                {
                    return true;
                }
            }
            return false;
        }

        for (int i = 0; i < targets.Length; i++)
        {
            if (!targets[i].IsPerFrameBoilerplate)
            {
                return true;
            }
        }
        return false;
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
            || HasAnimatedOperationsCached(ctx.Operations)
            || (ctx.HdrpDecalEmissiveDraw != null && HasAnimatedOperationsCached([ctx.HdrpDecalEmissiveDraw]))
            || (ctx.UrpDecalEmissiveDraw != null && HasAnimatedOperationsCached([ctx.UrpDecalEmissiveDraw]))
            || (ctx.HdrpDistortionDraw != null && !ctx.IsHdrpDistortionOnly && HasAnimatedOperationsCached([ctx.HdrpDistortionDraw]));
    }
}
