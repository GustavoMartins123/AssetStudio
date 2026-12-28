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

        // --- DistortionVectors ---
        private readonly List<Scene3DShaderDraw> _hdrpDistortionScratch = new();
        private GpuTextureHandle _hdrpDistortionTexture;
        private int _hdrpDistortionWidth;
        private int _hdrpDistortionHeight;
        private GpuGraphicsPipelineHandle _hdrpApplyDistortionPipeline;
        private GpuBufferHandle _hdrpDistortionApplyCb;
        private bool _hdrpDistortionPipelineInitialized;

        // --- 5. Advanced Secondary PostFX, SSR, Planar Reflections, Volumetric Fog, and APV ---

        internal int LastFrameAdvancedPostFxPassCount { get; private set; }
        internal bool LastFramePlanarReflectionActive { get; private set; }
        internal bool LastFrameVolumetricFogActive { get; private set; }
        internal bool LastFrameVolumetricFogUsedCompute { get; private set; }
        internal bool LastFrameSsrActive { get; private set; }
        internal bool LastFrameApvActive { get; private set; }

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

            CopyTargetToOpaqueCopy();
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

        private void ReleaseHdrpPostFxTargets()
        {
            ReleaseSubsurfaceTargets();
            ReleaseLitSsrTargets();
            ReleaseTexture(_hdrpDistortionTexture);
            _hdrpDistortionTexture = default;
            _hdrpDistortionWidth = 0;
            _hdrpDistortionHeight = 0;
            ReleaseTexture(_hdrpAoScratch);
            ReleaseTexture(_urpAoScratch);
            ReleaseTexture(_hdrpAoTexture);
            ReleaseTexture(_urpAoTexture);
            _hdrpAoScratch = default;
            _urpAoScratch = default;
            _hdrpAoTexture = default;
            _urpAoTexture = default;
            _hdrpAoWidth = 0;
            _hdrpAoHeight = 0;
            _urpAoWidth = 0;
            _urpAoHeight = 0;
            _urpAoScratchWidth = 0;
            _urpAoScratchHeight = 0;
            _hdrpAoReadyLastFrame = false;
            _urpAoReadyLastFrame = false;
            ReleaseHdrpBloomPyramid();
            ReleaseTexture(_refractionOutputTex);
            _refractionOutputTex = default;
            _refractionOutputWidth = 0;
            _refractionOutputHeight = 0;
            ReleaseTexture(_refractionParamsTex);
            ReleaseTexture(_refractionTintTex);
            ReleaseTexture(_reflectionNormalTex);
            _reflectionNormalTex = default;
            _hasOpaqueReflectionSurface = false;
            ReleaseTexture(_refractionDepthTex);
            _refractionParamsTex = default;
            _refractionTintTex = default;
            _refractionDepthTex = default;
            _refractionDepthHasStencil = false;
            _refractionMaskWidth = 0;
            _refractionMaskHeight = 0;
            LastFrameRefractionActive = false;
            ReleasePlanarReflectionTargets();
            ReleaseFogDensityTargets();
            ReleaseTexture(_volumetricFogFroxel3D);
            ReleaseTexture(_volumetricFogFroxelHistory3D);
            ReleaseTexture(_volumetricFogBlack3D);
            _volumetricFogFroxel3D = default;
            _volumetricFogFroxelHistory3D = default;
            _volumetricFogBlack3D = default;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _volumetricFroxelHistoryValid = false;
            _lastVolumetricShadowTex = default;
            _lastVolumetricLocalLightsBuf = default;
            _lastVolumetricLocalVolumesBuf = default;
        }

        private void DisposeHdrpPostFxResources()
        {
            DisposeHdrpSubsurface();
            ReleaseHdrpPostFxTargets();
            ReleaseBuffer(_hdrpDistortionApplyCb);
            ReleaseGraphicsPipeline(_hdrpApplyDistortionPipeline);
            _hdrpApplyDistortionPipeline = default;
            _hdrpDistortionApplyCb = default;
            _hdrpDistortionPipelineInitialized = false;
            _hdrpDistortionScratch.Clear();

            ReleaseBuffer(_hdrpSsaoCb);
            ReleaseBuffer(_hdrpLitScreenCb);
            ReleaseBuffer(_hdrpLitDepthCb);
            _hdrpLitScreenCb = default;
            _hdrpLitDepthCb = default;
            _hdrpBlack2DArray = default;
            ReleaseGraphicsPipeline(_hdrpSsaoPipeline);
            ReleaseGraphicsPipeline(_hdrpSsaoBlurPipeline);
            ReleaseGraphicsPipeline(_urpSsaoPipeline);
            ReleaseGraphicsPipeline(_urpSsaoBlurPipeline);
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
            ReleaseGraphicsPipeline(_hdrpAutoExpDown128Pipeline);
            ReleaseGraphicsPipeline(_hdrpAutoExpReducePipeline);
            ReleaseGraphicsPipeline(_hdrpAutoExpResolvePipeline);
            _hdrpAutoExpDown128Pipeline = default;
            _hdrpAutoExpReducePipeline = default;
            _hdrpAutoExpResolvePipeline = default;
            _hdrpAutoExpMeterCb = default;
            _hdrpAutoExpReduceCb = default;
            _hdrpAutoExpResolveCb = default;
            _hdrpAutoExpResourcesInitialized = false;

            ReleaseBuffer(_hdrpBloomCb);
            ReleaseGraphicsPipeline(_hdrpBloomPrefilterPipeline);
            ReleaseGraphicsPipeline(_hdrpBloomDownsamplePipeline);
            ReleaseGraphicsPipeline(_hdrpBloomFilterPipeline);
            ReleaseGraphicsPipeline(_hdrpBloomUpsamplePipeline);
            _hdrpBloomPrefilterPipeline = default;
            _hdrpBloomDownsamplePipeline = default;
            _hdrpBloomFilterPipeline = default;
            _hdrpBloomUpsamplePipeline = default;
            _hdrpBloomCb = default;
            _hdrpBlack2D = default;
            _hdrpBloomPipelinesInitialized = false;

            DisposeRefractionResources();
            DisposeAdvancedSsrResources();
            DisposeMultiPlanarResources();
            DisposeVolumetricFogPassResources();
            DisposePostFxResources();
            DisposeAdvancedPostFxAndEffectsResources();
        }

        // Advanced Post-Processing, SSR, Planar Reflections, Volumetric Fog, APV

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

        private void ResetHdrpPostFxSceneState()
        {
            _hdrpDistortionScratch.Clear();
            _hdrpBlack2D = default;
            _hdrpBlack2DArray = default;
            _postFxWhite2D = default;
            _postFxNeutralLut2D = default;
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
            ReleaseAdaptiveProbeVolumeExtraTextures();
            _apvShL0Tex = default;
            _apvShL1XTex = default;
            _apvShL1YTex = default;
            _apvShL1ZTex = default;
            _apvUploadedGeneration = -1;

            _hasPrevFrameViewProj = false;
            _cameraTaaStates.Clear();
            _volumetricLocalLightsScratch.Clear();
            _volumetricFroxelHistoryValid = false;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _lastVolumetricShadowTex = default;
            _lastVolumetricLocalLightsBuf = default;
            _lastVolumetricLocalVolumesBuf = default;
            _localVolumetricFogsOverride = null;
            LastFrameRefractionActive = false;
            ClearPostFxTextures();
            _activeBloomDirtTexture = Scene3DAssetRef.Empty;
            _activeBloomDirtIntensity = 0f;
            _ssrHistoryValid = false;
            _activeHdrpWaterState = Scene3DHdrpWaterCameraState.Disabled;
        }

        private void DisposeAdvancedPostFxAndEffectsResources()
        {
            ReleaseBuffer(_advDofCb);
            ReleaseGraphicsPipeline(_advDofPipeline);
            _advDofPipeline = default;
            _advDofCb = default;
            _advDofInitialized = false;

            ReleaseBuffer(_advMotionBlurCb);
            ReleaseGraphicsPipeline(_advMotionBlurPipeline);
            _advMotionBlurPipeline = default;
            _advMotionBlurCb = default;
            _advMotionBlurInitialized = false;
            _hasPrevFrameViewProj = false;

            ReleaseBuffer(_advFinalPostFxCb);
            ReleaseGraphicsPipeline(_advFinalPostFxPipeline);
            _advFinalPostFxPipeline = default;
            _advFinalPostFxCb = default;
            _advFinalPostFxInitialized = false;

            ReleaseBuffer(_advSsrCb);
            DisposeLitSsr();
            ReleaseGraphicsPipeline(_advSsrPipeline);
            _advSsrPipeline = default;
            _advSsrCb = default;
            _advSsrInitialized = false;

            ReleasePlanarReflectionTargets();
            ReleaseBuffer(_advPlanarCompositeCb);
            ReleaseGraphicsPipeline(_planarDepthPipeline);
            ReleaseGraphicsPipeline(_advPlanarCompositePipeline);
            _planarDepthPipeline = default;
            _advPlanarCompositePipeline = default;
            _advPlanarCompositeCb = default;
            _advPlanarInitialized = false;
            _planarDrawsScratch.Clear();
            _planarUrpDeferredScratch.Clear();
            _planarBuiltinDeferredScratch.Clear();
            _planarHdrpDeferredScratch.Clear();
            _planarGammaScratch.Clear();
            _planarTransparentScratch.Clear();
            _planarRenderedScratch.Reset();

            ReleaseFogDensityTargets();
            ReleaseTexture(_volumetricFogFroxel3D);
            ReleaseBuffer(_volumetricFogCb);
            _volumetricFogFroxel3D = default;
            ReleaseComputePipeline(_volumetricFogInjectPipeline);
            ReleaseComputePipeline(_hdrpFogInjectPipeline);
            _volumetricFogInjectPipeline = default;
            _hdrpFogInjectPipeline = default;
            ReleaseBuffer(_hdrpFogCascades);
            _hdrpFogCascades = default;
            ReleaseGraphicsPipeline(_volumetricFogApplyPipeline);
            ReleaseGraphicsPipeline(_volumetricFogRaymarchPipeline);
            _volumetricFogApplyPipeline = default;
            _volumetricFogRaymarchPipeline = default;
            _volumetricFogCb = default;
            _volumetricFogComputeInitialized = false;
            _volumetricFogRaymarchInitialized = false;

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);
            ReleaseAdaptiveProbeVolumeExtraTextures();
            ReleaseBuffer(_advApvApplyCb);
            ReleaseBuffer(_hdrpLitApvCb);
            _hdrpLitApvCb = default;
            ReleaseGraphicsPipeline(_advApvApplyPipeline);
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
