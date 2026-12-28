#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private enum DeferredGBufferLayout : byte
        {
            None = 0,
            UrpRawSigned = 1,
            UrpOctahedral = 2,
            BuiltInUnorm = 3,
            Hdrp = 4
        }

        [Flags]
        private enum DeferredGBufferLayouts : byte
        {
            None = 0,
            UrpRawSigned = 1 << 0,
            UrpOctahedral = 1 << 1,
            BuiltInUnorm = 1 << 2,
            Hdrp = 1 << 3
        }

        private readonly Dictionary<(bool DoubleSided, bool FrontCcw, PreviewVertexLayoutKind Layout, bool RawRgba8), GpuGraphicsPipelineHandle> _diagSurfacePipelines = new();
        private DeferredGBufferLayout _lastDeferredGBufferLayout;
        private DeferredGBufferLayouts _lastDeferredGBufferLayouts;
        internal bool LastFrameHadMixedUrpDeferredLayouts =>
            (_lastDeferredGBufferLayouts & (DeferredGBufferLayouts.UrpRawSigned | DeferredGBufferLayouts.UrpOctahedral))
            == (DeferredGBufferLayouts.UrpRawSigned | DeferredGBufferLayouts.UrpOctahedral);
        private GpuGraphicsPipelineHandle _diagFullscreenPipeline;
        private GpuBufferHandle _diagFrameCb;
        private GpuBufferHandle _diagObjectCb;
        private GpuBufferHandle _diagPassCb;
        private GpuSamplerHandle _diagPointClampSampler;
        private GpuTextureHandle _diagColorTarget;
        private int _diagColorWidth;
        private int _diagColorHeight;
        private GpuTextureHandle _diagIdTarget;
        private int _diagIdWidth;
        private int _diagIdHeight;
        private GpuTextureHandle _diagDepthTarget;
        private int _diagDepthWidth;
        private int _diagDepthHeight;
        private GpuTextureHandle _diagPrePostTarget;
        private int _diagPrePostWidth;
        private int _diagPrePostHeight;
        private GpuTextureHandle _diagSsaoVisTex;
        private int _diagSsaoVisWidth;
        private int _diagSsaoVisHeight;
        private GpuTextureHandle _diagFallbackCube;
        private Dictionary<(int MeshKey, int ItemIndex, int MaterialKey), NumericsMatrix4x4>? _diagPrevWorlds;
        private bool _diagResourcesAllocated;
        private long _diagGpuBytes;
        private long _diagColorTargetBytes;
        private long _diagIdTargetBytes;
        private long _diagDepthTargetBytes;
        private long _diagPrePostTargetBytes;
        private long _diagCbBytes;

        internal enum Scene3DPostFxDiagnosticBuffer
        {
            None = 0,
            Ssao = 1,
            Bloom = 2,
            AutoExposure = 3,
            Dof = 4,
            MotionBlur = 5,
            Ssr = 6,
            Refraction = 7,
            VolumetricFog = 8
        }

        private Scene3DPostFxDiagnosticBuffer _diagnosticPostFxBuffer;

        internal void SetDiagnosticPostFxBuffer(Scene3DPostFxDiagnosticBuffer buffer) =>
            _diagnosticPostFxBuffer = buffer;

        internal GpuTextureHandle GetDiagnosticPostFxBufferTexture(Scene3DPostFxDiagnosticBuffer buffer) =>
            buffer switch
            {
                Scene3DPostFxDiagnosticBuffer.Ssao => _hdrpAoReadyLastFrame && _hdrpAoTexture.IsValid
                    ? _hdrpAoTexture
                    : (_urpAoReadyLastFrame && _urpAoTexture.IsValid ? _urpAoTexture : default),
                Scene3DPostFxDiagnosticBuffer.Bloom => _bloomActiveLastFrame
                    ? (_bloomMipCount > 1 && _hdrpBloomUp.Length > 0 && _hdrpBloomUp[0].IsValid
                        ? _hdrpBloomUp[0]
                        : (_bloomMipCount > 0 && _hdrpBloomDown.Length > 0 ? _hdrpBloomDown[0] : default))
                    : default,
                Scene3DPostFxDiagnosticBuffer.AutoExposure => _autoExposureActiveLastFrame
                    ? (_activeExposureHistory is { Valid: true, Texture.IsValid: true } h
                        ? h.Texture
                        : _hdrpExposureTexture)
                    : default,
                Scene3DPostFxDiagnosticBuffer.Dof => _dofActiveLastFrame ? _postFxDofOutput : default,
                Scene3DPostFxDiagnosticBuffer.MotionBlur => _motionBlurActiveLastFrame ? _postFxMotionBlurOutput : default,
                Scene3DPostFxDiagnosticBuffer.Ssr => LastFrameSsrActive
                    ? (_hdrpColorPyramid.IsValid ? _hdrpColorPyramid : _ssrColorPyramid)
                    : default,
                Scene3DPostFxDiagnosticBuffer.Refraction => LastFrameRefractionActive && RefractionOutputTexture.IsValid
                    ? RefractionOutputTexture
                    : default,
                Scene3DPostFxDiagnosticBuffer.VolumetricFog => LastFrameVolumetricFogActive
                    ? VolumetricFogFroxelTexture
                    : default,
                _ => default
            };

        internal Half[]? CaptureDiagnosticAoPixels(out int width, out int height, out bool isInverted)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using (_device.EnterContextScope())
            {
                if (_hdrpAoReadyLastFrame && _hdrpAoTexture.IsValid && _hdrpAoScratch.IsValid && _hdrpAoWidth > 0 && _hdrpAoHeight > 0)
                {
                    width = _hdrpAoWidth;
                    height = _hdrpAoHeight;
                    isInverted = true;
                    _device.ClearBindings();
                    _device.CopySubresource(_hdrpAoTexture, 0, 0, _hdrpAoScratch, 0, 0);
                    int byteCount = checked(width * height * 4);
                    byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
                    try
                    {
                        _device.ReadPixelsInto(_hdrpAoScratch, width, height, PreviewTextureFormat.Rg16Float, rented.AsSpan(0, byteCount));
                        var halfs = new Half[width * height * 2];
                        MemoryMarshal.Cast<byte, Half>(rented.AsSpan(0, byteCount)).CopyTo(halfs);
                        return halfs;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                if (_urpAoReadyLastFrame && _urpAoTexture.IsValid && _urpAoWidth > 0 && _urpAoHeight > 0)
                {
                    width = _urpAoWidth;
                    height = _urpAoHeight;
                    isInverted = false;
                    _device.ClearBindings();
                    int byteCount = checked(width * height * 4);
                    byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
                    try
                    {
                        _device.ReadPixelsInto(_urpAoTexture, width, height, PreviewTextureFormat.Rg16Float, rented.AsSpan(0, byteCount));
                        var halfs = new Half[width * height * 2];
                        MemoryMarshal.Cast<byte, Half>(rented.AsSpan(0, byteCount)).CopyTo(halfs);
                        return halfs;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                width = 0;
                height = 0;
                isInverted = false;
                return null;
            }
        }

        internal Half[]? CaptureDiagnosticPostFxBufferHdr(Scene3DPostFxDiagnosticBuffer buffer, out int width, out int height)
        {
            width = 0;
            height = 0;
            var tex = GetDiagnosticPostFxBufferTexture(buffer);
            if (!tex.IsValid)
            {
                return null;
            }
            switch (buffer)
            {
                case Scene3DPostFxDiagnosticBuffer.Bloom:
                    width = _bloomMipCount > 0 && _hdrpBloomWidths.Length > 0 ? _hdrpBloomWidths[0] : 0;
                    height = _bloomMipCount > 0 && _hdrpBloomHeights.Length > 0 ? _hdrpBloomHeights[0] : 0;
                    break;
                case Scene3DPostFxDiagnosticBuffer.Dof:
                    width = _postFxDofWidth;
                    height = _postFxDofHeight;
                    break;
                case Scene3DPostFxDiagnosticBuffer.MotionBlur:
                    width = _postFxMbWidth;
                    height = _postFxMbHeight;
                    break;
                case Scene3DPostFxDiagnosticBuffer.Ssr:
                    width = _hdrpColorPyramid.IsValid ? _hdrpColorPyramidWidth : _ssrColorPyramidWidth;
                    height = _hdrpColorPyramid.IsValid ? _hdrpColorPyramidHeight : _ssrColorPyramidHeight;
                    break;
                case Scene3DPostFxDiagnosticBuffer.Refraction:
                    width = RefractionOutputTexture.IsValid ? _refractionOutputWidth : _hdrpDistortionWidth;
                    height = RefractionOutputTexture.IsValid ? _refractionOutputHeight : _hdrpDistortionHeight;
                    break;
                default:
                    return null;
            }
            if (width <= 0 || height <= 0)
            {
                return null;
            }
            ObjectDisposedException.ThrowIf(_disposed, this);
            using (_device.EnterContextScope())
            {
                _device.ClearBindings();
                return _readback.ReadRawHdrPixelsCopy(tex, width, height);
            }
        }

        internal bool DiagnosticResourcesAllocated => _diagResourcesAllocated;
        internal long DiagnosticGpuBytes => _diagGpuBytes;

        private static readonly string[] DiagBaseMapKeys = ["_BaseMap", "_MainTex", "_BaseColorMap", "_AlbedoMap", "_AlbedoTex"];
        private static readonly string[] DiagNormalMapKeys = ["_BumpMap", "_NormalMap", "_DetailNormalMap"];
        private static readonly string[] DiagEmissionMapKeys = ["_EmissionMap", "_EmissiveColorMap", "_EmissiveMap"];
        private static readonly string[] DiagBaseColorKeys = ["_BaseColor", "_Color", "_BaseColorFactor", "_TintColor"];
        private static readonly string[] DiagEmissionColorKeys = ["_EmissionColor", "_EmissiveColor"];
        private static readonly string[] DiagUvStKeys = ["_BaseMap_ST", "_MainTex_ST", "_BaseColorMap_ST"];
        private static readonly string[] DiagMetallicKeys = ["_Metallic", "_MetallicFactor"];
        private static readonly string[] DiagNormalScaleKeys = ["_BumpScale", "_NormalScale"];
        private static readonly string[] DiagOcclusionStrengthKeys = ["_OcclusionStrength", "_AORemapMax"];
        private static readonly string[] DiagCutoffKeys = ["_Cutoff", "_AlphaCutoff"];

        private void EnsureDiagnosticResources(int width, int height)
        {
            EnsureFallbackPbrResources();

            if (!_diagFrameCb.IsValid)
            {
                _diagFrameCb = _device.CreateBuffer<SceneFrameCb>([SceneFrameCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_diagFrameCb, GpuMemoryCategory.ConstantBuffers);
            }
            if (!_diagObjectCb.IsValid)
            {
                _diagObjectCb = _device.CreateBuffer<FallbackObjectCb>([FallbackObjectCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_diagObjectCb, GpuMemoryCategory.ConstantBuffers);
            }
            if (!_diagPassCb.IsValid)
            {
                _diagPassCb = _device.CreateBuffer<DiagnosticPassCb>([DiagnosticPassCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_diagPassCb, GpuMemoryCategory.ConstantBuffers);
            }
            _diagCbBytes = SceneFrameCb.SizeInBytes + FallbackObjectCb.SizeInBytes + DiagnosticPassCb.SizeInBytes;

            if (!_diagPointClampSampler.IsValid)
            {
                _diagPointClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            }

            if (!_diagFullscreenPipeline.IsValid)
            {
                _diagFullscreenPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererDiagnosticShaders.CreateStage(SceneRendererDiagnosticShaders.DiagnosticFullscreenPs),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]));
            }

            if (!_diagFallbackCube.IsValid)
            {
                byte[] zero = [0, 0, 0, 255];
                var subs = new PreviewTextureSubresource[6];
                byte[] allFaces = new byte[24];
                for (int face = 0; face < 6; face++)
                {
                    Buffer.BlockCopy(zero, 0, allFaces, face * 4, 4);
                    subs[face] = new PreviewTextureSubresource(face * 4, 4, 4, 4);
                }
                _diagFallbackCube = _device.CreateTexture(new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Cube,
                    MipLevels: 1,
                    ArraySize: 6),
                    allFaces,
                    subs);
            }

            _ = width;
            _ = height;
            _diagResourcesAllocated = true;
            RecomputeDiagnosticGpuBytes();
        }

        private void EnsureDiagnosticColorTarget(int width, int height)
        {
            if (_diagColorTarget.IsValid && _diagColorWidth == width && _diagColorHeight == height)
            {
                return;
            }
            ReleaseTexture(_diagColorTarget);
            _diagColorTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            _device.TagTextureCategory(_diagColorTarget, GpuMemoryCategory.RenderTargets);
            _diagColorWidth = width;
            _diagColorHeight = height;
            _diagColorTargetBytes = (long)width * height * 8L;
            RecomputeDiagnosticGpuBytes();
        }

        private void EnsureDiagnosticIdTarget(int width, int height)
        {
            if (_diagIdTarget.IsValid && _diagIdWidth == width && _diagIdHeight == height)
            {
                return;
            }
            ReleaseTexture(_diagIdTarget);
            _diagIdTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            _device.TagTextureCategory(_diagIdTarget, GpuMemoryCategory.RenderTargets);
            _diagIdWidth = width;
            _diagIdHeight = height;
            _diagIdTargetBytes = (long)width * height * 4L;
            RecomputeDiagnosticGpuBytes();
        }

        private void EnsureDiagnosticDepthTarget(int width, int height)
        {
            if (_diagDepthTarget.IsValid && _diagDepthWidth == width && _diagDepthHeight == height)
            {
                return;
            }
            ReleaseTexture(_diagDepthTarget);
            _diagDepthTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource));
            _device.TagTextureCategory(_diagDepthTarget, GpuMemoryCategory.RenderTargets);
            _diagDepthWidth = width;
            _diagDepthHeight = height;
            _diagDepthTargetBytes = (long)width * height * 4L;
            RecomputeDiagnosticGpuBytes();
        }

        private void EnsureDiagnosticPrePostTarget(int width, int height)
        {
            if (_diagPrePostTarget.IsValid && _diagPrePostWidth == width && _diagPrePostHeight == height)
            {
                _diagResourcesAllocated = true;
                return;
            }
            ReleaseTexture(_diagPrePostTarget);
            _diagPrePostTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource));
            _device.TagTextureCategory(_diagPrePostTarget, GpuMemoryCategory.RenderTargets);
            _diagPrePostWidth = width;
            _diagPrePostHeight = height;
            _diagPrePostTargetBytes = (long)width * height * 8L;
            _diagResourcesAllocated = true;
            RecomputeDiagnosticGpuBytes();
        }

        private void ReleaseDiagnosticPrePostTarget()
        {
            if (!_diagPrePostTarget.IsValid)
            {
                return;
            }

            ReleaseTexture(_diagPrePostTarget);
            _diagPrePostTarget = default;
            ReleaseTexture(_diagSsaoVisTex);
            _diagSsaoVisTex = default;
            _diagSsaoVisWidth = _diagSsaoVisHeight = 0;
            _diagPrePostWidth = _diagPrePostHeight = 0;
            _diagPrePostTargetBytes = 0L;
            RecomputeDiagnosticGpuBytes();
            if (_diagGpuBytes == 0L
                && !_diagColorTarget.IsValid
                && !_diagIdTarget.IsValid
                && !_diagDepthTarget.IsValid
                && !_diagFallbackCube.IsValid
                && !_diagPointClampSampler.IsValid
                && !_diagFrameCb.IsValid
                && !_diagObjectCb.IsValid
                && !_diagPassCb.IsValid
                && !_diagFullscreenPipeline.IsValid
                && _diagSurfacePipelines.Count == 0)
            {
                _diagResourcesAllocated = false;
            }
        }

        private void RecomputeDiagnosticGpuBytes()
        {
            _diagGpuBytes = _diagCbBytes
                + _diagColorTargetBytes
                + _diagIdTargetBytes
                + _diagDepthTargetBytes
                + _diagPrePostTargetBytes
                + (_diagFallbackCube.IsValid ? 24L : 0L);
        }

        private void ReleaseDiagnosticResources()
        {
            if (!_diagResourcesAllocated
                && !_diagColorTarget.IsValid
                && !_diagIdTarget.IsValid
                && !_diagDepthTarget.IsValid
                && !_diagPrePostTarget.IsValid
                && !_diagFallbackCube.IsValid
                && !_diagPointClampSampler.IsValid
                && !_diagFrameCb.IsValid
                && !_diagObjectCb.IsValid
                && !_diagPassCb.IsValid
                && !_diagFullscreenPipeline.IsValid
                && _diagSurfacePipelines.Count == 0)
            {
                return;
            }

            foreach (var pipeline in _diagSurfacePipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _diagSurfacePipelines.Clear();
            ReleaseGraphicsPipeline(_diagFullscreenPipeline);
            _diagFullscreenPipeline = default;
            ReleaseBuffer(_diagFrameCb);
            _diagFrameCb = default;
            ReleaseBuffer(_diagObjectCb);
            _diagObjectCb = default;
            ReleaseBuffer(_diagPassCb);
            _diagPassCb = default;
            ReleaseSampler(_diagPointClampSampler);
            _diagPointClampSampler = default;
            ReleaseTexture(_diagColorTarget);
            _diagColorTarget = default;
            ReleaseTexture(_diagIdTarget);
            _diagIdTarget = default;
            ReleaseTexture(_diagDepthTarget);
            _diagDepthTarget = default;
            ReleaseTexture(_diagPrePostTarget);
            _diagPrePostTarget = default;
            ReleaseTexture(_diagSsaoVisTex);
            _diagSsaoVisTex = default;
            _diagSsaoVisWidth = _diagSsaoVisHeight = 0;
            ReleaseTexture(_diagFallbackCube);
            _diagFallbackCube = default;
            _diagPrevWorlds = null;
            _diagColorWidth = _diagColorHeight = 0;
            _diagIdWidth = _diagIdHeight = 0;
            _diagDepthWidth = _diagDepthHeight = 0;
            _diagPrePostWidth = _diagPrePostHeight = 0;
            _diagColorTargetBytes = 0L;
            _diagIdTargetBytes = 0L;
            _diagDepthTargetBytes = 0L;
            _diagPrePostTargetBytes = 0L;
            _diagCbBytes = 0L;
            _diagGpuBytes = 0L;
            _diagResourcesAllocated = false;
        }

        private GpuGraphicsPipelineHandle GetDiagnosticSurfacePipeline(
            bool doubleSided,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind layout,
            bool rawRgba8)
        {
            var key = (doubleSided, frontCounterClockwise, layout, rawRgba8);
            if (_diagSurfacePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererDiagnosticShaders.CreateStage(SceneRendererDiagnosticShaders.DiagnosticSurfaceVs),
                Fragment: SceneRendererDiagnosticShaders.CreateStage(SceneRendererDiagnosticShaders.DiagnosticSurfacePs),
                State: new ShaderPreviewState
                {
                    Cull = doubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back,
                    ZTest = ShaderPreviewDepth.GEqual,
                    ZWrite = true,
                    ZClip = true,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                ColorTargetFormats: [rawRgba8 ? PreviewTextureFormat.Rgba8Unorm : PreviewTextureFormat.Rgba16Float],
                VertexLayout: layout));
            _diagSurfacePipelines.Add(key, pipeline);
            return pipeline;
        }

        private float[] CaptureDiagnosticDepthBufferIfRequested(
            SceneFrameContext frameCtx,
            in NumericsMatrix4x4 inputProjection,
            Scene3DShaderRenderOptions options)
        {
            bool needDepth = options.RequireCpuReadback
                && (options.CaptureDepthBuffer
                    || options.DiagnosticMode is Scene3DDiagnosticBufferMode.Depth or Scene3DDiagnosticBufferMode.LinearDepth);
            if (!needDepth || !_depthTexture.IsValid)
            {
                return Array.Empty<float>();
            }

            _device.ClearBindings();
            var depth = _readback.ReadDepthPixels(_depthTexture, frameCtx.Width, frameCtx.Height);
            if (options.DiagnosticMode == Scene3DDiagnosticBufferMode.Depth)
            {
                return depth;
            }

            // ReadDepthPixels un-reverses hardware Reversed-Z (1 = near, 0 = far) to [0 = near, 1 = far];
            // recover the raw hardware depth sample before linearizing.
            bool isOrtho = IsOrthographicProjection(in inputProjection);
            bool isReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            float near = MathF.Max(frameCtx.Near, 1e-5f);
            float far = MathF.Max(frameCtx.Far, near + 1e-4f);
            for (int i = 0; i < depth.Length; i++)
            {
                float rawHardwareDepth = 1f - depth[i];
                depth[i] = ReconstructLinear01Depth(rawHardwareDepth, near, far, isOrtho, isReversedZ);
            }
            return depth;
        }

        private Half[]? CaptureDiagnosticPrePostProcessing(int width, int height, Scene3DShaderRenderOptions options)
        {
            if (options.DiagnosticMode == Scene3DDiagnosticBufferMode.PrePostProcessing)
            {
                EnsureDiagnosticResources(width, height);
            }
            EnsureDiagnosticPrePostTarget(width, height);
            _device.ClearBindings();
            _device.CopyColor(_target, _diagPrePostTarget, resolveMultisample: false);
            return options.RequireCpuReadback
                ? _readback.ReadRawHdrPixelsCopy(_diagPrePostTarget, width, height)
                : null;
        }

        private void CaptureDiagnosticIdBuffersIfRequested(
            SceneFrameContext frameCtx,
            Scene3DShaderRenderOptions options,
            CancellationToken token,
            out int[]? objectIdBuffer,
            out int[]? materialIdBuffer)
        {
            bool needObjectIds = options.CaptureIdBuffers
                || (options.DiagnosticMode == Scene3DDiagnosticBufferMode.ObjectId && options.RequireCpuReadback);
            bool needMaterialIds = options.CaptureIdBuffers
                || (options.DiagnosticMode == Scene3DDiagnosticBufferMode.MaterialId && options.RequireCpuReadback);
            objectIdBuffer = null;
            materialIdBuffer = null;

            if (!needObjectIds && !needMaterialIds)
            {
                return;
            }

            EnsureDiagnosticResources(frameCtx.Width, frameCtx.Height);
            EnsureDiagnosticIdTarget(frameCtx.Width, frameCtx.Height);
            EnsureDiagnosticDepthTarget(frameCtx.Width, frameCtx.Height);

            if (needObjectIds)
            {
                objectIdBuffer = RenderAndDecodeRawIdBuffer(
                    frameCtx,
                    Scene3DDiagnosticBufferMode.ObjectId,
                    token);
            }
            if (needMaterialIds)
            {
                materialIdBuffer = RenderAndDecodeRawIdBuffer(
                    frameCtx,
                    Scene3DDiagnosticBufferMode.MaterialId,
                    token);
            }
        }

        private int[] RenderAndDecodeRawIdBuffer(
            SceneFrameContext frameCtx,
            Scene3DDiagnosticBufferMode idMode,
            CancellationToken token)
        {
            int width = frameCtx.Width;
            int height = frameCtx.Height;
            _device.ClearBindings();
            _device.ClearColor(_diagIdTarget, NumericsVector4.Zero);
            _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);

            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            var frameCb = BuildDiagnosticSceneFrameCb(frameCtx);
            RenderDiagnosticGeometryPass(
                frameCtx,
                in frameCb,
                _diagIdTarget,
                _diagDepthTarget,
                rawRgba8: true,
                viewportX: vpX,
                viewportY: vpY,
                viewportWidth: vpW,
                viewportHeight: vpH,
                mode: idMode,
                flags: DiagnosticPassFlags.RawId,
                gbufferSubMode: 0,
                prevViewProj: NumericsMatrix4x4.Identity,
                token);

            int pixelCount = checked(width * height);
            int byteCount = checked(pixelCount * 4);
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                _device.ClearBindings();
                _device.ReadPixelsInto(_diagIdTarget, width, height, PreviewTextureFormat.Rgba8Unorm, rented.AsSpan(0, byteCount));
                var decoded = GC.AllocateUninitializedArray<int>(pixelCount);
                for (int i = 0; i < pixelCount; i++)
                {
                    int o = i * 4;
                    decoded[i] = rented[o] | (rented[o + 1] << 8) | (rented[o + 2] << 16);
                }
                return decoded;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private byte[] ExecuteDiagnosticModeAndPresent(
            SceneFrameContext frameCtx,
            in NumericsMatrix4x4 inputProjection,
            long frameId,
            Scene3DShaderRenderOptions options,
            CancellationToken token,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            int width = frameCtx.Width;
            int height = frameCtx.Height;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            var mode = options.DiagnosticMode;

            EnsureDiagnosticResources(width, height);

            var passCb = DiagnosticPassCb.CreateDefault();
            passCb.InvViewProj = frameCtx.InvViewProj;
            passCb.Mode = (uint)mode;
            passCb.CameraParams = new NumericsVector4(
                frameCtx.Near,
                frameCtx.Far,
                1f / Math.Max(1, width),
                1f / Math.Max(1, height));
            passCb.MiscParams = new NumericsVector4(16f, 1f, 0f, 1f);

            GpuTextureHandle colorSource = _fallbackWhiteTex.Image;
            GpuTextureHandle depthSource = _fallbackEmptyShadowMap;

            if (mode == Scene3DDiagnosticBufferMode.Depth || mode == Scene3DDiagnosticBufferMode.LinearDepth)
            {
                _device.ClearBindings();
                CopyCameraDepth(CameraDepthViews.Texture2D);
                depthSource = _depthCopy.Image.IsValid ? _depthCopy.Image : _fallbackEmptyShadowMap;
                if (IsOrthographicProjection(in inputProjection))
                {
                    passCb.Flags |= (uint)DiagnosticPassFlags.IsOrtho;
                }
            }
            else if (_diagnosticPostFxBuffer != Scene3DPostFxDiagnosticBuffer.None)
            {
                var pfTex = GetDiagnosticPostFxBufferTexture(_diagnosticPostFxBuffer);
                if (pfTex.IsValid && _diagnosticPostFxBuffer is Scene3DPostFxDiagnosticBuffer.Bloom
                    or Scene3DPostFxDiagnosticBuffer.Dof
                    or Scene3DPostFxDiagnosticBuffer.MotionBlur
                    or Scene3DPostFxDiagnosticBuffer.Ssr
                    or Scene3DPostFxDiagnosticBuffer.Refraction)
                {
                    colorSource = pfTex;
                    passCb.Flags |= (uint)DiagnosticPassFlags.TonemapDisplay;
                }
                else if (pfTex.IsValid && _diagnosticPostFxBuffer == Scene3DPostFxDiagnosticBuffer.Ssao)
                {
                    var aoHalfs = CaptureDiagnosticAoPixels(out int aoW, out int aoH, out bool isInverted);
                    if (aoHalfs != null && aoW > 0 && aoH > 0)
                    {
                        var rgba = new byte[checked(aoW * aoH * 4)];
                        for (int i = 0; i < aoW * aoH; i++)
                        {
                            float aoVal = (float)aoHalfs[i * 2];
                            if (!float.IsFinite(aoVal)) aoVal = isInverted ? 0f : 1f;
                            float direct = isInverted ? (1f - aoVal) : aoVal;
                            byte b = (byte)Math.Clamp((int)MathF.Round(Math.Clamp(direct, 0f, 1f) * 255f), 0, 255);
                            int o = i * 4;
                            rgba[o] = b;
                            rgba[o + 1] = b;
                            rgba[o + 2] = b;
                            rgba[o + 3] = 255;
                        }
                        if (!_diagSsaoVisTex.IsValid || _diagSsaoVisWidth != aoW || _diagSsaoVisHeight != aoH)
                        {
                            ReleaseTexture(_diagSsaoVisTex);
                            _diagSsaoVisTex = _device.CreateTexture(new PreviewTextureDesc(
                                Width: aoW,
                                Height: aoH,
                                Format: PreviewTextureFormat.Rgba8Unorm,
                                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                                MipLevels: 1,
                                ArraySize: 1,
                                Mutable: true));
                            _diagSsaoVisWidth = aoW;
                            _diagSsaoVisHeight = aoH;
                        }
                        _device.UpdateTexture2D(_diagSsaoVisTex, rgba, rowPitch: aoW * 4);
                        colorSource = _diagSsaoVisTex;
                    }
                }
                else if (pfTex.IsValid && _diagnosticPostFxBuffer == Scene3DPostFxDiagnosticBuffer.AutoExposure)
                {
                    colorSource = pfTex;
                    passCb.Flags |= (uint)DiagnosticPassFlags.TonemapDisplay;
                }
            }
            else if (mode == Scene3DDiagnosticBufferMode.PrePostProcessing)
            {
                colorSource = _diagPrePostTarget.IsValid ? _diagPrePostTarget : _target;
                passCb.Flags |= (uint)DiagnosticPassFlags.SrgbOnly;
            }
            else if (mode == Scene3DDiagnosticBufferMode.GBuffer)
            {
                EnsureDiagnosticColorTarget(width, height);
                EnsureDiagnosticDepthTarget(width, height);
                var frameCb = BuildDiagnosticSceneFrameCb(frameCtx);
                _device.ClearBindings();
                _device.ClearColor(_diagColorTarget, new NumericsVector4(0f, 0f, 0f, 1f));

                int halfW = Math.Max(1, width / 2);
                int halfH = Math.Max(1, height / 2);
                int rightW = width - halfW;
                int bottomH = height - halfH;

                _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);
                RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagColorTarget, _diagDepthTarget, rawRgba8: false,
                    0, 0, halfW, halfH, mode, DiagnosticPassFlags.RawGBufferQuad, 0, NumericsMatrix4x4.Identity, token);

                if (rightW > 0)
                {
                    _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);
                    RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagColorTarget, _diagDepthTarget, rawRgba8: false,
                        halfW, 0, rightW, halfH, mode, DiagnosticPassFlags.RawGBufferQuad, 1, NumericsMatrix4x4.Identity, token);
                }

                if (bottomH > 0)
                {
                    _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);
                    RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagColorTarget, _diagDepthTarget, rawRgba8: false,
                        0, halfH, halfW, bottomH, mode, DiagnosticPassFlags.RawGBufferQuad, 2, NumericsMatrix4x4.Identity, token);
                }

                if (rightW > 0 && bottomH > 0)
                {
                    _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);
                    RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagColorTarget, _diagDepthTarget, rawRgba8: false,
                        halfW, halfH, rightW, bottomH, mode, DiagnosticPassFlags.RawGBufferQuad, 3, NumericsMatrix4x4.Identity, token);
                }

                colorSource = _diagColorTarget;
                bool hasCompatibleDeferred = _lastDeferredGBufferLayout is DeferredGBufferLayout.UrpRawSigned
                        or DeferredGBufferLayout.UrpOctahedral
                        or DeferredGBufferLayout.BuiltInUnorm
                    && _gbuffer0.IsValid && _gbuffer1.IsValid && _gbuffer2.IsValid && _gbuffer3.IsValid
                    && _gbufferWidth == width && _gbufferHeight == height;
                if (hasCompatibleDeferred)
                {
                    passCb.Flags |= (uint)DiagnosticPassFlags.HasDeferredGBuffer;
                    if (_lastDeferredGBufferLayout == DeferredGBufferLayout.BuiltInUnorm)
                    {
                        passCb.Flags |= (uint)DiagnosticPassFlags.DeferredGBufferUnormNormals;
                    }
                    else if (_lastDeferredGBufferLayout == DeferredGBufferLayout.UrpOctahedral
                        || ((_lastDeferredGBufferLayouts & DeferredGBufferLayouts.UrpOctahedral) != 0
                            && (_lastDeferredGBufferLayouts & DeferredGBufferLayouts.UrpRawSigned) == 0))
                    {
                        passCb.Flags |= (uint)DiagnosticPassFlags.DeferredGBufferOctNormals;
                    }
                }
            }
            else if (mode == Scene3DDiagnosticBufferMode.ObjectId || mode == Scene3DDiagnosticBufferMode.MaterialId)
            {
                EnsureDiagnosticIdTarget(width, height);
                EnsureDiagnosticDepthTarget(width, height);
                var frameCb = BuildDiagnosticSceneFrameCb(frameCtx);
                _device.ClearBindings();
                _device.ClearColor(_diagIdTarget, new NumericsVector4(0f, 0f, 0f, 1f));
                _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);
                RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagIdTarget, _diagDepthTarget, rawRgba8: true,
                    vpX, vpY, vpW, vpH, mode, DiagnosticPassFlags.None, 0, NumericsMatrix4x4.Identity, token);
                colorSource = _diagIdTarget;
            }
            else
            {
                EnsureDiagnosticColorTarget(width, height);
                EnsureDiagnosticDepthTarget(width, height);
                var frameCb = BuildDiagnosticSceneFrameCb(frameCtx);
                var clearColor = mode == Scene3DDiagnosticBufferMode.MotionVectors
                    ? new NumericsVector4(0.5f, 0.5f, 0.5f, 1f)
                    : new NumericsVector4(0f, 0f, 0f, 1f);
                _device.ClearBindings();
                _device.ClearColor(_diagColorTarget, clearColor);
                _device.ClearDepth(_diagDepthTarget, 0f, clearStencil: false);

                var surfFlags = DiagnosticPassFlags.None;
                var prevVp = frameCtx.ViewProj;
                if (mode == Scene3DDiagnosticBufferMode.MotionVectors && _hasPrevFrameViewProj)
                {
                    surfFlags |= DiagnosticPassFlags.HasMotion;
                    prevVp = _prevFrameViewProj;
                }

                RenderDiagnosticGeometryPass(frameCtx, in frameCb, _diagColorTarget, _diagDepthTarget, rawRgba8: false,
                    vpX, vpY, vpW, vpH, mode, surfFlags, 0, prevVp, token);

                if (mode == Scene3DDiagnosticBufferMode.MotionVectors)
                {
                    UpdateDiagnosticPreviousWorlds();
                }

                colorSource = _diagColorTarget;
                if (IsLinearSrgbOnlyDiagnosticMode(mode))
                {
                    passCb.Flags |= (uint)DiagnosticPassFlags.SrgbOnly;
                }
                else if (IsHdrTonemapDiagnosticMode(mode))
                {
                    passCb.Flags |= (uint)DiagnosticPassFlags.TonemapDisplay;
                }
            }

            using var target = _presentTargets.Acquire(width, height, options.UseSharedPresent, frameId);
            _device.ClearBindings();
            _device.UpdateBuffer(_diagPassCb, MemoryMarshal.CreateReadOnlySpan(ref passCb, 1));
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: target.Texture,
                DepthTarget: default,
                Pipeline: _diagFullscreenPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.DiagnosticPassCbFullscreenSlot, _diagPassCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenDepthTexSlot, depthSource);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenColorTexSlot, colorSource);
            bool bindGBuffer = (passCb.Flags & (uint)DiagnosticPassFlags.HasDeferredGBuffer) != 0u;
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer0Slot, bindGBuffer ? _gbuffer0 : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer1Slot, bindGBuffer ? _gbuffer1 : _fallbackWhiteTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer2Slot, bindGBuffer ? _gbuffer2 : _fallbackNormalTex.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer3Slot, bindGBuffer ? _gbuffer3 : _fallbackWhiteTex.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenPointSamplerSlot, _diagPointClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenDepthTexSlot, default);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenColorTexSlot, default);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer0Slot, default);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer1Slot, default);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer2Slot, default);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.FullscreenGBuffer3Slot, default);

            sharedHandle = target.SharedHandle;
            presentSlotIndex = target.Slot;
            return options.RequireCpuReadback
                ? _readback.ReadPresentPixels(target.Texture, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void RenderDiagnosticGeometryPass(
            SceneFrameContext frameCtx,
            in SceneFrameCb baseFrameCb,
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            bool rawRgba8,
            int viewportX,
            int viewportY,
            int viewportWidth,
            int viewportHeight,
            Scene3DDiagnosticBufferMode mode,
            DiagnosticPassFlags flags,
            int gbufferSubMode,
            NumericsMatrix4x4 prevViewProj,
            CancellationToken token)
        {
            var currentFrameCb = baseFrameCb;
            _device.UpdateBuffer(_diagFrameCb, MemoryMarshal.CreateReadOnlySpan(ref currentFrameCb, 1));

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool hasBoundMaterial = false;
            int lastBoundMaterialKey = 0;
            bool lastBoundMaterialIsFallback = false;
            bool commonBound = false;
            bool isOpenGl = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            float exposureScale = ResolveFallbackHdrpExposureScale(frameCtx);
            var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
            var fallbackCube = frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube.Image : _diagFallbackCube;
            bool trackMotion = mode == Scene3DDiagnosticBufferMode.MotionVectors;

            var passCb = DiagnosticPassCb.CreateDefault();
            passCb.PrevViewProj = prevViewProj;
            passCb.InvViewProj = frameCtx.InvViewProj;
            passCb.Mode = (uint)mode;
            passCb.Flags = (uint)flags;
            passCb.CameraParams = new NumericsVector4(
                frameCtx.Near,
                frameCtx.Far,
                1f / Math.Max(1, frameCtx.Width),
                1f / Math.Max(1, frameCtx.Height));
            passCb.MiscParams = new NumericsVector4(16f, 1f, gbufferSubMode, 1f);

            DrawList(_opaqueLinearScratch);
            DrawList(_opaqueDeferredScratch);
            DrawList(_builtinDeferredScratch);
            DrawList(_hdrpDeferredScratch);
            DrawList(_opaqueGammaScratch);
            DrawList(_transparentScratch);

            void DrawList(List<Scene3DShaderDraw> list)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    ref readonly var draw = ref span[i];
                    if (draw.ShadowPassOnly || draw.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                    {
                        continue;
                    }
                    if (!TryGetMesh(draw.MeshKey, out var mesh) || mesh.Count <= 0)
                    {
                        continue;
                    }

                    bool doubleSided;
                    FallbackObjectCb objCb;
                    GpuTextureHandle baseImg;
                    GpuTextureHandle normalImg;
                    GpuTextureHandle maskImg;
                    GpuTextureHandle emissionImg;
                    GpuSamplerHandle matSampler;
                    bool isMirrored = IsMirroredTransform(draw.WorldUnity);
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in draw, frameCtx, ref drawCtx);

                    if (draw.IsFallbackPbr)
                    {
                        if (!TryGetFallbackMaterial(draw.MaterialKey, out var fbMat))
                        {
                            continue;
                        }
                        doubleSided = fbMat.DoubleSided;
                        objCb = BuildFallbackObjectCb(in draw, fbMat, frameCtx, in drawCtx, isMirrored);
                        baseImg = fbMat.BaseMap.Image.IsValid ? fbMat.BaseMap.Image : _fallbackWhiteTex.Image;
                        normalImg = fbMat.NormalMap.Image.IsValid ? fbMat.NormalMap.Image : _fallbackNormalTex.Image;
                        maskImg = fbMat.MaskMap.Image.IsValid ? fbMat.MaskMap.Image : _fallbackWhiteTex.Image;
                        emissionImg = fbMat.EmissionMap.Image.IsValid ? fbMat.EmissionMap.Image : _fallbackWhiteTex.Image;
                        matSampler = fbMat.MaterialSampler.IsValid ? fbMat.MaterialSampler : _fallbackLinearWrapSampler;
                    }
                    else
                    {
                        if (!TryGetMaterial(draw.MaterialKey, out var mat))
                        {
                            continue;
                        }
                        doubleSided = mat.PrimaryTwoSided;
                        objCb = BuildRealMaterialDiagnosticObjectCb(
                            in draw,
                            mat,
                            frameCtx,
                            in drawCtx,
                            isMirrored,
                            out baseImg,
                            out normalImg,
                            out maskImg,
                            out emissionImg,
                            out matSampler);
                    }

                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                    var pipeline = GetDiagnosticSurfacePipeline(doubleSided, frontCounterClockwise: !isMirrored, layout, rawRgba8);

                    bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline;
                    if (pipelineChanged)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: colorTarget,
                            DepthTarget: depthTarget,
                            Pipeline: pipeline,
                            ViewportX: viewportX,
                            ViewportY: viewportY,
                            ViewportWidth: viewportWidth,
                            ViewportHeight: viewportHeight));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipeline;
                        bindState.LastStencilRef = 0;
                        bindState.LastMaterialPass = null;
                    }

                    BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

                    if (!commonBound || pipelineChanged)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _diagFrameCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _diagFrameCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _diagObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _diagObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneRendererDiagnosticShaders.DiagnosticPassCbSurfaceSlot, _diagPassCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.DiagnosticPassCbSurfaceSlot, _diagPassCb);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                        commonBound = true;
                        hasBoundMaterial = false;
                        bindState.LastFallbackSampler = matSampler;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastSpecCubeImage = default;
                    }
                    else if (bindState.LastFallbackSampler != matSampler)
                    {
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
                        bindState.LastFallbackSampler = matSampler;
                    }

                    var scaledSpecHdr = ScaleFallbackSpecCubeHdr(drawCtx.SpecCubeHdrFallback, exposureScale);
                    if (currentFrameCb.SpecCubeHdr != scaledSpecHdr)
                    {
                        currentFrameCb.SpecCubeHdr = scaledSpecHdr;
                        _device.UpdateBuffer(_diagFrameCb, MemoryMarshal.CreateReadOnlySpan(ref currentFrameCb, 1));
                        if (isOpenGl)
                        {
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _diagFrameCb);
                            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneFrameCb.Slot, _diagFrameCb);
                        }
                    }

                    if (!hasBoundMaterial || lastBoundMaterialKey != draw.MaterialKey || lastBoundMaterialIsFallback != draw.IsFallbackPbr)
                    {
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot, baseImg);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot, normalImg);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot, maskImg);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot, emissionImg);
                        hasBoundMaterial = true;
                        lastBoundMaterialKey = draw.MaterialKey;
                        lastBoundMaterialIsFallback = draw.IsFallbackPbr;
                    }

                    var specImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : fallbackCube;
                    if (bindState.LastSpecCubeImage != specImg)
                    {
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackSpecCubeSlot, specImg);
                        bindState.LastSpecCubeImage = specImg;
                    }

                    int lmIdx = drawCtx.Lightmap?.Index ?? -1;
                    if (bindState.LastLightmapIndex != lmIdx)
                    {
                        var lm = drawCtx.Lightmap;
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                            lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                            lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                            lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                        bindState.LastLightmapIndex = lmIdx;
                    }

                    passCb.ObjectId = EncodeDrawObjectId(draw.ItemIndex);
                    passCb.MaterialId = EncodeDrawMaterialId(draw.MaterialKey);
                    if (trackMotion)
                    {
                        var motionKey = (draw.MeshKey, draw.ItemIndex, draw.MaterialKey);
                        passCb.PrevObjectToWorld = _diagPrevWorlds != null && _diagPrevWorlds.TryGetValue(motionKey, out var prevWorld)
                            ? prevWorld
                            : draw.WorldUnity;
                    }
                    else
                    {
                        passCb.PrevObjectToWorld = draw.WorldUnity;
                    }

                    _device.UpdateBuffer(_diagObjectCb, MemoryMarshal.CreateReadOnlySpan(ref objCb, 1));
                    _device.UpdateBuffer(_diagPassCb, MemoryMarshal.CreateReadOnlySpan(ref passCb, 1));
                    if (isOpenGl)
                    {
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _diagObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _diagObjectCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneRendererDiagnosticShaders.DiagnosticPassCbSurfaceSlot, _diagPassCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneRendererDiagnosticShaders.DiagnosticPassCbSurfaceSlot, _diagPassCb);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                }
            }
        }

        private void UpdateDiagnosticPreviousWorlds()
        {
            var next = _diagPrevWorlds ??= new Dictionary<(int MeshKey, int ItemIndex, int MaterialKey), NumericsMatrix4x4>();
            next.Clear();
            RecordList(_opaqueLinearScratch);
            RecordList(_opaqueDeferredScratch);
            RecordList(_builtinDeferredScratch);
            RecordList(_hdrpDeferredScratch);
            RecordList(_opaqueGammaScratch);
            RecordList(_transparentScratch);

            void RecordList(List<Scene3DShaderDraw> list)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var draw = ref span[i];
                    if (draw.ShadowPassOnly || draw.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                    {
                        continue;
                    }
                    next[(draw.MeshKey, draw.ItemIndex, draw.MaterialKey)] = draw.WorldUnity;
                }
            }
        }

        private SceneFrameCb BuildDiagnosticSceneFrameCb(SceneFrameContext frameCtx)
        {
            float hdrpExposure = ResolveFallbackHdrpExposureScale(frameCtx);
            var cb = SceneFrameCb.CreateDefault();
            cb.ViewProj = frameCtx.ViewProj;
            cb.CameraPos = new NumericsVector4(frameCtx.Eye, 1f);
            cb.MainLightDir = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            cb.MainLightColor = new NumericsVector4(ResolveFallbackMainLightColorLinear(frameCtx, hdrpExposure), hdrpExposure);
            cb.MainLightShadowParams = frameCtx.ShadowActive ? frameCtx.PackedShadows.ShadowParams : NumericsVector4.Zero;
            cb.MainLightWorldToShadow = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : NumericsMatrix4x4.Identity;
            cb.MainLightShadowmapSize = frameCtx.PackedShadows.ShadowmapSize;
            cb.FogParams = new NumericsVector4(0f, 0f, 0f, 1f);
            cb.FogColor = NumericsVector4.Zero;

            var sh = frameCtx.IsHdrpScene ? ScaleShVectors(frameCtx.AmbientSh, hdrpExposure) : frameCtx.AmbientSh;
            cb.SHAr = sh.ShAr;
            cb.SHAg = sh.ShAg;
            cb.SHAb = sh.ShAb;
            cb.SHBr = sh.ShBr;
            cb.SHBg = sh.ShBg;
            cb.SHBb = sh.ShBb;
            cb.SHC = sh.ShC;
            cb.SpecCubeHdr = ScaleFallbackSpecCubeHdr(frameCtx.DefaultSpecCubeHdrFallback, hdrpExposure);

            bool scalePhysicalAdditionalLights = frameCtx.IsHdrpScene && frameCtx.SceneLighting is { UsingSceneLights: true };
            var packedAdd = frameCtx.PackedAdditionalLinear;
            int addCount = Math.Min(packedAdd.Count, SceneFrameCb.MaxAdditionalLights);
            cb.AdditionalLightCount = addCount;
            for (int i = 0; i < addCount; i++)
            {
                cb.AdditionalLightPos[i] = packedAdd.Positions[i];
                var addCol = packedAdd.Colors[i];
                cb.AdditionalLightColor[i] = scalePhysicalAdditionalLights
                    ? new NumericsVector4(addCol.X * hdrpExposure, addCol.Y * hdrpExposure, addCol.Z * hdrpExposure, addCol.W)
                    : addCol;
                cb.AdditionalLightAtten[i] = packedAdd.Attenuations[i];
                cb.AdditionalLightSpotDir[i] = packedAdd.SpotDirections[i];
            }
            return cb;
        }

        private FallbackObjectCb BuildRealMaterialDiagnosticObjectCb(
            in Scene3DShaderDraw draw,
            SceneMaterial mat,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored,
            out GpuTextureHandle baseImg,
            out GpuTextureHandle normalImg,
            out GpuTextureHandle maskImg,
            out GpuTextureHandle emissionImg,
            out GpuSamplerHandle matSampler)
        {
            var baseTex = FindMaterialTexture(mat, DiagBaseMapKeys);
            var normalTex = FindMaterialTexture(mat, DiagNormalMapKeys);
            var emissionTex = FindMaterialTexture(mat, DiagEmissionMapKeys);
            var maskMode = FallbackMaskPackingMode.None;
            ShaderPreviewRenderer.GpuTexture maskTex = default;
            if (mat.Textures.TryGetValue("_MaskMap", out var hdrpMask) && hdrpMask.Image.IsValid)
            {
                maskTex = hdrpMask;
                maskMode = FallbackMaskPackingMode.HdrpUrpMaskMap;
            }
            else if (mat.Textures.TryGetValue("_MetallicGlossMap", out var metallicGloss) && metallicGloss.Image.IsValid)
            {
                maskTex = metallicGloss;
                maskMode = FallbackMaskPackingMode.UnityMetallicSmoothness;
            }
            else if ((mat.Textures.TryGetValue("_MetallicRoughnessMap", out var gltfMr) && gltfMr.Image.IsValid)
                || (mat.Textures.TryGetValue("metallicRoughnessTexture", out gltfMr) && gltfMr.Image.IsValid))
            {
                maskTex = gltfMr;
                maskMode = FallbackMaskPackingMode.GltfMetallicRoughness;
            }
            else if (mat.Textures.TryGetValue("_OcclusionMap", out var occMap) && occMap.Image.IsValid)
            {
                maskTex = occMap;
                maskMode = FallbackMaskPackingMode.OcclusionOnly;
            }

            baseImg = baseTex.Image.IsValid ? baseTex.Image : _fallbackWhiteTex.Image;
            normalImg = normalTex.Image.IsValid ? normalTex.Image : _fallbackNormalTex.Image;
            maskImg = maskTex.Image.IsValid ? maskTex.Image : _fallbackWhiteTex.Image;
            emissionImg = emissionTex.Image.IsValid ? emissionTex.Image : _fallbackWhiteTex.Image;
            matSampler = baseTex.Sampler.IsValid ? baseTex.Sampler : _fallbackLinearWrapSampler;

            var values = mat.Scene.Values;
            var baseColor = FindMaterialVector(values, DiagBaseColorKeys, NumericsVector4.One);
            if (!mat.IsLinear)
            {
                baseColor = new NumericsVector4(
                    SrgbToLinearChannel(baseColor.X),
                    SrgbToLinearChannel(baseColor.Y),
                    SrgbToLinearChannel(baseColor.Z),
                    baseColor.W);
            }

            // PropertyResolutionStage already converts non-linear emission colors when mat.IsLinear is true;
            // only convert here when the material stayed in gamma space or came from an explicit LDR slot.
            NumericsVector4 emissionColor;
            if (TryFindMaterialVector(values, DiagEmissionColorKeys, out var foundEmission))
            {
                emissionColor = mat.IsLinear
                    ? new NumericsVector4(
                        SanitizeNonNegativeFinite(foundEmission.X),
                        SanitizeNonNegativeFinite(foundEmission.Y),
                        SanitizeNonNegativeFinite(foundEmission.Z),
                        1f)
                    : new NumericsVector4(
                        SrgbToLinearChannel(foundEmission.X),
                        SrgbToLinearChannel(foundEmission.Y),
                        SrgbToLinearChannel(foundEmission.Z),
                        1f);
            }
            else if (values != null && values.TryGetValue("_EmissiveColorLDR", out var emissiveLdr))
            {
                emissionColor = new NumericsVector4(
                    SrgbToLinearChannel(emissiveLdr.X),
                    SrgbToLinearChannel(emissiveLdr.Y),
                    SrgbToLinearChannel(emissiveLdr.Z),
                    1f);
            }
            else
            {
                emissionColor = new NumericsVector4(0f, 0f, 0f, 1f);
            }

            float hdrpExposure = ResolveFallbackHdrpExposureScale(frameCtx);
            if (frameCtx.IsHdrpScene)
            {
                float emissiveWeight = Math.Clamp(FindMaterialScalar(values, ["_EmissiveExposureWeight"], 1f), 0f, 1f);
                float emissiveExposure = 1f + (hdrpExposure - 1f) * emissiveWeight;
                emissionColor = new NumericsVector4(
                    emissionColor.X * emissiveExposure,
                    emissionColor.Y * emissiveExposure,
                    emissionColor.Z * emissiveExposure,
                    emissionColor.W);
            }

            var uvSt = FindMaterialVector(values, DiagUvStKeys, new NumericsVector4(1f, 1f, 0f, 0f));
            if (uvSt.X == 0f && uvSt.Y == 0f)
            {
                uvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            float metallic = Math.Clamp(FindMaterialScalar(values, DiagMetallicKeys, 0f), 0f, 1f);
            float smoothness = float.IsNaN(mat.SmoothnessEstimate) ? 0.5f : Math.Clamp(mat.SmoothnessEstimate, 0f, 1f);
            float normalScale = FindMaterialScalar(values, DiagNormalScaleKeys, 1f);
            if (!float.IsFinite(normalScale))
            {
                normalScale = 1f;
            }
            float occlusionStrength = Math.Clamp(FindMaterialScalar(values, DiagOcclusionStrengthKeys, 1f), 0f, 1f);
            float cutoff = mat.HasAlphaTestShadowFallback
                ? Math.Clamp(mat.AlphaTestShadowCutoff, 0f, 1f)
                : Math.Clamp(FindMaterialScalar(values, DiagCutoffKeys, 0.5f), 0f, 1f);

            var flags = FallbackSurfaceFlags.None;
            bool alphaClip = mat.HasAlphaTestShadowFallback
                || (values != null && values.TryGetValue("_AlphaClip", out var clipVal) && clipVal.X > 0.5f);
            if (alphaClip) flags |= FallbackSurfaceFlags.AlphaClip;
            if (normalTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasNormalMap;
            if (maskTex.Image.IsValid && maskMode != FallbackMaskPackingMode.None) flags |= FallbackSurfaceFlags.HasMaskMap;
            if (emissionTex.Image.IsValid) flags |= FallbackSurfaceFlags.HasEmissionMap;
            if (mat.PrimaryTwoSided) flags |= FallbackSurfaceFlags.DoubleSided;
            if (mat.Scene.ShaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)) flags |= FallbackSurfaceFlags.Unlit;
            if (frameCtx.UseBuiltInStandard) flags |= FallbackSurfaceFlags.BuiltInStandard;
            if ((frameCtx.ShadowActive || frameCtx.HdrpLitContactShadows) && draw.ReceiveShadows != 0)
            {
                flags |= FallbackSurfaceFlags.ReceiveShadows;
            }
            if (drawCtx.Lightmap is { Color.Image.IsValid: true } activeLm)
            {
                flags |= FallbackSurfaceFlags.HasLightmap;
                if (activeLm.Dir.Image.IsValid) flags |= FallbackSurfaceFlags.HasDirLightmap;
                if (activeLm.ShadowMask.Image.IsValid) flags |= FallbackSurfaceFlags.HasShadowMask;
            }

            if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
            {
                invWorld = NumericsMatrix4x4.Identity;
            }

            return new FallbackObjectCb
            {
                ObjectToWorld = draw.WorldUnity,
                WorldToObject = invWorld,
                WorldTransformParams = new NumericsVector4(-1f, 0f, 0f, isMirrored ? -1f : 1f),
                LightmapST = drawCtx.LightmapST,
                BaseColor = baseColor,
                EmissionColor = emissionColor,
                UvScaleOffset = uvSt,
                PbrParams = new NumericsVector4(metallic, smoothness, normalScale, occlusionStrength),
                AlphaCutoff = cutoff,
                MaskMode = (uint)maskMode,
                SurfaceFlags = (uint)flags,
                LightmapHdrScale = (drawCtx.Lightmap?.FallbackHdrScale ?? 1f) * hdrpExposure
            };
        }

        private static ShaderPreviewRenderer.GpuTexture FindMaterialTexture(SceneMaterial mat, string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (mat.Textures.TryGetValue(keys[i], out var tex) && tex.Image.IsValid)
                {
                    return tex;
                }
            }
            return default;
        }

        private static bool TryFindMaterialVector(
            IReadOnlyDictionary<string, NumericsVector4>? values,
            string[] keys,
            out NumericsVector4 result)
        {
            if (values != null)
            {
                for (int i = 0; i < keys.Length; i++)
                {
                    if (values.TryGetValue(keys[i], out var value))
                    {
                        result = value;
                        return true;
                    }
                }
            }
            result = default;
            return false;
        }

        private static float SanitizeNonNegativeFinite(float value) =>
            float.IsFinite(value) && value > 0f ? value : 0f;

        private static NumericsVector4 FindMaterialVector(
            IReadOnlyDictionary<string, NumericsVector4>? values,
            string[] keys,
            NumericsVector4 fallback)
        {
            if (values == null)
            {
                return fallback;
            }
            for (int i = 0; i < keys.Length; i++)
            {
                if (values.TryGetValue(keys[i], out var value))
                {
                    return value;
                }
            }
            return fallback;
        }

        private static float FindMaterialScalar(
            IReadOnlyDictionary<string, NumericsVector4>? values,
            string[] keys,
            float fallback)
        {
            if (values == null)
            {
                return fallback;
            }
            for (int i = 0; i < keys.Length; i++)
            {
                if (values.TryGetValue(keys[i], out var value) && float.IsFinite(value.X))
                {
                    return value.X;
                }
            }
            return fallback;
        }

        private static bool IsLinearSrgbOnlyDiagnosticMode(Scene3DDiagnosticBufferMode mode) => mode is
            Scene3DDiagnosticBufferMode.Albedo or
            Scene3DDiagnosticBufferMode.BaseColor or
            Scene3DDiagnosticBufferMode.PrePostProcessing;

        private static bool IsHdrTonemapDiagnosticMode(Scene3DDiagnosticBufferMode mode) => mode is
            Scene3DDiagnosticBufferMode.Emission or
            Scene3DDiagnosticBufferMode.DirectLighting or
            Scene3DDiagnosticBufferMode.IndirectLighting or
            Scene3DDiagnosticBufferMode.Lightmaps or
            Scene3DDiagnosticBufferMode.ReflectionProbes;

        private static bool IsOrthographicProjection(in NumericsMatrix4x4 projection) =>
            MathF.Abs(projection.M44 - 1f) < 1e-4f && MathF.Abs(projection.M34) < 1e-4f;

        private static uint EncodeDrawObjectId(int itemIndex) =>
            Scene3DDiagnosticIdCodec.EncodeObjectId(itemIndex);

        private static uint EncodeDrawMaterialId(int materialKey) =>
            Scene3DDiagnosticIdCodec.EncodeMaterialId(materialKey);
    }
}
