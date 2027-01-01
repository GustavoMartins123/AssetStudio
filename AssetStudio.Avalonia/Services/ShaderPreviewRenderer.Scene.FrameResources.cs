#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly GpuTextureHandle[] _gbufferExtraTargets = new GpuTextureHandle[2];
        private readonly GpuTextureHandle[] _urpGBufferShadowmaskExtra = new GpuTextureHandle[3];
        private readonly GpuTextureHandle[] _urpGBufferLayersExtra = new GpuTextureHandle[3];
        private readonly GpuTextureHandle[] _urpGBufferShadowmaskLayersExtra = new GpuTextureHandle[4];
        private GpuTextureHandle _urpGbuffer5;
        private GpuGraphicsPipelineHandle _urpGbufferResolvePipeline;
        private GpuBufferHandle _urpGbufferResolveCb;
        private GpuSamplerHandle _urpGbufferResolveSampler;
        private bool _urpGbufferResolveInitialized;
        private readonly List<Scene3DShaderDraw> _urpDeferredBatchScratch = new();

        private void EnsureGBufferTargets(int width, int height, bool lightLayers, bool urpShadowmask = false, bool urpRenderingLayers = false)
        {
            if (_gbuffer0.IsValid && _gbufferWidth == width && _gbufferHeight == height)
            {
                if (lightLayers && !_hdrpLightLayerTarget.IsValid) AllocateLightLayerTarget(width, height);
                if (urpShadowmask && !_urpGbuffer5.IsValid) AllocateUrpGbuffer5Target(width, height);
                if (urpRenderingLayers)
                {
                    EnsureUrpDepthNormalsTargets(width, height, withRenderingLayers: true);
                    RefreshUrpGBufferExtraTargetArrays();
                }
                else if (urpShadowmask)
                {
                    RefreshUrpGBufferExtraTargetArrays();
                }
                return;
            }

            ReleaseGBufferTargets();
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
            _gbuffer0 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[0], usage) { OptimizedClearColor = System.Numerics.Vector4.Zero });
            _gbuffer1 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[1], usage | PreviewTextureUsage.CopySource) { OptimizedClearColor = System.Numerics.Vector4.Zero });
            _gbuffer2 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[2], usage) { OptimizedClearColor = new System.Numerics.Vector4(-2f, -2f, -2f, -2f) });
            _gbuffer3 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[3], usage) { OptimizedClearColor = System.Numerics.Vector4.Zero });
            _device.TagTextureCategory(_gbuffer0, GpuMemoryCategory.RenderTargets);
            _device.TagTextureCategory(_gbuffer1, GpuMemoryCategory.RenderTargets);
            _device.TagTextureCategory(_gbuffer2, GpuMemoryCategory.RenderTargets);
            _device.TagTextureCategory(_gbuffer3, GpuMemoryCategory.RenderTargets);
            _gbufferExtraTargets[0] = _gbuffer2;
            _gbufferExtraTargets[1] = _gbuffer3;
            if (lightLayers) AllocateLightLayerTarget(width, height);
            if (urpShadowmask) AllocateUrpGbuffer5Target(width, height);
            if (urpRenderingLayers) EnsureUrpDepthNormalsTargets(width, height, withRenderingLayers: true);
            RefreshUrpGBufferExtraTargetArrays();
            _gbufferWidth = width;
            _gbufferHeight = height;
        }

        private void AllocateUrpGbuffer5Target(int width, int height)
        {
            _urpGbuffer5 = _device.CreateTexture(new PreviewTextureDesc(
                width,
                height,
                PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource)
            {
                OptimizedClearColor = System.Numerics.Vector4.One
            });
            _device.TagTextureCategory(_urpGbuffer5, GpuMemoryCategory.RenderTargets);
        }

        private void RefreshUrpGBufferExtraTargetArrays()
        {
            _urpGBufferShadowmaskExtra[0] = _gbuffer2;
            _urpGBufferShadowmaskExtra[1] = _gbuffer3;
            _urpGBufferShadowmaskExtra[2] = _urpGbuffer5;
            _urpGBufferLayersExtra[0] = _gbuffer2;
            _urpGBufferLayersExtra[1] = _gbuffer3;
            _urpGBufferLayersExtra[2] = _urpRenderingLayersTexture;
            _urpGBufferShadowmaskLayersExtra[0] = _gbuffer2;
            _urpGBufferShadowmaskLayersExtra[1] = _gbuffer3;
            _urpGBufferShadowmaskLayersExtra[2] = _urpGbuffer5;
            _urpGBufferShadowmaskLayersExtra[3] = _urpRenderingLayersTexture;
        }

        private void ReleaseGBufferTargets()
        {
            ReleaseTexture(_gbuffer0);
            ReleaseTexture(_gbuffer1);
            ReleaseTexture(_gbuffer2);
            ReleaseTexture(_gbuffer3);
            ReleaseTexture(_hdrpLightLayerTarget);
            ReleaseTexture(_urpGbuffer5);
            _hdrpLightLayerTarget = default;
            _urpGbuffer5 = default;
            _gbuffer0 = default;
            _gbuffer1 = default;
            _gbuffer2 = default;
            _gbuffer3 = default;
            _gbufferExtraTargets[0] = default;
            _gbufferExtraTargets[1] = default;
            Array.Clear(_urpGBufferShadowmaskExtra);
            Array.Clear(_urpGBufferLayersExtra);
            Array.Clear(_urpGBufferShadowmaskLayersExtra);
            _gbufferWidth = 0;
            _gbufferHeight = 0;
        }

        private void EnsureSceneDeferredResolveResources()
        {
            if (_gbufferResolveInitialized)
            {
                return;
            }

            _gbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(SceneDeferredResolvePsBytecode.Value));
            _gbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_gbufferResolveCb, GpuMemoryCategory.ConstantBuffers);
            _gbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _gbufferResolveInitialized = true;
        }

        private void EnsureUrpDeferredResolveResources()
        {
            if (_urpGbufferResolveInitialized)
            {
                return;
            }

            _urpGbufferResolvePipeline = CreateDeferredResolvePipeline(UrpDeferredLighting.SceneFragment.Value);
            _urpGbufferResolveCb = _device.CreateBuffer<NumericsVector4>(
                stackalloc NumericsVector4[UrpDeferredLighting.SceneConstantVectorCount],
                PreviewBufferKind.Constant,
                mutable: true);
            _device.TagBufferCategory(_urpGbufferResolveCb, GpuMemoryCategory.ConstantBuffers);
            _urpGbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
            _urpGbufferResolveInitialized = true;
        }

        private GpuGraphicsPipelineHandle CreateDeferredResolvePipeline(ShaderPreviewStage fragment) =>
            _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: fragment,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

        private bool NeedsD3D11DepthStencil()
        {
            if (_stencilMaterialCount > 0 || _stencilFallbackMaterialCount > 0)
            {
                return true;
            }
            if (_urpFeatureMaterials.Count > 0)
            {
                foreach (var mat in _urpFeatureMaterials.Values)
                {
                    if (mat.UsesStencil)
                    {
                        return true;
                    }
                }
            }
            var urpFeatures = _frameContext.ResolvedUrpFeatures;
            if (urpFeatures != null)
            {
                for (int i = 0; i < urpFeatures.Count; i++)
                {
                    if (urpFeatures[i].IsActive && urpFeatures[i].OverrideStencil)
                    {
                        return true;
                    }
                }
            }
            return _frameContext.HdrpLitApv
                || _apvStencilMarkPipelines.Count > 0
                || _advApvApplyMaskedPipeline.IsValid
                || _apvStencilClearPipeline.IsValid
                || NeedsSceneDepthStencilForGpuUi();
        }

        private void CopyTargetToOpaqueCopy()
        {
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
            _opaqueCopyVersion++;
        }

        private void EnsureTargets(int width, int height, bool unifiedMode)
        {
            bool effectiveLinear = unifiedMode || _linearMaterials;
            bool needStencil = NeedsD3D11DepthStencil();
            if (!_frameTargets.Matches(width, height, effectiveLinear, unifiedMode, needStencil))
            {
                InvalidateGpuOcclusionHistory();
                NotifyViewportResize(width, height, cameraId: -1);
                _decalTargets.Clear();
                _target = default;
                _depthTexture = default;
                _transparentDepthTexture = default;
                _opaqueCopy = default;
                _depthCopy = default;
                _frameTargets.Recreate(width, height, effectiveLinear, unifiedMode, needStencil);
                _target = _frameTargets.Color;
                _depthTexture = _frameTargets.Depth;
                _transparentDepthTexture = _frameTargets.TransparentDepth;
                _opaqueCopy = _frameTargets.OpaqueCopy;
                _depthCopy = _frameTargets.DepthCopy;
                _opaqueCopyVersion++;
                _builtinGammaOpaqueCopyVersion = -1;
                if (_subsurfaceTargets != null && (_subsurfaceWidth != width || _subsurfaceHeight != height))
                    ReleaseSubsurfaceTargets();
                if (_litSsrTargets != null && (_ssrWidth != width || _ssrHeight != height))
                    ReleaseLitSsrTargets();
                if (_highlightMask.IsValid && (_highlightWidth != width || _highlightHeight != height))
                    ReleaseHighlightPlusResources();
                if ((_hdrpColorPyramid.IsValid && (_hdrpColorPyramidWidth != width || _hdrpColorPyramidHeight != height))
                    || (_hdrpDepthPyramid.IsValid && (_hdrpDepthPyramidWidth != width || _hdrpDepthPyramidHeight != height))
                    || (_hdrpNormalBuffer.IsValid && (_hdrpNormalBufferWidth != width || _hdrpNormalBufferHeight != height)))
                    ReleaseHdrpAuxiliaryRenderTargets();
            }
            EnsureDecalTargets();
        }

        private void EnsureDecalTargets()
        {
            // URP loads its DBuffer at integer screen coordinates. Untouched pixels retain
            // the render pass clear values, even when the frame contains no decal draws.
            int maxUrpDBufferCount = 0;
            foreach (var kind in _decalInputs)
            {
                if (kind is >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2)
                {
                    int required = (int)kind - (int)DynamicTextureKind.UrpDBuffer0 + 1;
                    if (required > maxUrpDBufferCount)
                    {
                        maxUrpDBufferCount = required;
                    }
                    continue;
                }
                if (_decalTargets.ContainsKey(kind)) continue;
                var image = _frameTargets.CreateDecalTarget(kind == DynamicTextureKind.DecalNormal
                    ? new NumericsVector4(0.5f, 0.5f, 0.5f, 1) : NumericsVector4.UnitW);
                _decalTargets.Add(kind, image);
            }

            if (maxUrpDBufferCount > 0)
            {
                EnsureUrpDBuffer(_frameTargets.Width, _frameTargets.Height, Math.Max(_urpDBufferCount, maxUrpDBufferCount));
            }
        }
    }
}
