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
        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpAutoExpResolveCurveCb
        {
            public const int Slot = 0;
            public Vec4 Params0;
            public Vec4 Params1;
            public Vec4 Params2;
            public Vec4 CurveParams;
        }

        private static readonly byte[] HdrpAutoExpResolveCurvePsBytecode = Convert.FromBase64String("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");

        private const int HdrpAutoExpSize128 = 128;
        private const int HdrpAutoExpSize32 = 32;
        private const int HdrpAutoExpSize8 = 8;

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
            public Vec3 LastMainLightDir;
            public Vec3 LastMainLightColor;
            public float LastCompensation;
            public float LastLimitMin;
            public float LastLimitMax;
            public float LastExposureMultiplier = 1f;
            public float ElapsedAdaptationTime;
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
        private float _hdrpAutoExpLastTime;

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

        // Automatic exposure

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
                Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpAutoExpResolveCurvePsBytecode),
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpAutoExpMeterCb = _device.CreateBuffer<HdrpAutoExpMeterCb>([default], PreviewBufferKind.Constant, mutable: true);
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
                _device.TagTextureCategory(history.Texture, GpuMemoryCategory.TemporalHistoryBuffers);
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
            bool isCurveMapping = exp.Mode == Scene3DHdrpExposureMode.CurveMapping;
            var curveTex = EnsureHdrpAutoExposureCurveTexture(
                isCurveMapping ? exp.CurveMap : null,
                isCurveMapping ? exp.LimitMinCurveMap : null,
                isCurveMapping ? exp.LimitMaxCurveMap : null,
                out int curveCount,
                out int minCurveCount,
                out int maxCurveCount);

            var resolveCb = new HdrpAutoExpResolveCurveCb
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
                    MathF.Max(0f, exp.AdaptationSpeedLightToDark)),
                CurveParams = new Vec4(
                    curveCount,
                    minCurveCount,
                    maxCurveCount,
                    isCurveMapping ? 1f : 0f)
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

            // GPU-only copy so next frame's pre-exposure begins already converged (0 CPU readbacks, 0 stalls).
            _device.CopySubresource(dstState, 0, 0, _hdrpExposureTexture, 0, 0);
            _hdrpExposureLastValue = float.NaN;
            frameCtx.HdrpAutoExposureStateTex = dstState;

            bool lightingChanged = history.Valid
                && (history.LastMainLightDir != frameCtx.MainLightDirLH
                    || history.LastMainLightColor != frameCtx.MainLightColorLinear
                    || history.LastCompensation != exp.Compensation
                    || history.LastLimitMin != exp.LimitMin
                    || history.LastLimitMax != exp.LimitMax);
            if (lightingChanged && !frameCtx.HdrpAutoExposureSnapImmediate)
            {
                history.ElapsedAdaptationTime = 0f;
            }

            history.Valid = true;
            history.Mode = exp.Mode;
            history.ElapsedAdaptationTime = frameCtx.HdrpAutoExposureSnapImmediate
                ? float.PositiveInfinity
                : history.ElapsedAdaptationTime + frameCtx.HdrpAutoExposureDeltaTime;
            history.Eye = frameCtx.Eye;
            history.LastMainLightDir = frameCtx.MainLightDirLH;
            history.LastMainLightColor = frameCtx.MainLightColorLinear;
            history.LastCompensation = exp.Compensation;
            history.LastLimitMin = exp.LimitMin;
            history.LastLimitMax = exp.LimitMax;
            history.Forward = NormalizeDirectionOrDefault(
                new Vec3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33),
                Vec3.UnitZ);
            _hdrpAutoExpLastTime = frameCtx.Time;
        }
    }
}
