#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void ExecuteBuiltinGammaMergePass(GpuTextureHandle hdrTarget, int width, int height)
        {
            EnsureFullscreenPostPipelines();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrTarget,
                DepthTarget: default,
                Pipeline: _builtinGammaMergePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, _builtinGammaTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
        }

        private void ExecuteBuiltinGammaTransparentMergePass(GpuTextureHandle hdrTarget, int width, int height)
        {
            EnsureFullscreenPostPipelines();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrTarget,
                DepthTarget: default,
                Pipeline: _builtinGammaTransparentMergePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, _builtinGammaTarget);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
        }

        private ShaderPreviewRenderer.GpuTexture PrepareBuiltinGammaOpaqueCopy(int width, int height, out bool ranFullscreenCopy)
        {
            var dst = EnsureBuiltinGammaOpaqueCopy(width, height);
            if (_builtinGammaOpaqueCopyVersion == _opaqueCopyVersion && _builtinGammaOpaqueCopyVersion > 0)
            {
                ranFullscreenCopy = false;
                return dst;
            }
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: dst.Image,
                DepthTarget: default,
                Pipeline: _linearToSrgbCopyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, _opaqueCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
            _builtinGammaOpaqueCopyVersion = _opaqueCopyVersion;
            ranFullscreenCopy = true;
            return dst;
        }

        private byte[] ExecuteGpuAcesTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            out nint sharedHandle,
            out int presentSlotIndex,
            bool passThroughGamma = false)
        {
            bool useUnified = !_postFxIsolationMask.Equals(PostFxIsolationMask.All)
                || HasActiveVignette(cameraColor)
                || NeedsFinalLdrOutputPass(frameCtx, cameraColor)
                || cameraColor is { Tonemapping: Scene3DTonemapping.Custom or Scene3DTonemapping.External } or { HasExtendedPostFx: true };
            if (!options.SkipPostProcessing && useUnified)
            {
                return ExecuteGpuUnifiedTonemapAndPresent(
                    hdrTarget,
                    width,
                    height,
                    frameId,
                    options,
                    frameCtx,
                    cameraColor,
                    passThroughGamma,
                    out sharedHandle,
                    out presentSlotIndex);
            }

            EnsureFullscreenPostPipelines();
            if (_capturePreTonemapHdrEnabled && !options.SkipPostProcessing)
            {
                if (cameraColor is { } grading && grading != default)
                    RunPostFxGradingTonemapPass(hdrTarget, default, width, height, frameCtx, cameraColor,
                        options.PreserveOutputAlpha, outputLinearForFinalLdr: true, passThroughGamma, captureOnly: true);
                else
                    CapturePreTonemapHdrTargetIfRequested(hdrTarget, width, height);
            }
            var parameters = cameraColor?.ShaderParameters ?? default;
            var resolveOptions = new NumericsVector4(
                options.PreserveOutputAlpha ? 1f : 0f,
                passThroughGamma ? 1f : 0f,
                0f,
                0f);
            if (parameters != _cameraColorParameters || resolveOptions != _cameraColorOptions)
            {
                Span<NumericsVector4> cb = [parameters, resolveOptions];
                _device.UpdateBuffer<NumericsVector4>(_cameraColorBuffer, cb);
                _cameraColorParameters = parameters;
                _cameraColorOptions = resolveOptions;
            }
            using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
            RunAcesTonemapPass(hdrTarget, target.Texture, width, height);
            RenderWalkAvatarOverlayIfActive(target.Texture, width, height, frameCtx);
            RenderGpuUiOverlayPassIfActive(target.Texture, width, height, frameCtx);
            sharedHandle = target.SharedHandle;
            presentSlotIndex = target.Slot;
            return options.RequireCpuReadback
                ? _readback.ReadPresentPixels(target.Texture, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void RunAcesTonemapPass(GpuTextureHandle hdrSource, GpuTextureHandle presentDestination, int width, int height)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _acesTonemapResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrSource);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _cameraColorBuffer);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, default);
        }
    }
}
