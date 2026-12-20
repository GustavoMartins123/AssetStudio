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
        private const int MaxHdrpBloomMipCount = 16;
        private int _bloomMipCount;
        private bool _bloomHdrp;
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
        private GpuGraphicsPipelineHandle _urpSsaoPipeline;
        private GpuGraphicsPipelineHandle _urpSsaoBlurPipeline;
        private GpuBufferHandle _hdrpSsaoCb;
        private GpuBufferHandle _hdrpLitScreenCb;
        private GpuBufferHandle _hdrpLitDepthCb;

        // --- 4-Pass GPU Auto-Exposure ---
        private GpuTextureHandle _expMeter128;
        private GpuTextureHandle _expMeter32;
        private GpuTextureHandle _expMeter8;
        private sealed class CameraExposureHistory
        {
            public GpuTextureHandle Texture;
            public Scene3DHdrpExposureMode Mode;
            public Vec3 Eye;
            public Vec3 Forward;
            public bool Valid;
        }

        private Dictionary<Scene3DAssetRef, CameraExposureHistory>? _exposureHistories;
        private CameraExposureHistory? _activeExposureHistory;
        private GpuTextureHandle _hdrpNeutralAutoExpTex;
        private GpuGraphicsPipelineHandle _hdrpAutoExpDown128Pipeline;
        private GpuGraphicsPipelineHandle _hdrpAutoExpReducePipeline;
        private GpuGraphicsPipelineHandle _hdrpAutoExpResolvePipeline;
        private GpuBufferHandle _hdrpAutoExpMeterCb;
        private GpuBufferHandle _hdrpAutoExpReduceCb;
        private GpuBufferHandle _hdrpAutoExpResolveCb;
        private bool _hdrpAutoExpResourcesInitialized;
        private float _hdrpAutoExpLastTime;

        // --- Bloom ---
        private readonly GpuTextureHandle[] _hdrpBloomDown = new GpuTextureHandle[MaxHdrpBloomMipCount];
        private readonly GpuTextureHandle[] _hdrpBloomUp = new GpuTextureHandle[MaxHdrpBloomMipCount - 1];
        private readonly int[] _hdrpBloomWidths = new int[MaxHdrpBloomMipCount];
        private readonly int[] _hdrpBloomHeights = new int[MaxHdrpBloomMipCount];
        private int _hdrpBloomBaseWidth;
        private int _hdrpBloomBaseHeight;
        private GpuGraphicsPipelineHandle _hdrpBloomPrefilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomDownsamplePipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomFilterPipeline;
        private GpuGraphicsPipelineHandle _hdrpBloomUpsamplePipeline;
        private GpuBufferHandle _hdrpBloomCb;
        private GpuTextureHandle _hdrpBlack2D;
        private bool _hdrpBloomPipelinesInitialized;

        // --- 5. Advanced Secondary PostFX, SSR, Planar Reflections, Volumetric Fog, and APV ---
        private const int VolumetricFogGridW = 64;
        private const int VolumetricFogGridH = 36;
        private const int VolumetricFogGridD = 32;

        internal int LastFrameAdvancedPostFxPassCount { get; private set; }
        internal bool LastFramePlanarReflectionActive { get; private set; }
        internal bool LastFrameVolumetricFogActive { get; private set; }
        internal bool LastFrameVolumetricFogUsedCompute { get; private set; }
        internal bool LastFrameSsrActive { get; private set; }
        internal bool LastFrameApvActive { get; private set; }

        private GpuGraphicsPipelineHandle _advDofPipeline;
        private GpuBufferHandle _advDofCb;
        private bool _advDofInitialized;

        private GpuGraphicsPipelineHandle _advMotionBlurPipeline;
        private GpuBufferHandle _advMotionBlurCb;
        private bool _advMotionBlurInitialized;

        private GpuGraphicsPipelineHandle _advSplitToningPipeline;
        private GpuBufferHandle _advSplitToningCb;
        private bool _advSplitToningInitialized;

        private GpuGraphicsPipelineHandle _advFinalPostFxPipeline;
        private GpuBufferHandle _advFinalPostFxCb;
        private GpuTextureHandle _advPostFxLdrScratch;
        private int _advPostFxLdrWidth;
        private int _advPostFxLdrHeight;
        private bool _advFinalPostFxInitialized;

        private GpuGraphicsPipelineHandle _advSsrPipeline;
        private GpuBufferHandle _advSsrCb;
        private bool _advSsrInitialized;

        private GpuTextureHandle _planarReflColor;
        private GpuTextureHandle _planarReflDepth;
        private int _planarReflSize;
        private bool _planarHasMips;
        private GpuGraphicsPipelineHandle _planarDepthPipeline;
        private GpuGraphicsPipelineHandle _advPlanarCompositePipeline;
        private GpuBufferHandle _advPlanarCompositeCb;
        private bool _advPlanarInitialized;
        private readonly List<Scene3DShaderDraw> _planarDrawsScratch = new();
        private readonly List<Scene3DShaderDraw> _planarTransparentScratch = new();
        private readonly BitsetReadOnlySet _planarRenderedScratch = new();

        private GpuTextureHandle _volumetricFogFroxel3D;
        private GpuComputePipelineHandle _volumetricFogInjectPipeline;
        private GpuComputePipelineHandle _hdrpFogInjectPipeline;
        private GpuBufferHandle _hdrpFogCascades;
        private GpuGraphicsPipelineHandle _volumetricFogApplyPipeline;
        private GpuGraphicsPipelineHandle _volumetricFogRaymarchPipeline;
        private GpuBufferHandle _volumetricFogCb;
        private bool _volumetricFogComputeInitialized;
        private bool _volumetricFogRaymarchInitialized;

        private GpuGraphicsPipelineHandle _advApvApplyPipeline;
        private GpuBufferHandle _advApvApplyCb;
        private GpuBufferHandle _hdrpLitApvCb;
        private GpuTextureHandle _apvShL0Tex;
        private GpuTextureHandle _apvShL1XTex;
        private GpuTextureHandle _apvShL1YTex;
        private GpuTextureHandle _apvShL1ZTex;
        private long _apvUploadedGeneration = -1;
        private bool _advApvInitialized;

        private static bool IsHdrpSsaoActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && frameCtx.HdrpVolumeState.AmbientOcclusion.Intensity > 0.001f;

        private static bool IsHdrpAutoExposureActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && frameCtx.HdrpVolumeState.Exposure.Mode is Scene3DHdrpExposureMode.Automatic or Scene3DHdrpExposureMode.AutomaticHistogram;

        internal static void ComputeHdrpBloomThresholdCurve(float gammaThreshold, out float linearThreshold, out Vec3 curve, bool hdrp = true)
        {
            float t = float.IsFinite(gammaThreshold) ? MathF.Max(0f, gammaThreshold) : 0f;
            linearThreshold = t <= 0.04045f
                ? t / 12.92f
                : hdrp && t > 1f ? MathF.Pow(t, 2.2f) : MathF.Pow((t + 0.055f) / 1.055f, 2.4f);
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

        private void EnsureSsaoResources(int width, int height)
        {
            EnsureHdrpExposureTexture();
            if (!_hdrpSsaoCb.IsValid)
                _hdrpSsaoCb = _device.CreateBuffer<HdrpSsaoCb>([default], PreviewBufferKind.Constant, mutable: true);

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

        private void DrawHdrpLitDepth(SceneFrameContext frame, CancellationToken token)
        {
            var bindings = default(PassBindState);
            foreach (ref readonly var item in CollectionsMarshal.AsSpan(_opaqueLinearScratch))
            {
                if (!item.IsFallbackPbr) continue;
                token.ThrowIfCancellationRequested();
                var material = GetFallbackMaterialByKey(item.MaterialKey);
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool alphaClip = material.Data.AlphaMode == 1 || material.Data.AutoAlphaClip;
                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                var cull = material.DoubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back;
                var pipeline = GetFallbackShadowCasterPipeline(alphaClip, cull, !IsMirroredTransform(item.WorldUnity), layout, cameraDepth: true);
                if (!bindings.HasPipeline || bindings.LastPipeline != pipeline)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(default, _depthTexture, pipeline, 0, 0, frame.Width, frame.Height));
                    bindings.HasPipeline = true;
                    bindings.LastPipeline = pipeline;
                }
                BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindings);
                var cb = new ShadowCasterCb
                {
                    LightViewProj = frame.ViewProj,
                    ObjectToWorld = item.WorldUnity,
                    UvScaleOffset = material.Data.UvScaleOffset,
                    Cutoff = new Vec4(material.Data.AlphaCutoff, material.Data.BaseColorLinear.W, 0f, 0f)
                };
                if (!_hdrpLitDepthCb.IsValid)
                    _hdrpLitDepthCb = _device.CreateBuffer<ShadowCasterCb>([cb], PreviewBufferKind.Constant, mutable: true);
                else
                    _device.UpdateBuffer<ShadowCasterCb>(_hdrpLitDepthCb, [cb]);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _hdrpLitDepthCb);
                if (alphaClip)
                {
                    var tex = material.BaseMap.Image.IsValid ? material.BaseMap : _fallbackWhiteTex;
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _hdrpLitDepthCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, tex.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                        material.MaterialSampler.IsValid ? material.MaterialSampler : _fallbackLinearWrapSampler);
                }
                _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
            }
        }

        private void PrepareHdrpLitScreen(SceneFrameContext frame)
        {
            Span<Vec4> cb = stackalloc Vec4[22];
            FillHdrpScreenLighting(cb[..8], frame, skyOnlyPass: false);
            cb[8] = new Vec4(frame.Width, frame.Height, 1f / frame.Width, 1f / frame.Height);
            cb[9] = HdrpDeferredLighting.ViewForward(frame.View, frame.RenderProjection);
            var fog = frame.HdrpFog;
            cb[10] = fog.Enabled
                ? new Vec4(fog.HeightFogBaseHeightRWS, fog.HeightFogExponents.X, fog.HeightFogExponents.Y, fog.HeightFogBaseExtinction)
                : default;
            cb[11] = fog.Enabled && !frame.AdvancedPostFx.HasVolumetricFog
                ? new Vec4(fog.FogColor.X * frame.HdrpExposureMultiplier, fog.FogColor.Y * frame.HdrpExposureMultiplier,
                    fog.FogColor.Z * frame.HdrpExposureMultiplier, fog.MaxFogDistance)
                : default;
            cb[12] = new Vec4(frame.HdrpAutoExposureActive ? frame.HdrpInverseExposureMultiplier : 0f, 0f, 0f, 0f);
            cb[13..].Clear();
            if (frame.PlanarReflectionReady && frame.ActivePlanarProbe is { } probe)
            {
                MemoryMarshal.Write(MemoryMarshal.AsBytes(cb[13..17]), in frame.PlanarReflViewProj);
                cb[17] = new Vec4(probe.PlaneOriginUnity, probe.PlaneThickness);
                cb[18] = new Vec4(Vec3.Normalize(probe.PlaneNormalUnity), probe.Intensity);
                cb[19] = new Vec4(Vec3.Normalize(probe.PlaneRightUnity), probe.HalfExtents.X);
                cb[20] = new Vec4(Vec3.Normalize(probe.PlaneForwardUnity), probe.HalfExtents.Y);
                var projection = frame.RenderProjection;
                cb[12].Y = projection.M33;
                cb[12].Z = projection.M43;
                cb[12].W = projection.M34;
                cb[21] = new Vec4(probe.BlendDistance, probe.Weight, _planarReflSize, 2f * MathF.Atan(1f / MathF.Abs(projection.M22)));
            }
            if (!_hdrpLitScreenCb.IsValid)
                _hdrpLitScreenCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpLitScreenCb, cb);
            frame.HdrpLitScreenActive = true;
        }

        private void RenderHdrpSsao(SceneFrameContext frameCtx)
        {
            if (!IsHdrpSsaoActive(frameCtx) || !_depthTexture.IsValid)
            {
                frameCtx.HdrpSsaoReady = false;
                return;
            }

            EnsureSsaoResources(frameCtx.Width, frameCtx.Height);
            if (!_hdrpSsaoPipeline.IsValid)
                _hdrpSsaoPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.Ssao.Value);
            if (!_hdrpSsaoBlurPipeline.IsValid)
                _hdrpSsaoBlurPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.SsaoBlur.Value);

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
            // HDRP expresses the radius in pixels at 960 x 540. The shader samples full-resolution depth.
            float resolutionScale = MathF.Sqrt((_hdrpAoWidth * (float)_hdrpAoHeight) / (960f * 540f));
            float maxRadiusPx = 2f * MathF.Max(16f, ao.MaximumRadiusInPixels * resolutionScale);
            float intensity = Math.Clamp(ao.Intensity, 0f, 4f);

            var cb = new HdrpSsaoCb
            {
                InvViewProj = invVp,
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(projScale, radius, maxRadiusPx, intensity),
                Params1 = new Vec4(1f / _hdrpAoWidth, 1f / _hdrpAoHeight, 25f, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpSsaoCb>(_hdrpSsaoCb, [cb]);

            // Store occlusion and depth together so the bilateral filter needs one texture read per tap.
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

            // Filter only the occlusion mask, before shading the material.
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
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpAoScratch);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _hdrpPointClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            frameCtx.HdrpSsaoReady = true;
        }

        private void EnsureUrpSsaoResources(int width, int height)
        {
            EnsureSsaoResources(width, height);
            if (!_urpSsaoPipeline.IsValid)
                _urpSsaoPipeline = CreateFullscreenEffectPipeline(SceneRendererBuiltinShaders.HdrpSsaoPs);
            if (!_urpSsaoBlurPipeline.IsValid)
                _urpSsaoBlurPipeline = CreateFullscreenEffectPipeline(SceneRendererBuiltinShaders.HdrpSsaoBlurPs);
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
                Pipeline: _urpSsaoPipeline,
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
                Pipeline: _urpSsaoBlurPipeline,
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

        // --- Automatic exposure ---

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
            var camera = frameCtx.SceneLighting?.Camera?.Source ?? Scene3DAssetRef.Empty;
            if (!IsHdrpAutoExposureActive(frameCtx))
            {
                frameCtx.HdrpAutoExposureActive = false;
                frameCtx.HdrpAutoExposureSnapImmediate = false;
                frameCtx.HdrpAutoExposureDeltaTime = 0f;
                frameCtx.HdrpAutoExposureStateTex = default;
                if (_exposureHistories != null && _exposureHistories.TryGetValue(camera, out var inactive))
                    inactive.Valid = false;
                _activeExposureHistory = null;
                _hdrpAutoExpLastTime = frameCtx.Time;
                UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);
                return;
            }

            _exposureHistories ??= new();
            if (!_exposureHistories.TryGetValue(camera, out var history))
            {
                history = new CameraExposureHistory
                {
                    Texture = _device.CreateTexture(new PreviewTextureDesc(
                        Width: 1, Height: 1, Format: PreviewTextureFormat.Rgba32Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource))
                };
                _exposureHistories.Add(camera, history);
            }
            var exp = frameCtx.HdrpVolumeState.Exposure;
            var camForward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            // Unity advances the selected camera by one frame, excluding the time it was inactive.
            float dt = float.IsFinite(frameCtx.Time) && float.IsFinite(_hdrpAutoExpLastTime)
                ? (frameCtx.Time - _hdrpAutoExpLastTime)
                : 0f;

            bool snapImmediate = !history.Valid
                || history.Mode != exp.Mode
                || exp.AdaptationMode == 0
                || dt <= 0f
                || Vec3.DistanceSquared(frameCtx.Eye, history.Eye) > 4.0f
                || Vec3.Dot(camForward, history.Forward) < 0.85f;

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
            else if (history != _activeExposureHistory)
            {
                _device.CopySubresource(history.Texture, 0, 0, _hdrpExposureTexture, 0, 0);
                _hdrpExposureLastValue = float.NaN;
            }
            _activeExposureHistory = history;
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
            bool histogram = exp.Mode == Scene3DHdrpExposureMode.AutomaticHistogram;
            float calibrationK = HdrpVolumeSettings.ComputeExposureCalibrationK(exp.TargetMidGray);

            var procCenter = (exp.ProceduralRadii.X > 1e-4f || exp.ProceduralRadii.Y > 1e-4f)
                ? exp.ProceduralCenter
                : new Vec2(0.5f, 0.5f);
            var procRadii = new Vec2(
                exp.ProceduralRadii.X > 1e-4f ? exp.ProceduralRadii.X : 0.3f,
                exp.ProceduralRadii.Y > 1e-4f ? exp.ProceduralRadii.Y : 0.3f);

            // Meter scene luminance in EV100 before spatial or percentile reduction.
            var meterCb = new HdrpAutoExpMeterCb
            {
                MeterParams = new Vec4(Math.Clamp(exp.MeteringMode, 0, 3), calibrationK, histogram ? 1f : 0f, Math.Clamp(exp.ProceduralSoftness, 0.001f, 1f)),
                SrcTexelSize = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, lo, hi),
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

            // Histogram rows hold 128 bins packed four per pixel. Average mode reduces weighted EV instead.
            var red128Cb = new HdrpAutoExpReduceCb { SrcInvSize = new Vec4(1f / HdrpAutoExpSize128, 1f / HdrpAutoExpSize128, histogram ? 1f : 0f, 0f) };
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

            // Sum histogram rows or reduce the average mode to 8 x 8.
            var red32Cb = new HdrpAutoExpReduceCb { SrcInvSize = new Vec4(1f / HdrpAutoExpSize32, 1f / HdrpAutoExpSize32, histogram ? 2f : 0f, 0f) };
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

            // Resolve percentiles, compensate, adapt, then clamp the final EV.
            var history = _activeExposureHistory ?? throw new InvalidOperationException("Missing camera exposure history.");
            GpuTextureHandle dstState = history.Texture;

            float lensAtten = float.IsFinite(exp.LensAttenuation) && exp.LensAttenuation > 0f
                ? exp.LensAttenuation
                : HdrpVolumeSettings.ImperfectLensAttenuation;
            float histLow = Math.Clamp(exp.HistogramLowPercent * 0.01f, 0f, 1f);
            float histHigh = Math.Clamp(MathF.Max(exp.HistogramHighPercent, exp.HistogramLowPercent) * 0.01f, histLow, 1f);
            var resolveCb = new HdrpAutoExpResolveCb
            {
                Params0 = new Vec4(
                    histogram ? 1f : 0f,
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
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpExposureTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _hdrpExposureTexture);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // GPU-only copy so next frame's pre-exposure begins already converged (0 CPU readbacks, 0 stalls).
            _device.CopySubresource(dstState, 0, 0, _hdrpExposureTexture, 0, 0);
            _hdrpExposureLastValue = float.NaN;
            frameCtx.HdrpAutoExposureStateTex = dstState;

            history.Valid = true;
            history.Mode = exp.Mode;
            history.Eye = frameCtx.Eye;
            history.Forward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            _hdrpAutoExpLastTime = frameCtx.Time;
        }

        internal static int ComputeHdrpBloomMipCount(int width, int height) =>
            Math.Clamp(System.Numerics.BitOperations.Log2((uint)Math.Max(width, height)) - 2, 1, MaxHdrpBloomMipCount);

        private void EnsureHdrpBloomResources(int width, int height, bool hdrp)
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

            if (_hdrpBloomDown[0].IsValid && _hdrpBloomBaseWidth == width && _hdrpBloomBaseHeight == height && _bloomHdrp == hdrp)
            {
                return;
            }

            ReleaseHdrpBloomPyramid();
            _bloomHdrp = hdrp;
            _bloomMipCount = hdrp ? ComputeHdrpBloomMipCount(width, height) : 5;
            for (int i = 0; i < _bloomMipCount; i++)
            {
                int divisor = 1 << (i + 1);
                int mipW = Math.Max(1, hdrp ? (int)MathF.Round((float)width / divisor) : width / divisor);
                int mipH = Math.Max(1, hdrp ? (int)MathF.Round((float)height / divisor) : height / divisor);
                _hdrpBloomWidths[i] = mipW;
                _hdrpBloomHeights[i] = mipH;
                _hdrpBloomDown[i] = _device.CreateTexture(new PreviewTextureDesc(
                    Width: mipW,
                    Height: mipH,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                if (i < _bloomMipCount - 1)
                {
                    _hdrpBloomUp[i] = _device.CreateTexture(new PreviewTextureDesc(
                        Width: mipW,
                        Height: mipH,
                        Format: PreviewTextureFormat.Rgba16Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                }
            }
            _hdrpBloomBaseWidth = width;
            _hdrpBloomBaseHeight = height;
        }

        private void ReleaseHdrpBloomPyramid()
        {
            for (int i = 0; i < _bloomMipCount; i++)
            {
                ReleaseTexture(_hdrpBloomDown[i]);
                _hdrpBloomDown[i] = default;
                _hdrpBloomWidths[i] = 0;
                _hdrpBloomHeights[i] = 0;
            }
            for (int i = 0; i < _bloomMipCount - 1; i++)
            {
                ReleaseTexture(_hdrpBloomUp[i]);
                _hdrpBloomUp[i] = default;
            }
            _hdrpBloomBaseWidth = 0;
            _hdrpBloomBaseHeight = 0;
            _bloomMipCount = 0;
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
            EnsureHdrpBloomResources(frameCtx.Width, frameCtx.Height, frameCtx.IsHdrpScene);

            ComputeHdrpBloomThresholdCurve(threshold, out float lthresh, out var curve, frameCtx.IsHdrpScene);
            var autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            bool hdrpFilter = frameCtx.IsHdrpScene && _bloomMipCount > 1;
            if (hdrpFilter && !_hdrpBloomFilterPipeline.IsValid)
                _hdrpBloomFilterPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.BloomFilter.Value);

            // The first upsample target is free until the final composition.
            var prefilterCb = new HdrpBloomCb
            {
                Params0 = new Vec4(lthresh, curve.X, curve.Y, curve.Z),
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, clampMax, useAutoExp ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [prefilterCb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: hdrpFilter ? _hdrpBloomUp[0] : _hdrpBloomDown[0],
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

            // HDRP filters the first level at half resolution, then filters each smaller level.
            for (int i = hdrpFilter ? 0 : 1; i < _bloomMipCount; i++)
            {
                int step = hdrpFilter ? i : i - 1;
                var downCb = new HdrpBloomCb
                {
                    Params1 = new Vec4(1f / _hdrpBloomWidths[step], 1f / _hdrpBloomHeights[step], scatterLerp, 0f)
                };
                _device.UpdateBuffer<HdrpBloomCb>(_hdrpBloomCb, [downCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpBloomDown[i],
                    DepthTarget: default,
                    Pipeline: hdrpFilter ? _hdrpBloomFilterPipeline : _hdrpBloomDownsamplePipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: _hdrpBloomWidths[i],
                    ViewportHeight: _hdrpBloomHeights[i]));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpBloomCb.Slot, _hdrpBloomCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, i == 0 ? _hdrpBloomUp[0] : _hdrpBloomDown[i - 1]);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
            }

            // Combine levels from the coarsest downsample.
            for (int i = _bloomMipCount - 2; i >= 0; i--)
            {
                GpuTextureHandle lowTex = (i == _bloomMipCount - 2) ? _hdrpBloomDown[i + 1] : _hdrpBloomUp[i + 1];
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

            frameCtx.HdrpBloomTexture = _bloomMipCount > 1 ? _hdrpBloomUp[0] : _hdrpBloomDown[0];
        }

        private void DisposeHdrpPostFxResources()
        {
            DisposeHdrpSubsurface();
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
            ReleaseBuffer(_hdrpLitScreenCb);
            ReleaseBuffer(_hdrpLitDepthCb);
            _hdrpLitScreenCb = default;
            _hdrpLitDepthCb = default;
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
            _urpSsaoPipeline = default;
            _urpSsaoBlurPipeline = default;
            _hdrpSsaoCb = default;

            ReleaseTexture(_expMeter128);
            ReleaseTexture(_expMeter32);
            ReleaseTexture(_expMeter8);
            if (_exposureHistories != null)
            {
                foreach (var history in _exposureHistories.Values)
                    ReleaseTexture(history.Texture);
                _exposureHistories.Clear();
            }
            _activeExposureHistory = null;
            ReleaseTexture(_hdrpNeutralAutoExpTex);
            ReleaseBuffer(_hdrpAutoExpMeterCb);
            ReleaseBuffer(_hdrpAutoExpReduceCb);
            ReleaseBuffer(_hdrpAutoExpResolveCb);
            _expMeter128 = default;
            _expMeter32 = default;
            _expMeter8 = default;
            _hdrpNeutralAutoExpTex = default;
            _hdrpAutoExpDown128Pipeline = default;
            _hdrpAutoExpReducePipeline = default;
            _hdrpAutoExpResolvePipeline = default;
            _hdrpAutoExpMeterCb = default;
            _hdrpAutoExpReduceCb = default;
            _hdrpAutoExpResolveCb = default;
            _hdrpAutoExpResourcesInitialized = false;

            ReleaseHdrpBloomPyramid();
            ReleaseBuffer(_hdrpBloomCb);
            _hdrpBloomPrefilterPipeline = default;
            _hdrpBloomDownsamplePipeline = default;
            _hdrpBloomFilterPipeline = default;
            _hdrpBloomUpsamplePipeline = default;
            _hdrpBloomCb = default;
            _hdrpBlack2D = default;
            _hdrpBloomPipelinesInitialized = false;

            DisposeAdvancedPostFxAndEffectsResources();
        }

        // =========================================================================
        // 5. Advanced Post-Processing, SSR, Planar Reflections, Volumetric Fog, APV
        // =========================================================================

        private static ShaderPreviewState CreateFullscreenPassState() => new()
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.Always,
            ZWrite = false,
            Blend = false
        };

        private GpuGraphicsPipelineHandle CreateFullscreenEffectPipeline(byte[] pixelBytecode) =>
            _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(pixelBytecode),
                State: CreateFullscreenPassState(),
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

        // --- 5A. Planar Reflection Probe Pass + Composite ---

        private bool _planarReflHasStencil;

        private void EnsurePlanarReflectionResources(int resolution, bool rough)
        {
            int size = Math.Clamp(resolution, 64, 1024);
            bool needStencil = NeedsD3D11DepthStencil();
            if (!_planarReflColor.IsValid || _planarReflSize != size || (rough && !_planarHasMips))
            {
                ReleaseTexture(_planarReflColor);
                _planarReflColor = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    GenerateMips: rough));
                _planarHasMips = rough;
            }
            if (!_planarReflDepth.IsValid || _planarReflSize != size || _planarReflHasStencil != needStencil)
            {
                ReleaseTexture(_planarReflDepth);
                _planarReflDepth = _device.CreateTexture(new PreviewTextureDesc(
                    Width: size,
                    Height: size,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: needStencil));
                _planarReflSize = size;
                _planarReflHasStencil = needStencil;
            }
        }

        private void RenderPlanarReflectionPass(SceneFrameContext frameCtx, CancellationToken token)
        {
            frameCtx.PlanarReflectionReady = false;
            frameCtx.ActivePlanarProbe = null;
            frameCtx.PlanarReflViewProj = Mat4.Identity;

            uint lightLayers = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;
            if (!TrySelectActivePlanarProbe(frameCtx.Eye, lightLayers, out var probe))
            {
                return;
            }

            var origin = probe.PlaneOriginUnity;
            var normal = probe.PlaneNormalUnity;
            float clipBias = MathF.Max(0.01f, probe.ClipPlaneOffset) + 0.02f;
            var mirrorCam = ScenePlanarCamera.BuildMirroredReflectionCamera(
                in frameCtx.View,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                origin,
                normal,
                clipPlaneOffset: clipBias,
                includeTransparents: true);

            var viewRefl = mirrorCam.ReflectedView;
            var projRefl = mirrorCam.ReflectedProjection;
            var vpRefl = mirrorCam.ReflectedViewProj;
            var invVpRefl = mirrorCam.ReflectedInvViewProj;
            var eyeRefl = mirrorCam.ReflectedEye;

            // Filter draws that extend onto the positive (reflective) side of the mirror plane (opaque + transparent).
            bool filterPlanar = false;
            _planarDrawsScratch.Clear();
            for (int i = 0; i < _opaqueLinearScratch.Count; i++)
            {
                var d = _opaqueLinearScratch[i];
                ComputeDrawWorldAabb(in d, out var low, out var high);
                if (!filterPlanar && frameCtx.HasHdrpLitDraws)
                    filterPlanar = IsRoughPlanarReceiver(in d, low, high, probe);
                if (mirrorCam.ShouldIncludeBounds(low, high))
                {
                    _planarDrawsScratch.Add(d);
                }
            }
            _planarTransparentScratch.Clear();
            for (int i = 0; i < _transparentScratch.Count; i++)
            {
                var d = _transparentScratch[i];
                ComputeDrawWorldAabb(in d, out var low, out var high);
                if (!filterPlanar && frameCtx.HasHdrpLitDraws)
                    filterPlanar = IsRoughPlanarReceiver(in d, low, high, probe);
                if (mirrorCam.ShouldIncludeBounds(low, high))
                {
                    _planarTransparentScratch.Add(d);
                }
            }

            EnsurePlanarReflectionResources(probe.Resolution, filterPlanar);
            var savedFrameId = frameCtx.FrameId;
            var savedWidth = frameCtx.Width;
            var savedHeight = frameCtx.Height;
            var savedView = frameCtx.View;
            var savedProj = frameCtx.RenderProjection;
            var savedVp = frameCtx.ViewProj;
            var savedInvVp = frameCtx.InvViewProj;
            var savedEye = frameCtx.Eye;
            var savedDepth = _depthTexture;
            bool anyFallbackInPlanar = false;
            for (int i = 0; i < _planarDrawsScratch.Count; i++)
            {
                if (_planarDrawsScratch[i].IsFallbackPbr) { anyFallbackInPlanar = true; break; }
            }
            if (!anyFallbackInPlanar)
            {
                for (int i = 0; i < _planarTransparentScratch.Count; i++)
                {
                    if (_planarTransparentScratch[i].IsFallbackPbr) { anyFallbackInPlanar = true; break; }
                }
            }

            try
            {
                _depthTexture = _planarReflDepth;
                frameCtx.FrameId = ++_frameId;
                frameCtx.Width = _planarReflSize;
                frameCtx.Height = _planarReflSize;
                frameCtx.View = viewRefl;
                frameCtx.RenderProjection = projRefl;
                frameCtx.ViewProj = vpRefl;
                frameCtx.InvViewProj = invVpRefl;
                frameCtx.Eye = eyeRefl;

                _device.ClearBindings();
                _device.ClearDepth(_planarReflDepth, 0f, clearStencil: _planarReflHasStencil);
                _device.ClearColor(_planarReflColor, new Vec4(0f, 0f, 0f, 1f));

                if (anyFallbackInPlanar)
                {
                    PrepareFallbackSceneFrameCb(frameCtx);
                }

                _planarRenderedScratch.Reset();
                if (_planarDrawsScratch.Count > 0)
                {
                    DrawUnifiedList(_planarReflColor, _planarDrawsScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: false, token);
                }

                // Draw reflected skybox into uncovered pixels with Reversed-Z depth test.
                if (frameCtx.IsHdrpScene)
                {
                    DrawHdrpSkyBackdrop(_planarReflColor, _planarReflDepth, frameCtx);
                }
                else
                {
                    bool skyRendered = false;
                    if (frameCtx.Options.EnableSkybox && _skyboxMaterial != null)
                    {
                        skyRendered = DrawRealSkybox(_planarReflColor, _planarReflDepth, frameCtx, token);
                    }
                    if (!skyRendered)
                    {
                        DrawSkyBackdrop(viewRefl, projRefl, _planarReflSize, _planarReflSize, frameCtx.SceneLighting, linearOutput: true, depthTarget: _planarReflDepth);
                    }
                }

                if (_planarTransparentScratch.Count > 0)
                {
                    DrawUnifiedList(_planarReflColor, _planarTransparentScratch, frameCtx, _planarRenderedScratch, unifiedTransparentPass: true, token);
                }
                _device.ClearBindings();
                if (filterPlanar)
                    FilterPlanarReflection();
            }
            finally
            {
                _depthTexture = savedDepth;
                frameCtx.FrameId = savedFrameId;
                frameCtx.Width = savedWidth;
                frameCtx.Height = savedHeight;
                frameCtx.View = savedView;
                frameCtx.RenderProjection = savedProj;
                frameCtx.ViewProj = savedVp;
                frameCtx.InvViewProj = savedInvVp;
                frameCtx.Eye = savedEye;
            }

            frameCtx.ActivePlanarProbe = probe;
            frameCtx.PlanarReflViewProj = vpRefl;
            frameCtx.PlanarReflectionReady = true;
            LastFramePlanarReflectionActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        private bool IsDrawAbovePlanarMirror(in Scene3DShaderDraw draw, Vec3 origin, Vec3 normal, float clipBias)
        {
            ComputeDrawWorldAabb(in draw, out var low, out var high);
            var center = (low + high) * 0.5f;
            var extent = (high - low) * 0.5f;
            float signedCenter = Vec3.Dot(center - origin, normal);
            float projectedExtent = MathF.Abs(normal.X) * extent.X
                + MathF.Abs(normal.Y) * extent.Y
                + MathF.Abs(normal.Z) * extent.Z;
            return (signedCenter + projectedExtent) > clipBias;
        }

        private void RenderPlanarReflectionCompositePass(SceneFrameContext frameCtx)
        {
            if (!frameCtx.PlanarReflectionReady || frameCtx.ActivePlanarProbe is not { } probe || !_planarReflColor.IsValid)
            {
                return;
            }

            if (!_advPlanarInitialized)
            {
                _advPlanarCompositePipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedPlanarReflectionCompositePsBytecode);
                _advPlanarCompositeCb = _device.CreateBuffer<AdvancedPlanarCompositeCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advPlanarInitialized = true;
            }
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            var normal = probe.PlaneNormalUnity;
            float nLenSq = normal.LengthSquared();
            normal = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? normal / MathF.Sqrt(nLenSq) : Vec3.UnitY;

            var right = probe.PlaneRightUnity;
            float rLenSq = right.LengthSquared();
            right = float.IsFinite(rLenSq) && rLenSq > 1e-8f ? right / MathF.Sqrt(rLenSq) : Vec3.UnitX;

            var fwd = probe.PlaneForwardUnity;
            float fLenSq = fwd.LengthSquared();
            fwd = float.IsFinite(fLenSq) && fLenSq > 1e-8f ? fwd / MathF.Sqrt(fLenSq) : Vec3.UnitZ;

            var cb = new AdvancedPlanarCompositeCb
            {
                InvViewProj = frameCtx.InvViewProj,
                PlanarReflViewProj = frameCtx.PlanarReflViewProj,
                OriginAndThickness = new Vec4(probe.PlaneOriginUnity, MathF.Max(0.05f, probe.PlaneThickness)),
                NormalAndIntensity = new Vec4(normal, Math.Clamp(probe.Intensity * probe.Weight, 0f, 4f)),
                RightAndExtentX = new Vec4(right, MathF.Max(0.05f, probe.HalfExtents.X)),
                ForwardAndExtentZ = new Vec4(fwd, MathF.Max(0.05f, probe.HalfExtents.Y)),
                CameraAndBlend = new Vec4(frameCtx.Eye, MathF.Max(0.05f, probe.BlendDistance)),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
            };
            _device.UpdateBuffer<AdvancedPlanarCompositeCb>(_advPlanarCompositeCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advPlanarCompositePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedPlanarCompositeCb.Slot, _advPlanarCompositeCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _planarReflColor);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5B. Adaptive Probe Volume (APV) Spatial 3D SH Brick Pass ---

        private void PrepareHdrpLitApv(AdaptiveProbeVolumeData apv, float exposure)
        {
            EnsureAdaptiveProbeVolumeResources(apv);
            var size = apv.WorldMaxUnity - apv.WorldMinUnity;
            ReadOnlySpan<Vec4> cb =
            [
                new Vec4(apv.WorldMinUnity, apv.Intensity * exposure),
                new Vec4(Vec3.One / size, 0f),
                new Vec4(0.5f / apv.GridX, 0.5f / apv.GridY, 0.5f / apv.GridZ, 0f)
            ];
            if (!_hdrpLitApvCb.IsValid)
                _hdrpLitApvCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpLitApvCb, cb);
        }

        private void BindHdrpLitApv()
        {
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 5, _hdrpLitApvCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 16, _apvShL0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 17, _apvShL1XTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 18, _apvShL1YTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 19, _apvShL1ZTex);
            LastFrameApvActive = true;
        }

        private void EnsureAdaptiveProbeVolumeResources(AdaptiveProbeVolumeData apv)
        {
            if (_apvUploadedGeneration == _adaptiveProbeVolumeGeneration && _apvShL0Tex.IsValid)
            {
                return;
            }

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);

            _apvShL0Tex = CreateApvBandTexture3D(apv, apv.L0);
            _apvShL1XTex = CreateApvBandTexture3D(apv, apv.L1X);
            _apvShL1YTex = CreateApvBandTexture3D(apv, apv.L1Y);
            _apvShL1ZTex = CreateApvBandTexture3D(apv, apv.L1Z);
            _apvUploadedGeneration = _adaptiveProbeVolumeGeneration;
        }

        private GpuTextureHandle CreateApvBandTexture3D(AdaptiveProbeVolumeData apv, Vec3[] band)
        {
            var packed = apv.PackBandAsRgba16F(band);
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private void RenderAdaptiveProbeVolumePass(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ApvActive || _adaptiveProbeVolume is not { IsValid: true, HasSpatialVariation: true } apv)
            {
                return;
            }

            EnsureFullscreenPostPipelines();
            if (!_advApvInitialized)
            {
                _advApvApplyPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdaptiveProbeVolumeApplyPsBytecode);
                _advApvApplyCb = _device.CreateBuffer<ApvApplyCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advApvInitialized = true;
            }
            EnsureAdaptiveProbeVolumeResources(apv);
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            var size = apv.WorldMaxUnity - apv.WorldMinUnity;
            var invSize = new Vec3(
                1f / MathF.Max(size.X, 1e-4f),
                1f / MathF.Max(size.Y, 1e-4f),
                1f / MathF.Max(size.Z, 1e-4f));
            float exposureScale = (frameCtx.IsHdrpScene ? frameCtx.HdrpExposureMultiplier : 1f) * 0.62f;

            var cb = new ApvApplyCb
            {
                InvViewProj = frameCtx.InvViewProj,
                VolumeMinAndStrength = new Vec4(apv.WorldMinUnity, apv.Intensity),
                VolumeInvSizeAndExposure = new Vec4(invSize, exposureScale),
                BaseShAr = frameCtx.ApvBaseSh.ShAr,
                BaseShAg = frameCtx.ApvBaseSh.ShAg,
                BaseShAb = frameCtx.ApvBaseSh.ShAb,
                CameraPos = new Vec4(frameCtx.Eye, 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
            };
            _device.UpdateBuffer<ApvApplyCb>(_advApvApplyCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advApvApplyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ApvApplyCb.Slot, _advApvApplyCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _apvShL0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, _apvShL1XTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, _apvShL1YTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, _apvShL1ZTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameApvActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5C. Screen-Space Reflections (SSR) ---

        private void EnsureAdvancedSsrResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advSsrInitialized)
            {
                return;
            }
            _advSsrPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedSsrPsBytecode);
            _advSsrCb = _device.CreateBuffer<AdvancedSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advSsrInitialized = true;
        }

        private void RenderAdvancedSsrPass(SceneFrameContext frameCtx)
        {
            var ssr = frameCtx.AdvancedPostFx.ScreenSpaceReflection;
            if (!ssr.IsActive)
            {
                return;
            }

            EnsureAdvancedSsrResources();
            var ssrInputs = ResolveSsrSceneInputs(frameCtx, ssr.MinSmoothness);
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float defaultSmoothness = ssrInputs.ResolvedDefaultSmoothness;
            var cb = new AdvancedSsrCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ViewProj = frameCtx.ViewProj,
                CameraPos = new Vec4(frameCtx.Eye, isOrtho ? 1f : 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                Params0 = new Vec4(
                    Math.Clamp(ssr.MaxRaySteps, 8, 64),
                    Math.Clamp(ssr.ObjectThickness, 0.02f, 2f),
                    Math.Clamp(ssr.MinSmoothness, 0f, 1f),
                    Math.Clamp(MathF.Max(ssr.SmoothnessFadeStart, ssr.MinSmoothness + 1e-3f), 0.001f, 1f)),
                Params1 = new Vec4(
                    Math.Clamp(ssr.ScreenFadeDistance, 0.02f, 0.5f),
                    Math.Clamp(ssr.MaxRayDistance, 1f, 250f),
                    ssrInputs.TemporalStabilityWeight,
                    Math.Clamp(ssr.Intensity, 0f, 2f)),
                SkyAndDefault = new Vec4(frameCtx.AmbientSkyLinear, defaultSmoothness)
            };
            _device.UpdateBuffer<AdvancedSsrCb>(_advSsrCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advSsrPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedSsrCb.Slot, _advSsrCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, ssrInputs.HiZDepthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, ssrInputs.NormalRoughnessTexture);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            if (ssrInputs.TemporalHistoryTexture.IsValid)
            {
                _device.CopyColor(_target, ssrInputs.TemporalHistoryTexture, resolveMultisample: false);
                _ssrHistoryValid = true;
            }
            LastFrameSsrActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5D. Volumetric Fog (3D Froxel Compute Grid + Trilinear Composite / PS Fallback) ---

        private void EnsureVolumetricFogResources(bool useCompute, bool hdrp)
        {
            EnsureFullscreenPostPipelines();
            if (!_volumetricFogCb.IsValid)
            {
                _volumetricFogCb = _device.CreateBuffer<VolumetricFogCb>([default], PreviewBufferKind.Constant, mutable: true);
            }

            if (useCompute)
            {
                if (hdrp && !_hdrpFogInjectPipeline.IsValid)
                    _hdrpFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(HdrpDeferredLighting.VolumetricFog.Value));
                if (!hdrp && !_volumetricFogInjectPipeline.IsValid)
                    _volumetricFogInjectPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        SceneRendererBuiltinShaders.CreateComputeKernel("VolumetricFogInjectCs",
                            AdvancedPostFxShaders.VolumetricFogInjectCsBytecode, 8, 8, 1)));
                if (_volumetricFogComputeInitialized)
                {
                    return;
                }
                _volumetricFogFroxel3D = _device.CreateTexture(new PreviewTextureDesc(
                    Width: VolumetricFogGridW,
                    Height: VolumetricFogGridH,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: VolumetricFogGridD));
                _volumetricFogApplyPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.VolumetricFogApplyPsBytecode);
                _volumetricFogComputeInitialized = true;
            }
            else
            {
                if (_volumetricFogRaymarchInitialized)
                {
                    return;
                }
                _volumetricFogRaymarchPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.VolumetricFogRaymarchPsBytecode);
                _volumetricFogRaymarchInitialized = true;
            }
        }

        private void BindHdrpFogCascades(SceneFrameContext frame, bool active)
        {
            if (active || !_hdrpFogCascades.IsValid)
            {
                Span<Vec4> data = stackalloc Vec4[20];
                data.Clear();
                for (int i = 0; active && i < frame.HdrpCascadeShadowCount; i++)
                {
                    // HDRP stores three packed rotation rows, followed by the camera-relative translation.
                    var shadow = _hdrpShadowDatasScratch.AsSpan(i * HdrpRenderPipelineProvider.HdShadowDataStride);
                    var rows = MemoryMarshal.Cast<byte, Vec3>(shadow[..48]);
                    var projection = MemoryMarshal.Read<Vec4>(shadow[48..]);
                    var tile = MemoryMarshal.Read<Vec2>(shadow[96..]);
                    var offset = MemoryMarshal.Read<Vec2>(shadow[64..]);
                    data[i * 5] = new Vec4(rows[0], rows[3].X);
                    data[i * 5 + 1] = new Vec4(rows[1], rows[3].Y);
                    data[i * 5 + 2] = new Vec4(rows[2], rows[3].Z);
                    data[i * 5 + 3] = projection;
                    data[i * 5 + 4] = new Vec4(offset, tile.X / _hdrpCascadeAtlasWidth, tile.Y / _hdrpCascadeAtlasHeight);
                }
                if (!_hdrpFogCascades.IsValid)
                    _hdrpFogCascades = _device.CreateBuffer<Vec4>(data, PreviewBufferKind.Constant, mutable: true);
                else
                    _device.UpdateBuffer<Vec4>(_hdrpFogCascades, data);
            }
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 1, _hdrpFogCascades);
        }

        private void RenderVolumetricFogPass(SceneFrameContext frameCtx)
        {
            var vf = frameCtx.AdvancedPostFx.VolumetricFog;
            if (!vf.IsActive || !frameCtx.Options.EnableFog)
            {
                return;
            }

            bool useCompute = _device.Capabilities.SupportsCompute;
            if (frameCtx.IsHdrpScene && !useCompute)
                throw new NotSupportedException("HDRP volumetric fog requires compute shaders.");
            EnsureVolumetricFogResources(useCompute, frameCtx.IsHdrpScene);
            var localLights = CollectVolumetricLocalLights(frameCtx);
            bool froxelHistoryValid = false;
            var froxelHistoryTex = frameCtx.IsHdrpScene ? default : EnsureVolumetricFroxelHistoryTexture(out froxelHistoryValid);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float baseExt = 1f / MathF.Max(vf.MeanFreePath, 0.05f);
            float heightSpan = MathF.Max(vf.MaximumHeight - vf.BaseHeight, 0.01f);
            float heightFalloffExp = (frameCtx.IsHdrpScene ? MathF.Log(1000f) : 4.0f) / heightSpan;
            float nearD = MathF.Max(frameCtx.Near, 0.05f);
            float depthExtent = Math.Clamp(vf.DepthExtent, nearD + 0.5f, MathF.Max(frameCtx.Far, nearD + 1f));
            float exposureScale = frameCtx.IsHdrpScene ? frameCtx.HdrpExposureMultiplier : 1f;
            bool hasUrpShadow = !frameCtx.IsHdrpScene && frameCtx.ShadowActive && _shadowMap.IsValid;
            bool hasHdrpShadow = frameCtx.IsHdrpScene && frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid;
            bool hasShadow = hasUrpShadow || hasHdrpShadow;

            // Accumulate local point/spot light scattering contribution into fog ambient + directional light budget
            // alongside per-camera temporal history stabilization.
            var localScatterBoost = Vec3.Zero;
            if (localLights.Length > 0)
            {
                var samplePoint = frameCtx.Eye + new Vec3(0f, 0f, MathF.Min(depthExtent * 0.25f, 8f));
                localScatterBoost = VolumetricFroxelIntegrator.EvaluateLocalLightInscattering(
                    samplePoint,
                    Vec3.UnitZ,
                    vf.Anisotropy,
                    localLights);
            }

            var light = frameCtx.MainLightColorLinear;
            var ambient = frameCtx.AmbientEquatorLinear;
            if (frameCtx.IsHdrpScene)
            {
                // The injection shader evaluates the angular term. Convert lux to
                // radiance with the normalized phase function before pre-exposure.
                const float invFourPi = 1f / (4f * MathF.PI);
                light = ResolveFallbackMainLightColorLinear(frameCtx, 1f) * invFourPi;
                localScatterBoost *= invFourPi;
                ambient = frameCtx.HasHdrpSky ? ambient : Vec3.Zero;
            }
            var cb = new VolumetricFogCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ShadowMatrix = hasUrpShadow ? frameCtx.WorldToShadow0 : Mat4.Identity,
                CameraPosAndNear = new Vec4(frameCtx.Eye, nearD),
                Params0 = new Vec4(baseExt, vf.BaseHeight, heightFalloffExp, depthExtent),
                Params1 = new Vec4(
                    Math.Clamp(vf.Anisotropy, -0.92f, 0.92f),
                    Math.Clamp(vf.SliceDistributionUniformity, 0f, 1f),
                    Math.Clamp(vf.GlobalLightProbeDimmer, 0f, 4f),
                    hasHdrpShadow ? frameCtx.HdrpCascadeShadowCount : hasShadow ? 1f : 0f),
                AlbedoAndMaxDist = new Vec4(Vec3.Max(vf.AlbedoLinear, Vec3.Zero), MathF.Max(vf.MaxFogDistance, nearD + 0.5f)),
                MainLightDirAndShadow = new Vec4(frameCtx.MainLightDirLH, frameCtx.MainLightShadowStrength),
                MainLightColorAndExposure = new Vec4(light, exposureScale),
                AmbientColor = new Vec4(ambient + localScatterBoost, froxelHistoryValid ? 0.85f : 1f),
                GridDims = new Vec4(VolumetricFogGridW, VolumetricFogGridH, VolumetricFogGridD, 1f / VolumetricFogGridD),
                ScreenAndOrtho = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, isOrtho ? 1f : 0f)
            };
            _device.UpdateBuffer<VolumetricFogCb>(_volumetricFogCb, [cb]);

            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            if (useCompute)
            {
                _device.BindComputePipeline(frameCtx.IsHdrpScene ? _hdrpFogInjectPipeline : _volumetricFogInjectPipeline);
                if (frameCtx.IsHdrpScene)
                    BindHdrpFogCascades(frameCtx, hasHdrpShadow);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, hasUrpShadow ? _shadowMap : hasHdrpShadow ? _hdrpCascadeShadowAtlas : EnsureHdrpBlack2D());
                _device.SetSampler(ShaderPreviewProgramKind.Compute, 0, _depthCopy.Sampler);
                _device.SetComputeOutput(0, _volumetricFogFroxel3D);
                _device.Dispatch((uint)((VolumetricFogGridW + 7) >> 3), (uint)((VolumetricFogGridH + 7) >> 3), 1u);
                _device.SetComputeOutput(0, default(GpuTextureHandle));
                _device.ClearBindings();
                if (froxelHistoryTex.IsValid)
                {
                    _volumetricFroxelHistoryValid = true;
                }

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogApplyPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _volumetricFogFroxel3D);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameVolumetricFogUsedCompute = true;
            }
            else
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: default,
                    Pipeline: _volumetricFogRaymarchPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, VolumetricFogCb.Slot, _volumetricFogCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameVolumetricFogUsedCompute = false;
            }

            LastFrameVolumetricFogActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5E. Depth of Field (Gaussian, Physical Bokeh, HDRP Manual) ---

        private void EnsureAdvancedDofResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advDofInitialized)
            {
                return;
            }
            _advDofPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedDofPsBytecode);
            _advDofCb = _device.CreateBuffer<AdvancedDofCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advDofInitialized = true;
        }

        private void RenderAdvancedDofPass(SceneFrameContext frameCtx)
        {
            var dof = frameCtx.AdvancedPostFx.DepthOfField;
            if (!dof.IsActive)
            {
                return;
            }

            EnsureAdvancedDofResources();
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            Vec4 params0;
            Vec4 params2 = default;
            Vec4 params4 = new(0f, 0f, isOrtho ? 1f : 0f, 0f);

            if (dof.Mode == AdvancedDofMode.Gaussian)
            {
                float start = MathF.Max(0f, dof.GaussianStart);
                float end = MathF.Max(start + 1e-3f, dof.GaussianEnd);
                float maxBlurPx = Math.Clamp(dof.GaussianMaxRadius * 8f, 0.5f, 32f);
                params0 = new Vec4(1f, start, 1f / (end - start), maxBlurPx);
            }
            else if (dof.Mode == AdvancedDofMode.Bokeh)
            {
                float focus = MathF.Max(0.05f, dof.FocusDistance);
                float fMeters = Math.Clamp(dof.FocalLength, 1f, 300f) * 0.001f;
                float aperture = Math.Clamp(dof.Aperture, 0.5f, 32f);
                float cocScale = Math.Clamp((fMeters * fMeters) / (aperture * MathF.Max(focus - fMeters, 0.05f) * 0.024f) * 6f, 0.1f, 8f);
                float maxBlurPx = Math.Clamp(12f * MathF.Min(cocScale, 2f), 2f, 28f);
                params0 = new Vec4(2f, focus, cocScale, maxBlurPx);
            }
            else
            {
                float nearMax = Math.Clamp(dof.NearMaxBlur, 0f, 32f);
                float farMax = Math.Clamp(dof.FarMaxBlur, 0f, 32f);
                params0 = new Vec4(3f, 0f, 0f, MathF.Max(nearMax, farMax));
                params2 = new Vec4(dof.NearFocusStart, dof.NearFocusEnd, dof.FarFocusStart, dof.FarFocusEnd);
                params4 = new Vec4(nearMax, farMax, isOrtho ? 1f : 0f, 0f);
            }

            var cb = new AdvancedDofCb
            {
                Params0 = params0,
                Params1 = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, frameCtx.Near, frameCtx.Far),
                Params2 = params2,
                ZBufferParams = ReversedDepthParameters(frameCtx.Near, frameCtx.Far),
                Params4 = params4
            };
            _device.UpdateBuffer<AdvancedDofCb>(_advDofCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advDofPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedDofCb.Slot, _advDofCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5F. Camera Velocity Motion Blur ---

        private void EnsureAdvancedMotionBlurResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advMotionBlurInitialized)
            {
                return;
            }
            _advMotionBlurPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedMotionBlurPsBytecode);
            _advMotionBlurCb = _device.CreateBuffer<AdvancedMotionBlurCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advMotionBlurInitialized = true;
        }

        private void RenderAdvancedMotionBlurPass(SceneFrameContext frameCtx)
        {
            var mb = frameCtx.AdvancedPostFx.MotionBlur;
            if (!mb.IsActive)
            {
                return;
            }

            bool hasExplicit = mb.ExplicitScreenVelocity.LengthSquared() > 1e-8f;
            var camMotion = _motionTracker.ActiveCamera;
            bool hasMotionHistory = (camMotion.HasValidHistory && !camMotion.WasCutThisFrame && camMotion.FramesSinceReset > 0) || _hasPrevFrameViewProj;
            if (!hasMotionHistory && !hasExplicit)
            {
                return;
            }

            // Skip camera-reprojection velocity on cuts/resizes/teleports unless explicit velocity is provided.
            Mat4 prevVp = camMotion.HasValidHistory && !camMotion.WasCutThisFrame && camMotion.FramesSinceReset > 0
                ? camMotion.PreviousViewProj
                : (_hasPrevFrameViewProj && Vec3.DistanceSquared(frameCtx.Eye, _prevFrameEye) < 10000f
                    ? _prevFrameViewProj
                    : frameCtx.ViewProj);

            if (!hasExplicit && prevVp == frameCtx.ViewProj)
            {
                return;
            }

            EnsureAdvancedMotionBlurResources();
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            var cb = new AdvancedMotionBlurCb
            {
                InvViewProj = frameCtx.InvViewProj,
                PrevViewProj = prevVp,
                Params0 = new Vec4(
                    Math.Clamp(mb.Intensity, 0f, 4f),
                    Math.Clamp(mb.Clamp, 1e-4f, 0.25f),
                    9f,
                    Math.Clamp(mb.MinimumVelocity, 0f, 0.1f)),
                Params1 = new Vec4(
                    1f / frameCtx.Width,
                    1f / frameCtx.Height,
                    Math.Clamp(mb.ExplicitScreenVelocity.X, -0.25f, 0.25f),
                    Math.Clamp(mb.ExplicitScreenVelocity.Y, -0.25f, 0.25f))
            };
            _device.UpdateBuffer<AdvancedMotionBlurCb>(_advMotionBlurCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advMotionBlurPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedMotionBlurCb.Slot, _advMotionBlurCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5G. Split Toning (URP + HDRP Parity) ---

        private void EnsureAdvancedSplitToningResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advSplitToningInitialized)
            {
                return;
            }
            _advSplitToningPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedSplitToningPsBytecode);
            _advSplitToningCb = _device.CreateBuffer<AdvancedSplitToningCb>([default], PreviewBufferKind.Constant, mutable: true);
            _advSplitToningInitialized = true;
        }

        private void RenderAdvancedSplitToningPass(SceneFrameContext frameCtx)
        {
            var st = frameCtx.AdvancedPostFx.SplitToning;
            if (!st.IsActive)
            {
                return;
            }

            EnsureAdvancedSplitToningResources();
            _device.ClearBindings();
            _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);

            var cb = new AdvancedSplitToningCb
            {
                ShadowsAndBalance = new Vec4(
                    Vec3.Clamp(st.ShadowsColor, Vec3.Zero, Vec3.One),
                    Math.Clamp(st.Balance * 0.01f, -1f, 1f)),
                HighlightsAndFlag = new Vec4(
                    Vec3.Clamp(st.HighlightsColor, Vec3.Zero, Vec3.One),
                    1f)
            };
            _device.UpdateBuffer<AdvancedSplitToningCb>(_advSplitToningCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advSplitToningPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedSplitToningCb.Slot, _advSplitToningCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        // --- 5H. Final Secondary Uber PostFX (Lens Distortion + Chromatic Aberration + Film Grain) ---

        private void EnsureAdvancedFinalPostFxResources(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (!_advFinalPostFxInitialized)
            {
                _advFinalPostFxPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdvancedFinalPostFxPsBytecode);
                _advFinalPostFxCb = _device.CreateBuffer<AdvancedFinalPostFxCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advFinalPostFxInitialized = true;
            }
            if (!_advPostFxLdrScratch.IsValid || _advPostFxLdrWidth != width || _advPostFxLdrHeight != height)
            {
                ReleaseTexture(_advPostFxLdrScratch);
                _advPostFxLdrScratch = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _advPostFxLdrWidth = width;
                _advPostFxLdrHeight = height;
            }
        }

        private void RunAdvancedFinalPostFxPass(
            GpuTextureHandle ldrSource,
            GpuTextureHandle presentDestination,
            int width,
            int height,
            SceneFrameContext frameCtx)
        {
            var ld = frameCtx.AdvancedPostFx.LensDistortion;
            var ca = frameCtx.AdvancedPostFx.ChromaticAberration;
            var fg = frameCtx.AdvancedPostFx.FilmGrain;

            float intensity100 = ld.IsActive ? Math.Clamp(ld.Intensity, -1f, 1f) * 100f : 0f;
            float amount = 1.6f * MathF.Max(MathF.Abs(intensity100), 1f);
            float theta = (MathF.PI / 180f) * MathF.Min(160f, amount);
            float sigma = 2f * MathF.Tan(theta * 0.5f);
            float invScale = 1f / Math.Clamp(ld.Scale, 0.01f, 5f);
            float lensP2X = intensity100 >= 0f ? theta : (1f / MathF.Max(theta, 1e-5f));

            float cx = float.IsFinite(ld.Center.X) ? ld.Center.X * 2f - 1f : 0f;
            float cy = float.IsFinite(ld.Center.Y) ? ld.Center.Y * 2f - 1f : 0f;
            float xMult = Math.Clamp(ld.XMultiplier, 0f, 1f);
            float yMult = Math.Clamp(ld.YMultiplier, 0f, 1f);
            float seed = float.IsFinite(frameCtx.Time) ? MathF.Floor(frameCtx.Time * 24f) * 0.137f : 0f;

            var cb = new AdvancedFinalPostFxCb
            {
                LensP1 = new Vec4(cx, cy, MathF.Max(xMult, 1e-4f), MathF.Max(yMult, 1e-4f)),
                LensP2 = new Vec4(lensP2X, sigma, invScale, intensity100),
                CaAndGrain0 = new Vec4(
                    ca.IsActive ? Math.Clamp(ca.Intensity, 0f, 2f) : 0f,
                    fg.IsActive ? Math.Clamp(fg.Intensity, 0f, 2f) : 0f,
                    Math.Clamp(fg.Response, 0f, 1f),
                    fg.GrainScalePixels),
                ScreenAndSeed = new Vec4(width, height, seed, ld.IsActive ? 1f : 0f)
            };
            _device.UpdateBuffer<AdvancedFinalPostFxCb>(_advFinalPostFxCb, [cb]);

            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _advFinalPostFxPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedFinalPostFxCb.Slot, _advFinalPostFxCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, ldrSource);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            LastFrameAdvancedPostFxPassCount++;
        }

        private byte[] ExecuteGpuTonemapWithFinalPostFxAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            bool useUrpExtendedPostFx,
            Scene3DCameraColor? urpEvaluatedColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureAdvancedFinalPostFxResources(width, height);

            // Route tonemap -> final post-fx intermediate target through the shared Scene3DRenderGraph
            // so transient LDR targets alias across passes without pinning redundant dedicated textures.
            var rg = SceneRenderGraph;
            rg.BeginFrame();
            var ldrDesc = new RenderGraphTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
            var hdrImport = rg.ImportTexture("SceneHdrColor", hdrTarget, new RenderGraphTextureDesc(
                width, height, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            var ldrTransient = rg.CreateTransientTexture("TonemapLdrTransient", ldrDesc);
            rg.AddPass("TonemapResolve", [hdrImport], [ldrTransient], null);
            rg.AddPass("FinalPostFxConsume", [ldrTransient], [], null);
            rg.Compile();
            var ldrScratch = rg.ResolveTexture(ldrTransient);
            if (!ldrScratch.IsValid)
            {
                ldrScratch = _advPostFxLdrScratch;
            }

            // Step 1: Run exact tonemap resolve into render-graph aliased LDR target
            if (frameCtx.HasHdrpVolumeState)
            {
                EnsureHdrpTonemapPipeline();
                var cb = BuildHdrpTonemapCb(frameCtx, width, height, out var bloomTex, out var autoExpTex);
                if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
                {
                    _device.UpdateBuffer<HdrpCameraColorCb>(_hdrpCameraColorBuffer, [cb]);
                    _hdrpCameraColorLast = cb;
                }
                RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, ldrScratch, width, height);
            }
            else if (useUrpExtendedPostFx && urpEvaluatedColor.HasValue)
            {
                EnsureHdrpTonemapPipeline();
                var cb = BuildUrpTonemapCb(frameCtx, urpEvaluatedColor.Value, width, height, out var bloomTex, out var autoExpTex);
                if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
                {
                    _device.UpdateBuffer<HdrpCameraColorCb>(_hdrpCameraColorBuffer, [cb]);
                    _hdrpCameraColorLast = cb;
                }
                RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, ldrScratch, width, height);
            }
            else
            {
                EnsureFullscreenPostPipelines();
                var parameters = urpEvaluatedColor?.ShaderParameters ?? default;
                if (parameters != _cameraColorParameters)
                {
                    _device.UpdateBuffer(_cameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(ref parameters, 1));
                    _cameraColorParameters = parameters;
                }
                RunAcesTonemapPass(hdrTarget, ldrScratch, width, height);
            }

            // Step 2: Run Lens Distortion + Chromatic Aberration + Film Grain directly into present target
            bool externalPresent = HasExternalPresentTarget;
            bool requestShared = !externalPresent && options.UseSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            EnsureUnifiedPresentTargets(width, height, requestShared, frameId);

            sharedHandle = 0;
            presentSlotIndex = -1;

            if (TryAcquireSharedPresentSlot(out int slot, out GpuTextureHandle targetSlot))
            {
                try
                {
                    RunAdvancedFinalPostFxPass(ldrScratch, targetSlot, width, height, frameCtx);
                    RenderWalkAvatarOverlayIfActive(targetSlot, width, height, frameCtx);
                    if (slot >= 0)
                    {
                        sharedHandle = _presentSlotHandles[slot];
                        presentSlotIndex = slot;
                    }

                    if (options.RequireCpuReadback)
                    {
                        return ReadPresentPixels(targetSlot, width, height, options.ReuseReadbackBuffer);
                    }

                    return Array.Empty<byte>();
                }
                finally
                {
                    if (slot >= 0)
                    {
                        _device.ReleaseSharedTexture(targetSlot);
                    }
                }
            }

        if (requestShared || externalPresent)
            {
                throw CreateSharedPresentUnavailableException();
            }

            if (!_presentReadbackTarget.IsValid || _presentWidth != width || _presentHeight != height)
            {
                ReleaseTexture(_presentReadbackTarget);
                _presentReadbackTarget = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            }

            RunAdvancedFinalPostFxPass(ldrScratch, _presentReadbackTarget, width, height, frameCtx);
            RenderWalkAvatarOverlayIfActive(_presentReadbackTarget, width, height, frameCtx);
            return options.RequireCpuReadback
                ? ReadPresentPixels(_presentReadbackTarget, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void ResetHdrpPostFxSceneState()
        {
            _hdrpDistortionScratch.Clear();
            _hdrpBlack2D = default;
            _hdrpBlack2DArray = default;
            if (_exposureHistories != null)
            {
                foreach (var history in _exposureHistories.Values)
                {
                    ReleaseTexture(history.Texture);
                }
                _exposureHistories.Clear();
            }
            _activeExposureHistory = null;
            _hdrpExposureLastValue = float.NaN;

            _planarDrawsScratch.Clear();
            _planarTransparentScratch.Clear();
            _planarRenderedScratch.Reset();

            ReleaseBuffer(_hdrpFogCascades);
            _hdrpFogCascades = default;

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);
            _apvShL0Tex = default;
            _apvShL1XTex = default;
            _apvShL1YTex = default;
            _apvShL1ZTex = default;
            _apvUploadedGeneration = -1;

            _hasPrevFrameViewProj = false;
            _cameraTaaStates.Clear();
            _volumetricLocalLightsScratch.Clear();
            _volumetricFroxelHistoryValid = false;
            _ssrHistoryValid = false;
            _activeHdrpWaterState = Scene3DHdrpWaterCameraState.Disabled;
        }

        private void DisposeAdvancedPostFxAndEffectsResources()
        {
            ReleaseBuffer(_advDofCb);
            _advDofPipeline = default;
            _advDofCb = default;
            _advDofInitialized = false;

            ReleaseBuffer(_advMotionBlurCb);
            _advMotionBlurPipeline = default;
            _advMotionBlurCb = default;
            _advMotionBlurInitialized = false;
            _hasPrevFrameViewProj = false;

            ReleaseBuffer(_advSplitToningCb);
            _advSplitToningPipeline = default;
            _advSplitToningCb = default;
            _advSplitToningInitialized = false;

            ReleaseTexture(_advPostFxLdrScratch);
            ReleaseBuffer(_advFinalPostFxCb);
            _advFinalPostFxPipeline = default;
            _advFinalPostFxCb = default;
            _advPostFxLdrScratch = default;
            _advPostFxLdrWidth = 0;
            _advPostFxLdrHeight = 0;
            _advFinalPostFxInitialized = false;

            ReleaseBuffer(_advSsrCb);
            DisposeLitSsr();
            _advSsrPipeline = default;
            _advSsrCb = default;
            _advSsrInitialized = false;

            ReleaseTexture(_planarReflColor);
            ReleaseTexture(_planarReflDepth);
            ReleaseBuffer(_advPlanarCompositeCb);
            _planarReflColor = default;
            _planarReflDepth = default;
            _planarReflSize = 0;
            _planarHasMips = false;
            _planarDepthPipeline = default;
            _advPlanarCompositePipeline = default;
            _advPlanarCompositeCb = default;
            _advPlanarInitialized = false;
            _planarDrawsScratch.Clear();
            _planarTransparentScratch.Clear();
            _planarRenderedScratch.Reset();

            ReleaseTexture(_volumetricFogFroxel3D);
            ReleaseBuffer(_volumetricFogCb);
            _volumetricFogFroxel3D = default;
            _volumetricFogInjectPipeline = default;
            _hdrpFogInjectPipeline = default;
            ReleaseBuffer(_hdrpFogCascades);
            _hdrpFogCascades = default;
            _volumetricFogApplyPipeline = default;
            _volumetricFogRaymarchPipeline = default;
            _volumetricFogCb = default;
            _volumetricFogComputeInitialized = false;
            _volumetricFogRaymarchInitialized = false;

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);
            ReleaseBuffer(_advApvApplyCb);
            ReleaseBuffer(_hdrpLitApvCb);
            _hdrpLitApvCb = default;
            _advApvApplyPipeline = default;
            _advApvApplyCb = default;
            _apvShL0Tex = default;
            _apvShL1XTex = default;
            _apvShL1YTex = default;
            _apvShL1ZTex = default;
            _apvUploadedGeneration = -1;
            _advApvInitialized = false;
            DisposeTemporalAndEffectsResources();
        }
    }
}
