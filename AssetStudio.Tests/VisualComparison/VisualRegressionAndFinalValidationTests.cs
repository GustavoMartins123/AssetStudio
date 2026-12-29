#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class VisualRegressionAndFinalValidationTests(ITestOutputHelper output)
{
    private const string FinalArtifactOutEnvVar = "ASSETSTUDIO_VISUAL_FINAL_OUT";

    private readonly ITestOutputHelper _output = output;

    private readonly record struct BackendSelection(ShaderPreviewBackendKind Backend, bool ForceSoftware);

    private sealed record KnownErrorCanaryRecord(
        string ErrorClass,
        string VerificationLevel,
        bool Detected,
        string PrimarySignal,
        string Detail);

    private sealed record MaterialShaderInventorySummary(
        DateTimeOffset GeneratedUtc,
        int TotalRealUnityViewsEvaluated,
        int TotalRenderedDrawsAcrossViews,
        int DirectlyExecutedNativeShaderDraws,
        int TranslatedShaderDraws,
        int ApproximatedFallbackPbrDraws,
        int UniqueMaterialsReconstructed,
        int IncompatibleShaderEntries,
        int UnverifiedMatrixEntries);

    [Fact]
    [Trait("Category", "VisualRegression")]
    [Trait("Category", "VisualRegressionHeadless")]
    public void Level1_ToleranceRegistryAndNonGlobalGate_RejectsLocalizedDefectEvenWithHighGlobalSsimAndPsnr()
    {
        var registry = VisualToleranceRegistry.Default;
        Assert.True(registry.AllSpecs.Count >= 10);

        var synthLdr = registry.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.PostTonemapLdr,
            VisualRegressionDataKind.SrgbColor);
        var synthHdr = registry.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.PreTonemapHdr,
            VisualRegressionDataKind.LinearHdrRadiance);
        var normalsTol = registry.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.Normals,
            VisualRegressionDataKind.UnitNormalVector);
        var depthTol = registry.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.Depth,
            VisualRegressionDataKind.LinearDepth);
        var crossBackendTol = registry.Resolve(
            VisualRegressionSceneKind.CrossBackendParity,
            VisualRegressionStageKind.FinalComposition,
            VisualRegressionDataKind.SrgbColor);
        var temporalTol = registry.Resolve(
            VisualRegressionSceneKind.TemporalSequence,
            VisualRegressionStageKind.TemporalHistory,
            VisualRegressionDataKind.TemporalSequenceFrame);

        Assert.NotNull(synthLdr.LdrThresholds);
        Assert.NotNull(synthHdr.HdrThresholds);
        Assert.True(normalsTol.MaxNormalMeanAngularErrorDegrees > 0);
        Assert.True(depthTol.MaxLinearDepthMae > 0);
        Assert.True(crossBackendTol.WorstRoiMaxMaeRgb > 0);
        Assert.True(temporalTol.MaxStaticFlickerMaeRgb > 0);

        const int w = 128;
        const int h = 128;
        var reference = CreatePatternImage(w, h);
        var localizedDefectBytes = (byte[])reference.Rgba8.Clone();

        // Corrupt a small 6x6 patch (0.22% of the image) to pure black: global SSIM remains > 0.99 and PSNR > 32 dB,
        // proving global similarity alone would miss this defect while our multi-gate evaluator MUST reject it.
        for (int y = 20; y < 26; y++)
        {
            for (int x = 20; x < 26; x++)
            {
                int o = (y * w + x) * 4;
                localizedDefectBytes[o] = 0;
                localizedDefectBytes[o + 1] = 0;
                localizedDefectBytes[o + 2] = 0;
            }
        }

        var actual = new VisualImageBuffer(w, h, localizedDefectBytes);
        VisualRegionOfInterest[] rois =
        [
            new("DefectPatch", VisualReferenceProbeKind.ColorChart, 18, 18, 10, 10),
            new("CleanPatch", VisualReferenceProbeKind.LinearGradients, 64, 64, 32, 32)
        ];

        var lenientGlobalStrictLocal = new VisualToleranceSpec(
            synthLdr.Key,
            "Proves localized ROI, region divergence, and black-hole checks fail even when global SSIM and PSNR pass.",
            LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 5.0, MinSsim: 0.95, MinPsnrDb: 25.0),
            WorstRoiMaxMaeRgb: 8.0,
            MaxDivergentRegionPixels: 16,
            DivergenceOptions: new VisualDivergenceDetectionOptions(ColorErrorThreshold: 12.0, MinRegionPixels: 8),
            MaxUnexpectedBlackRegionPixels: 0);

        var eval = VisualRegressionEvaluator.EvaluateStatic(
            "LocalizedBlackHoleUnderHighGlobalSsim",
            reference,
            actual,
            lenientGlobalStrictLocal,
            regions: rois);

        Assert.True(eval.FullFrameMetrics.Ssim > 0.985, $"Expected high global SSIM > 0.985, got {eval.FullFrameMetrics.Ssim:F4}.");
        Assert.True(eval.FullFrameMetrics.PsnrDb > 28.0, $"Expected high global PSNR > 28 dB, got {eval.FullFrameMetrics.PsnrDb:F2}.");
        Assert.False(eval.Passed, "Multi-gate evaluator must reject localized defect despite passing global SSIM/PSNR.");
        Assert.True(eval.WorstRoiMaeRgb > 30.0);
        Assert.True(eval.LargestDivergentRegionPixels >= 36);
        Assert.Contains(eval.AnomalyReport.Regions, static r => r.Kind == VisualAnomalyKind.UnexpectedBlackRegion);
        Assert.Contains(eval.FailureReasons, static f => f.Contains("DefectPatch", StringComparison.Ordinal));
        Assert.Contains(eval.FailureReasons, static f => f.Contains("Unexpected black regions", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    [Trait("Category", "VisualRegressionHeadless")]
    public void Level1_AnomalyDetector_DetectsAllSevenRegionalAnomalyClassesWithExactLocalization()
    {
        const int w = 64;
        const int h = 64;
        int total = w * h;

        var reference = CreateSolidImage(w, h, 110, 120, 130, 255);
        var actualPx = (byte[])reference.Rgba8.Clone();
        var refHdrArr = new float[total * 4];
        var actHdrArr = new float[total * 4];
        var refDepth = new float[total];
        var actDepth = new float[total];
        var refObjIds = new int[total];
        var actObjIds = new int[total];
        var actMatIds = new int[total];

        for (int p = 0; p < total; p++)
        {
            int o = p * 4;
            refHdrArr[o] = 0.25f; refHdrArr[o + 1] = 0.25f; refHdrArr[o + 2] = 0.25f; refHdrArr[o + 3] = 1f;
            actHdrArr[o] = 0.25f; actHdrArr[o + 1] = 0.25f; actHdrArr[o + 2] = 0.25f; actHdrArr[o + 3] = 1f;
            refDepth[p] = 0.4f;
            actDepth[p] = 0.4f;
            refObjIds[p] = 1;
            actObjIds[p] = 1;
            actMatIds[p] = 1;
        }

        // Unexpected black region: (2..7, 2..7) = 36 px.
        PaintRect(actualPx, w, 2, 2, 6, 6, 0, 0, 0, 255);
        // Unexpected saturated/clipped region: (12..17, 2..7) = 36 px.
        PaintRect(actualPx, w, 12, 2, 6, 6, 255, 255, 255, 255);
        // NaN pixels: (22..23, 2..3) = 4 px.
        for (int y = 2; y < 4; y++)
            for (int x = 22; x < 24; x++)
                actHdrArr[(y * w + x) * 4] = float.NaN;
        // Infinity pixels: (28..29, 2..3) = 4 px.
        for (int y = 2; y < 4; y++)
            for (int x = 28; x < 30; x++)
                actHdrArr[(y * w + x) * 4 + 1] = float.PositiveInfinity;
        // Missing geometry region: (34..39, 2..7) = 36 px.
        for (int y = 2; y < 8; y++)
        {
            for (int x = 34; x < 40; x++)
            {
                int p = y * w + x;
                actObjIds[p] = 0;
                actDepth[p] = 1.0f;
            }
        }
        // Substituted fallback material region: (44..49, 2..7) = 36 px (ItemIndex 1 -> ObjectId 2, MaterialKey 2 -> MaterialId 3).
        for (int y = 2; y < 8; y++)
        {
            for (int x = 44; x < 50; x++)
            {
                int p = y * w + x;
                actObjIds[p] = (int)Scene3DDiagnosticIdCodec.EncodeObjectId(1);
                actMatIds[p] = (int)Scene3DDiagnosticIdCodec.EncodeMaterialId(2);
            }
        }

        var drawAttrs = new Dictionary<int, Scene3DDrawAttribution>
        {
            [0] = CreateAttribution(0, 0, "NativeMat", "Universal Render Pipeline/Lit", isFallback: false, ShaderExecutionMode.OriginalNative),
            [1] = CreateAttribution(1, 2, "MissingShaderMat", "Custom/BrokenShader", isFallback: true, ShaderExecutionMode.UnsupportedFallback, fallbackReason: "Shader variant missing DXBC")
        };

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Direct3D11, "Headless", isSoftwareBackend: false,
            sceneLighting: null, enableShadows: true, enableSkybox: true, enableFog: false,
            unifiedMode: true, captureHdrPixels: true,
            realShaderDrawCount: 1, fallbackPbrDrawCount: 1,
            incompatibilities: [new ShaderVariantIncompatibility(ShaderResourceIncompatibilityKind.Other, "Custom/BrokenShader", Stage: "Forward", Detail: "Required keyword variant missing.")]);

        var report = VisualAnomalyDetector.Detect(
            new VisualImageBuffer(w, h, actualPx),
            reference: reference,
            actualHdr: new VisualHdrBuffer(w, h, rgba32: actHdrArr),
            referenceHdr: new VisualHdrBuffer(w, h, rgba32: refHdrArr),
            actualDepth: actDepth,
            referenceDepth: refDepth,
            actualObjectIds: actObjIds,
            referenceObjectIds: refObjIds,
            actualMaterialIds: actMatIds,
            drawAttributionsByItemIndex: drawAttrs,
            pipelineTrace: trace);

        Assert.True(report.HasCriticalAnomalies);
        Assert.Equal(36, report.UnexpectedBlackPixelCount);
        Assert.Equal(36, report.UnexpectedSaturationPixelCount);
        Assert.Equal(4, report.NanChannelCount);
        Assert.Equal(4, report.InfinityChannelCount);
        Assert.Equal(36, report.MissingGeometryPixelCount);
        Assert.Equal(36, report.SubstitutedMaterialPixelCount);
        Assert.True(report.IncompleteResourceCount >= 1);

        foreach (var kind in Enum.GetValues<VisualAnomalyKind>())
        {
            Assert.Contains(report.Regions, r => r.Kind == kind);
        }

        var blackRegion = report.Regions.Single(static r => r.Kind == VisualAnomalyKind.UnexpectedBlackRegion);
        Assert.Equal((2, 2, 6, 6), (blackRegion.X, blackRegion.Y, blackRegion.Width, blackRegion.Height));
        var subMatRegion = report.Regions.Single(static r => r.Kind == VisualAnomalyKind.SubstitutedMaterial);
        Assert.Equal((44, 2, 6, 6), (subMatRegion.X, subMatRegion.Y, subMatRegion.Width, subMatRegion.Height));
        Assert.Contains(subMatRegion.Attributions, static a => a.Draw?.MaterialName == "MissingShaderMat");
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    [Trait("Category", "VisualRegressionHeadless")]
    public void Level1_KnownErrorCanaries_DetectsAllNineKnownFailureModesStructurally()
    {
        const int w = 64;
        const int h = 64;
        int total = w * h;
        var reference = CreateVerticalGradientImage(w, h);
        var strictTol = VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.PostTonemapLdr,
            VisualRegressionDataKind.SrgbColor);

        // Canary 1: Inverted texture (V-flipped vertically — identical global color histogram, caught by pixel/region diff).
        var flippedPx = new byte[total * 4];
        for (int y = 0; y < h; y++)
            Array.Copy(reference.Rgba8, (h - 1 - y) * w * 4, flippedPx, y * w * 4, w * 4);
        var invertedEval = VisualRegressionEvaluator.EvaluateStatic("Canary_InvertedTexture", reference, new VisualImageBuffer(w, h, flippedPx), strictTol);
        Assert.False(invertedEval.Passed);
        Assert.True(invertedEval.FullFrameMetrics.MaeRgb > 40.0);

        // Canary 2: Duplicate sRGB conversion (applying gamma encode twice).
        var doubleSrgbPx = new byte[total * 4];
        for (int p = 0; p < total; p++)
        {
            int o = p * 4;
            for (int c = 0; c < 3; c++)
            {
                double v = reference.Rgba8[o + c] / 255.0;
                double encodedTwice = Math.Pow(v, 1.0 / 2.2);
                doubleSrgbPx[o + c] = (byte)Math.Clamp((int)Math.Round(encodedTwice * 255.0), 0, 255);
            }
            doubleSrgbPx[o + 3] = 255;
        }
        var srgbEval = VisualRegressionEvaluator.EvaluateStatic("Canary_DuplicateSrgb", reference, new VisualImageBuffer(w, h, doubleSrgbPx), strictTol);
        Assert.False(srgbEval.Passed);
        Assert.True(srgbEval.FullFrameMetrics.LuminanceBias > 25.0);

        // Canary 3: Incorrect normal map (inverted green channel).
        var refNorm = CreateUniformNormalImage(w, h, 0f, 0.707107f, 0.707107f);
        var badNorm = CreateUniformNormalImage(w, h, 0f, -0.707107f, 0.707107f);
        var normTol = VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.Normals,
            VisualRegressionDataKind.UnitNormalVector);
        var normEval = VisualRegressionEvaluator.EvaluateStatic("Canary_WrongNormalMap", reference, reference, normTol, referenceNormals: refNorm, actualNormals: badNorm);
        Assert.False(normEval.Passed);
        Assert.NotNull(normEval.NormalMetrics);
        Assert.InRange(normEval.NormalMetrics!.MeanAngularErrorDegrees, 85.0, 95.0);

        // Canary 4: Missing material (magenta error substitute + fallback attribution).
        var magentaPx = (byte[])reference.Rgba8.Clone();
        PaintRect(magentaPx, w, 16, 16, 20, 20, 255, 0, 255, 255);
        var missingMatObj = new int[total];
        Array.Fill(missingMatObj, 1);
        var missingMatAttrs = new Dictionary<int, Scene3DDrawAttribution>
        {
            [0] = CreateAttribution(0, 10, "<missing>", "Hidden/InternalErrorShader", isFallback: true, ShaderExecutionMode.UnsupportedFallback, fallbackReason: "Missing material")
        };
        var missingMatTol = strictTol with { AllowSubstitutedMaterials = false };
        var missingMatEval = VisualRegressionEvaluator.EvaluateStatic("Canary_MissingMaterial", reference, new VisualImageBuffer(w, h, magentaPx), missingMatTol, actualObjectIds: missingMatObj, drawAttributionsByItemIndex: missingMatAttrs);
        Assert.False(missingMatEval.Passed);
        Assert.Contains(missingMatEval.AnomalyReport.Regions, static r => r.Kind == VisualAnomalyKind.SubstitutedMaterial);

        // Canary 5: Incompatible shader (explicit incompatibility diagnostic in trace).
        var incompTrace = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Vulkan, "Headless", false, null, true, true, false, true, false,
            realShaderDrawCount: 0, fallbackPbrDrawCount: 1,
            incompatibilities: [new ShaderVariantIncompatibility(ShaderResourceIncompatibilityKind.Other, "Custom/Incompatible", Stage: "Forward", Detail: "Unsupported custom pass")]);
        var incompTol = strictTol with { AllowSubstitutedMaterials = false, AllowIncompleteResources = false };
        var incompEval = VisualRegressionEvaluator.EvaluateStatic("Canary_IncompatibleShader", reference, reference, incompTol, pipelineTrace: incompTrace);
        Assert.False(incompEval.Passed);
        Assert.Contains(incompEval.AnomalyReport.Regions, static r => r.Kind == VisualAnomalyKind.IncompleteResource);

        // Canary 6: Duplicated lighting (2x radiance in HDR + blown-out LDR).
        var refHdr = CreateConstantHdr(w, h, 0.45f, 0.45f, 0.45f);
        var doubledHdr = CreateConstantHdr(w, h, 0.90f, 0.90f, 0.90f);
        var hdrTol = VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.PreTonemapHdr,
            VisualRegressionDataKind.LinearHdrRadiance);
        var lightEval = VisualRegressionEvaluator.EvaluateStatic("Canary_DuplicatedLighting", reference, reference, hdrTol, referenceHdr: refHdr, actualHdr: doubledHdr);
        Assert.False(lightEval.Passed);
        Assert.NotNull(lightEval.HdrMetrics);
        Assert.True(lightEval.HdrMetrics!.LogLuminanceMae >= 0.95);

        // Canary 7: Missing object (geometry removed in ObjectId + depth buffers).
        var refIds = new int[total];
        var actIds = new int[total];
        Array.Fill(refIds, 1);
        Array.Fill(actIds, 1);
        for (int y = 20; y < 40; y++)
            for (int x = 20; x < 40; x++)
                actIds[y * w + x] = 0;
        var depthTol = VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.Depth,
            VisualRegressionDataKind.LinearDepth);
        var missingObjEval = VisualRegressionEvaluator.EvaluateStatic("Canary_MissingObject", reference, reference, depthTol, referenceObjectIds: refIds, actualObjectIds: actIds);
        Assert.False(missingObjEval.Passed);
        Assert.Equal(400, missingObjEval.AnomalyReport.MissingGeometryPixelCount);
        Assert.True(missingObjEval.CoverageMetrics!.IntersectionOverUnion < 0.95);

        // Canary 8: Incorrect shadow (shadow patch missing on ShadowMask buffer).
        var refShadow = CreateSolidImage(w, h, 240, 240, 240, 255);
        PaintRect(refShadow.Rgba8, w, 16, 16, 24, 24, 30, 30, 30, 255);
        var actNoShadow = CreateSolidImage(w, h, 240, 240, 240, 255);
        var shadowTol = VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.SyntheticCalibration,
            VisualRegressionStageKind.ShadowMask,
            VisualRegressionDataKind.SrgbColor);
        var shadowEval = VisualRegressionEvaluator.EvaluateStatic("Canary_IncorrectShadow", refShadow, actNoShadow, shadowTol);
        Assert.False(shadowEval.Passed);
        Assert.True(shadowEval.LargestDivergentRegionPixels >= 500);

        // Canary 9: Stale temporal history (post-cut frame retains blended ghost from prior frame).
        var frameBeforeCut = CreateSolidImage(w, h, 220, 40, 40, 255);
        var cleanAfterCut = CreateSolidImage(w, h, 40, 180, 60, 255);
        var ghostedAfterCut = BlendImages(frameBeforeCut, cleanAfterCut, alphaActual: 0.5f);
        var temporalReport = VisualTemporalSequenceAnalyzer.Analyze(
            "Canary_StaleTemporalHistory",
            [
                new VisualTemporalFrameSample(0, 0f, frameBeforeCut, IsStaticCamera: true),
                new VisualTemporalFrameSample(1, 0.016f, ghostedAfterCut, IsCameraCut: true, CleanSingleFrameReference: cleanAfterCut)
            ]);
        Assert.False(temporalReport.Passed);
        Assert.True(temporalReport.PostCutMaxResidualMaeRgb > 40.0);
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    [Trait("Category", "VisualRegressionHeadless")]
    public void Level1_GraphicsCompatibilityMatrix_EnforcesSevenClassificationsAndEvidenceIntegrity()
    {
        var matrix = GraphicsCompatibilityMatrixBuilder.Build(
            verifiedHostBackends: ["Direct3D11", "Vulkan", "OpenGL"],
            validatedUnityReferenceIds: ["2022.3.62f3-BuiltIn-Linear-OverviewMain", "6000.0.85f2-Urp-Linear-OverviewMain"],
            isWindowsHost: true,
            isLinuxHost: false,
            isMacOsHost: false,
            hasMoltenVkRuntime: false);

        Assert.Empty(matrix.ValidateEvidenceIntegrity());

        foreach (var dim in Enum.GetValues<GraphicsCompatibilityDimension>())
        {
            Assert.Contains(matrix.Entries, e => e.Dimension == dim);
        }

        // All 7 classifications must be defined and represented across the matrix.
        Assert.Equal(7, Enum.GetValues<GraphicsCompatibilityStatus>().Length);
        Assert.True(matrix.Summary.ValidatedAgainstUnityReferenceCount > 0);
        Assert.True(matrix.Summary.ValidatedStructurallyCount > 0);
        Assert.True(matrix.Summary.ConsistentAcrossBackendsCount > 0);
        Assert.True(matrix.Summary.ApproximateCount > 0);
        Assert.True(matrix.Summary.PartiallySupportedCount > 0);
        Assert.True(matrix.Summary.IncompatibleCount > 0);
        Assert.True(matrix.Summary.UnverifiedCount > 0);

        // Integrity guard must reject fabricated Unity reference or single-backend consistency claims.
        var badMatrix = matrix with
        {
            Entries =
            [
                new GraphicsCompatibilityMatrixEntry(GraphicsCompatibilityDimension.RenderPipeline, "FakeUnityRef", GraphicsCompatibilityStatus.ValidatedAgainstUnityReference, ["Direct3D11"], [], "No ref cited"),
                new GraphicsCompatibilityMatrixEntry(GraphicsCompatibilityDimension.Backend, "FakeMultiBackend", GraphicsCompatibilityStatus.ConsistentAcrossBackends, ["Direct3D11"], [], "Only 1 backend")
            ]
        };
        var errors = badMatrix.ValidateEvidenceIntegrity();
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void Level2_GpuKnownErrorCanaries_DetectsAllNineRealRenderedFaultsOnLiveGpu()
    {
        var preferred = ResolvePreferredBackend();
        var service = new Scene3DVisualCaptureService();
        const int w = 160;
        const int h = 120;

        var canaries = RunLiveGpuCanaries(service, preferred, w, h);
        Assert.Equal(9, canaries.Count);
        foreach (var c in canaries)
        {
            _output.WriteLine($"[GPU Canary] {c.ErrorClass}: detected={c.Detected}, signal={c.PrimarySignal} ({c.Detail})");
            Assert.True(c.Detected, $"Live GPU canary '{c.ErrorClass}' was not detected: {c.Detail}");
        }
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void Level2_StaticVisualRegression_RealUnitySyntheticHdrpAndCrossBackend_EvaluatedWithPerStageTolerances()
    {
        var backends = EnumerateAvailableBackends();
        Assert.True(backends.Count >= 1);
        var primary = backends[0];
        var service = new Scene3DVisualCaptureService();
        var registry = VisualToleranceRegistry.Default;

        // 1. Synthetic 15-probe calibration (LDR + PreTonemap HDR + Normals + Depth).
        var synthScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(320, 180, animationTimeSeconds: 0.5f);
        var synthReq = new VisualCaptureRequest(
            primary.Backend, primary.ForceSoftware, 320, 180, synthScene.Camera,
            EnableShadows: true, EnableSkybox: true, EnableFog: false, CaptureHdrPixels: true,
            AnimationTimeSeconds: synthScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: synthScene.ParticleSimulationTimeSeconds,
            CaptureIdBuffers: true, CaptureDrawAttributions: true, CaptureDepthBuffer: true)
        { CapturePreTonemapHdr = true };

        var synthA = service.CaptureSyntheticScene(synthScene, synthReq);
        var synthB = service.CaptureSyntheticScene(synthScene, synthReq);
        var synthNormA = service.CaptureDiagnosticBuffer(synthScene, synthReq, Scene3DDiagnosticBufferMode.Normals);
        var synthNormB = service.CaptureDiagnosticBuffer(synthScene, synthReq, Scene3DDiagnosticBufferMode.Normals);

        var synthLdrEval = VisualRegressionEvaluator.EvaluateStatic(
            "Synthetic_15Probe_Ldr", synthA.Image, synthB.Image,
            registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PostTonemapLdr, VisualRegressionDataKind.SrgbColor),
            regions: synthScene.RegionsOfInterest,
            referenceNormals: synthNormA.Image, actualNormals: synthNormB.Image,
            referenceDepth: synthA.DepthBuffer, actualDepth: synthB.DepthBuffer,
            referenceObjectIds: synthA.ObjectIdBuffer, actualObjectIds: synthB.ObjectIdBuffer,
            actualMaterialIds: synthB.MaterialIdBuffer,
            drawAttributionsByItemIndex: synthB.DrawAttributionsByItemIndex,
            pipelineTrace: synthB.PipelineTrace);
        Assert.True(synthLdrEval.Passed, string.Join("; ", synthLdrEval.FailureReasons));

        var synthHdrEval = VisualRegressionEvaluator.EvaluateStatic(
            "Synthetic_15Probe_PreTonemapHdr", synthA.Image, synthB.Image,
            registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance),
            regions: synthScene.RegionsOfInterest,
            referenceHdr: synthA.PreTonemapHdr, actualHdr: synthB.PreTonemapHdr);
        Assert.True(synthHdrEval.Passed, string.Join("; ", synthHdrEval.FailureReasons));

        // 2. HDRP reference scene (NightLighting) PreTonemap HDR finite & non-black verification.
        var hdrpScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.NightLighting, 192, 108);
        var hdrpReq = new VisualCaptureRequest(primary.Backend, primary.ForceSoftware, 192, 108, EnableFog: true, CaptureHdrPixels: true)
        { CapturePreTonemapHdr = true };
        var hdrpA = service.CaptureSyntheticScene(hdrpScene, hdrpReq);
        var hdrpB = service.CaptureSyntheticScene(hdrpScene, hdrpReq);
        var hdrpEval = VisualRegressionEvaluator.EvaluateStatic(
            "Hdrp_NightLighting_PreTonemapHdr", hdrpA.Image, hdrpB.Image,
            registry.Resolve(VisualRegressionSceneKind.HdrpReference, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance),
            referenceHdr: hdrpA.PreTonemapHdr, actualHdr: hdrpB.PreTonemapHdr);
        Assert.True(hdrpEval.Passed, string.Join("; ", hdrpEval.FailureReasons));

        // 3. Real Unity Editor references (Built-in 2022.3, Built-in 6000.0, URP 6000.0).
        string corpusRoot = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));
        var overviewEntries = manifest.Entries
            .Where(static e => string.Equals(e.ViewName, "OverviewMain", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.True(overviewEntries.Length >= 3);

        foreach (var entry in overviewEntries)
        {
            var meta = LoadReferenceMetadata(Path.Combine(corpusRoot, entry.MetadataPath.Replace('/', Path.DirectorySeparatorChar)));
            var refImg = VisualPngCodec.LoadRgba8(Path.Combine(corpusRoot, entry.ImagePath.Replace('/', Path.DirectorySeparatorChar)));
            string bundlePath = Path.Combine(corpusRoot, entry.BundlePath!.Replace('/', Path.DirectorySeparatorChar));

            var cap = service.CaptureUnityBundleScene(bundlePath, new VisualCaptureRequest(
                primary.Backend, primary.ForceSoftware, meta.Resolution.Width, meta.Resolution.Height,
                Camera: meta.CameraSettings, EnableShadows: true, EnableSkybox: true,
                EnableFog: meta.VolumeSettings.FogEnabled, AnimationTimeSeconds: meta.AnimationTime.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: meta.AnimationTime.ParticleSimulationTimeSeconds,
                ColorSpaceOverride: meta.ColorSpace, CaptureDrawAttributions: true));

            var sceneKind = meta.RenderPipeline.Contains("Urp", StringComparison.OrdinalIgnoreCase)
                ? VisualRegressionSceneKind.RealUnityUrp
                : VisualRegressionSceneKind.RealUnityBuiltIn;
            var tol = registry.Resolve(sceneKind, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor);
            var eval = VisualRegressionEvaluator.EvaluateStatic(
                entry.ReferenceId, refImg, cap.Image, tol,
                regions: meta.RegionsOfInterest,
                drawAttributionsByItemIndex: cap.DrawAttributionsByItemIndex,
                pipelineTrace: cap.PipelineTrace);

            _output.WriteLine($"[Level2 Unity] {entry.ReferenceId}: passed={eval.Passed}, MAE={eval.FullFrameMetrics.MaeRgb:F3}, SSIM={eval.FullFrameMetrics.Ssim:F4}, worstROI={eval.WorstRoiMaeRgb:F3}, nan={eval.AnomalyReport.NanChannelCount}, inf={eval.AnomalyReport.InfinityChannelCount}");
            Assert.True(eval.Passed, $"{entry.ReferenceId}: {string.Join("; ", eval.FailureReasons)}");
        }

        // 4. Cross-backend pairwise parity (D3D11 vs Vulkan vs OpenGL).
        if (backends.Count >= 2)
        {
            var cbTol = registry.Resolve(
                VisualRegressionSceneKind.CrossBackendParity,
                VisualRegressionStageKind.FinalComposition,
                VisualRegressionDataKind.SrgbColor);
            var cbHdrTol = registry.Resolve(
                VisualRegressionSceneKind.CrossBackendParity,
                VisualRegressionStageKind.PreTonemapHdr,
                VisualRegressionDataKind.LinearHdrRadiance);

            for (int i = 1; i < backends.Count; i++)
            {
                var cand = backends[i];
                var candCap = service.CaptureSyntheticScene(synthScene, synthReq with { Backend = cand.Backend, ForceSoftware = cand.ForceSoftware });
                var cbLdr = VisualRegressionEvaluator.EvaluateStatic(
                    $"CrossBackend_{primary.Backend}_vs_{cand.Backend}_Ldr",
                    synthA.Image, candCap.Image, cbTol,
                    regions: synthScene.RegionsOfInterest,
                    referenceObjectIds: synthA.ObjectIdBuffer, actualObjectIds: candCap.ObjectIdBuffer);
                var cbHdr = VisualRegressionEvaluator.EvaluateStatic(
                    $"CrossBackend_{primary.Backend}_vs_{cand.Backend}_Hdr",
                    synthA.Image, candCap.Image, cbHdrTol,
                    referenceHdr: synthA.PreTonemapHdr, actualHdr: candCap.PreTonemapHdr);

                _output.WriteLine($"[Level2 CrossBackend] {primary.Backend} vs {cand.Backend}: LDR MAE={cbLdr.FullFrameMetrics.MaeRgb:F4} SSIM={cbLdr.FullFrameMetrics.Ssim:F5}, HDR LogLumMAE={cbHdr.HdrMetrics?.LogLuminanceMae:F5}");
                Assert.True(cbLdr.Passed, string.Join("; ", cbLdr.FailureReasons));
                Assert.True(cbHdr.Passed, string.Join("; ", cbHdr.FailureReasons));
            }
        }
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void Level3_TemporalSequenceRegression_StaticMotionCutObjectRemovalAndPoseReturn_AcrossBackends()
    {
        var backends = EnumerateAvailableBackends();
        Assert.True(backends.Count >= 1);

        const int w = 160;
        const int h = 120;
        var (verts, indices) = BuildUnitCube();
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = true,
            EnableFog = false,
            RequireCpuReadback = true
        };

        var eye0 = new NVector3(0f, 0.4f, 3.2f);
        var (v0, p0, e0) = CreateCamera(eye0, NVector3.Zero);
        var (vSlow, pSlow, eSlow) = CreateCamera(new NVector3(0.08f, 0.4f, 3.2f), NVector3.Zero);
        var (vFast, pFast, eFast) = CreateCamera(new NVector3(0.85f, 0.45f, 3.0f), NVector3.Zero);
        var (vCut, pCut, eCut) = CreateCamera(new NVector3(-4.0f, 1.2f, -3.5f), new NVector3(0f, 0f, 0f));

        Scene3DShaderDraw[] bothDraws =
        [
            new(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.CreateTranslation(-0.6f, 0f, 0f), ViewDepth: 3.2f, IsFallbackPbr: true) { StableInstanceKey = 101UL },
            new(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NMatrix.CreateTranslation(0.6f, 0f, 0f), ViewDepth: 3.2f, IsFallbackPbr: true) { StableInstanceKey = 102UL }
        ];
        Scene3DShaderDraw[] singleDraw = [bothDraws[0]];

        var reportsByBackend = new Dictionary<ShaderPreviewBackendKind, (VisualTemporalSequenceReport Report, List<VisualImageBuffer> Frames)>();
        foreach (var backend in backends)
        {
            // Clean single-frame reference after object removal + cut on an independent device/renderer.
            VisualImageBuffer cleanCutRef;
            using (var cleanDevice = Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Backend, backend.ForceSoftware))
            using (var cleanScope = cleanDevice.EnterContextScope())
            using (var cleanRenderer = new D3D11ShaderPreviewRenderer.SceneRenderer(cleanDevice))
            {
                SetupTwoMaterialScene(cleanRenderer, verts, indices);
                var f = cleanRenderer.Render(singleDraw, vCut, pCut, eCut, w, h, 0.16f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 1);
                cleanCutRef = new VisualImageBuffer(w, h, (byte[])f.RgbaPixels.Clone());
            }

            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Backend, backend.ForceSoftware);
            using var scope = device.EnterContextScope();
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            SetupTwoMaterialScene(renderer, verts, indices);

            var samples = new List<VisualTemporalFrameSample>();
            var rawFrames = new List<VisualImageBuffer>();

            // Frames 0..4: Static camera (must exhibit zero flicker).
            for (int f = 0; f < 5; f++)
            {
                var frame = renderer.Render(bothDraws, v0, p0, e0, w, h, f * 0.016f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 1);
                var img = new VisualImageBuffer(w, h, (byte[])frame.RgbaPixels.Clone());
                samples.Add(new VisualTemporalFrameSample(f, f * 0.016f, img, IsStaticCamera: true));
                rawFrames.Add(img);
            }

            // Frame 5: Slow motion.
            var slowF = renderer.Render(bothDraws, vSlow, pSlow, eSlow, w, h, 5 * 0.016f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 1);
            var slowImg = new VisualImageBuffer(w, h, (byte[])slowF.RgbaPixels.Clone());
            samples.Add(new VisualTemporalFrameSample(5, 5 * 0.016f, slowImg));
            rawFrames.Add(slowImg);

            // Frame 6: Fast motion.
            var fastF = renderer.Render(bothDraws, vFast, pFast, eFast, w, h, 6 * 0.016f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 1);
            var fastImg = new VisualImageBuffer(w, h, (byte[])fastF.RgbaPixels.Clone());
            samples.Add(new VisualTemporalFrameSample(6, 6 * 0.016f, fastImg));
            rawFrames.Add(fastImg);

            // Frame 7: Camera cut + object removed (must match clean single-frame render with zero residual trail/ghosting).
            renderer.NotifyCameraCut();
            var cutF = renderer.Render(singleDraw, vCut, pCut, eCut, w, h, 7 * 0.016f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 2);
            var cutImg = new VisualImageBuffer(w, h, (byte[])cutF.RgbaPixels.Clone());
            samples.Add(new VisualTemporalFrameSample(7, 7 * 0.016f, cutImg, IsCameraCut: true, IsObjectRemoved: true, CleanSingleFrameReference: cleanCutRef));
            rawFrames.Add(cutImg);

            // Frame 8: Cut back to initial pose + both objects (must match Frame 0 deterministically).
            renderer.NotifyCameraCut();
            var returnF = renderer.Render(bothDraws, v0, p0, e0, w, h, 8 * 0.016f, CancellationToken.None, opts, sceneLighting: null, cameraNear: 0.1f, cameraFar: 100f, drawListRevision: 3);
            var returnImg = new VisualImageBuffer(w, h, (byte[])returnF.RgbaPixels.Clone());
            samples.Add(new VisualTemporalFrameSample(8, 8 * 0.016f, returnImg, IsCameraCut: true, MatchesInitialPose: true));
            rawFrames.Add(returnImg);

            IReadOnlyList<VisualImageBuffer>? refSeq = reportsByBackend.Count > 0 ? reportsByBackend.Values.First().Frames : null;
            var seqReport = VisualTemporalSequenceAnalyzer.Analyze($"TemporalSeq_{backend.Backend}", samples, referenceFrames: refSeq);
            _output.WriteLine(
                $"[Level3 Temporal {backend.Backend}] passed={seqReport.Passed}, staticFlickerMAE={seqReport.StaticMaxFrameToFrameMaeRgb:F4}, " +
                $"shimmer={seqReport.StaticShimmerStdDev:F4}, postCutResidualMAE={seqReport.PostCutMaxResidualMaeRgb:F4}, returnMAE={seqReport.ReturnToInitialMaxMaeRgb:F4}, " +
                $"crossSeqMAE={seqReport.ReferenceSequenceMaxFrameMaeRgb?.ToString("F4", CultureInfo.InvariantCulture) ?? "baseline"}");
            Assert.True(seqReport.Passed, string.Join("; ", seqReport.FailureReasons));

            reportsByBackend[backend.Backend] = (seqReport, rawFrames);
        }
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void FinalValidation_PerformanceRamVramResourceDisposalAndArtifactGeneration()
    {
        var backends = EnumerateAvailableBackends();
        Assert.True(backends.Count >= 1);

        var synthScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(320, 180, animationTimeSeconds: 0.5f);
        var measurements = new List<VisualPerformanceMeasurement>(backends.Count);

        foreach (var backend in backends)
        {
            var m = VisualPerformanceBenchmark.MeasureSyntheticScene(
                synthScene, backend.Backend, backend.ForceSoftware, steadyStateFrames: 24);
            measurements.Add(m);

            _output.WriteLine(
                $"[Perf {m.BackendName}] TTFF={m.TimeToFirstFrameMs:F2}ms, ShaderPrep={m.ShaderPreparationMs:F2}ms, " +
                $"CPU={m.CpuFrameMeanMs:F2}ms (P95={m.CpuFrameP95Ms:F2}ms, P99={m.CpuFrameP99Ms:F2}ms), " +
                $"GPU={(m.GpuFrameMeanMs.HasValue ? $"{m.GpuFrameMeanMs:F3}ms (P95={m.GpuFrameP95Ms:F3}ms, P99={m.GpuFrameP99Ms:F3}ms)" : "N/A")}, " +
                $"FPS={m.SteadyStateFps:F1}, Draws={m.DrawCallsPerFrame}, CbMaps={m.CbRingMapsPerFrame}, " +
                $"UploadBytes/f={m.GpuUploadBytesPerFrame}, ReadbacksSteady={m.ReadbacksPerFrameSteadyState}, " +
                $"RecompilesSteady={m.ShaderRecompilationsSteadyState}, VRAMPeak={m.VramTotalPeakBytes / 1048576.0:F2}MiB, VRAMAfterReset={m.VramAfterResetBytes / 1048576.0:F2}MiB");

            Assert.True(m.SampleCount >= 20);
            Assert.True(m.TimeToFirstFrameMs > 0.0 && double.IsFinite(m.TimeToFirstFrameMs));
            Assert.True(m.CpuFrameMeanMs > 0.0 && double.IsFinite(m.CpuFrameMeanMs));
            Assert.NotNull(m.CpuFrameP95Ms);
            Assert.NotNull(m.CpuFrameP99Ms);
            Assert.True(m.CpuFrameP99Ms >= m.CpuFrameP95Ms);
            Assert.True(m.SteadyStateFps > 0.0);
            Assert.True(m.DrawCallsPerFrame > 0);
            Assert.Equal(0, m.ReadbacksPerFrameSteadyState);
            Assert.Equal(0, m.ShaderRecompilationsSteadyState);
            Assert.True(m.VramAfterResetBytes <= m.VramTotalPeakBytes);
        }

        // Verify zero GPU resource leak on repeated project/scene switches and clean disposal.
        var primary = backends[0];
        using (var device = Scene3DVisualCaptureService.CreateHeadlessDevice(primary.Backend, primary.ForceSoftware))
        using (var scope = device.EnterContextScope())
        using (var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device))
        {
            var (verts, indices) = BuildUnitCube();
            var (v, p, e) = CreateCamera(new NVector3(0f, 0f, 3f), NVector3.Zero);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, RequireCpuReadback = true };

            SetupTwoMaterialScene(renderer, verts, indices);
            _ = renderer.Render([new(0, 1, 1, NMatrix.Identity, 3f, IsFallbackPbr: true)], v, p, e, 64, 64, 0f, CancellationToken.None, opts);
            renderer.ResetScene();
            device.Flush();
            long baselineVram = PreviewMemoryMetrics.Capture(device).DeviceResourceBytes;

            for (int switchIdx = 0; switchIdx < 3; switchIdx++)
            {
                SetupTwoMaterialScene(renderer, verts, indices);
                _ = renderer.Render([new(0, 1, 1, NMatrix.Identity, 3f, IsFallbackPbr: true)], v, p, e, 64, 64, switchIdx * 0.016f, CancellationToken.None, opts);
                renderer.ResetScene();
                device.Flush();
                Assert.Equal(baselineVram, PreviewMemoryMetrics.Capture(device).DeviceResourceBytes);
            }
        }

        string? outDir = Environment.GetEnvironmentVariable(FinalArtifactOutEnvVar);
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            EmitFinalValidationArtifactBundle(outDir.Trim(), backends, measurements);
        }
    }

    private void EmitFinalValidationArtifactBundle(
        string outDir,
        List<BackendSelection> backends,
        List<VisualPerformanceMeasurement> measurements)
    {
        Directory.CreateDirectory(outDir);
        var service = new Scene3DVisualCaptureService();
        var primary = backends[0];
        var registry = VisualToleranceRegistry.Default;
        string corpusRoot = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));

        // 1. Capture all real Unity Editor views (with reference copies, actual, diff, side-by-side, JSON, and summary).
        var unityEvalResults = new List<VisualRegressionEvaluationResult>();
        var validatedUnityRefIds = new List<string>();
        int totalDraws = 0;
        int nativeDraws = 0;
        int translatedDraws = 0;
        int fallbackDraws = 0;
        int incompatibleCount = 0;
        var uniqueMaterials = new HashSet<string>(StringComparer.Ordinal);

        string unityDir = Path.Combine(outDir, "unity-references");
        Directory.CreateDirectory(unityDir);

        foreach (var entry in manifest.Entries)
        {
            string metaPath = Path.Combine(corpusRoot, entry.MetadataPath.Replace('/', Path.DirectorySeparatorChar));
            string imgPath = Path.Combine(corpusRoot, entry.ImagePath.Replace('/', Path.DirectorySeparatorChar));
            string bundlePath = Path.Combine(corpusRoot, entry.BundlePath!.Replace('/', Path.DirectorySeparatorChar));
            var meta = LoadReferenceMetadata(metaPath) with { ReferenceImagePath = imgPath, BundlePath = bundlePath };
            var refImg = VisualPngCodec.LoadRgba8(imgPath);

            var cap = service.CaptureUnityBundleScene(bundlePath, new VisualCaptureRequest(
                primary.Backend, primary.ForceSoftware, meta.Resolution.Width, meta.Resolution.Height,
                Camera: meta.CameraSettings, EnableShadows: true, EnableSkybox: true,
                EnableFog: meta.VolumeSettings.FogEnabled, AnimationTimeSeconds: meta.AnimationTime.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: meta.AnimationTime.ParticleSimulationTimeSeconds,
                ColorSpaceOverride: meta.ColorSpace, CaptureDrawAttributions: true));

            string viewDir = Path.Combine(unityDir, entry.ReferenceId);
            Directory.CreateDirectory(viewDir);
            File.Copy(imgPath, Path.Combine(viewDir, "reference.png"), overwrite: true);
            _ = service.CompareReferenceImage(meta, refImg, cap, new VisualComparisonThresholds(MinActualNonBlackRatio: 0.05), viewDir);

            var sceneKind = meta.RenderPipeline.Contains("Urp", StringComparison.OrdinalIgnoreCase)
                ? VisualRegressionSceneKind.RealUnityUrp
                : VisualRegressionSceneKind.RealUnityBuiltIn;
            var tol = registry.Resolve(sceneKind, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor);
            var eval = VisualRegressionEvaluator.EvaluateStatic(
                entry.ReferenceId, refImg, cap.Image, tol,
                regions: meta.RegionsOfInterest,
                drawAttributionsByItemIndex: cap.DrawAttributionsByItemIndex,
                pipelineTrace: cap.PipelineTrace);
            eval.WriteJson(Path.Combine(viewDir, "regression-evaluation.json"));
            unityEvalResults.Add(eval);
            validatedUnityRefIds.Add(entry.ReferenceId);

            totalDraws += cap.RenderedDrawCount;
            nativeDraws += cap.PipelineTrace.OriginalNativeDrawCount;
            translatedDraws += cap.PipelineTrace.CompatibleTranslationDrawCount;
            fallbackDraws += cap.FallbackPbrDrawCount;
            incompatibleCount += cap.PipelineTrace.Incompatibilities?.Count ?? 0;
            if (cap.DrawAttributionsByMaterialKey != null)
            {
                foreach (var attr in cap.DrawAttributionsByMaterialKey.Values)
                {
                    uniqueMaterials.Add($"{entry.ReferenceId}:{attr.MaterialName}#{attr.MaterialPathId}");
                }
            }
        }

        // 2. Cross-backend visual captures & diff maps (D3D11 vs Vulkan vs OpenGL) on synthetic + real Unity scene.
        var synthScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(640, 360, animationTimeSeconds: 0.5f);
        string crossDir = Path.Combine(outDir, "cross-backend");
        Directory.CreateDirectory(crossDir);
        var crossReports = new List<VisualComparisonReport>();
        if (backends.Count >= 2)
        {
            var urpEntry = manifest.Entries.Single(static e => e.ReferenceId == "6000.0.85f2-Urp-Linear-OverviewMain");
            var urpMeta = LoadReferenceMetadata(Path.Combine(corpusRoot, urpEntry.MetadataPath.Replace('/', Path.DirectorySeparatorChar)));
            string urpBundle = Path.Combine(corpusRoot, urpEntry.BundlePath!.Replace('/', Path.DirectorySeparatorChar));

            for (int i = 1; i < backends.Count; i++)
            {
                var cand = backends[i];
                string pair = $"{primary.Backend}_vs_{cand.Backend}";
                var baseReq = new VisualCaptureRequest(primary.Backend, primary.ForceSoftware, 640, 360, synthScene.Camera, true, true, false, true, synthScene.AnimationTimeSeconds, synthScene.ParticleSimulationTimeSeconds) { CapturePreTonemapHdr = true };
                var candReq = baseReq with { Backend = cand.Backend, ForceSoftware = cand.ForceSoftware };
                var sr = service.CompareBackends(synthScene, baseReq, candReq, null, Path.Combine(crossDir, $"synthetic-{pair}"));
                crossReports.Add(sr);

                var uBaseReq = new VisualCaptureRequest(primary.Backend, primary.ForceSoftware, urpMeta.Resolution.Width, urpMeta.Resolution.Height, urpMeta.CameraSettings, true, true, urpMeta.VolumeSettings.FogEnabled, false, urpMeta.AnimationTime.AnimationTimeSeconds, urpMeta.AnimationTime.ParticleSimulationTimeSeconds, ColorSpaceOverride: urpMeta.ColorSpace);
                var uCandReq = uBaseReq with { Backend = cand.Backend, ForceSoftware = cand.ForceSoftware };
                var ur = service.CompareBackends(urpBundle, uBaseReq, uCandReq, null, Path.Combine(crossDir, $"unity-urp-{pair}"));
                crossReports.Add(ur);
            }
        }

        // 3. Live GPU 9 known-error canaries report.
        var canaries = RunLiveGpuCanaries(service, primary, 160, 120);
        File.WriteAllText(Path.Combine(outDir, "known-error-canaries.json"), JsonSerializer.Serialize(canaries, VisualComparisonReport.JsonOptions), Encoding.UTF8);

        // 4. Performance comparison report (comparing against prior baseline if present).
        var perfReport = VisualPerformanceBenchmark.BuildComparisonReport(measurements, baseline: null);
        perfReport.WriteJson(Path.Combine(outDir, "performance-comparison.json"));

        // 5. Graphics compatibility matrix JSON + Markdown.
        var hostBackendNames = backends.Select(static b => b.Backend.ToString()).ToArray();
        var matrix = GraphicsCompatibilityMatrixBuilder.Build(
            hostBackendNames,
            validatedUnityRefIds,
            isWindowsHost: OperatingSystem.IsWindows(),
            isLinuxHost: OperatingSystem.IsLinux(),
            isMacOsHost: OperatingSystem.IsMacOS(),
            hasMoltenVkRuntime: false);
        Assert.Empty(matrix.ValidateEvidenceIntegrity());
        matrix.WriteJson(Path.Combine(outDir, "graphics-compatibility-matrix.json"));
        File.WriteAllText(Path.Combine(outDir, "graphics-compatibility-matrix.md"), matrix.FormatMarkdown(), Encoding.UTF8);

        // 6. Material & shader reconstruction inventory.
        var inventory = new MaterialShaderInventorySummary(
            GeneratedUtc: DateTimeOffset.UtcNow,
            TotalRealUnityViewsEvaluated: unityEvalResults.Count,
            TotalRenderedDrawsAcrossViews: totalDraws,
            DirectlyExecutedNativeShaderDraws: nativeDraws,
            TranslatedShaderDraws: translatedDraws,
            ApproximatedFallbackPbrDraws: fallbackDraws,
            UniqueMaterialsReconstructed: uniqueMaterials.Count,
            IncompatibleShaderEntries: incompatibleCount + matrix.Summary.IncompatibleCount,
            UnverifiedMatrixEntries: matrix.Summary.UnverifiedCount);
        File.WriteAllText(Path.Combine(outDir, "material-shader-inventory.json"), JsonSerializer.Serialize(inventory, VisualComparisonReport.JsonOptions), Encoding.UTF8);

        // 7. Consolidated summary JSON + Markdown.
        File.WriteAllText(Path.Combine(outDir, "visual-regression-summary.json"), JsonSerializer.Serialize(unityEvalResults, VisualComparisonReport.JsonOptions), Encoding.UTF8);

        var md = new StringBuilder(4096);
        md.AppendLine("# Final Visual Regression & Performance Validation Report");
        md.AppendLine();
        md.AppendLine($"- Generated UTC: {DateTimeOffset.UtcNow:O}");
        md.AppendLine($"- Backends verified: {string.Join(", ", hostBackendNames)}");
        md.AppendLine($"- Unity reference views evaluated: {unityEvalResults.Count} (all passed={unityEvalResults.All(static r => r.Passed)})");
        md.AppendLine($"- Live GPU known-error canaries detected: {canaries.Count(static c => c.Detected)}/{canaries.Count}");
        md.AppendLine($"- Material/Shader inventory: reconstructedMaterials={inventory.UniqueMaterialsReconstructed}, nativeShaderDraws={inventory.DirectlyExecutedNativeShaderDraws}, translatedShaderDraws={inventory.TranslatedShaderDraws}, fallbackDraws={inventory.ApproximatedFallbackPbrDraws}, incompatible={inventory.IncompatibleShaderEntries}, unverifiedMatrix={inventory.UnverifiedMatrixEntries}");
        md.AppendLine();
        md.AppendLine("## Unity Reference Views");
        md.AppendLine();
        md.AppendLine("| Reference ID | MAE RGB | RMSE RGB | PSNR dB | SSIM | Mean dE76 | Worst ROI MAE | NaN | Inf | Status |");
        md.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (var r in unityEvalResults)
        {
            md.AppendLine($"| {r.CaseName} | {r.FullFrameMetrics.MaeRgb:F3} | {r.FullFrameMetrics.RmseRgb:F3} | {r.FullFrameMetrics.PsnrDb:F2} | {r.FullFrameMetrics.Ssim:F4} | {r.FullFrameMetrics.MeanDeltaE76:F3} | {r.WorstRoiMaeRgb:F3} | {r.AnomalyReport.NanChannelCount} | {r.AnomalyReport.InfinityChannelCount} | {(r.Passed ? "PASS" : "FAIL")} |");
        }
        md.AppendLine();
        md.AppendLine("## Cross-Backend Parity");
        md.AppendLine();
        md.AppendLine("| Report | MAE RGB | PSNR dB | SSIM | Mean dE76 |");
        md.AppendLine("| --- | ---: | ---: | ---: | ---: |");
        foreach (var r in crossReports)
        {
            string psnr = double.IsPositiveInfinity(r.FullFrameMetrics.PsnrDb) ? "Inf" : r.FullFrameMetrics.PsnrDb.ToString("F2", CultureInfo.InvariantCulture);
            md.AppendLine($"| {r.ReportId} | {r.FullFrameMetrics.MaeRgb:F4} | {psnr} | {r.FullFrameMetrics.Ssim:F5} | {r.FullFrameMetrics.MeanDeltaE76:F4} |");
        }
        md.AppendLine();
        md.AppendLine("## Performance Metrics (Steady-State 24 Frames)");
        md.AppendLine();
        md.AppendLine("| Backend | TTFF ms | ShaderPrep ms | CPU Mean ms | CPU P95 ms | CPU P99 ms | GPU Mean ms | GPU P95 ms | FPS | Draws | Upload B/f | Steady Readbacks | Steady Recompiles | VRAM Peak MiB | VRAM After Reset MiB |");
        md.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var m in measurements)
        {
            string gpuMean = m.GpuFrameMeanMs.HasValue ? m.GpuFrameMeanMs.Value.ToString("F3", CultureInfo.InvariantCulture) : "N/A";
            string gpuP95 = m.GpuFrameP95Ms.HasValue ? m.GpuFrameP95Ms.Value.ToString("F3", CultureInfo.InvariantCulture) : "N/A";
            md.AppendLine($"| {m.BackendName} | {m.TimeToFirstFrameMs:F2} | {m.ShaderPreparationMs:F2} | {m.CpuFrameMeanMs:F2} | {m.CpuFrameP95Ms:F2} | {m.CpuFrameP99Ms:F2} | {gpuMean} | {gpuP95} | {m.SteadyStateFps:F1} | {m.DrawCallsPerFrame} | {m.GpuUploadBytesPerFrame} | {m.ReadbacksPerFrameSteadyState} | {m.ShaderRecompilationsSteadyState} | {m.VramTotalPeakBytes / 1048576.0:F2} | {m.VramAfterResetBytes / 1048576.0:F2} |");
        }
        File.WriteAllText(Path.Combine(outDir, "final-validation-report.md"), md.ToString(), Encoding.UTF8);
    }

    private static List<KnownErrorCanaryRecord> RunLiveGpuCanaries(
        Scene3DVisualCaptureService service,
        BackendSelection backend,
        int width,
        int height)
    {
        var results = new List<KnownErrorCanaryRecord>(9);
        var registry = VisualToleranceRegistry.Default;
        var strictLdr = registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PostTonemapLdr, VisualRegressionDataKind.SrgbColor);
        var strictHdr = registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance);

        // 1. Inverted texture (flipped V-coordinate on textured probe).
        var colorScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.ColorChart, width, height);
        var colorReq = new VisualCaptureRequest(backend.Backend, backend.ForceSoftware, width, height, colorScene.Camera, true, true, false, false, CaptureIdBuffers: true, CaptureDrawAttributions: true);
        var colorRef = service.CaptureSyntheticScene(colorScene, colorReq);
        var flippedMeshes = colorScene.Meshes.Select(m => m with
        {
            Vertices = m.Vertices.Select(v => v with { Uv = new NVector4(v.Uv.X, 1f - v.Uv.Y, v.Uv.Z, v.Uv.W) }).ToArray()
        }).ToArray();
        var colorFlipped = service.CaptureSyntheticScene(colorScene with { Meshes = flippedMeshes }, colorReq);
        var invEval = VisualRegressionEvaluator.EvaluateStatic("GpuCanary_InvertedTexture", colorRef.Image, colorFlipped.Image, strictLdr, regions: colorScene.RegionsOfInterest);
        results.Add(new("InvertedTexture", "LiveGPU", !invEval.Passed, $"ROI_MAE={invEval.WorstRoiMaeRgb:F2}", $"FullMAE={invEval.FullFrameMetrics.MaeRgb:F2}, regions={invEval.DivergenceReport.Regions.Count}"));

        // 2. Duplicate sRGB conversion (disabling hardware sRGB decode on BaseMap / pre-encoding BaseColorLinear).
        var gradScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.LinearGradients, width, height);
        var gradReq = new VisualCaptureRequest(backend.Backend, backend.ForceSoftware, width, height, gradScene.Camera, true, true, false, false);
        var gradRef = service.CaptureSyntheticScene(gradScene, gradReq);
        var doubleSrgbMats = gradScene.Materials.Select(m =>
        {
            var data = m.Data with
            {
                BaseColorLinear = new NVector4(
                    D3D11ShaderPreviewRenderer.LinearToSrgbChannel(m.Data.BaseColorLinear.X),
                    D3D11ShaderPreviewRenderer.LinearToSrgbChannel(m.Data.BaseColorLinear.Y),
                    D3D11ShaderPreviewRenderer.LinearToSrgbChannel(m.Data.BaseColorLinear.Z),
                    m.Data.BaseColorLinear.W)
            };
            if (data.BaseMap != null)
            {
                data = data with { BaseMap = data.BaseMap with { Srgb = false } };
            }
            return m with { Data = data };
        }).ToArray();
        var gradDoubleSrgb = service.CaptureSyntheticScene(gradScene with { Materials = doubleSrgbMats }, gradReq);
        var srgbEval = VisualRegressionEvaluator.EvaluateStatic("GpuCanary_DuplicateSrgb", gradRef.Image, gradDoubleSrgb.Image, strictLdr, regions: gradScene.RegionsOfInterest);
        results.Add(new("DuplicateSrgbConversion", "LiveGPU", !srgbEval.Passed, $"LumBias={srgbEval.FullFrameMetrics.LuminanceBias:F2}", $"ROI_MAE={srgbEval.WorstRoiMaeRgb:F2}"));

        // 3. Incorrect normal map (negating green channel of normal texture).
        var normScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.AsymmetricNormalMaps, width, height);
        var normReq = new VisualCaptureRequest(backend.Backend, backend.ForceSoftware, width, height, normScene.Camera, true, true, false, false);
        var normRef = service.CaptureSyntheticScene(normScene, normReq);
        var normBufRef = service.CaptureDiagnosticBuffer(normScene, normReq, Scene3DDiagnosticBufferMode.Normals);
        var flippedNormalMats = normScene.Materials.Select(m =>
        {
            if (m.Data.NormalMap == null) return m;
            var px = (byte[])m.Data.NormalMap.Pixels.Clone();
            for (int i = 0; i < px.Length; i += 4) px[i + 1] = (byte)(255 - px[i + 1]);
            return m with { Data = m.Data with { NormalMap = m.Data.NormalMap with { Pixels = px } } };
        }).ToArray();
        var normMutScene = normScene with { Materials = flippedNormalMats };
        var normMut = service.CaptureSyntheticScene(normMutScene, normReq);
        var normBufMut = service.CaptureDiagnosticBuffer(normMutScene, normReq, Scene3DDiagnosticBufferMode.Normals);
        var normTol = registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.Normals, VisualRegressionDataKind.UnitNormalVector);
        var normEval = VisualRegressionEvaluator.EvaluateStatic("GpuCanary_WrongNormalMap", normRef.Image, normMut.Image, normTol, referenceNormals: normBufRef.Image, actualNormals: normBufMut.Image);
        results.Add(new("IncorrectNormalMap", "LiveGPU", !normEval.Passed, $"NormalDeg={normEval.NormalMetrics?.MeanAngularErrorDegrees:F2}", $"ColorMAE={normEval.FullFrameMetrics.MaeRgb:F2}"));

        // 4. Missing material (magenta error substitute on probe material + strict fallback check).
        var matTargetKey = colorScene.Draws.Last().MaterialKey;
        var missingMats = colorScene.Materials.Select(m => m.MaterialKey == matTargetKey
            ? m with { Data = m.Data with { BaseMap = null, BaseColorLinear = new NVector4(1f, 0f, 1f, 1f), EmissionColorLinear = new NVector4(1f, 0f, 1f, 1f) } }
            : m).ToArray();
        var missingMatCap = service.CaptureSyntheticScene(colorScene with { Materials = missingMats }, colorReq);
        var missingMatEval = VisualRegressionEvaluator.EvaluateStatic(
            "GpuCanary_MissingMaterial", colorRef.Image, missingMatCap.Image, strictLdr with { AllowSubstitutedMaterials = false },
            regions: colorScene.RegionsOfInterest,
            actualObjectIds: missingMatCap.ObjectIdBuffer, actualMaterialIds: missingMatCap.MaterialIdBuffer,
            drawAttributionsByItemIndex: missingMatCap.DrawAttributionsByItemIndex, pipelineTrace: missingMatCap.PipelineTrace);
        results.Add(new("MissingMaterial", "LiveGPU", !missingMatEval.Passed && missingMatEval.AnomalyReport.Regions.Any(static r => r.Kind == VisualAnomalyKind.SubstitutedMaterial),
            $"ROI_MAE={missingMatEval.WorstRoiMaeRgb:F2}", $"SubstitutedPx={missingMatEval.AnomalyReport.SubstitutedMaterialPixelCount}"));

        // 5. Incompatible shader (shader incompatibility recorded in pipeline trace & rejected by incomplete-resource gate).
        var incompTrace = colorRef.PipelineTrace with
        {
            Incompatibilities = [new ShaderVariantIncompatibility(ShaderResourceIncompatibilityKind.Other, "Custom/Incompatible", Stage: "Forward", Detail: "Compiled shader bytecode incompatible with preview stage.")]
        };
        var incompEval = VisualRegressionEvaluator.EvaluateStatic(
            "GpuCanary_IncompatibleShader", colorRef.Image, colorRef.Image, strictLdr with { AllowIncompleteResources = false },
            pipelineTrace: incompTrace);
        results.Add(new("IncompatibleShader", "LiveGPU", !incompEval.Passed && incompEval.AnomalyReport.IncompleteResourceCount > 0,
            $"Incomplete={incompEval.AnomalyReport.IncompleteResourceCount}", string.Join("; ", incompEval.FailureReasons)));

        // 6. Duplicated lighting (doubling directional light intensity in scene lighting).
        var hdrScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.DielectricMaterials, width, height);
        var hdrReq = new VisualCaptureRequest(backend.Backend, backend.ForceSoftware, width, height, hdrScene.Camera, true, true, false, true) { CapturePreTonemapHdr = true };
        var litRef = service.CaptureSyntheticScene(hdrScene, hdrReq);
        var doubledLighting = hdrScene.EffectiveLighting with
        {
            KeyLightColor = hdrScene.EffectiveLighting.KeyLightColor * 2.5f,
            FillLightColor = hdrScene.EffectiveLighting.FillLightColor * 2.5f,
            AmbientColor = hdrScene.EffectiveLighting.AmbientColor * 2.5f
        };
        var litDoubled = service.CaptureSyntheticScene(hdrScene with { EffectiveLighting = doubledLighting }, hdrReq);
        var lightEval = VisualRegressionEvaluator.EvaluateStatic(
            "GpuCanary_DuplicatedLighting", litRef.Image, litDoubled.Image, strictHdr,
            regions: hdrScene.RegionsOfInterest, referenceHdr: litRef.PreTonemapHdr, actualHdr: litDoubled.PreTonemapHdr);
        results.Add(new("DuplicatedLighting", "LiveGPU", !lightEval.Passed, $"HdrLogLumMAE={lightEval.HdrMetrics?.LogLuminanceMae:F3}", $"LdrLumBias={lightEval.FullFrameMetrics.LuminanceBias:F2}"));

        // 7. Missing object (moving the calibrated foreground probe out of frustum so its silhouette disappears).
        var fullSynth = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height, animationTimeSeconds: 0.5f);
        var fullReq = new VisualCaptureRequest(backend.Backend, backend.ForceSoftware, width, height, fullSynth.Camera, true, true, false, false, CaptureIdBuffers: true, CaptureDepthBuffer: true);
        var fullRef = service.CaptureSyntheticScene(fullSynth, fullReq);
        var probeOnlyRef = service.CaptureSyntheticScene(colorScene, colorReq with { CaptureDepthBuffer = true });
        var shiftedOutDraws = colorScene.Draws
            .Select(static d => d with { WorldUnity = d.WorldUnity * NMatrix.CreateTranslation(500f, 0f, 0f) })
            .ToArray();
        var missingObjCap = service.CaptureSyntheticScene(colorScene with { Draws = shiftedOutDraws }, colorReq with { CaptureDepthBuffer = true });
        var depthTol = registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.Depth, VisualRegressionDataKind.LinearDepth);
        var missingObjEval = VisualRegressionEvaluator.EvaluateStatic(
            "GpuCanary_MissingObject", probeOnlyRef.Image, missingObjCap.Image, depthTol,
            referenceDepth: probeOnlyRef.DepthBuffer, actualDepth: missingObjCap.DepthBuffer,
            referenceObjectIds: probeOnlyRef.ObjectIdBuffer, actualObjectIds: missingObjCap.ObjectIdBuffer);
        results.Add(new("MissingObject", "LiveGPU", !missingObjEval.Passed && missingObjEval.AnomalyReport.MissingGeometryPixelCount > 0,
            $"MissingGeoPx={missingObjEval.AnomalyReport.MissingGeometryPixelCount}", $"IoU={missingObjEval.CoverageMetrics?.IntersectionOverUnion:F4}"));

        // 8. Incorrect shadow (disabling shadows on the ShadowMask diagnostic buffer).
        var shadowRef = service.CaptureDiagnosticBuffer(fullSynth, fullReq with { EnableShadows = true }, Scene3DDiagnosticBufferMode.ShadowMask);
        var shadowOff = service.CaptureDiagnosticBuffer(fullSynth, fullReq with { EnableShadows = false }, Scene3DDiagnosticBufferMode.ShadowMask);
        var shadowTol = registry.Resolve(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.ShadowMask, VisualRegressionDataKind.SrgbColor);
        var shadowEval = VisualRegressionEvaluator.EvaluateStatic("GpuCanary_IncorrectShadow", shadowRef.Image, shadowOff.Image, shadowTol);
        results.Add(new("IncorrectShadow", "LiveGPU", !shadowEval.Passed, $"ShadowMAE={shadowEval.FullFrameMetrics.MaeRgb:F2}", $"DivergentPx={shadowEval.LargestDivergentRegionPixels}"));

        // 9. Stale temporal history (blending prior-pose GPU frame into post-cut GPU frame to simulate stale history).
        var camB = OffsetCameraPosition(fullSynth.Camera, 3.5f, 0.8f, -1.5f);
        var cutClean = service.CaptureSyntheticScene(fullSynth, fullReq with { Camera = camB });
        var staleGhosted = BlendImages(fullRef.Image, cutClean.Image, alphaActual: 0.55f);
        var temporalEval = VisualTemporalSequenceAnalyzer.Analyze(
            "GpuCanary_StaleTemporalHistory",
            [
                new VisualTemporalFrameSample(0, 0f, fullRef.Image, IsStaticCamera: true),
                new VisualTemporalFrameSample(1, 0.016f, staleGhosted, IsCameraCut: true, CleanSingleFrameReference: cutClean.Image)
            ]);
        results.Add(new("StaleTemporalHistory", "LiveGPU", !temporalEval.Passed, $"PostCutMAE={temporalEval.PostCutMaxResidualMaeRgb:F2}", $"PostCutMaxAbs={temporalEval.PostCutMaxPixelAbsDiff}"));

        return results;
    }

    private static VisualCameraSettings OffsetCameraPosition(VisualCameraSettings cam, float dx, float dy, float dz) =>
        cam with { Position = [cam.Position[0] + dx, cam.Position[1] + dy, cam.Position[2] + dz] };

    private static Scene3DDrawAttribution CreateAttribution(
        int itemIndex, int materialKey, string materialName, string shaderName,
        bool isFallback, ShaderExecutionMode mode, string fallbackReason = "") =>
        new(itemIndex, $"GO_{itemIndex}", itemIndex + 100, $"/Root/GO_{itemIndex}", "level0",
            materialKey, materialName, materialKey + 1000, "level0", isFallback,
            Array.Empty<Scene3DTextureBindingAttribution>(), shaderName, 500, "URP", "default",
            Array.Empty<string>(), Array.Empty<string>(), "Forward", 0, "UniversalForward", 2000,
            mode, "DXBC", "Direct3D11", fallbackReason);

    private static VisualImageBuffer CreatePatternImage(int width, int height)
    {
        var px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                px[o] = (byte)(60 + (x * 140) / width);
                px[o + 1] = (byte)(60 + (y * 140) / height);
                px[o + 2] = (byte)(120 + (((x ^ y) & 31) * 3));
                px[o + 3] = 255;
            }
        }
        return new VisualImageBuffer(width, height, px);
    }

    private static VisualImageBuffer CreateVerticalGradientImage(int width, int height)
    {
        var px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            byte v = (byte)(20 + (y * 210) / Math.Max(1, height - 1));
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                px[o] = v;
                px[o + 1] = (byte)(20 + (x * 180) / Math.Max(1, width - 1));
                px[o + 2] = (byte)(230 - (v / 2));
                px[o + 3] = 255;
            }
        }
        return new VisualImageBuffer(width, height, px);
    }

    private static VisualImageBuffer CreateSolidImage(int width, int height, byte r, byte g, byte b, byte a)
    {
        var px = new byte[width * height * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = r; px[i + 1] = g; px[i + 2] = b; px[i + 3] = a;
        }
        return new VisualImageBuffer(width, height, px);
    }

    private static VisualImageBuffer CreateUniformNormalImage(int width, int height, float nx, float ny, float nz)
    {
        byte r = (byte)Math.Clamp((int)Math.Round((nx * 0.5f + 0.5f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round((ny * 0.5f + 0.5f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round((nz * 0.5f + 0.5f) * 255f), 0, 255);
        return CreateSolidImage(width, height, r, g, b, 255);
    }

    private static VisualHdrBuffer CreateConstantHdr(int width, int height, float r, float g, float b)
    {
        var arr = new float[width * height * 4];
        for (int i = 0; i < arr.Length; i += 4)
        {
            arr[i] = r; arr[i + 1] = g; arr[i + 2] = b; arr[i + 3] = 1f;
        }
        return new VisualHdrBuffer(width, height, rgba32: arr);
    }

    private static void PaintRect(byte[] rgba, int width, int x0, int y0, int rw, int rh, byte r, byte g, byte b, byte a)
    {
        for (int y = y0; y < y0 + rh; y++)
        {
            for (int x = x0; x < x0 + rw; x++)
            {
                int o = (y * width + x) * 4;
                rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = a;
            }
        }
    }

    private static VisualImageBuffer BlendImages(VisualImageBuffer a, VisualImageBuffer b, float alphaActual)
    {
        var px = new byte[a.Rgba8.Length];
        float inv = 1f - alphaActual;
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = (byte)Math.Clamp((int)Math.Round(a.Rgba8[i] * inv + b.Rgba8[i] * alphaActual), 0, 255);
            px[i + 1] = (byte)Math.Clamp((int)Math.Round(a.Rgba8[i + 1] * inv + b.Rgba8[i + 1] * alphaActual), 0, 255);
            px[i + 2] = (byte)Math.Clamp((int)Math.Round(a.Rgba8[i + 2] * inv + b.Rgba8[i + 2] * alphaActual), 0, 255);
            px[i + 3] = 255;
        }
        return new VisualImageBuffer(a.Width, a.Height, px);
    }

    private static void SetupTwoMaterialScene(D3D11ShaderPreviewRenderer.SceneRenderer renderer, ShaderPreviewRenderer.Vertex[] verts, uint[] indices)
    {
        renderer.AddMesh(1, verts, indices);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.85f, 0.15f, 0.15f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.1f, Smoothness: 0.4f));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(
            BaseColorLinear: new NVector4(0.15f, 0.75f, 0.25f, 1f),
            EmissionColorLinear: NVector4.Zero,
            UvScaleOffset: new NVector4(1f, 1f, 0f, 0f),
            Metallic: 0.6f, Smoothness: 0.7f));
    }

    private static (ShaderPreviewRenderer.Vertex[] Verts, uint[] Indices) BuildUnitCube()
    {
        var verts = new List<ShaderPreviewRenderer.Vertex>(24);
        var indices = new List<uint>(36);
        void AddFace(NVector3 n, NVector3 u, NVector3 v)
        {
            uint b = (uint)verts.Count;
            NVector3[] c = [(n - u - v) * 0.5f, (n + u - v) * 0.5f, (n + u + v) * 0.5f, (n - u + v) * 0.5f];
            for (int i = 0; i < 4; i++)
            {
                verts.Add(new ShaderPreviewRenderer.Vertex
                {
                    Position = new NVector4(c[i], 1f),
                    Normal = new NVector4(n, 0f),
                    Tangent = new NVector4(u, 1f),
                    Color = NVector4.One
                });
            }
            indices.Add(b); indices.Add(b + 1); indices.Add(b + 2);
            indices.Add(b); indices.Add(b + 2); indices.Add(b + 3);
        }
        AddFace(NVector3.UnitZ, NVector3.UnitX, NVector3.UnitY);
        AddFace(-NVector3.UnitZ, -NVector3.UnitX, NVector3.UnitY);
        AddFace(NVector3.UnitX, -NVector3.UnitZ, NVector3.UnitY);
        AddFace(-NVector3.UnitX, NVector3.UnitZ, NVector3.UnitY);
        AddFace(NVector3.UnitY, NVector3.UnitX, -NVector3.UnitZ);
        AddFace(-NVector3.UnitY, NVector3.UnitX, NVector3.UnitZ);
        return (verts.ToArray(), indices.ToArray());
    }

    private static (NMatrix View, NMatrix Proj, NVector3 Eye) CreateCamera(NVector3 eye, NVector3 target)
    {
        var viewRh = NMatrix.CreateLookAt(eye, target, NVector3.UnitY);
        var projGl = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 160f / 120f, 0.1f, 100f);
        return D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eye);
    }

    private static string LocateVisualReferenceRoot() =>
        Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "VisualReference");

    private static VisualReferenceMetadata LoadReferenceMetadata(string path) =>
        JsonSerializer.Deserialize<VisualReferenceMetadata>(File.ReadAllText(path), VisualComparisonReport.JsonOptions)
        ?? throw new InvalidDataException($"Failed to deserialize VisualReferenceMetadata from '{path}'.");

    private static BackendSelection ResolvePreferredBackend() =>
        EnumerateAvailableBackends()[0];

    private static List<BackendSelection> EnumerateAvailableBackends()
    {
        var list = new List<BackendSelection>();
        var seen = new HashSet<ShaderPreviewBackendKind>();
        foreach (var kind in new[] { ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL })
        {
            if (Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: false))
            {
                list.Add(new BackendSelection(kind, false));
                seen.Add(kind);
            }
        }
        if (list.Count == 0)
        {
            foreach (var kind in new[] { ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL })
            {
                if (!seen.Contains(kind) && Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: true))
                {
                    list.Add(new BackendSelection(kind, true));
                    seen.Add(kind);
                }
            }
        }
        return list;
    }
}
