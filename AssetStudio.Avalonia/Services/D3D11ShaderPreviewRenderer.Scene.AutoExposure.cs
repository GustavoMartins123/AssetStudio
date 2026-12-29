#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpAutoExpMeterExtendedCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 64;
            public Vec4 MeterParams;
            public Vec4 SrcTexelSize;
            public Vec4 ProceduralMask;
            public Vec4 ExtraParams;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpAutoExpResolveCurveCb
        {
            public const int Slot = 0;
            public const int SizeInBytes = 80;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 Params2;
            public Vec4 CurveParams;
            public Vec4 ExtraResolve;
        }

        private static readonly byte[] HdrpAutoExpDown128PsBytecode = Convert.FromBase64String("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");
        private static readonly byte[] HdrpAutoExpReducePsBytecode = Convert.FromBase64String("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");

        private const int HdrpAutoExpSize128 = 128;
        private const int HdrpAutoExpSize32 = 32;
        private const int HdrpAutoExpSize8 = 8;

        private GpuTextureHandle _expMeter128;
        private GpuTextureHandle _expMeter32;
        private GpuTextureHandle _expMeter8;

        private sealed class CameraExposureHistory
        {
            public GpuTextureHandle Texture;
            public Scene3DHdrpExposureMode Mode;
            public Vec3 Eye;
            public Vec3 Forward;
            public Vec3 LastMainLightDir;
            public Vec3 LastMainLightColor;
            public float LastCompensation;
            public float LastLimitMin;
            public float LastLimitMax;
            public float LastExposureMultiplier = 1f;
            public float ElapsedAdaptationTime;
            public float LastTime;
            public bool HasLastTime;
            public bool ForceReset = true;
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
        private GpuTextureHandle _hdrpAutoExpCurveTex;
        private Scene3DHdrpExposureCurvePoint[]? _hdrpAutoExpCachedCurve;
        private Scene3DHdrpExposureCurvePoint[]? _hdrpAutoExpCachedMinCurve;
        private Scene3DHdrpExposureCurvePoint[]? _hdrpAutoExpCachedMaxCurve;
        private float[] _hdrpAutoExpCurveScratch = Array.Empty<float>();
        private bool _hdrpAutoExpResourcesInitialized;

        internal void ResetAutoExposureHistory() => ResetAutoExposureHistory(cameraSource: null);

        internal void ResetAutoExposureHistory(Scene3DAssetRef? cameraSource)
        {
            if (_exposureHistories == null)
            {
                return;
            }
            if (cameraSource.HasValue)
            {
                if (_exposureHistories.TryGetValue(cameraSource.Value, out var h))
                {
                    h.ForceReset = true;
                    h.Valid = false;
                    h.HasLastTime = false;
                }
                return;
            }
            foreach (var h in _exposureHistories.Values)
            {
                h.ForceReset = true;
                h.Valid = false;
                h.HasLastTime = false;
            }
        }

        private static bool IsHdrpAutoExposureActive(SceneFrameContext frameCtx) =>
            frameCtx.IsHdrpScene
            && frameCtx.HasHdrpVolumeState
            && (frameCtx.HdrpVolumeState.Exposure.Mode is Scene3DHdrpExposureMode.Automatic or Scene3DHdrpExposureMode.AutomaticHistogram
                || (frameCtx.HdrpVolumeState.Exposure.Mode == Scene3DHdrpExposureMode.CurveMapping
                    && (frameCtx.HdrpVolumeState.Exposure.CurveMap is { Length: > 0 }
                        || frameCtx.HdrpVolumeState.Exposure.LimitMinCurveMap is { Length: > 0 }
                        || frameCtx.HdrpVolumeState.Exposure.LimitMaxCurveMap is { Length: > 0 })));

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
            _device.TagTextureCategory(_hdrpNeutralAutoExpTex, GpuMemoryCategory.TemporalHistoryBuffers);
            return _hdrpNeutralAutoExpTex;
        }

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
            _device.TagTextureCategory(_expMeter128, GpuMemoryCategory.RenderTargets);
            _expMeter32 = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpAutoExpSize32,
                Height: HdrpAutoExpSize32,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _device.TagTextureCategory(_expMeter32, GpuMemoryCategory.RenderTargets);
            _expMeter8 = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpAutoExpSize8,
                Height: HdrpAutoExpSize8,
                Format: PreviewTextureFormat.Rgba32Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            _device.TagTextureCategory(_expMeter8, GpuMemoryCategory.RenderTargets);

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
                Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpAutoExpDown128PsBytecode),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpAutoExpReducePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpAutoExpReducePsBytecode),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpAutoExpResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: SceneRendererBuiltinShaders.CreateStage(ReadSceneShaderBytecode("HdrpExposure.dxbc")),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpAutoExpMeterCb = _device.CreateBuffer<HdrpAutoExpMeterExtendedCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpAutoExpReduceCb = _device.CreateBuffer<HdrpAutoExpReduceCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpAutoExpResolveCb = _device.CreateBuffer<HdrpAutoExpResolveCurveCb>([default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_hdrpAutoExpMeterCb, GpuMemoryCategory.ConstantBuffers);
            _device.TagBufferCategory(_hdrpAutoExpReduceCb, GpuMemoryCategory.ConstantBuffers);
            _device.TagBufferCategory(_hdrpAutoExpResolveCb, GpuMemoryCategory.ConstantBuffers);
            _hdrpAutoExpResourcesInitialized = true;
        }

        private void PrepareHdrpAutoExposureFrame(SceneFrameContext frameCtx)
        {
            var camera = frameCtx.SceneLighting?.Camera?.Source ?? Scene3DAssetRef.Empty;
            bool enableExposure = _postFxIsolationMask.IsEnabled(PostFxEffectFlags.AutoExposure);
            if (!enableExposure || !IsHdrpAutoExposureActive(frameCtx))
            {
                frameCtx.HdrpAutoExposureActive = false;
                frameCtx.HdrpAutoExposureSnapImmediate = false;
                frameCtx.HdrpAutoExposureDeltaTime = 0f;
                frameCtx.HdrpAutoExposureStateTex = default;
                if (!frameCtx.Options.IsOverlayPass && _exposureHistories != null && _exposureHistories.TryGetValue(camera, out var inactive))
                {
                    inactive.Valid = false;
                    inactive.ForceReset = true;
                    inactive.HasLastTime = false;
                }
                _activeExposureHistory = null;
                UpdateHdrpExposureTexture(enableExposure ? frameCtx.HdrpExposureMultiplier : 1f,
                    enableExposure ? frameCtx.HdrpInverseExposureMultiplier : 1f);
                return;
            }

            if (frameCtx.Options.IsOverlayPass)
            {
                frameCtx.HdrpAutoExposureActive = _activeExposureHistory is { Valid: true };
                frameCtx.HdrpAutoExposureSnapImmediate = false;
                frameCtx.HdrpAutoExposureDeltaTime = 0f;
                frameCtx.HdrpAutoExposureStateTex = _activeExposureHistory is { Valid: true } shared ? shared.Texture : default;
                return;
            }

            _exposureHistories ??= new();
            if (!_exposureHistories.TryGetValue(camera, out var history))
            {
                history = new CameraExposureHistory
                {
                    Texture = _device.CreateTexture(new PreviewTextureDesc(
                        Width: 1,
                        Height: 1,
                        Format: PreviewTextureFormat.Rgba32Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource))
                };
                _device.TagTextureCategory(history.Texture, GpuMemoryCategory.TemporalHistoryBuffers);
                _exposureHistories.Add(camera, history);
            }

            var exp = frameCtx.HdrpVolumeState.Exposure;
            var camForward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            float dt = history.HasLastTime && float.IsFinite(frameCtx.Time) && float.IsFinite(history.LastTime)
                ? (frameCtx.Time - history.LastTime)
                : 0f;
            bool explicitReset = history.ForceReset
                || !history.Valid
                || history.Mode != exp.Mode
                || exp.AdaptationMode == 0
                || dt <= 0f
                || Vec3.DistanceSquared(frameCtx.Eye, history.Eye) > 4.0f
                || Vec3.Dot(camForward, history.Forward) < 0.85f
                || _motionTracker.ActiveCamera.WasCutThisFrame;
            bool snapImmediate = explicitReset;
            history.ForceReset = false;

            frameCtx.HdrpAutoExposureActive = true;
            frameCtx.HdrpAutoExposureSnapImmediate = snapImmediate;
            frameCtx.HdrpAutoExposureDeltaTime = snapImmediate ? 0f : dt;
            frameCtx.HdrpAutoExposureStateTex = default;

            EnsureHdrpExposureTexture();
            if (snapImmediate)
            {
                UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);
            }
            else if (history != _activeExposureHistory)
            {
                _device.CopySubresource(history.Texture, 0, 0, _hdrpExposureTexture, 0, 0);
                _hdrpExposureLastValue = float.NaN;
            }
            _activeExposureHistory = history;
        }

        private GpuTextureHandle EnsureHdrpAutoExposureCurveTexture(
            Scene3DHdrpExposureCurvePoint[]? curveMap,
            Scene3DHdrpExposureCurvePoint[]? minCurveMap,
            Scene3DHdrpExposureCurvePoint[]? maxCurveMap,
            out int curveCount,
            out int minCount,
            out int maxCount)
        {
            curveCount = curveMap?.Length ?? 0;
            minCount = minCurveMap?.Length ?? 0;
            maxCount = maxCurveMap?.Length ?? 0;

            bool matches = _hdrpAutoExpCurveTex.IsValid
                && CurvesEqual(_hdrpAutoExpCachedCurve, curveMap)
                && CurvesEqual(_hdrpAutoExpCachedMinCurve, minCurveMap)
                && CurvesEqual(_hdrpAutoExpCachedMaxCurve, maxCurveMap);
            if (matches)
            {
                return _hdrpAutoExpCurveTex;
            }

            int width = Math.Max(1, Math.Max(curveCount, Math.Max(minCount, maxCount)));
            int floatCount = width * 3 * 4;
            if (_hdrpAutoExpCurveScratch.Length < floatCount)
            {
                _hdrpAutoExpCurveScratch = new float[floatCount];
            }
            var data = _hdrpAutoExpCurveScratch.AsSpan(0, floatCount);
            data.Clear();

            WriteCurveRow(data, width, row: 0, curveMap);
            WriteCurveRow(data, width, row: 1, minCurveMap);
            WriteCurveRow(data, width, row: 2, maxCurveMap);

            int rowPitch = width * 16;
            int slicePitch = rowPitch * 3;
            var sub = new PreviewTextureSubresource(Offset: 0, Length: slicePitch, RowPitch: rowPitch, SlicePitch: slicePitch);
            var newTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: width,
                    Height: 3,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                MemoryMarshal.AsBytes(data),
                [sub]);
            _device.TagTextureCategory(newTex, GpuMemoryCategory.TemporalHistoryBuffers);
            ReleaseTexture(_hdrpAutoExpCurveTex);
            _hdrpAutoExpCurveTex = newTex;
            _hdrpAutoExpCachedCurve = curveMap is { Length: > 0 } ? (Scene3DHdrpExposureCurvePoint[])curveMap.Clone() : null;
            _hdrpAutoExpCachedMinCurve = minCurveMap is { Length: > 0 } ? (Scene3DHdrpExposureCurvePoint[])minCurveMap.Clone() : null;
            _hdrpAutoExpCachedMaxCurve = maxCurveMap is { Length: > 0 } ? (Scene3DHdrpExposureCurvePoint[])maxCurveMap.Clone() : null;
            return _hdrpAutoExpCurveTex;

            static void WriteCurveRow(Span<float> dst, int rowWidth, int row, Scene3DHdrpExposureCurvePoint[]? pts)
            {
                if (pts == null || pts.Length == 0)
                {
                    return;
                }
                int rowBase = row * rowWidth * 4;
                for (int i = 0; i < pts.Length; i++)
                {
                    int o = rowBase + i * 4;
                    dst[o] = pts[i].Time;
                    dst[o + 1] = pts[i].Value;
                }
            }

            static bool CurvesEqual(Scene3DHdrpExposureCurvePoint[]? a, Scene3DHdrpExposureCurvePoint[]? b)
            {
                int la = a?.Length ?? 0;
                int lb = b?.Length ?? 0;
                if (la != lb) return false;
                for (int i = 0; i < la; i++)
                {
                    if (a![i].Time != b![i].Time || a[i].Value != b[i].Value) return false;
                }
                return true;
            }
        }

        private void ReleaseHdrpAutoExposureCurveResources()
        {
            ReleaseTexture(_hdrpAutoExpCurveTex);
            _hdrpAutoExpCurveTex = default;
            _hdrpAutoExpCachedCurve = null;
            _hdrpAutoExpCachedMinCurve = null;
            _hdrpAutoExpCachedMaxCurve = null;
        }

        private void RenderHdrpAutoExposure(SceneFrameContext frameCtx)
        {
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.AutoExposure) || !frameCtx.HdrpAutoExposureActive)
            {
                return;
            }

            var exp = frameCtx.HdrpVolumeState.Exposure;
            bool isCurveMapping = exp.Mode == Scene3DHdrpExposureMode.CurveMapping;
            bool histogram = exp.Mode == Scene3DHdrpExposureMode.AutomaticHistogram;
            bool hasWeightMask = exp.MeteringMode == 3;
            var weightMaskTex = EnsurePostFxWhite2D();
            if (hasWeightMask)
            {
                if (!TryGetPostFxTexture(exp.WeightTextureMask, false, "exposure metering", out var weight))
                {
                    frameCtx.HdrpAutoExposureActive = false;
                    frameCtx.HdrpAutoExposureStateTex = default;
                    return;
                }
                weightMaskTex = weight.Gpu.Image;
            }

            ExecuteAutoExposurePasses(
                frameCtx,
                histogram,
                // The shader encodes procedural metering before texture-weighted metering.
                exp.MeteringMode switch { 3 => 4, 4 => 3, _ => exp.MeteringMode },
                exp.TargetMidGray,
                exp.LimitMin,
                exp.LimitMax,
                exp.Compensation,
                exp.LensAttenuation,
                exp.HistogramLowPercent,
                exp.HistogramHighPercent,
                exp.AdaptationSpeedDarkToLight,
                exp.AdaptationSpeedLightToDark,
                exp.ProceduralCenter,
                exp.ProceduralRadii,
                exp.ProceduralSoftness,
                weightMaskTex,
                hasWeightMask,
                exp.LuminanceSource,
                exp.CenterAroundExposureTarget,
                exp.HistogramUseCurveRemapping,
                isCurveMapping,
                exp.CurveMap,
                exp.LimitMinCurveMap,
                exp.LimitMaxCurveMap,
                exp.Mode);
        }

        private void RenderPostFxAutoExposureForVolume(SceneFrameContext frameCtx, Scene3DExposureState exposure)
        {
            if (!_postFxIsolationMask.IsEnabled(PostFxEffectFlags.AutoExposure) || !exposure.IsAutoExposure)
            {
                frameCtx.HdrpAutoExposureActive = false;
                frameCtx.HdrpAutoExposureStateTex = default;
                return;
            }

            if (frameCtx.Options.IsOverlayPass)
            {
                return;
            }

            var camera = frameCtx.SceneLighting?.Camera?.Source ?? Scene3DAssetRef.Empty;
            _exposureHistories ??= new();
            if (!_exposureHistories.TryGetValue(camera, out var history))
            {
                history = new CameraExposureHistory
                {
                    Texture = _device.CreateTexture(new PreviewTextureDesc(
                        Width: 1,
                        Height: 1,
                        Format: PreviewTextureFormat.Rgba32Float,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource))
                };
                _device.TagTextureCategory(history.Texture, GpuMemoryCategory.TemporalHistoryBuffers);
                _exposureHistories.Add(camera, history);
            }

            var camForward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            float dt = history.HasLastTime && float.IsFinite(frameCtx.Time) && float.IsFinite(history.LastTime)
                ? (frameCtx.Time - history.LastTime)
                : 0f;
            bool snap = history.ForceReset
                || !history.Valid
                || exposure.AdaptationMode == 0
                || dt <= 0f
                || Vec3.DistanceSquared(frameCtx.Eye, history.Eye) > 4.0f
                || Vec3.Dot(camForward, history.Forward) < 0.85f
                || _motionTracker.ActiveCamera.WasCutThisFrame;
            history.ForceReset = false;
            frameCtx.HdrpAutoExposureActive = true;
            frameCtx.HdrpAutoExposureSnapImmediate = snap;
            frameCtx.HdrpAutoExposureDeltaTime = snap ? 0f : dt;
            frameCtx.HdrpAutoExposureStateTex = default;

            EnsureHdrpExposureTexture();
            if (snap)
            {
                UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);
            }
            else if (history != _activeExposureHistory)
            {
                _device.CopySubresource(history.Texture, 0, 0, _hdrpExposureTexture, 0, 0);
                _hdrpExposureLastValue = float.NaN;
            }
            _activeExposureHistory = history;

            bool hasWeightMask = exposure.WeightTextureMask.IsValid;
            var weightMaskTex = EnsurePostFxWhite2D();
            if (hasWeightMask)
            {
                if (!TryGetPostFxTexture(exposure.WeightTextureMask, false, "exposure metering", out var weight))
                {
                    frameCtx.HdrpAutoExposureActive = false;
                    frameCtx.HdrpAutoExposureStateTex = default;
                    return;
                }
                weightMaskTex = weight.Gpu.Image;
            }
            float compEv = exposure.KeyValue > 0f && float.IsFinite(exposure.KeyValue) ? -MathF.Log2(exposure.KeyValue) : 0f;

            ExecuteAutoExposurePasses(
                frameCtx,
                histogram: true,
                meteringMode: hasWeightMask ? 4 : 0,
                targetMidGray: 0,
                limitMin: exposure.MinLuminance,
                limitMax: exposure.MaxLuminance,
                compensation: compEv,
                lensAttenuation: HdrpVolumeSettings.ImperfectLensAttenuation,
                histogramLowPercent: exposure.Filtering.X,
                histogramHighPercent: exposure.Filtering.Y,
                adaptationDarkToLight: exposure.SpeedUp,
                adaptationLightToDark: exposure.SpeedDown,
                proceduralCenter: new Vec2(0.5f, 0.5f),
                proceduralRadii: new Vec2(0.3f, 0.3f),
                proceduralSoftness: 0.5f,
                weightMaskTex: weightMaskTex,
                hasWeightMask: hasWeightMask,
                luminanceSource: exposure.LuminanceSource,
                centerAroundExposureTarget: exposure.CenterAroundExposureTarget,
                histogramUseCurveRemapping: exposure.HistogramUseCurveRemapping,
                isCurveMapping: false,
                curveMap: null,
                minCurveMap: null,
                maxCurveMap: null,
                mode: Scene3DHdrpExposureMode.AutomaticHistogram);
        }

        private void ExecuteAutoExposurePasses(
            SceneFrameContext frameCtx,
            bool histogram,
            int meteringMode,
            int targetMidGray,
            float limitMin,
            float limitMax,
            float compensation,
            float lensAttenuation,
            float histogramLowPercent,
            float histogramHighPercent,
            float adaptationDarkToLight,
            float adaptationLightToDark,
            Vec2 proceduralCenter,
            Vec2 proceduralRadii,
            float proceduralSoftness,
            GpuTextureHandle weightMaskTex,
            bool hasWeightMask,
            int luminanceSource,
            bool centerAroundExposureTarget,
            bool histogramUseCurveRemapping,
            bool isCurveMapping,
            Scene3DHdrpExposureCurvePoint[]? curveMap,
            Scene3DHdrpExposureCurvePoint[]? minCurveMap,
            Scene3DHdrpExposureCurvePoint[]? maxCurveMap,
            Scene3DHdrpExposureMode mode)
        {
            EnsureHdrpAutoExposureResources();
            EnsureHdrpExposureTexture();

            float lo = MathF.Min(limitMin, limitMax);
            float hi = MathF.Max(limitMin, limitMax);
            float calibrationK = HdrpVolumeSettings.ComputeExposureCalibrationK(targetMidGray);

            var procCenter = (proceduralRadii.X > 1e-4f || proceduralRadii.Y > 1e-4f)
                ? proceduralCenter
                : new Vec2(0.5f, 0.5f);
            var procRadii = new Vec2(
                proceduralRadii.X > 1e-4f ? proceduralRadii.X : 0.3f,
                proceduralRadii.Y > 1e-4f ? proceduralRadii.Y : 0.3f);

            var meterCb = new HdrpAutoExpMeterExtendedCb
            {
                MeterParams = new Vec4(
                    Math.Clamp(meteringMode, 0, 4),
                    calibrationK,
                    histogram ? 1f : 0f,
                    float.IsFinite(proceduralSoftness) && proceduralSoftness > 0f ? proceduralSoftness : 0.5f),
                SrcTexelSize = new Vec4(1f / frameCtx.Width, 1f / frameCtx.Height, lo, hi),
                ProceduralMask = new Vec4(procCenter.X, procCenter.Y, procRadii.X, procRadii.Y),
                ExtraParams = new Vec4(
                    hasWeightMask ? 1f : 0f,
                    luminanceSource,
                    centerAroundExposureTarget ? 1f : 0f,
                    histogramUseCurveRemapping ? 1f : 0f)
            };
            _device.UpdateBuffer<HdrpAutoExpMeterExtendedCb>(_hdrpAutoExpMeterCb, [meterCb]);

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
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpMeterExtendedCb.Slot, _hdrpAutoExpMeterCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _target);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpExposureTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, weightMaskTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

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

            var history = _activeExposureHistory ?? throw new InvalidOperationException("Missing camera exposure history.");
            GpuTextureHandle dstState = history.Texture;

            float safeLensAtten = float.IsFinite(lensAttenuation) && lensAttenuation > 0f
                ? lensAttenuation
                : HdrpVolumeSettings.ImperfectLensAttenuation;
            float histLow = Math.Clamp(histogramLowPercent * 0.01f, 0f, 1f);
            float histHigh = Math.Clamp(MathF.Max(histogramHighPercent, histogramLowPercent) * 0.01f, histLow, 1f);
            var curveTex = EnsureHdrpAutoExposureCurveTexture(
                isCurveMapping ? curveMap : null,
                isCurveMapping ? minCurveMap : null,
                isCurveMapping ? maxCurveMap : null,
                out int curveCount,
                out int minCurveCount,
                out int maxCurveCount);

            var resolveCb = new HdrpAutoExpResolveCurveCb
            {
                Params0 = new Vec4(
                    histogram ? 1f : 0f,
                    lo,
                    hi,
                    float.IsFinite(compensation) ? compensation : 0f),
                Params1 = new Vec4(calibrationK, safeLensAtten, histLow, histHigh),
                Params2 = new Vec4(
                    frameCtx.HdrpAutoExposureSnapImmediate ? 1f : 0f,
                    MathF.Max(0f, frameCtx.HdrpAutoExposureDeltaTime),
                    MathF.Max(0f, float.IsFinite(adaptationDarkToLight) ? adaptationDarkToLight : 0f),
                    MathF.Max(0f, float.IsFinite(adaptationLightToDark) ? adaptationLightToDark : 0f)),
                CurveParams = new Vec4(
                    curveCount,
                    minCurveCount,
                    maxCurveCount,
                    isCurveMapping ? 1f : 0f),
                ExtraResolve = new Vec4(
                    centerAroundExposureTarget ? 1f : 0f,
                    histogramUseCurveRemapping ? 1f : 0f,
                    0f,
                    0f)
            };
            _device.UpdateBuffer<HdrpAutoExpResolveCurveCb>(_hdrpAutoExpResolveCb, [resolveCb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: dstState,
                DepthTarget: default,
                Pipeline: _hdrpAutoExpResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: 1,
                ViewportHeight: 1));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpAutoExpResolveCurveCb.Slot, _hdrpAutoExpResolveCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _expMeter8);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _hdrpExposureTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _hdrpExposureTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, curveTex);
            _device.DrawVertices(3);
            _device.ClearBindings();

            _device.CopySubresource(dstState, 0, 0, _hdrpExposureTexture, 0, 0);
            _hdrpExposureLastValue = float.NaN;
            frameCtx.HdrpAutoExposureStateTex = dstState;

            bool lightingChanged = history.Valid
                && (Vec3.DistanceSquared(history.LastMainLightDir, frameCtx.MainLightDirLH) > 1e-8f
                    || Vec3.DistanceSquared(history.LastMainLightColor, frameCtx.MainLightColorLinear) > 1e-8f
                    || MathF.Abs(history.LastCompensation - compensation) > 1e-5f
                    || MathF.Abs(history.LastLimitMin - limitMin) > 1e-5f
                    || MathF.Abs(history.LastLimitMax - limitMax) > 1e-5f);
            if (lightingChanged && !frameCtx.HdrpAutoExposureSnapImmediate)
            {
                history.ElapsedAdaptationTime = 0f;
            }

            history.Valid = true;
            history.Mode = mode;
            history.ElapsedAdaptationTime = frameCtx.HdrpAutoExposureSnapImmediate
                ? float.PositiveInfinity
                : history.ElapsedAdaptationTime + frameCtx.HdrpAutoExposureDeltaTime;
            history.Eye = frameCtx.Eye;
            history.LastMainLightDir = frameCtx.MainLightDirLH;
            history.LastMainLightColor = frameCtx.MainLightColorLinear;
            history.LastCompensation = compensation;
            history.LastLimitMin = limitMin;
            history.LastLimitMax = limitMax;
            history.Forward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            if (float.IsFinite(frameCtx.Time) && (!history.HasLastTime || frameCtx.Time >= history.LastTime))
            {
                history.LastTime = frameCtx.Time;
                history.HasLastTime = true;
            }
        }
    }
}
