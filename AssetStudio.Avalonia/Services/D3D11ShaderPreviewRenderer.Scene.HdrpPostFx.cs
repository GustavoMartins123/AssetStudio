using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private static readonly PreviewTextureFormat[] HdrpDistortionFormats = [PreviewTextureFormat.Rgba16Float];
        private const int HdrpBloomMipCount = 5;
        private const int HdrpAutoExpSize128 = 128;
        private const int HdrpAutoExpSize32 = 32;
        private const int HdrpAutoExpSize8 = 8;

        // --- DistortionVectors ---
        private readonly List<Scene3DShaderDraw> _hdrpDistortionScratch = new();
        private GpuTextureHandle _hdrpDistortionTexture;
        private int _hdrpDistortionWidth;
        private int _hdrpDistortionHeight;
        private GpuGraphicsPipelineHandle _hdrpApplyDistortionPipeline;
        private GpuBufferHandle _hdrpDistortionApplyCb;
        private bool _hdrpDistortionPipelineInitialized;

        // --- Half-Res SSAO ---
        private GpuTextureHandle _hdrpAoScratch;
        private GpuTextureHandle _hdrpAoTexture;
        private GpuTextureHandle _urpAoTexture;
        private GpuTextureHandle _hdrpBlack2DArray;
        private int _hdrpAoWidth;
        private int _hdrpAoHeight;
        private int _urpAoWidth;
        private int _urpAoHeight;
        private GpuGraphicsPipelineHandle _hdrpSsaoPipeline;
        private GpuGraphicsPipelineHandle _hdrpSsaoBlurPipeline;
        private GpuBufferHandle _hdrpSsaoCb;
        private bool _hdrpSsaoPipelinesInitialized;

        // --- 4-Pass GPU Auto-Exposure ---
        private GpuTextureHandle _expMeter128;
        private GpuTextureHandle _expMeter32;
        private GpuTextureHandle _expMeter8;
        private GpuTextureHandle _expStateA;
        private GpuTextureHandle _expStateB;
        private GpuTextureHandle _hdrpNeutralAutoExpTex;
        private GpuGraphicsPipelineHandle _hdrpAutoExpDown128Pipeline;
        private GpuGraphicsPipelineHandle _hdrpAutoExpReducePipeline;
        private GpuGraphicsPipelineHandle _hdrpAutoExpResolvePipeline;
        private GpuBufferHandle _hdrpAutoExpMeterCb;
        private GpuBufferHandle _hdrpAutoExpReduceCb;
        private GpuBufferHandle _hdrpAutoExpResolveCb;
        private bool _hdrpAutoExpResourcesInitialized;
        private bool _hdrpAutoExpPingPong;
        private bool _hdrpAutoExpHasHistory;
        private Scene3DHdrpExposureMode _hdrpAutoExpLastMode;
        private Vec3 _hdrpAutoExpLastEye;
        private Vec3 _hdrpAutoExpLastForward;
        private float _hdrpAutoExpLastTime;

        // --- 5-Level HDRP 14 Bloom ---
        private readonly GpuTextureHandle[] _hdrpBloomDown = new GpuTextureHandle[HdrpBloomMipCount];
        private readonly GpuTextureHandle[] _hdrpBloomUp = new GpuTextureHandle[HdrpBloomMipCount - 1];
        private readonly int[] _hdrpBloomWidths = new int[HdrpBloomMipCount];
        private readonly int[] _hdrpBloomHeights = new int[HdrpBloomMipCount];
        private int _hdrpBloomBaseWidth;
        private int _hdrpBloomBaseHeight;
        private GpuGraphicsPipelineHandle _hdrpBloomPrefilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomDownsamplePipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomUpsamplePipeline;
        private GpuBufferHandle _hdrpBloomCb;
        private GpuTextureHandle _hdrpBlack2D;
        private bool _hdrpBloomPipelinesInitialized;

        private static bool IsHdrpSsaoActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && frameCtx.HdrpVolumeState.AmbientOcclusion.Intensity > 0.001f;

        private static bool IsHdrpAutoExposureActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && frameCtx.HdrpVolumeState.Exposure.Mode is Scene3DHdrpExposureMode.Automatic or Scene3DHdrpExposureMode.AutomaticHistogram;

        internal static void ComputeHdrpBloomThresholdCurve(float gammaThreshold, out float linearThreshold, out Vec3 curve)
        {
            float t = float.IsFinite(gammaThreshold) ? MathF.Max(0f, gammaThreshold) : 0f;
            linearThreshold = t <= 0.04045f
                ? t / 12.92f
                : MathF.Pow((t + 0.055f) / 1.055f, 2.4f);
            float knee = linearThreshold * 0.5f + 1e-5f;
            curve = new Vec3(linearThreshold - knee, 2f * knee, 0.25f / knee);
        }

        private GpuTextureHandle EnsureHdrpBlack2D()
        {
            if (_hdrpBlack2D.IsValid)
            {
                return _hdrpBlack2D;
            }

            var black = SoftUniformDefaults.CreateSolid2D([0, 0, 0, 255]);
            _hdrpBlack2D = GetOrUploadSharedTexture(black, "__hdrp_black_2d").Image;
            return _hdrpBlack2D;
        }

        private GpuTextureHandle EnsureHdrpBlack2DArray()
        {
            if (_hdrpBlack2DArray.IsValid)
            {
                return _hdrpBlack2DArray;
            }

            var blackArr = SoftUniformDefaults.CreateSolid2DArray([0, 0, 0, 0], arraySize: 1);
            _hdrpBlack2DArray = GetOrUploadSharedTexture(blackArr, "__hdrp_black_2d_array").Image;
            return _hdrpBlack2DArray;
        }

        private GpuTextureHandle EnsureHdrpNeutralAutoExpTexture()
        {
            if (_hdrpNeutralAutoExpTex.IsValid)
            {
                return _hdrpNeutralAutoExpTex;
            }

            Span<float> neutral = [1f, 1f, 1f, 0f];
            var sub = new PreviewTextureSubresource(0, 16, 16, 16);
            _hdrpNeutralAutoExpTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                MemoryMarshal.AsBytes(neutral),
                [sub]);
            return _hdrpNeutralAutoExpTex;
        }

        // --- 1. HDRP DistortionVectors (AccumulateDistortion + ApplyDistortion) ---

        private void EnsureHdrpDistortionResources(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (!_hdrpDistortionPipelineInitialized)
            {
                var fsState = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                };
                _hdrpApplyDistortionPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpApplyDistortionPs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpDistortionApplyCb = _device.CreateBuffer<HdrpDistortionApplyCb>([default], PreviewBufferKind.Constant, mutable: true);
                _hdrpDistortionPipelineInitialized = true;
            }

            if (!_hdrpDistortionTexture.IsValid || _hdrpDistortionWidth != width || _hdrpDistortionHeight != height)
            {
                ReleaseTexture(_hdrpDistortionTexture);
                _hdrpDistortionTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _hdrpDistortionWidth = width;
                _hdrpDistortionHeight = height;
            }
        }

        private void RenderHdrpDistortion(SceneFrameContext frameCtx, BitsetReadOnlySet rendered, CancellationToken token)
        {
            int count = _hdrpDistortionScratch.Count;
            if (count == 0)
            {
                return;
            }

            if (count > 1)
            {
                _hdrpDistortionScratch.Sort(_transparentSortComparison);
            }

            EnsureHdrpDistortionResources(frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.ClearColor(_hdrpDistortionTexture, Vec4.Zero);
            CopyCameraDepth(CameraDepthViews.Texture2D | CameraDepthViews.Texture2DArray);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            bool anyDrawn = false;

            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = _hdrpDistortionScratch[i];
                var material = GetMaterialByKey(item.MaterialKey);
                var distortionPass = material.HdrpDistortionPass;
                if (distortionPass == null)
                {
                    continue;
                }

                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        _hdrpDistortionTexture,
                        material,
                        distortionPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        drawSeq: drawSeq,
                        depthOnly: false);
                    rendered.Add(item.ItemIndex);
                    anyDrawn = true;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, "DistortionVectors")))
                    {
                        Logger.Warning($"HDRP DistortionVectors pass skipped: {ex.Message}");
                    }
                }
            }

            _device.ClearBindings();
            if (!anyDrawn)
            {
                return;
            }

            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
            var cb = new HdrpDistortionApplyCb
            {
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
            };
            _device.UpdateBuffer<HdrpDistortionApplyCb>(_hdrpDistortionApplyCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _hdrpApplyDistortionPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpDistortionApplyCb.Slot, _hdrpDistortionApplyCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpDistortionTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        // --- 2. Half-Res HDRP Screen-Space Ambient Occlusion (SSAO) ---

        private void EnsureHdrpSsaoResources(int width, int height)
        {
            EnsureHdrpExposureTexture();
            if (!_hdrpSsaoPipelinesInitialized)
            {
                var fsState = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                };
                var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
                _hdrpSsaoPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSsaoPs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpSsaoBlurPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSsaoBlurPs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpSsaoCb = _device.CreateBuffer<HdrpSsaoCb>([default], PreviewBufferKind.Constant, mutable: true);
                _hdrpSsaoPipelinesInitialized = true;
            }

            int halfW = Math.Max(1, width / 2);
            int halfH = Math.Max(1, height / 2);
            if (!_hdrpAoTexture.IsValid || _hdrpAoWidth != halfW || _hdrpAoHeight != halfH)
            {
                ReleaseTexture(_hdrpAoScratch);
                ReleaseTexture(_hdrpAoTexture);
                _hdrpAoScratch = _device.CreateTexture(new PreviewTextureDesc(
                    Width: halfW,
                    Height: halfH,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _hdrpAoTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: halfW,
                    Height: halfH,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                    ArraySize: 1));
                _hdrpAoWidth = halfW;
                _hdrpAoHeight = halfH;
            }
        }

        private void RenderHdrpSsao(SceneFrameContext frameCtx)
        {
            if (!IsHdrpSsaoActive(frameCtx) || !_depthTexture.IsValid)
            {
                frameCtx.HdrpSsaoReady = false;
                return;
            }

            EnsureHdrpSsaoResources(frameCtx.Width, frameCtx.Height);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.HdrpSsaoReady = false;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            var ao = frameCtx.HdrpVolumeState.AmbientOcclusion;
            float radius = float.IsFinite(ao.Radius) && ao.Radius > 0.05f ? Math.Clamp(ao.Radius, 0.1f, 10f) : 2.0f;
            float maxRadiusPx = Math.Clamp(ao.MaximumRadiusInPixels > 0 ? ao.MaximumRadiusInPixels : 40, 4, 128);
            float intensity = Math.Clamp(ao.Intensity, 0f, 4f);

            var cb = new HdrpSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _hdrpAoWidth, 1f / _hdrpAoHeight, 25f, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpSsaoCb>(_hdrpSsaoCb, [cb]);

            // Pass 1: Half-res 8-tap hemisphere occlusion into _hdrpAoScratch
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAoScratch,
                DepthTarget: default,
                Pipeline: _hdrpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAoWidth,
                ViewportHeight: _hdrpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Pass 2: 5-tap depth-aware bilateral blur into _hdrpAoTexture (Texture2DArray slice 0)
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAoTexture,
                DepthTarget: default,
                Pipeline: _hdrpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpAoWidth,
                ViewportHeight: _hdrpAoHeight,
                RenderTargetArraySlice: 0,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpAoScratch);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.HdrpSsaoReady = true;
        }

        private void EnsureUrpSsaoResources(int width, int height)
        {
            EnsureHdrpSsaoResources(width, height);
            int halfW = Math.Max(1, width / 2);
            int halfH = Math.Max(1, height / 2);
            if (!_urpAoTexture.IsValid || _urpAoWidth != halfW || _urpAoHeight != halfH)
            {
                ReleaseTexture(_urpAoTexture);
                _urpAoTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: halfW,
                    Height: halfH,
                    Format: PreviewTextureFormat.R8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _urpAoWidth = halfW;
                _urpAoHeight = halfH;
            }
        }

        private void RenderUrpSsao(SceneFrameContext frameCtx, Scene3DUrpRendererSettings urpSettings)
        {
            if (frameCtx.IsHdrpScene || !urpSettings.SsaoEnabled || urpSettings.SsaoIntensity <= 0.001f || !_depthTexture.IsValid)
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                return;
            }

            EnsureUrpSsaoResources(frameCtx.Width, frameCtx.Height);

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!Mat4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                frameCtx.UrpSsaoReady = false;
                frameCtx.UrpSsaoDirectLightingStrength = 0f;
                return;
            }

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float projScale = 0.5f * frameCtx.Height * MathF.Abs(frameCtx.RenderProjection.M22);
            if (!float.IsFinite(projScale) || projScale <= 1e-4f)
            {
                projScale = 0.5f * frameCtx.Height;
            }

            float radius = float.IsFinite(urpSettings.SsaoRadius) && urpSettings.SsaoRadius > 0.02f
                ? Math.Clamp(urpSettings.SsaoRadius, 0.05f, 10f)
                : 0.35f;
            float maxRadiusPx = 40f;
            float intensity = Math.Clamp(urpSettings.SsaoIntensity, 0f, 4f);

            // Pass 1: Half-res 8-tap hemisphere occlusion into _hdrpAoScratch (inverse AO: 0=open, 1=occluded)
            var ssaoCb = new HdrpSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _urpAoWidth, 1f / _urpAoHeight, -25f, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpSsaoCb>(_hdrpSsaoCb, [ssaoCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpAoScratch,
                DepthTarget: default,
                Pipeline: _hdrpSsaoPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAoWidth,
                ViewportHeight: _urpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Pass 2: 5-tap depth-aware bilateral blur into _urpAoTexture (Texture2D R8Unorm, negative Params1.z => URP direct AO: 1=open, 0=occluded)
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _urpAoTexture,
                DepthTarget: default,
                Pipeline: _hdrpSsaoBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _urpAoWidth,
                ViewportHeight: _urpAoHeight));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSsaoCb.Slot, _hdrpSsaoCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpAoScratch);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.UrpSsaoReady = true;
            frameCtx.UrpSsaoDirectLightingStrength = float.IsFinite(urpSettings.SsaoDirectLightingStrength)
                ? Math.Clamp(urpSettings.SsaoDirectLightingStrength, 0f, 1f)
                : 0.25f;
        }

        // --- 3. 4-Pass Zero-Compute GPU Auto-Exposure (Automatic / AutomaticHistogram) ---

        private void EnsureHdrpAutoExposureResources()
        {
            EnsureFullscreenPostPipelines();
            if (_hdrpAutoExpResourcesInitialized)
            {
                return;
            }

            _expMeter128 = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpAutoExpSize128,
                Height: HdrpAutoExpSize128,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _expMeter32 = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpAutoExpSize32,
                Height: HdrpAutoExpSize32,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _expMeter8 = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpAutoExpSize8,
                Height: HdrpAutoExpSize8,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));

            Span<float> initialState = [1f, 1f, 1f, 0f];
            var sub = new PreviewTextureSubresource(0, 16, 16, 16);
            var stateDesc = new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource);
            _expStateA = _device.CreateTexture(stateDesc, MemoryMarshal.AsBytes(initialState), [sub]);
            _expStateB = _device.CreateTexture(stateDesc, MemoryMarshal.AsBytes(initialState), [sub]);

            var fsState = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
            _hdrpAutoExpDown128Pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpAutoExpDown128Ps),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpAutoExpReducePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpAutoExpReducePs),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpAutoExpResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpAutoExpResolvePs),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpAutoExpMeterCb = _device.CreateBuffer<HdrpAutoExpMeterCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpAutoExpReduceCb = _device.CreateBuffer<HdrpAutoExpReduceCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpAutoExpResolveCb = _device.CreateBuffer<HdrpAutoExpResolveCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpAutoExpResourcesInitialized = true;
        }

        private void PrepareHdrpAutoExposureFrame(SceneFrameContext frameCtx)
        {
            if (!IsHdrpAutoExposureActive(frameCtx))
            {
                frameCtx.HdrpAutoExposureActive = false;
                frameCtx.HdrpAutoExposureSnapImmediate = false;
                frameCtx.HdrpAutoExposureDeltaTime = 0f;
                frameCtx.HdrpAutoExposureStateTex = default;
                _hdrpAutoExpHasHistory = false;
                UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);
                return;
            }

            var exp = frameCtx.HdrpVolumeState.Exposure;
            var camForward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            float dt = _hdrpAutoExpHasHistory && float.IsFinite(frameCtx.Time) && float.IsFinite(_hdrpAutoExpLastTime)
                ? (frameCtx.Time - _hdrpAutoExpLastTime)
                : 0f;

            bool snapImmediate = !_hdrpAutoExpHasHistory
                || _hdrpAutoExpLastMode != exp.Mode
                || exp.AdaptationMode == 0
                || dt <= 0f
                || Vec3.DistanceSquared(frameCtx.Eye, _hdrpAutoExpLastEye) > 4.0f
                || Vec3.Dot(camForward, _hdrpAutoExpLastForward) < 0.85f;

            frameCtx.HdrpAutoExposureActive = true;
            frameCtx.HdrpAutoExposureSnapImmediate = snapImmediate;
            frameCtx.HdrpAutoExposureDeltaTime = snapImmediate ? 0f : Math.Clamp(dt, 1e-4f, 0.25f);
            frameCtx.HdrpAutoExposureStateTex = default;

            EnsureHdrpExposureTexture();
            if (snapImmediate)
            {
                // On frame 0 / camera cut / static time, seed _hdrpExposureTexture with deterministic midpoint EV.
                UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);
            }
        }

        private void RenderHdrpAutoExposure(SceneFrameContext frameCtx)
        {
            if (!frameCtx.HdrpAutoExposureActive)
            {
                return;
            }

            EnsureHdrpAutoExposureResources();
            EnsureHdrpExposureTexture();

            var exp = frameCtx.HdrpVolumeState.Exposure;
            float lo = MathF.Min(exp.LimitMin, exp.LimitMax);
            float hi = MathF.Max(exp.LimitMin, exp.LimitMax);
            float minLogLum = lo - 4.0f;
            float maxLogLum = hi + 4.0f;

            var procCenter = (exp.ProceduralRadii.X > 1e-4f || exp.ProceduralRadii.Y > 1e-4f)
                ? exp.ProceduralCenter
                : new Vec2(0.5f, 0.5f);
            var procRadii = new Vec2(
                exp.ProceduralRadii.X > 1e-4f ? exp.ProceduralRadii.X : 0.3f,
                exp.ProceduralRadii.Y > 1e-4f ? exp.ProceduralRadii.Y : 0.3f);

            // Pass 1: 128x128 4-tap weighted log2 luminance meter
            var meterCb = new HdrpAutoExpMeterCb
            {
                MeterParams = new Vec4(Math.Clamp(exp.MeteringMode, 0, 3), minLogLum, maxLogLum, Math.Clamp(exp.ProceduralSoftness, 0.001f, 1f)),
                SrcTexelSize = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, frameCtx.Width, frameCtx.Height),
                ProceduralMask = new Vec4(procCenter.X, procCenter.Y, procRadii.X, procRadii.Y)
            };
            _device.UpdateBuffer<HdrpAutoExpMeterCb>(_hdrpAutoExpMeterCb, [meterCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _expMeter128,
                DepthTarget: default,
                Pipeline: _hdrpAutoExpDown128Pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: HdrpAutoExpSize128,
                ViewportHeight: HdrpAutoExpSize128));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpMeterCb.Slot, _hdrpAutoExpMeterCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _target);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpExposureTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Pass 2: 128x128 -> 32x32 4x4 gather reduction
            var red128Cb = new HdrpAutoExpReduceCb { SrcInvSize = new Vec4(1f / HdrpAutoExpSize128, 1f / HdrpAutoExpSize128, 0f, 0f) };
            _device.UpdateBuffer<HdrpAutoExpReduceCb>(_hdrpAutoExpReduceCb, [red128Cb]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _expMeter32,
                DepthTarget: default,
                Pipeline: _hdrpAutoExpReducePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: HdrpAutoExpSize32,
                ViewportHeight: HdrpAutoExpSize32));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpReduceCb.Slot, _hdrpAutoExpReduceCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _expMeter128);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Pass 3: 32x32 -> 8x8 4x4 gather reduction
            var red32Cb = new HdrpAutoExpReduceCb { SrcInvSize = new Vec4(1f / HdrpAutoExpSize32, 1f / HdrpAutoExpSize32, 0f, 0f) };
            _device.UpdateBuffer<HdrpAutoExpReduceCb>(_hdrpAutoExpReduceCb, [red32Cb]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _expMeter8,
                DepthTarget: default,
                Pipeline: _hdrpAutoExpReducePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: HdrpAutoExpSize8,
                ViewportHeight: HdrpAutoExpSize8));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpReduceCb.Slot, _hdrpAutoExpReduceCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _expMeter32);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Pass 4: 8x8 -> 1x1 32-bin histogram percentile resolve + temporal adaptation
            GpuTextureHandle dstState = _hdrpAutoExpPingPong ? _expStateB : _expStateA;
            GpuTextureHandle prevState = _hdrpAutoExpPingPong ? _expStateA : _expStateB;
            _hdrpAutoExpPingPong = !_hdrpAutoExpPingPong;

            float calibrationK = HdrpVolumeSettings.ComputeExposureCalibrationK(exp.TargetMidGray);
            float lensAtten = float.IsFinite(exp.LensAttenuation) && exp.LensAttenuation > 0f
                ? exp.LensAttenuation
                : HdrpVolumeSettings.ImperfectLensAttenuation;
            float histLow = Math.Clamp(exp.HistogramLowPercent * 0.01f, 0f, 1f);
            float histHigh = Math.Clamp(MathF.Max(exp.HistogramHighPercent, exp.HistogramLowPercent) * 0.01f, histLow, 1f);
            var resolveCb = new HdrpAutoExpResolveCb
            {
                Params0 = new Vec4(
                    exp.Mode == Scene3DHdrpExposureMode.AutomaticHistogram ? 1f : 0f,
                    lo,
                    hi,
                    float.IsFinite(exp.Compensation) ? exp.Compensation : 0f),
                Params1 = new Vec4(calibrationK, lensAtten, histLow, histHigh),
                Params2 = new Vec4(
                    frameCtx.HdrpAutoExposureSnapImmediate ? 1f : 0f,
                    frameCtx.HdrpAutoExposureDeltaTime,
                    MathF.Max(0f, exp.AdaptationSpeedDarkToLight),
                    MathF.Max(0f, exp.AdaptationSpeedLightToDark))
            };
            _device.UpdateBuffer<HdrpAutoExpResolveCb>(_hdrpAutoExpResolveCb, [resolveCb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: dstState,
                DepthTarget: default,
                Pipeline: _hdrpAutoExpResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: 1,
                ViewportHeight: 1));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpResolveCb.Slot, _hdrpAutoExpResolveCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _expMeter8);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, prevState);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _hdrpExposureTexture);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // GPU-only copy so next frame's pre-exposure begins already converged (0 CPU readbacks, 0 stalls).
            _device.CopySubresource(dstState, 0, 0, _hdrpExposureTexture, 0, 0);
            _hdrpExposureLastValue = float.NaN;
            frameCtx.HdrpAutoExposureStateTex = dstState;

            _hdrpAutoExpHasHistory = true;
            _hdrpAutoExpLastMode = exp.Mode;
            _hdrpAutoExpLastEye = frameCtx.Eye;
            _hdrpAutoExpLastForward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            _hdrpAutoExpLastTime = frameCtx.Time;
        }

        // --- 4. 5-Level HDRP 14 Bloom Pyramid ---

        private void EnsureHdrpBloomResources(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (!_hdrpBloomPipelinesInitialized)
            {
                var fsState = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                };
                var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
                _hdrpBloomPrefilterPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomPrefilterPs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomDownsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomDownsamplePs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomUpsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: fsVs,
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpBloomUpsamplePs),
                    State: fsState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
                _hdrpBloomCb = _device.CreateBuffer<HdrpBloomCb>([default], PreviewBufferKind.Constant, mutable: true);
                _hdrpBloomPipelinesInitialized = true;
            }

            if (_hdrpBloomDown[0].IsValid && _hdrpBloomBaseWidth == width && _hdrpBloomBaseHeight == height)
            {
                return;
            }

            ReleaseHdrpBloomPyramid();
            int mipW = Math.Max(1, width / 2);
            int mipH = Math.Max(1, height / 2);
            for (int i = 0; i < HdrpBloomMipCount; i++)
            {
                _hdrpBloomWidths[i] = mipW;
                _hdrpBloomHeights[i] = mipH;
                _hdrpBloomDown[i] = _device.CreateTexture(new PreviewTextureDesc(
                    Width: mipW,
                    Height: mipH,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                if (i < HdrpBloomMipCount - 1)
                {
                    _hdrpBloomUp[i] = _device.CreateTexture(new PreviewTextureDesc(
                        Width: mipW,
                        Height: mipH,
                        Format: PreviewTextureFormat.Rgba16Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                }
                mipW = Math.Max(1, mipW / 2);
                mipH = Math.Max(1, mipH / 2);
            }
            _hdrpBloomBaseWidth = width;
            _hdrpBloomBaseHeight = height;
        }

        private void ReleaseHdrpBloomPyramid()
        {
            for (int i = 0; i < HdrpBloomMipCount; i++)
            {
                ReleaseTexture(_hdrpBloomDown[i]);
                _hdrpBloomDown[i] = default;
                _hdrpBloomWidths[i] = 0;
                _hdrpBloomHeights[i] = 0;
            }
            for (int i = 0; i < HdrpBloomMipCount - 1; i++)
            {
                ReleaseTexture(_hdrpBloomUp[i]);
                _hdrpBloomUp[i] = default;
            }
            _hdrpBloomBaseWidth = 0;
            _hdrpBloomBaseHeight = 0;
        }

        private void RenderHdrpBloom(SceneFrameContext frameCtx)
        {
            frameCtx.HdrpBloomTexture = default;
            if (!frameCtx.IsHdrpScene
                || !frameCtx.HasHdrpVolumeState
                || frameCtx.HdrpVolumeState.Bloom.Intensity <= 0.001f)
            {
                return;
            }

            var bloom = frameCtx.HdrpVolumeState.Bloom;
            float scatterLerp = 0.05f + 0.90f * Math.Clamp(bloom.Scatter, 0f, 1f);
            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            RenderPostFxBloom(frameCtx, bloom.Threshold, scatterLerp, clampMax: 0f, useAutoExp: useAutoExp);
        }

        internal static float ComputeUrpBloomScatterLerp(float scatter) =>
            0.05f + 0.90f * Math.Clamp(float.IsFinite(scatter) ? scatter : 0.7f, 0f, 1f);

        private void RenderUrpBloom(SceneFrameContext frameCtx, Scene3DUrpBloomState bloom, bool hdrGrading)
        {
            frameCtx.HdrpBloomTexture = default;
            if (!bloom.Enabled || !float.IsFinite(bloom.Intensity) || bloom.Intensity <= 0.001f)
            {
                return;
            }

            float scatterLerp = ComputeUrpBloomScatterLerp(bloom.Scatter);
            // In LDR URP cameras, Unity renders into an R8G8B8A8 color buffer clamped to [0, 1] before Bloom prefilter.
            // Because our shared scene render target is Rgba16Float, clamp the prefilter input to 1.0 in LDR mode so
            // high-intensity lights cannot flood the frame with unclamped additive bloom.
            float maxAllowed = hdrGrading ? 65472f : 1f;
            float clampMax = float.IsFinite(bloom.Clamp) && bloom.Clamp > 0f
                ? Math.Clamp(bloom.Clamp, 1e-4f, maxAllowed)
                : maxAllowed;
            RenderPostFxBloom(frameCtx, bloom.Threshold, scatterLerp, clampMax: clampMax, useAutoExp: false);
        }

        private void RenderPostFxBloom(SceneFrameContext frameCtx, float threshold, float scatterLerp, float clampMax, bool useAutoExp)
        {
            EnsureHdrpBloomResources(frameCtx.Width, frameCtx.Height);

            ComputeHdrpBloomThresholdCurve(threshold, out float lthresh, out var curve);
            var autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            // 1. Prefilter: full-res HDR -> half-res _hdrpBloomDown[0]
            var prefilterCb = new HdrpBloomCb
            {
                Params0 = new Vec4(lthresh, curve.X, curve.Y, curve.Z),
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, clampMax, useAutoExp ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [prefilterCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpBloomDown[0],
                DepthTarget: default,
                Pipeline: _hdrpBloomPrefilterPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: _hdrpBloomWidths[0],
                ViewportHeight: _hdrpBloomHeights[0]));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _target);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, autoExpTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // 2. Downsample chain: level 0 -> 1 -> 2 -> 3 -> 4
            for (int i = 1; i < HdrpBloomMipCount; i++)
            {
                var downCb = new HdrpBloomCb
                {
                    Params0 = default,
                    Params1 = new Vec4(1f / _hdrpBloomWidths[i - 1], 1f / _hdrpBloomHeights[i - 1], scatterLerp, 0f)
                };
                _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [downCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomDown[i],
                    DepthTarget: default,
                    Pipeline: _hdrpBloomDownsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpBloomDown[i - 1]);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            // 3. Upsample chain: level 4 -> 3 -> 2 -> 1 -> 0
            for (int i = HdrpBloomMipCount - 2; i >= 0; i--)
            {
                GpuTextureHandle lowTex = (i == HdrpBloomMipCount - 2) ? _hdrpBloomDown[i + 1] : _hdrpBloomUp[i + 1];
                var upCb = new HdrpBloomCb
                {
                    Params0 = default,
                    Params1 = new Vec4(1f / _hdrpBloomWidths[i + 1], 1f / _hdrpBloomHeights[i + 1], scatterLerp, 0f)
                };
                _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [upCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomUp[i],
                    DepthTarget: default,
                    Pipeline: _hdrpBloomUpsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpBloomDown[i]);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, lowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            frameCtx.HdrpBloomTexture = _hdrpBloomUp[0];
        }

        private void DisposeHdrpPostFxResources()
        {
            ReleaseTexture(_hdrpDistortionTexture);
            ReleaseBuffer(_hdrpDistortionApplyCb);
            _hdrpDistortionTexture = default;
            _hdrpDistortionWidth = 0;
            _hdrpDistortionHeight = 0;
            _hdrpApplyDistortionPipeline = default;
            _hdrpDistortionApplyCb = default;
            _hdrpDistortionPipelineInitialized = false;
            _hdrpDistortionScratch.Clear();

            ReleaseTexture(_hdrpAoScratch);
            ReleaseTexture(_hdrpAoTexture);
            ReleaseTexture(_urpAoTexture);
            ReleaseBuffer(_hdrpSsaoCb);
            _hdrpAoScratch = default;
            _hdrpAoTexture = default;
            _urpAoTexture = default;
            _hdrpBlack2DArray = default;
            _hdrpAoWidth = 0;
            _hdrpAoHeight = 0;
            _urpAoWidth = 0;
            _urpAoHeight = 0;
            _hdrpSsaoPipeline = default;
            _hdrpSsaoBlurPipeline = default;
            _hdrpSsaoCb = default;
            _hdrpSsaoPipelinesInitialized = false;

            ReleaseTexture(_expMeter128);
            ReleaseTexture(_expMeter32);
            ReleaseTexture(_expMeter8);
            ReleaseTexture(_expStateA);
            ReleaseTexture(_expStateB);
            ReleaseTexture(_hdrpNeutralAutoExpTex);
            ReleaseBuffer(_hdrpAutoExpMeterCb);
            ReleaseBuffer(_hdrpAutoExpReduceCb);
            ReleaseBuffer(_hdrpAutoExpResolveCb);
            _expMeter128 = default;
            _expMeter32 = default;
            _expMeter8 = default;
            _expStateA = default;
            _expStateB = default;
            _hdrpNeutralAutoExpTex = default;
            _hdrpAutoExpDown128Pipeline = default;
            _hdrpAutoExpReducePipeline = default;
            _hdrpAutoExpResolvePipeline = default;
            _hdrpAutoExpMeterCb = default;
            _hdrpAutoExpReduceCb = default;
            _hdrpAutoExpResolveCb = default;
            _hdrpAutoExpResourcesInitialized = false;
            _hdrpAutoExpPingPong = false;
            _hdrpAutoExpHasHistory = false;

            ReleaseHdrpBloomPyramid();
            ReleaseBuffer(_hdrpBloomCb);
            _hdrpBloomPrefilterPipeline = default;
            _hdrpBloomDownsamplePipeline = default;
            _hdrpBloomUpsamplePipeline = default;
            _hdrpBloomCb = default;
            _hdrpBlack2D = default;
            _hdrpBloomPipelinesInitialized = false;
        }
    }
}
