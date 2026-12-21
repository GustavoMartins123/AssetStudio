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

        private byte[] ExecuteGpuAcesTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor? cameraColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureFullscreenPostPipelines();
            var parameters = cameraColor?.ShaderParameters ?? default;
            if (parameters != _cameraColorParameters)
            {
                _device.UpdateBuffer(_cameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(ref parameters, 1));
                _cameraColorParameters = parameters;
            }
            using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
            RunAcesTonemapPass(hdrTarget, target.Texture, width, height);
            RenderWalkAvatarOverlayIfActive(target.Texture, width, height, frameCtx);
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
