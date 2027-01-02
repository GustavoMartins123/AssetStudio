#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class VisualDiagnosticsAndBuffersTests(ITestOutputHelper output)
{
    private const string DiagOutputEnvVar = "ASSETSTUDIO_VISUAL_DIAG_OUT";
    private const double MinValidCoverageRatio = 0.05;

    private static readonly Scene3DDiagnosticBufferMode[] AllModes = Enum.GetValues<Scene3DDiagnosticBufferMode>();

    private static readonly Scene3DDiagnosticBufferMode[] CrossBackendModes =
    [
        Scene3DDiagnosticBufferMode.Albedo,
        Scene3DDiagnosticBufferMode.Normals,
        Scene3DDiagnosticBufferMode.Tangents,
        Scene3DDiagnosticBufferMode.Depth,
        Scene3DDiagnosticBufferMode.LinearDepth,
        Scene3DDiagnosticBufferMode.ObjectId,
        Scene3DDiagnosticBufferMode.MaterialId,
        Scene3DDiagnosticBufferMode.Metallic,
        Scene3DDiagnosticBufferMode.Roughness,
        Scene3DDiagnosticBufferMode.DirectLighting,
        Scene3DDiagnosticBufferMode.IndirectLighting,
        Scene3DDiagnosticBufferMode.GBuffer,
        Scene3DDiagnosticBufferMode.PrePostProcessing
    ];

    private static readonly Scene3DDiagnosticBufferMode[] RepresentativeUnityModes =
    [
        Scene3DDiagnosticBufferMode.Albedo,
        Scene3DDiagnosticBufferMode.BaseColor,
        Scene3DDiagnosticBufferMode.Normals,
        Scene3DDiagnosticBufferMode.Tangents,
        Scene3DDiagnosticBufferMode.Bitangents,
        Scene3DDiagnosticBufferMode.Depth,
        Scene3DDiagnosticBufferMode.LinearDepth,
        Scene3DDiagnosticBufferMode.ObjectId,
        Scene3DDiagnosticBufferMode.MaterialId,
        Scene3DDiagnosticBufferMode.Uv0,
        Scene3DDiagnosticBufferMode.Metallic,
        Scene3DDiagnosticBufferMode.Roughness,
        Scene3DDiagnosticBufferMode.Smoothness,
        Scene3DDiagnosticBufferMode.Emission,
        Scene3DDiagnosticBufferMode.Alpha,
        Scene3DDiagnosticBufferMode.DirectLighting,
        Scene3DDiagnosticBufferMode.IndirectLighting,
        Scene3DDiagnosticBufferMode.ShadowMask,
        Scene3DDiagnosticBufferMode.ReflectionProbes,
        Scene3DDiagnosticBufferMode.MotionVectors,
        Scene3DDiagnosticBufferMode.GBuffer,
        Scene3DDiagnosticBufferMode.PrePostProcessing,
        Scene3DDiagnosticBufferMode.PostPostProcessing
    ];

    private readonly ITestOutputHelper _output = output;

    private readonly record struct BackendSelection(ShaderPreviewBackendKind Backend, bool ForceSoftware);

    [Fact]
    public void All26DiagnosticBufferModes_RenderValidDistinctBuffers_OnSyntheticAndRealUnityScenes()
    {
        Assert.Equal(27, AllModes.Length);
        var activeModes = AllModes.Where(static m => m != Scene3DDiagnosticBufferMode.None).ToArray();
        Assert.Equal(26, activeModes.Length);

        var preferred = ResolvePreferredBackend();
        _output.WriteLine($"Diagnostic buffer capture backend: {preferred.Backend} (software={preferred.ForceSoftware})");

        const int width = 320;
        const int height = 180;
        var service = new Scene3DVisualCaptureService();
        var syntheticScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height, animationTimeSeconds: 0.5f);
        var shiftedPreviousCamera = OffsetCameraPosition(syntheticScene.Camera, 0.6f, 0.25f, 0f);

        string? diagRoot = GetOptionalDiagArtifactRoot();
        string? syntheticOutDir = diagRoot != null ? Path.Combine(diagRoot, "buffers") : null;
        if (syntheticOutDir != null)
        {
            Directory.CreateDirectory(syntheticOutDir);
        }

        var syntheticCaptures = new Dictionary<Scene3DDiagnosticBufferMode, VisualCaptureResult>(activeModes.Length);
        foreach (var mode in activeModes)
        {
            var request = new VisualCaptureRequest(
                Backend: preferred.Backend,
                ForceSoftware: preferred.ForceSoftware,
                Width: width,
                Height: height,
                Camera: syntheticScene.Camera,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: false,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds,
                CaptureDrawAttributions: mode is Scene3DDiagnosticBufferMode.ObjectId or Scene3DDiagnosticBufferMode.MaterialId,
                PreviousCamera: mode == Scene3DDiagnosticBufferMode.MotionVectors ? shiftedPreviousCamera : null);

            var capture = service.CaptureDiagnosticBuffer(syntheticScene, request, mode);
            Assert.Equal(width, capture.Image.Width);
            Assert.Equal(height, capture.Image.Height);
            Assert.Equal(mode, capture.ActiveDiagnosticMode);
            Assert.True(capture.RenderedDrawCount > 0, $"Synthetic mode '{mode}' produced zero rendered draws.");

            double nonBlackRatio = ComputeNonBlackRatio(capture.Image);
            _output.WriteLine($"[Synthetic {mode}] nonBlack={nonBlackRatio:F4}, draws={capture.RenderedDrawCount}");
            syntheticCaptures[mode] = capture;

            if (syntheticOutDir != null)
            {
                VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, $"{mode}.png"), capture.Image);
            }
        }

        Scene3DDiagnosticBufferMode[] broadSyntheticModes =
        [
            Scene3DDiagnosticBufferMode.Albedo,
            Scene3DDiagnosticBufferMode.BaseColor,
            Scene3DDiagnosticBufferMode.Normals,
            Scene3DDiagnosticBufferMode.Tangents,
            Scene3DDiagnosticBufferMode.Bitangents,
            Scene3DDiagnosticBufferMode.Depth,
            Scene3DDiagnosticBufferMode.LinearDepth,
            Scene3DDiagnosticBufferMode.ObjectId,
            Scene3DDiagnosticBufferMode.MaterialId,
            Scene3DDiagnosticBufferMode.Uv0,
            Scene3DDiagnosticBufferMode.Roughness,
            Scene3DDiagnosticBufferMode.Smoothness,
            Scene3DDiagnosticBufferMode.AmbientOcclusion,
            Scene3DDiagnosticBufferMode.Alpha,
            Scene3DDiagnosticBufferMode.DirectLighting,
            Scene3DDiagnosticBufferMode.IndirectLighting,
            Scene3DDiagnosticBufferMode.ShadowMask,
            Scene3DDiagnosticBufferMode.ReflectionProbes,
            Scene3DDiagnosticBufferMode.MotionVectors,
            Scene3DDiagnosticBufferMode.GBuffer,
            Scene3DDiagnosticBufferMode.PrePostProcessing,
            Scene3DDiagnosticBufferMode.PostPostProcessing
        ];
        foreach (var mode in broadSyntheticModes)
        {
            double ratio = ComputeNonBlackRatio(syntheticCaptures[mode].Image);
            Assert.True(ratio > MinValidCoverageRatio, $"Synthetic buffer '{mode}' has insufficient coverage ({ratio:F4}).");
        }

        Assert.True(CountNonBlackPixels(syntheticCaptures[Scene3DDiagnosticBufferMode.Metallic].Image) > 50,
            "Synthetic Metallic buffer should contain non-zero metallic probe pixels.");
        Assert.True(CountNonBlackPixels(syntheticCaptures[Scene3DDiagnosticBufferMode.Emission].Image) > 50,
            "Synthetic Emission buffer should contain non-zero emissive probe pixels.");

        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.Normals, Scene3DDiagnosticBufferMode.Albedo, minMae: 5.0);
        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.Tangents, Scene3DDiagnosticBufferMode.Bitangents, minMae: 5.0);
        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.Metallic, Scene3DDiagnosticBufferMode.Roughness, minMae: 5.0);
        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.Depth, Scene3DDiagnosticBufferMode.LinearDepth, minMae: 20.0);
        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.DirectLighting, Scene3DDiagnosticBufferMode.IndirectLighting, minMae: 2.0);
        AssertBuffersDistinct(syntheticCaptures, Scene3DDiagnosticBufferMode.BaseColor, Scene3DDiagnosticBufferMode.Albedo, minMae: 0.5);

        var objectIdCap = syntheticCaptures[Scene3DDiagnosticBufferMode.ObjectId];
        var materialIdCap = syntheticCaptures[Scene3DDiagnosticBufferMode.MaterialId];
        Assert.NotNull(objectIdCap.ObjectIdBuffer);
        Assert.Equal(width * height, objectIdCap.ObjectIdBuffer!.Length);
        var distinctObjectIds = objectIdCap.ObjectIdBuffer.Where(static id => id > 0).Distinct().ToArray();
        Assert.True(distinctObjectIds.Length >= 5, $"Expected multiple distinct ObjectIds > 0, got {distinctObjectIds.Length}.");

        Assert.NotNull(materialIdCap.MaterialIdBuffer);
        Assert.Equal(width * height, materialIdCap.MaterialIdBuffer!.Length);
        var distinctMaterialIds = materialIdCap.MaterialIdBuffer.Where(static id => id > 0).Distinct().ToArray();
        Assert.True(distinctMaterialIds.Length >= 5, $"Expected multiple distinct MaterialIds > 0, got {distinctMaterialIds.Length}.");

        AssertRoughnessSmoothnessComplementarity(
            syntheticCaptures[Scene3DDiagnosticBufferMode.Roughness].Image,
            syntheticCaptures[Scene3DDiagnosticBufferMode.Smoothness].Image,
            objectIdCap.ObjectIdBuffer);

        var prePostCap = syntheticCaptures[Scene3DDiagnosticBufferMode.PrePostProcessing];
        Assert.NotNull(prePostCap.PrePostProcessingHdrRgba);
        Assert.Equal(width * height * 4, prePostCap.PrePostProcessingHdrRgba!.Length);
        int finitePrePostCount = 0;
        int positivePrePostCount = 0;
        for (int i = 0; i < prePostCap.PrePostProcessingHdrRgba.Length; i += 4)
        {
            float r = (float)prePostCap.PrePostProcessingHdrRgba[i];
            float g = (float)prePostCap.PrePostProcessingHdrRgba[i + 1];
            float b = (float)prePostCap.PrePostProcessingHdrRgba[i + 2];
            Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b), "PrePostProcessing HDR buffer contains non-finite value.");
            finitePrePostCount++;
            if (r > 0f || g > 0f || b > 0f)
            {
                positivePrePostCount++;
            }
        }
        Assert.Equal(width * height, finitePrePostCount);
        Assert.True(positivePrePostCount > 0, "PrePostProcessing HDR buffer should contain positive radiance values.");

        int movingPixels = CountNonNeutralMotionPixels(syntheticCaptures[Scene3DDiagnosticBufferMode.MotionVectors].Image, tolerance: 2);
        _output.WriteLine($"[Synthetic MotionVectors] nonNeutralPixels={movingPixels}");
        Assert.True(movingPixels > 100, $"Expected non-zero motion vector pixels after camera shift, got {movingPixels}.");

        AssertGBufferQuadrantsPopulated(syntheticCaptures[Scene3DDiagnosticBufferMode.GBuffer].Image, "Synthetic");

        string corpusRoot = LocateVisualReferenceRoot();
        string urpMetaPath = Path.Combine(corpusRoot, "6000.0.85f2-Urp-Linear", "OverviewMain.metadata.json");
        string urpBundlePath = Path.Combine(corpusRoot, "6000.0.85f2-Urp-Linear", "visual_reference_scene.bundle");
        var urpMetadata = LoadReferenceMetadata(urpMetaPath);
        var urpShiftedPrevCam = OffsetCameraPosition(urpMetadata.CameraSettings, 0.5f, 0.2f, 0f);
        string? unityOutDir = diagRoot != null ? Path.Combine(diagRoot, "buffers", "unity-urp") : null;
        if (unityOutDir != null)
        {
            Directory.CreateDirectory(unityOutDir);
        }

        foreach (var mode in RepresentativeUnityModes)
        {
            var unityRequest = new VisualCaptureRequest(
                Backend: preferred.Backend,
                ForceSoftware: preferred.ForceSoftware,
                Width: width,
                Height: height,
                Camera: urpMetadata.CameraSettings,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: urpMetadata.VolumeSettings.FogEnabled,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: urpMetadata.AnimationTime.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: urpMetadata.AnimationTime.ParticleSimulationTimeSeconds,
                CaptureDrawAttributions: mode is Scene3DDiagnosticBufferMode.ObjectId or Scene3DDiagnosticBufferMode.MaterialId,
                PreviousCamera: mode == Scene3DDiagnosticBufferMode.MotionVectors ? urpShiftedPrevCam : null);

            var capture = service.CaptureDiagnosticBuffer(urpBundlePath, unityRequest, mode);
            Assert.Equal(width, capture.Image.Width);
            Assert.Equal(height, capture.Image.Height);
            Assert.Equal(mode, capture.ActiveDiagnosticMode);
            Assert.True(capture.RenderedDrawCount > 0, $"Real Unity mode '{mode}' produced zero rendered draws.");
            Assert.True(capture.RealShaderDrawCount > 0, $"Real Unity mode '{mode}' expected real-shader draws > 0.");

            double nonBlackRatio = ComputeNonBlackRatio(capture.Image);
            _output.WriteLine($"[UnityURP {mode}] nonBlack={nonBlackRatio:F4}, draws={capture.RenderedDrawCount} (real={capture.RealShaderDrawCount})");

            if (mode is Scene3DDiagnosticBufferMode.Metallic or Scene3DDiagnosticBufferMode.Emission or Scene3DDiagnosticBufferMode.ReflectionProbes)
            {
                Assert.True(CountNonBlackPixels(capture.Image) > 0, $"Real Unity buffer '{mode}' rendered completely black.");
            }
            else
            {
                Assert.True(nonBlackRatio > 0.02, $"Real Unity buffer '{mode}' has insufficient coverage ({nonBlackRatio:F4}).");
            }

            if (mode == Scene3DDiagnosticBufferMode.ObjectId)
            {
                Assert.NotNull(capture.ObjectIdBuffer);
                Assert.NotNull(capture.DrawAttributionsByItemIndex);
                var ids = capture.ObjectIdBuffer!.Where(static id => id > 0).Distinct().ToArray();
                Assert.True(ids.Length >= 2, $"Real Unity ObjectId buffer expected >= 2 distinct object IDs, got {ids.Length}.");
                foreach (int id in ids)
                {
                    Assert.True(
                        capture.DrawAttributionsByItemIndex!.ContainsKey(id - 1),
                        $"Decoded ObjectId {id} (ItemIndex {id - 1}) missing from DrawAttributionsByItemIndex.");
                }
            }
            else if (mode == Scene3DDiagnosticBufferMode.MaterialId)
            {
                Assert.NotNull(capture.MaterialIdBuffer);
                Assert.NotNull(capture.DrawAttributionsByMaterialKey);
                var ids = capture.MaterialIdBuffer!.Where(static id => id > 0).Distinct().ToArray();
                Assert.True(ids.Length >= 2, $"Real Unity MaterialId buffer expected >= 2 distinct material IDs, got {ids.Length}.");
                foreach (int id in ids)
                {
                    Assert.True(
                        Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(id, out int materialKey),
                        $"Failed to decode MaterialId {id}.");
                    Assert.True(
                        capture.DrawAttributionsByMaterialKey!.ContainsKey(materialKey),
                        $"Decoded MaterialId {id} (MaterialKey {materialKey}) missing from DrawAttributionsByMaterialKey.");
                }
            }
            else if (mode == Scene3DDiagnosticBufferMode.MotionVectors)
            {
                int unityMoving = CountNonNeutralMotionPixels(capture.Image, tolerance: 2);
                Assert.True(unityMoving > 50, $"Real Unity MotionVectors expected non-neutral velocity pixels > 50, got {unityMoving}.");
            }
            else if (mode == Scene3DDiagnosticBufferMode.GBuffer)
            {
                AssertGBufferQuadrantsPopulated(capture.Image, "UnityURP");
            }
            else if (mode == Scene3DDiagnosticBufferMode.PrePostProcessing)
            {
                Assert.NotNull(capture.PrePostProcessingHdrRgba);
                Assert.Equal(width * height * 4, capture.PrePostProcessingHdrRgba!.Length);
            }

            if (unityOutDir != null)
            {
                VisualPngCodec.SaveRgba8(Path.Combine(unityOutDir, $"{mode}.png"), capture.Image);
            }
        }
    }

    [Fact]
    public void DiagnosticBufferShaders_CrossBackendParity_WorkOnDirect3D11VulkanAndOpenGL()
    {
        var backends = EnumerateAllAvailableBackends();
        _output.WriteLine("Available backends: " + string.Join(", ", backends.Select(static b => $"{b.Backend}(sw={b.ForceSoftware})")));
        Assert.True(backends.Count >= 2, $"Cross-backend diagnostic parity requires at least 2 backends, found {backends.Count}.");

        const int width = 320;
        const int height = 180;
        var service = new Scene3DVisualCaptureService();
        var syntheticScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height, animationTimeSeconds: 0.5f);

        var capturesByBackend = new Dictionary<ShaderPreviewBackendKind, Dictionary<Scene3DDiagnosticBufferMode, VisualCaptureResult>>();
        foreach (var backend in backends)
        {
            var request = new VisualCaptureRequest(
                Backend: backend.Backend,
                ForceSoftware: backend.ForceSoftware,
                Width: width,
                Height: height,
                Camera: syntheticScene.Camera,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: false,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds);

            var modeMap = service.CaptureDiagnosticBuffers(syntheticScene, request, CrossBackendModes);
            foreach (var mode in CrossBackendModes)
            {
                var capture = modeMap[mode];
                Assert.Equal(width, capture.Image.Width);
                Assert.Equal(height, capture.Image.Height);
                Assert.Equal(mode, capture.ActiveDiagnosticMode);
                Assert.True(CountNonBlackPixels(capture.Image) > 0, $"{backend.Backend} mode '{mode}' rendered completely black.");
            }
            capturesByBackend[backend.Backend] = modeMap;
        }

        var baseline = backends[0];
        var baseMap = capturesByBackend[baseline.Backend];

        for (int i = 1; i < backends.Count; i++)
        {
            var candidate = backends[i];
            var candMap = capturesByBackend[candidate.Backend];
            bool isD3D11VsVulkan =
                (baseline.Backend == ShaderPreviewBackendKind.Direct3D11 && candidate.Backend == ShaderPreviewBackendKind.Vulkan)
                || (baseline.Backend == ShaderPreviewBackendKind.Vulkan && candidate.Backend == ShaderPreviewBackendKind.Direct3D11);
            double minSsim = isD3D11VsVulkan ? 0.90 : 0.80;

            foreach (var mode in CrossBackendModes)
            {
                var refCap = baseMap[mode];
                var actCap = candMap[mode];

                if (mode == Scene3DDiagnosticBufferMode.ObjectId)
                {
                    Assert.NotNull(refCap.ObjectIdBuffer);
                    Assert.NotNull(actCap.ObjectIdBuffer);
                    var cov = VisualImageMetrics.CompareGeometryCoverageFromObjectIds(
                        width, height, refCap.ObjectIdBuffer!, actCap.ObjectIdBuffer!);
                    _output.WriteLine($"[{baseline.Backend} vs {candidate.Backend} ObjectId] IoU={cov.IntersectionOverUnion:F4}, missing={cov.MissingGeometryPixels}, extra={cov.ExtraGeometryPixels}");
                    Assert.True(
                        cov.IntersectionOverUnion >= 0.95,
                        $"{baseline.Backend} vs {candidate.Backend} ObjectId occupancy IoU {cov.IntersectionOverUnion:F4} fell below 0.95.");
                }
                else if (mode == Scene3DDiagnosticBufferMode.MaterialId)
                {
                    Assert.NotNull(refCap.MaterialIdBuffer);
                    Assert.NotNull(actCap.MaterialIdBuffer);
                    var cov = VisualImageMetrics.CompareGeometryCoverageFromObjectIds(
                        width, height, refCap.MaterialIdBuffer!, actCap.MaterialIdBuffer!);
                    _output.WriteLine($"[{baseline.Backend} vs {candidate.Backend} MaterialId] IoU={cov.IntersectionOverUnion:F4}, missing={cov.MissingGeometryPixels}, extra={cov.ExtraGeometryPixels}");
                    Assert.True(
                        cov.IntersectionOverUnion >= 0.95,
                        $"{baseline.Backend} vs {candidate.Backend} MaterialId occupancy IoU {cov.IntersectionOverUnion:F4} fell below 0.95.");
                }
                else
                {
                    var (metrics, _, _, _) = VisualImageMetrics.Compare(refCap.Image, actCap.Image);
                    _output.WriteLine($"[{baseline.Backend} vs {candidate.Backend} {mode}] MAE={metrics.MaeRgb:F3}, SSIM={metrics.Ssim:F4} (min {minSsim:F2})");
                    Assert.True(
                        metrics.Ssim >= minSsim,
                        $"{baseline.Backend} vs {candidate.Backend} mode '{mode}' SSIM {metrics.Ssim:F4} fell below {minSsim:F2}.");
                }
            }
        }
    }

    [Fact]
    public void ExtendedComparisonMetrics_And_VisualDiffMaps_VerifyAll9MetricsAndMaps()
    {
        const int width = 16;
        const int height = 16;
        int totalPixels = width * height;

        var baseImg = CreateVariedTestImage(width, height, maxChannel: 180);
        var identicalImg = new VisualImageBuffer(width, height, (byte[])baseImg.Rgba8.Clone());

        var (exactMetrics, _, exactPassed, exactFailures) = VisualImageMetrics.Compare(baseImg, identicalImg);
        Assert.True(exactPassed, string.Join("; ", exactFailures));
        Assert.True(exactMetrics.PsnrApplicable);
        Assert.True(double.IsPositiveInfinity(exactMetrics.PsnrDb));
        Assert.Equal(1.0, exactMetrics.Ssim, precision: 12);
        Assert.Equal(0.0, exactMetrics.MaeRgb, precision: 12);
        Assert.Equal(0.0, exactMetrics.RmseRgb, precision: 12);
        Assert.Equal(0.0, exactMetrics.LuminanceMae, precision: 12);
        Assert.Equal(0.0, exactMetrics.LuminanceRmse, precision: 12);
        Assert.Equal(0.0, exactMetrics.LuminanceBias, precision: 12);
        Assert.Equal(0.0, exactMetrics.AlphaMae, precision: 12);
        Assert.Equal(0.0, exactMetrics.AlphaRmse, precision: 12);
        Assert.Equal(0, exactMetrics.AlphaMaxAbsDiff);

        var (nonApplicableMetrics, _, nonApplicablePassed, nonApplicableFailures) = VisualImageMetrics.Compare(
            baseImg,
            identicalImg,
            thresholds: new VisualComparisonThresholds(MinPsnrDb: 30.0),
            psnrApplicable: false);
        Assert.False(nonApplicableMetrics.PsnrApplicable);
        Assert.True(double.IsNaN(nonApplicableMetrics.PsnrDb));
        Assert.False(nonApplicablePassed);
        Assert.Contains(nonApplicableFailures, static f => f.Contains("PSNR", StringComparison.OrdinalIgnoreCase));

        var (_, _, missingHdrPassed, missingHdrFailures) = VisualImageMetrics.Compare(
            baseImg,
            identicalImg,
            thresholds: new VisualComparisonThresholds(MaxHdrLinearMaeRgb: 0.25));
        Assert.False(missingHdrPassed);
        Assert.Contains(missingHdrFailures, static f => f.Contains("HDR", StringComparison.OrdinalIgnoreCase));

        var nanHdrRef = new Half[totalPixels * 4];
        var nanHdrAct = new Half[totalPixels * 4];
        Array.Fill(nanHdrRef, (Half)1.0f);
        Array.Fill(nanHdrAct, (Half)1.0f);
        nanHdrRef[0] = Half.NaN;
        nanHdrAct[0] = Half.NaN;
        var (nanHdrMetrics, _, nanHdrPassed, nanHdrFailures) = VisualImageMetrics.Compare(
            new VisualImageBuffer(width, height, (byte[])baseImg.Rgba8.Clone(), nanHdrRef),
            new VisualImageBuffer(width, height, (byte[])baseImg.Rgba8.Clone(), nanHdrAct),
            thresholds: new VisualComparisonThresholds(MaxHdrLinearMaeRgb: 1.0));
        Assert.True(nanHdrMetrics.HasHdrComparison);
        Assert.True(double.IsPositiveInfinity(nanHdrMetrics.HdrLinearMaeRgb));
        Assert.False(nanHdrPassed);
        Assert.Contains(nanHdrFailures, static f => f.Contains("HDR", StringComparison.OrdinalIgnoreCase));

        byte[] brighterPx = (byte[])baseImg.Rgba8.Clone();
        byte[] darkerPx = (byte[])baseImg.Rgba8.Clone();
        for (int i = 0; i < brighterPx.Length; i += 4)
        {
            brighterPx[i] = (byte)(brighterPx[i] + 20);
            brighterPx[i + 1] = (byte)(brighterPx[i + 1] + 20);
            brighterPx[i + 2] = (byte)(brighterPx[i + 2] + 20);

            darkerPx[i] = (byte)Math.Max(0, darkerPx[i] - 20);
            darkerPx[i + 1] = (byte)Math.Max(0, darkerPx[i + 1] - 20);
            darkerPx[i + 2] = (byte)Math.Max(0, darkerPx[i + 2] - 20);
        }
        var brighterImg = new VisualImageBuffer(width, height, brighterPx);
        var darkerImg = new VisualImageBuffer(width, height, darkerPx);

        var (brightMetrics, _, _, _) = VisualImageMetrics.Compare(baseImg, brighterImg);
        Assert.Equal(20.0, brightMetrics.MaeRgb, precision: 9);
        Assert.Equal(20.0, brightMetrics.RmseRgb, precision: 9);
        Assert.Equal(20.0 * Math.Log10(255.0 / 20.0), brightMetrics.PsnrDb, precision: 6);
        Assert.True(brightMetrics.Ssim < 1.0);
        Assert.Equal(20.0, brightMetrics.LuminanceMae, precision: 6);
        Assert.Equal(20.0, brightMetrics.LuminanceRmse, precision: 6);
        Assert.True(brightMetrics.LuminanceBias > 19.9, $"Expected positive LuminanceBias near +20, got {brightMetrics.LuminanceBias:F4}.");

        var (darkMetrics, _, _, _) = VisualImageMetrics.Compare(baseImg, darkerImg);
        Assert.True(darkMetrics.LuminanceBias < 0.0, $"Expected negative LuminanceBias for darker actual, got {darkMetrics.LuminanceBias:F4}.");

        byte[] alphaActPx = (byte[])baseImg.Rgba8.Clone();
        for (int p = 0; p < totalPixels; p++)
        {
            if (p >= totalPixels / 2)
            {
                alphaActPx[p * 4 + 3] = 215;
            }
        }
        var alphaActImg = new VisualImageBuffer(width, height, alphaActPx);
        var (alphaMetrics, _, _, _) = VisualImageMetrics.Compare(baseImg, alphaActImg);
        Assert.Equal(20.0, alphaMetrics.AlphaMae, precision: 9);
        Assert.Equal(Math.Sqrt(800.0), alphaMetrics.AlphaRmse, precision: 9);
        Assert.Equal(40, alphaMetrics.AlphaMaxAbsDiff);

        var refNormPx = new byte[totalPixels * 4];
        var actNormPx = new byte[totalPixels * 4];
        var refNormFloats = new float[totalPixels * 4];
        var actNormFloats = new float[totalPixels * 4];
        float invSqrt2 = MathF.Sqrt(0.5f);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int p = y * width + x;
                int o = p * 4;
                if (y < 4)
                {
                    refNormPx[o] = 128; refNormPx[o + 1] = 128; refNormPx[o + 2] = 128; refNormPx[o + 3] = 0;
                    actNormPx[o] = 128; actNormPx[o + 1] = 128; actNormPx[o + 2] = 128; actNormPx[o + 3] = 0;
                    refNormFloats[o + 3] = 0f;
                    actNormFloats[o + 3] = 0f;
                    continue;
                }

                WriteEncodedNormal(refNormPx, o, 0f, 0f, 1f);
                refNormFloats[o] = 0f; refNormFloats[o + 1] = 0f; refNormFloats[o + 2] = 1f; refNormFloats[o + 3] = 1f;

                if (y < 8)
                {
                    WriteEncodedNormal(actNormPx, o, 0f, 0f, 1f);
                    actNormFloats[o] = 0f; actNormFloats[o + 1] = 0f; actNormFloats[o + 2] = 1f; actNormFloats[o + 3] = 1f;
                }
                else if (y < 12)
                {
                    WriteEncodedNormal(actNormPx, o, invSqrt2, 0f, invSqrt2);
                    actNormFloats[o] = invSqrt2; actNormFloats[o + 1] = 0f; actNormFloats[o + 2] = invSqrt2; actNormFloats[o + 3] = 1f;
                }
                else
                {
                    WriteEncodedNormal(actNormPx, o, 1f, 0f, 0f);
                    actNormFloats[o] = 1f; actNormFloats[o + 1] = 0f; actNormFloats[o + 2] = 0f; actNormFloats[o + 3] = 1f;
                }
            }
        }
        var refNormImg = new VisualImageBuffer(width, height, refNormPx);
        var actNormImg = new VisualImageBuffer(width, height, actNormPx);
        var normalMetricsRgba = VisualImageMetrics.CompareNormals(refNormImg, actNormImg);
        Assert.Equal(12 * width, normalMetricsRgba.ValidNormalPixelCount);
        Assert.Equal(0.75, normalMetricsRgba.ValidNormalRatio, precision: 9);
        Assert.InRange(normalMetricsRgba.MeanAngularErrorDegrees, 45.0 - 1.5, 45.0 + 1.5);
        Assert.InRange(normalMetricsRgba.P95AngularErrorDegrees, 90.0 - 1.5, 90.0 + 1.5);
        Assert.InRange(normalMetricsRgba.MaxAngularErrorDegrees, 90.0 - 1.5, 90.0 + 1.5);

        var normalMetricsFloat = VisualImageMetrics.CompareNormals(width, height, refNormFloats, actNormFloats, channelCount: 4);
        Assert.Equal(12 * width, normalMetricsFloat.ValidNormalPixelCount);
        Assert.Equal(45.0, normalMetricsFloat.MeanAngularErrorDegrees, precision: 4);
        Assert.Equal(90.0, normalMetricsFloat.P95AngularErrorDegrees, precision: 4);
        Assert.Equal(90.0, normalMetricsFloat.MaxAngularErrorDegrees, precision: 4);

        var refLinDepth = new float[totalPixels];
        var actLinDepth = new float[totalPixels];
        for (int p = 0; p < totalPixels; p++)
        {
            if (p < totalPixels / 2)
            {
                refLinDepth[p] = 0.25f;
                actLinDepth[p] = 0.30f;
            }
            else
            {
                refLinDepth[p] = 1.0f;
                actLinDepth[p] = 1.0f;
            }
        }
        var depthMetrics = VisualImageMetrics.CompareDepth(width, height, refLinDepth, actLinDepth, farThreshold: 0.9999f);
        Assert.Equal(totalPixels / 2, depthMetrics.ValidDepthPixelCount);
        Assert.Equal(0.5, depthMetrics.ValidDepthRatio, precision: 9);
        Assert.Equal(0.05, depthMetrics.LinearDepthMae, precision: 5);
        Assert.Equal(0.05, depthMetrics.LinearDepthRmse, precision: 5);
        Assert.Equal(0.05, depthMetrics.LinearDepthMaxAbsDiff, precision: 5);
        Assert.Equal(0.20, depthMetrics.RelativeDepthMae, precision: 5);

        const float nearClip = 0.5f;
        const float farClip = 100.0f;
        var refRawDepth = new float[totalPixels];
        var actRawDepth = new float[totalPixels];
        float eyeRef = 10.0f;
        float eyeAct = 20.0f;
        float zRef = ((farClip * eyeRef) - (nearClip * farClip)) / (eyeRef * (farClip - nearClip));
        float zAct = ((farClip * eyeAct) - (nearClip * farClip)) / (eyeAct * (farClip - nearClip));
        float rawReversedRef = 1.0f - zRef;
        float rawReversedAct = 1.0f - zAct;
        for (int p = 0; p < totalPixels; p++)
        {
            if (p < totalPixels / 4)
            {
                refRawDepth[p] = rawReversedRef;
                actRawDepth[p] = rawReversedAct;
            }
            else
            {
                refRawDepth[p] = 0.0f;
                actRawDepth[p] = 0.0f;
            }
        }
        var rawDepthMetrics = VisualImageMetrics.CompareRawDepth(
            width, height, refRawDepth, actRawDepth, nearClip, farClip, reversedZ: true, farThreshold: 0.9999f);
        Assert.Equal(totalPixels / 4, rawDepthMetrics.ValidDepthPixelCount);
        Assert.Equal(0.10, rawDepthMetrics.LinearDepthMae, precision: 4);
        Assert.Equal(0.10, rawDepthMetrics.LinearDepthRmse, precision: 4);
        Assert.Equal(1.00, rawDepthMetrics.RelativeDepthMae, precision: 3);

        var refCovered = new bool[totalPixels];
        var actCovered = new bool[totalPixels];
        var refObjIds = new int[totalPixels];
        var actObjIds = new int[totalPixels];
        var covRefDepth = new float[totalPixels];
        var covActDepth = new float[totalPixels];
        for (int p = 0; p < totalPixels; p++)
        {
            bool r = p < 128;
            bool a = p >= 32 && p < 192;
            refCovered[p] = r;
            actCovered[p] = a;
            refObjIds[p] = r ? 1 : 0;
            actObjIds[p] = a ? 1 : 0;
            covRefDepth[p] = r ? 0.4f : 1.0f;
            covActDepth[p] = a ? 0.4f : 1.0f;
        }
        var covBool = VisualImageMetrics.CompareGeometryCoverage(width, height, refCovered, actCovered);
        var covIds = VisualImageMetrics.CompareGeometryCoverageFromObjectIds(width, height, refObjIds, actObjIds);
        var covDepth = VisualImageMetrics.CompareGeometryCoverageFromDepth(width, height, covRefDepth, covActDepth);
        foreach (var cov in new[] { covBool, covIds, covDepth })
        {
            Assert.Equal(128, cov.CoveredReferencePixels);
            Assert.Equal(160, cov.CoveredActualPixels);
            Assert.Equal(96, cov.IntersectionPixels);
            Assert.Equal(32, cov.MissingGeometryPixels);
            Assert.Equal(64, cov.ExtraGeometryPixels);
            Assert.Equal(96.0 / 192.0, cov.IntersectionOverUnion, precision: 9);
            Assert.Equal(96.0 / totalPixels, cov.CoverageMismatchRatio, precision: 9);
        }

        var ampDiffMap = VisualImageMetrics.GenerateAmplifiedDiffMap(baseImg, brighterImg, amplification: 4f);
        var lumBrightDiffMap = VisualImageMetrics.GenerateLuminanceDiffMap(baseImg, brighterImg, amplification: 4f);
        var lumDarkDiffMap = VisualImageMetrics.GenerateLuminanceDiffMap(baseImg, darkerImg, amplification: 4f);
        var alphaDiffMap = VisualImageMetrics.GenerateAlphaDiffMap(baseImg, alphaActImg, amplification: 4f);
        var normalDiffMap = VisualImageMetrics.GenerateNormalAngularErrorMap(refNormImg, actNormImg, maxAngleDegrees: 90f);
        var depthDiffMap = VisualImageMetrics.GenerateDepthDiffMap(width, height, refLinDepth, actLinDepth, amplification: 10f);
        var covDiffMapBool = VisualImageMetrics.GenerateGeometryCoverageDiffMap(width, height, refCovered, actCovered);
        var covDiffMapIds = VisualImageMetrics.GenerateGeometryCoverageDiffMap(width, height, refObjIds, actObjIds);
        var covDiffMapDepth = VisualImageMetrics.GenerateGeometryCoverageDiffMap(width, height, covRefDepth, covActDepth);

        Assert.True(lumBrightDiffMap.Rgba8[0] > lumBrightDiffMap.Rgba8[2], "Positive luminance diff map should emphasize red.");
        Assert.True(lumDarkDiffMap.Rgba8[2] > lumDarkDiffMap.Rgba8[0], "Negative luminance diff map should emphasize blue.");

        VisualImageBuffer[] allDiffMaps =
        [
            ampDiffMap,
            lumBrightDiffMap,
            lumDarkDiffMap,
            alphaDiffMap,
            normalDiffMap,
            depthDiffMap,
            covDiffMapBool,
            covDiffMapIds,
            covDiffMapDepth
        ];
        foreach (var map in allDiffMaps)
        {
            Assert.Equal(width, map.Width);
            Assert.Equal(height, map.Height);
            Assert.True(CountNonBlackPixels(map) > 0, "Generated diff map must contain non-black signal pixels.");
            byte[] png = VisualPngCodec.EncodeRgba8(map);
            var decoded = VisualPngCodec.DecodeRgba8(png);
            var (roundTrip, _, _, _) = VisualImageMetrics.Compare(map, decoded);
            Assert.Equal(0.0, roundTrip.MaeRgb, precision: 12);
            Assert.Equal(0.0, roundTrip.MaeA, precision: 12);
            Assert.Equal(0, roundTrip.MaxAbsDiffRgb);
        }
    }

    [Fact]
    public void AutomaticDivergenceDetection_And_Attribution_IdentifiesResponsibleObjectMaterialTextureShaderVariantAndPass()
    {
        var preferred = ResolvePreferredBackend();
        var service = new Scene3DVisualCaptureService();

        const int synthWidth = 320;
        const int synthHeight = 180;
        var baseSynth = SyntheticVisualReferenceBuilder.BuildReferenceScene(synthWidth, synthHeight, animationTimeSeconds: 0.5f);
        var targetRoi = baseSynth.RegionsOfInterest.Single(static r => r.ProbeKind == VisualReferenceProbeKind.ColorChart);

        var synthRequest = new VisualCaptureRequest(
            Backend: preferred.Backend,
            ForceSoftware: preferred.ForceSoftware,
            Width: synthWidth,
            Height: synthHeight,
            Camera: baseSynth.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            CaptureHdrPixels: false,
            AnimationTimeSeconds: baseSynth.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: baseSynth.ParticleSimulationTimeSeconds,
            CaptureIdBuffers: true,
            CaptureDrawAttributions: true);

        var refSynth = service.CaptureSyntheticScene(baseSynth, synthRequest);
        Assert.NotNull(refSynth.ObjectIdBuffer);
        Assert.NotNull(refSynth.MaterialIdBuffer);
        Assert.NotNull(refSynth.DrawAttributionsByItemIndex);
        Assert.NotNull(refSynth.DrawAttributionsByMaterialKey);

        int targetObjectId = FindDominantPositiveIdInRoi(refSynth.ObjectIdBuffer!, synthWidth, synthHeight, targetRoi);
        Assert.True(targetObjectId > 0, "Expected non-zero ObjectId inside ColorChart ROI.");
        int targetItemIndex = targetObjectId - 1;
        var targetDraw = baseSynth.Draws.Single(d => d.ItemIndex == targetItemIndex);
        int targetMaterialKey = targetDraw.MaterialKey;
        Assert.Equal(1, baseSynth.Draws.Count(d => d.MaterialKey == targetMaterialKey));

        var perturbedMaterials = baseSynth.Materials
            .Select(m => m.MaterialKey == targetMaterialKey
                ? m with { Data = m.Data with { BaseColorLinear = new NumericsVector4(0.05f, 0.95f, 0.08f, 1.0f) } }
                : m)
            .ToArray();
        var perturbedSynth = baseSynth with { Materials = perturbedMaterials };
        var actSynth = service.CaptureSyntheticScene(perturbedSynth, synthRequest);

        Assert.NotNull(actSynth.ObjectIdBuffer);
        Assert.NotNull(actSynth.MaterialIdBuffer);
        Assert.NotNull(actSynth.DrawAttributionsByItemIndex);
        Assert.NotNull(actSynth.DrawAttributionsByMaterialKey);
        Assert.True(actSynth.DrawAttributionsByItemIndex!.TryGetValue(targetItemIndex, out var expectedAttr));
        Assert.NotNull(expectedAttr);

        var synthAnalysis = VisualDivergenceAnalyzer.Analyze(
            refSynth.Image,
            actSynth.Image,
            objectIdBuffer: actSynth.ObjectIdBuffer,
            materialIdBuffer: actSynth.MaterialIdBuffer,
            drawAttributionsByItemIndex: actSynth.DrawAttributionsByItemIndex,
            drawAttributionsByMaterialKey: actSynth.DrawAttributionsByMaterialKey);

        Assert.True(synthAnalysis.Regions.Count >= 1, "Expected at least 1 automatically detected divergent region.");
        var primaryRegion = synthAnalysis.Regions[0];
        Assert.True(primaryRegion.SeverityScore > 0.0);
        Assert.True(
            RegionsOverlap(primaryRegion, targetRoi),
            $"Detected region ({primaryRegion.X},{primaryRegion.Y} {primaryRegion.Width}x{primaryRegion.Height}) does not overlap ColorChart ROI ({targetRoi.X},{targetRoi.Y} {targetRoi.Width}x{targetRoi.Height}).");
        Assert.NotEmpty(primaryRegion.Attributions);

        var topAttr = primaryRegion.Attributions[0];
        Assert.True(topAttr.ShareOfRegionDivergentPixels > 0.70, $"Expected dominant share > 0.70, got {topAttr.ShareOfRegionDivergentPixels:F4}.");
        Assert.NotNull(topAttr.Draw);
        Assert.Equal(expectedAttr!.ItemIndex, topAttr.Draw!.ItemIndex);
        Assert.Equal(expectedAttr.GameObjectName, topAttr.Draw.GameObjectName);
        Assert.Equal(expectedAttr.MaterialKey, topAttr.Draw.MaterialKey);
        Assert.Equal(expectedAttr.MaterialName, topAttr.Draw.MaterialName);
        Assert.Equal(expectedAttr.ShaderName, topAttr.Draw.ShaderName);
        Assert.Equal(expectedAttr.VariantKey, topAttr.Draw.VariantKey);
        Assert.Equal(expectedAttr.PassName, topAttr.Draw.PassName);
        Assert.False(string.IsNullOrWhiteSpace(topAttr.Draw.GameObjectName));
        Assert.False(string.IsNullOrWhiteSpace(topAttr.Draw.MaterialName));
        Assert.False(string.IsNullOrWhiteSpace(topAttr.Draw.ShaderName));
        Assert.False(string.IsNullOrWhiteSpace(topAttr.Draw.VariantKey));
        Assert.False(string.IsNullOrWhiteSpace(topAttr.Draw.PassName));

        string corpusRoot = LocateVisualReferenceRoot();
        string? diagRoot = GetOptionalDiagArtifactRoot();
        string[] targetFolders =
        [
            "2022.3.62f3-BuiltIn-Linear",
            "6000.0.85f2-Urp-Linear"
        ];

        foreach (string folder in targetFolders)
        {
            string metaPath = Path.Combine(corpusRoot, folder, "OverviewMain.metadata.json");
            string imgPath = Path.Combine(corpusRoot, folder, "OverviewMain.png");
            string bundlePath = Path.Combine(corpusRoot, folder, "visual_reference_scene.bundle");
            var metadata = LoadReferenceMetadata(metaPath) with
            {
                ReferenceImagePath = imgPath,
                BundlePath = bundlePath
            };
            var refImage = VisualPngCodec.LoadRgba8(imgPath);

            var unityRequest = new VisualCaptureRequest(
                Backend: preferred.Backend,
                ForceSoftware: preferred.ForceSoftware,
                Width: metadata.Resolution.Width,
                Height: metadata.Resolution.Height,
                Camera: metadata.CameraSettings,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: metadata.VolumeSettings.FogEnabled,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: metadata.AnimationTime.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: metadata.AnimationTime.ParticleSimulationTimeSeconds,
                CaptureIdBuffers: true,
                CaptureDrawAttributions: true);

            var actual = service.CaptureUnityBundleScene(bundlePath, unityRequest);
            string? artifactDir = diagRoot != null ? Path.Combine(diagRoot, "diagnostics-compare", folder) : null;
            var report = service.CompareWithDiagnostics(
                metadata,
                refImage,
                actual,
                artifactOutputDir: artifactDir);

            Assert.NotNull(report.DivergenceAnalysis);
            Assert.True(report.DivergenceAnalysis!.Regions.Count >= 1, $"{folder}: expected at least 1 divergent region.");
            Assert.True(report.DivergenceAnalysis.TopCulprits.Count >= 1, $"{folder}: expected at least 1 top culprit.");

            var attributedCulprits = report.DivergenceAnalysis.TopCulprits
                .Where(static c => c.Draw != null)
                .ToArray();
            Assert.NotEmpty(attributedCulprits);

            var leadingDraw = attributedCulprits[0].Draw!;
            _output.WriteLine(
                $"[{folder}] regions={report.DivergenceAnalysis.Regions.Count}, topCulprit={leadingDraw.GameObjectName}, " +
                $"mat={leadingDraw.MaterialName}, shader={leadingDraw.ShaderName}, variant={leadingDraw.VariantKey}, pass={leadingDraw.PassName}, textures={leadingDraw.Textures.Count}");
            Assert.False(string.IsNullOrWhiteSpace(leadingDraw.GameObjectName));
            Assert.False(string.IsNullOrWhiteSpace(leadingDraw.MaterialName));
            Assert.False(string.IsNullOrWhiteSpace(leadingDraw.ShaderName));
            Assert.True(!string.IsNullOrWhiteSpace(leadingDraw.VariantKey) || leadingDraw.Keywords.Count > 0,
                $"{folder}: expected VariantKey or Keywords on top culprit.");
            Assert.False(string.IsNullOrWhiteSpace(leadingDraw.PassName));
            Assert.True(leadingDraw.RenderQueue >= 0);
            Assert.Contains(attributedCulprits, static c => c.Draw!.Textures.Count > 0);

            string json = report.ToJson();
            var roundTripped = VisualComparisonReport.FromJson(json);
            Assert.NotNull(roundTripped.DivergenceAnalysis);
            Assert.Equal(report.DivergenceAnalysis.TotalDivergentPixels, roundTripped.DivergenceAnalysis!.TotalDivergentPixels);
            Assert.Equal(report.DivergenceAnalysis.Regions.Count, roundTripped.DivergenceAnalysis.Regions.Count);
            Assert.Equal(report.DivergenceAnalysis.TopCulprits.Count, roundTripped.DivergenceAnalysis.TopCulprits.Count);
            Assert.Equal(report.FullFrameMetrics.LuminanceMae, roundTripped.FullFrameMetrics.LuminanceMae, precision: 9);
            Assert.Equal(report.FullFrameMetrics.LuminanceRmse, roundTripped.FullFrameMetrics.LuminanceRmse, precision: 9);
            Assert.Equal(report.FullFrameMetrics.LuminanceBias, roundTripped.FullFrameMetrics.LuminanceBias, precision: 9);
            Assert.Equal(report.FullFrameMetrics.AlphaMae, roundTripped.FullFrameMetrics.AlphaMae, precision: 9);
            Assert.Equal(report.FullFrameMetrics.AlphaRmse, roundTripped.FullFrameMetrics.AlphaRmse, precision: 9);
            Assert.Equal(report.FullFrameMetrics.AlphaMaxAbsDiff, roundTripped.FullFrameMetrics.AlphaMaxAbsDiff);

            var roundTrippedLead = roundTripped.DivergenceAnalysis.TopCulprits.First(static c => c.Draw != null).Draw!;
            Assert.Equal(leadingDraw.GameObjectName, roundTrippedLead.GameObjectName);
            Assert.Equal(leadingDraw.MaterialName, roundTrippedLead.MaterialName);
            Assert.Equal(leadingDraw.ShaderName, roundTrippedLead.ShaderName);
            Assert.Equal(leadingDraw.VariantKey, roundTrippedLead.VariantKey);
            Assert.Equal(leadingDraw.PassName, roundTrippedLead.PassName);
            Assert.Equal(leadingDraw.RenderQueue, roundTrippedLead.RenderQueue);
            Assert.Equal(leadingDraw.Textures.Count, roundTrippedLead.Textures.Count);

            string markdown = roundTripped.FormatMarkdownSummary();
            Assert.Contains("## Divergence Analysis", markdown, StringComparison.Ordinal);
            Assert.Contains("### Top Culprits", markdown, StringComparison.Ordinal);
            Assert.Contains(leadingDraw.GameObjectName, markdown, StringComparison.Ordinal);
            Assert.Contains(leadingDraw.MaterialName, markdown, StringComparison.Ordinal);

            if (artifactDir != null)
            {
                Assert.True(Directory.Exists(artifactDir));
                Assert.True(File.Exists(Path.Combine(artifactDir, "report.json")));
                Assert.True(File.Exists(Path.Combine(artifactDir, "summary.md")));
            }
        }
    }

    [Fact]
    public void DiagnosticResources_DisabledByDefault_ZeroOverheadAndImmediateReleaseOnReturnToNone()
    {
        Assert.Equal(Scene3DDiagnosticBufferMode.None, Scene3DShaderRenderOptions.UnifiedDefault.DiagnosticMode);
        Assert.False(Scene3DShaderRenderOptions.UnifiedDefault.CaptureIdBuffers);

        var preferred = ResolvePreferredBackend();
        const int width = 160;
        const int height = 120;
        var synthScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(
            VisualReferenceProbeKind.ColorChart, width, height);
        var (viewRh, projGl, eyeRh) = Scene3DVisualCaptureService.BuildSceneRendererCamera(synthScene.Camera, width, height);
        var (viewUnity, projUnity, eyeUnity) = ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var draws = synthScene.Draws
            .Select(static d => new Scene3DShaderDraw(
                ItemIndex: d.ItemIndex,
                MaterialKey: d.MaterialKey,
                MeshKey: d.MeshKey,
                WorldUnity: d.WorldUnity,
                ViewDepth: d.ViewDepth,
                IsFallbackPbr: true,
                CastShadows: d.CastShadows ? Renderer.ShadowCastingModeOn : Renderer.ShadowCastingModeOff,
                ReceiveShadows: (byte)(d.ReceiveShadows ? 1 : 0),
                ReflectionProbeIndex: d.ReflectionProbeIndex,
                WorldCenterUnity: d.WorldCenterUnity,
                WorldBoundsExtentUnity: d.WorldBoundsExtentUnity))
            .ToArray();

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(preferred.Backend, preferred.ForceSoftware);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        foreach (var mesh in synthScene.Meshes)
        {
            renderer.AddMesh(mesh.MeshKey, mesh.Vertices, mesh.Indices);
        }
        foreach (var mat in synthScene.Materials)
        {
            renderer.SetFallbackMaterial(mat.MaterialKey, mat.Data);
        }

        var baselineFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);

        Assert.False(renderer.DiagnosticResourcesAllocated);
        Assert.Equal(0L, renderer.DiagnosticGpuBytes);
        Assert.Empty(baselineFrame.Depth);
        Assert.Null(baselineFrame.ObjectIdBuffer);
        Assert.Null(baselineFrame.MaterialIdBuffer);
        Assert.Null(baselineFrame.PrePostProcessingHdrRgba);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, baselineFrame.ActiveDiagnosticMode);

        var normalsFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { DiagnosticMode = Scene3DDiagnosticBufferMode.Normals },
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);
        Assert.Equal(Scene3DDiagnosticBufferMode.Normals, normalsFrame.ActiveDiagnosticMode);
        Assert.True(renderer.DiagnosticResourcesAllocated);
        Assert.True(renderer.DiagnosticGpuBytes > 0L);

        var gbufferFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { DiagnosticMode = Scene3DDiagnosticBufferMode.GBuffer },
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);
        Assert.Equal(Scene3DDiagnosticBufferMode.GBuffer, gbufferFrame.ActiveDiagnosticMode);
        Assert.True(renderer.DiagnosticResourcesAllocated);
        Assert.True(renderer.DiagnosticGpuBytes > 0L);

        var prePostFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { DiagnosticMode = Scene3DDiagnosticBufferMode.PrePostProcessing },
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);
        Assert.Equal(Scene3DDiagnosticBufferMode.PrePostProcessing, prePostFrame.ActiveDiagnosticMode);
        Assert.NotNull(prePostFrame.PrePostProcessingHdrRgba);
        Assert.True(renderer.DiagnosticResourcesAllocated);
        Assert.True(renderer.DiagnosticGpuBytes > 0L);

        var idFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault with { CaptureIdBuffers = true },
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);
        Assert.NotNull(idFrame.ObjectIdBuffer);
        Assert.NotNull(idFrame.MaterialIdBuffer);
        Assert.True(renderer.DiagnosticResourcesAllocated);
        Assert.True(renderer.DiagnosticGpuBytes > 0L);

        var restoredFrame = renderer.Render(
            draws, viewUnity, projUnity, eyeUnity, width, height,
            synthScene.AnimationTimeSeconds, CancellationToken.None,
            Scene3DShaderRenderOptions.UnifiedDefault,
            sceneLighting: synthScene.EffectiveLighting,
            cameraNear: synthScene.Camera.NearClip,
            cameraFar: synthScene.Camera.FarClip);
        Assert.False(renderer.DiagnosticResourcesAllocated);
        Assert.Equal(0L, renderer.DiagnosticGpuBytes);
        Assert.Null(restoredFrame.ObjectIdBuffer);
        Assert.Null(restoredFrame.MaterialIdBuffer);
        Assert.Null(restoredFrame.PrePostProcessingHdrRgba);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, restoredFrame.ActiveDiagnosticMode);
    }

    [Fact]
    public void Scene3DPreviewViewModel_DiagnosticBufferModes_DefaultOffAndCycleAll26Modes()
    {
        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        Assert.Equal(0, vm.SelectedDiagnosticBufferModeIndex);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.False(vm.IsDiagnosticBufferModeActive);
        Assert.Equal(27, vm.DiagnosticBufferModeOptions.Count);
        Assert.Equal(string.Empty, vm.DiagnosticBufferLegendText);

        int filtersChangedCount = 0;
        int modeChangedCount = 0;
        Scene3DDiagnosticBufferMode lastMode = Scene3DDiagnosticBufferMode.None;
        vm.FiltersChanged += () => filtersChangedCount++;
        vm.DiagnosticBufferModeChanged += mode =>
        {
            modeChangedCount++;
            lastMode = mode;
        };

        for (int i = 1; i <= 26; i++)
        {
            filtersChangedCount = 0;
            modeChangedCount = 0;
            lastMode = Scene3DDiagnosticBufferMode.None;

            vm.SelectedDiagnosticBufferModeIndex = i;

            var expected = (Scene3DDiagnosticBufferMode)i;
            Assert.Equal(expected, vm.DiagnosticBufferMode);
            Assert.True(vm.IsDiagnosticBufferModeActive);
            Assert.False(string.IsNullOrWhiteSpace(vm.DiagnosticBufferLegendText));
            Assert.Equal(1, filtersChangedCount);
            Assert.Equal(1, modeChangedCount);
            Assert.Equal(expected, lastMode);
        }

        vm.ClearScene();
        Assert.Equal(0, vm.SelectedDiagnosticBufferModeIndex);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.False(vm.IsDiagnosticBufferModeActive);
        Assert.Equal(string.Empty, vm.DiagnosticBufferLegendText);
        Assert.Equal(0, vm.SelectedShadingModeIndex);

        Assert.Equal(30, vm.ShadingModeOptions.Count);
        Assert.Equal(30, vm.ShadingModeOptions.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("Lit PBR", vm.ShadingModeOptions[0]);
        Assert.Equal("Wireframe", vm.ShadingModeOptions[1]);
        Assert.Equal("Shading Heatmap", vm.ShadingModeOptions[2]);
        Assert.Equal("Bone Weights", vm.ShadingModeOptions[3]);
        Assert.Equal("Albedo", vm.ShadingModeOptions[4]);
        Assert.Equal("Post-Processing", vm.ShadingModeOptions[29]);

        vm.SelectedShadingModeIndex = 1;
        Assert.Equal((int)Scene3DDisplayMode.Wireframe, vm.SelectedDisplayModeIndex);
        Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.False(vm.HasShadingModeLegendText);

        vm.SelectedShadingModeIndex = 2;
        Assert.Equal((int)Scene3DDisplayMode.ShadingHeatmap, vm.SelectedDisplayModeIndex);
        Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.True(vm.HasShadingModeLegendText);
        Assert.Equal(vm.HeatmapLegendText, vm.ShadingModeLegendText);

        vm.SelectedShadingModeIndex = 3;
        Assert.Equal((int)Scene3DDisplayMode.LitPbr, vm.SelectedDisplayModeIndex);
        Assert.Equal(Scene3DMeshDebugMode.BoneWeights, vm.MeshDebugMode);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.True(vm.HasShadingModeLegendText);
        Assert.Equal(vm.MeshDebugLegendText, vm.ShadingModeLegendText);

        for (int idx = 4; idx < vm.ShadingModeOptions.Count; idx++)
        {
            vm.SelectedShadingModeIndex = idx;
            Assert.Equal((int)Scene3DDisplayMode.LitPbr, vm.SelectedDisplayModeIndex);
            Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
            Assert.Equal((Scene3DDiagnosticBufferMode)(idx - 3), vm.DiagnosticBufferMode);
            Assert.True(vm.HasShadingModeLegendText);
            Assert.Equal(vm.DiagnosticBufferLegendText, vm.ShadingModeLegendText);
            Assert.Equal(idx, vm.SelectedShadingModeIndex);
        }

        vm.SelectedShadingModeIndex = 0;
        Assert.Equal((int)Scene3DDisplayMode.LitPbr, vm.SelectedDisplayModeIndex);
        Assert.Equal(Scene3DMeshDebugMode.None, vm.MeshDebugMode);
        Assert.Equal(Scene3DDiagnosticBufferMode.None, vm.DiagnosticBufferMode);
        Assert.False(vm.HasShadingModeLegendText);
    }

    [Fact]
    public void NegativeFallbackMaterialKeys_And_DepthReadback_PreserveFullAttributionAndMetrics()
    {
        int[] sampleKeys =
        [
            0,
            1,
            42,
            Scene3DDiagnosticIdCodec.MaxNonNegativeMaterialKey,
            -1,
            -42,
            Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(5),
            Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(12345),
            Scene3DDiagnosticIdCodec.MinNegativeMaterialKey
        ];
        var seenEncoded = new HashSet<uint>();
        foreach (int key in sampleKeys)
        {
            uint encoded = Scene3DDiagnosticIdCodec.EncodeMaterialId(key);
            Assert.True(encoded > 0u && encoded <= (uint)Scene3DDiagnosticIdCodec.MaxRawId,
                $"MaterialKey {key} encoded to invalid 24-bit ID {encoded}.");
            Assert.True(seenEncoded.Add(encoded), $"Duplicate encoded MaterialId {encoded} for key {key}.");
            Assert.True(Scene3DDiagnosticIdCodec.TryDecodeMaterialKey((int)encoded, out int decoded));
            Assert.Equal(key, decoded);
        }
        Assert.False(Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(0, out _));
        Assert.False(Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(Scene3DDiagnosticIdCodec.NegativeMaterialIdFlag, out _));

        var preferred = ResolvePreferredBackend();
        const int width = 320;
        const int height = 180;
        var service = new Scene3DVisualCaptureService();
        var baseSynth = SyntheticVisualReferenceBuilder.BuildReferenceScene(width, height, animationTimeSeconds: 0.5f);

        var keyRemap = new Dictionary<int, int>();
        var remappedDraws = new SyntheticSceneDraw[baseSynth.Draws.Count];
        var remappedMaterials = new List<SyntheticMaterialAsset>(baseSynth.Draws.Count);
        var baseMatByKey = baseSynth.Materials.ToDictionary(static m => m.MaterialKey, static m => m.Data);
        for (int i = 0; i < baseSynth.Draws.Count; i++)
        {
            var d = baseSynth.Draws[i];
            int negKey = Scene3DShaderKeyCodec.LiveOverrideFallbackMaterialKey(d.ItemIndex);
            Assert.True(negKey < 0);
            keyRemap[d.ItemIndex] = negKey;
            remappedDraws[i] = d with { MaterialKey = negKey };
            remappedMaterials.Add(new SyntheticMaterialAsset(negKey, baseMatByKey[d.MaterialKey]));
        }
        var negScene = baseSynth with { Draws = remappedDraws, Materials = remappedMaterials };

        var normalReq = new VisualCaptureRequest(
            Backend: preferred.Backend,
            ForceSoftware: preferred.ForceSoftware,
            Width: width,
            Height: height,
            Camera: negScene.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            AnimationTimeSeconds: negScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: negScene.ParticleSimulationTimeSeconds);
        var normalCap = service.CaptureSyntheticScene(negScene, normalReq);
        Assert.NotNull(normalCap.DepthBuffer);
        Assert.Empty(normalCap.DepthBuffer!);

        var matIdCap = service.CaptureDiagnosticBuffer(
            negScene,
            normalReq with { CaptureIdBuffers = true, CaptureDrawAttributions = true },
            Scene3DDiagnosticBufferMode.MaterialId);
        Assert.True(ComputeNonBlackRatio(matIdCap.Image) > MinValidCoverageRatio,
            "Negative fallback MaterialKey scene rendered black in MaterialId mode.");
        Assert.NotNull(matIdCap.ObjectIdBuffer);
        Assert.NotNull(matIdCap.MaterialIdBuffer);
        Assert.NotNull(matIdCap.DrawAttributionsByMaterialKey);

        int coveredPixels = 0;
        for (int p = 0; p < matIdCap.ObjectIdBuffer!.Length; p++)
        {
            if (matIdCap.ObjectIdBuffer[p] > 0)
            {
                coveredPixels++;
                int matId = matIdCap.MaterialIdBuffer![p];
                Assert.True(matId > 0, $"Covered pixel {p} with negative MaterialKey collapsed to MaterialId == 0.");
                Assert.True(Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(matId, out int decodedKey));
                Assert.True(decodedKey < 0);
                Assert.True(matIdCap.DrawAttributionsByMaterialKey!.ContainsKey(decodedKey));
            }
        }
        Assert.True(coveredPixels > 1000);

        var targetRoi = negScene.RegionsOfInterest.Single(static r => r.ProbeKind == VisualReferenceProbeKind.ColorChart);
        int targetObjId = FindDominantPositiveIdInRoi(matIdCap.ObjectIdBuffer, width, height, targetRoi);
        Assert.True(Scene3DDiagnosticIdCodec.TryDecodeObjectItemIndex(targetObjId, out int targetItemIndex));
        int targetNegKey = keyRemap[targetItemIndex];
        var perturbedNegScene = negScene with
        {
            Materials = negScene.Materials
                .Select(m => m.MaterialKey == targetNegKey
                    ? m with { Data = m.Data with { BaseColorLinear = new NumericsVector4(0.05f, 0.95f, 0.08f, 1.0f) } }
                    : m)
                .ToArray()
        };
        var perturbedCap = service.CaptureSyntheticScene(
            perturbedNegScene,
            normalReq with { CaptureIdBuffers = true, CaptureDrawAttributions = true, CaptureDepthBuffer = true });

        var matOnlyAnalysis = VisualDivergenceAnalyzer.Analyze(
            normalCap.Image,
            perturbedCap.Image,
            objectIdBuffer: null,
            materialIdBuffer: perturbedCap.MaterialIdBuffer,
            drawAttributionsByItemIndex: null,
            drawAttributionsByMaterialKey: perturbedCap.DrawAttributionsByMaterialKey);
        Assert.NotEmpty(matOnlyAnalysis.Regions);
        Assert.NotEmpty(matOnlyAnalysis.Regions[0].Attributions);
        var topMatAttr = matOnlyAnalysis.Regions[0].Attributions[0];
        Assert.NotNull(topMatAttr.Draw);
        Assert.Equal(targetNegKey, topMatAttr.Draw!.MaterialKey);

        var rawDepthCap = service.CaptureDiagnosticBuffer(negScene, normalReq, Scene3DDiagnosticBufferMode.Depth);
        var linDepthCap = service.CaptureDiagnosticBuffer(negScene, normalReq, Scene3DDiagnosticBufferMode.LinearDepth);
        Assert.NotNull(rawDepthCap.DepthBuffer);
        Assert.Equal(width * height, rawDepthCap.DepthBuffer!.Length);
        Assert.NotNull(linDepthCap.DepthBuffer);
        Assert.Equal(width * height, linDepthCap.DepthBuffer!.Length);
        Assert.NotNull(perturbedCap.DepthBuffer);
        Assert.Equal(width * height, perturbedCap.DepthBuffer!.Length);

        var crossDepthMetrics = VisualImageMetrics.CompareRawDepth(
            width,
            height,
            rawDepthCap.DepthBuffer,
            rawDepthCap.DepthBuffer,
            negScene.Camera.NearClip,
            negScene.Camera.FarClip,
            reversedZ: false);
        Assert.True(crossDepthMetrics.ValidDepthPixelCount > 1000);
        Assert.Equal(0.0, crossDepthMetrics.LinearDepthMae, precision: 6);

        var linVsRaw = VisualImageMetrics.CompareDepth(width, height, linDepthCap.DepthBuffer, perturbedCap.DepthBuffer);
        Assert.True(linVsRaw.ValidDepthPixelCount > 1000);
        Assert.True(linVsRaw.LinearDepthMae < 1e-4, $"Expected captured linear depth parity, got MAE={linVsRaw.LinearDepthMae}.");

        var autoDepthReport = service.CompareWithDiagnostics(
            negScene.Metadata,
            normalCap.Image,
            perturbedCap,
            referenceDepth: linDepthCap.DepthBuffer);
        Assert.NotNull(autoDepthReport.DepthMetrics);
        Assert.True(autoDepthReport.DepthMetrics!.ValidDepthPixelCount > 1000);
        Assert.True(autoDepthReport.DepthMetrics.LinearDepthMae < 1e-4);
        Assert.NotNull(autoDepthReport.CoverageMetrics);
        Assert.True(autoDepthReport.CoverageMetrics!.IntersectionOverUnion > 0.99);
    }

    [Fact]
    public void MixedDeferredGBuffer_PreservesClearedSentinelAndAccurateNormalDecoding()
    {
        var preferred = ResolvePreferredBackend();
        const int width = 160;
        const int height = 160;
        const float near = 0.1f;
        const float far = 100f;
        var eye = new NumericsVector3(0f, 0f, 4f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, near, far);

        var env = new Scene3DEnvironmentInfo
        {
            AmbientMode = 3,
            AmbientSkyColor = new NumericsVector3(0.2f, 0.25f, 0.3f),
            AmbientEquatorColor = new NumericsVector3(0.15f, 0.15f, 0.18f),
            AmbientGroundColor = new NumericsVector3(0.1f, 0.1f, 0.1f)
        };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NumericsVector3(0f, 0f, -1f), NumericsVector3.One, 1.5f, 0f, true);
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, eye);

        ShaderPreviewRenderer.Vertex[] quadVerts =
        [
            new(new(-0.75f, -0.75f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 0.75f, -0.75f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new( 0.75f,  0.75f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
            new(new(-0.75f,  0.75f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
        ];
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];

        // Built-in Deferred: GBuffer2 stores unorm normal * 0.5 + 0.5 = (0.0, 1.0, 0.5) => normal (-1, +1, 0).
        // Double-biasing would produce (0.5, 1.0, 0.75) => R ~ 128 instead of R ~ 0.
        var builtInScene = BuildSyntheticDeferredScene(
            pipelineKind: RenderPipelineKind.BuiltIn,
            lightMode: "Deferred",
            keywords: ["UNITY_HDR_ON"],
            albedo: new NumericsVector4(0.8f, 0.2f, 0.1f, 1.0f),
            gbuffer2Normal: new NumericsVector4(0.0f, 1.0f, 0.5f, 1.0f),
            emission: new NumericsVector4(0.05f, 0.05f, 0.05f, 1.0f));

        // URP Deferred with _GBUFFER_NORMALS_OCT: pack (-1, 0, 0) via exact URP PackOctNormal888.
        var packedOct = UrpDeferredLighting.PackOctNormal888(new NumericsVector3(-1f, 0f, 0f));
        var urpOctScene = BuildSyntheticDeferredScene(
            pipelineKind: RenderPipelineKind.Urp,
            lightMode: "UniversalGBuffer",
            keywords: ["_GBUFFER_NORMALS_OCT"],
            albedo: new NumericsVector4(0.1f, 0.8f, 0.2f, 1.0f),
            gbuffer2Normal: new NumericsVector4(packedOct.X, packedOct.Y, packedOct.Z, 0.5f),
            emission: new NumericsVector4(0.05f, 0.05f, 0.05f, 1.0f));

        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(preferred.Backend, preferred.ForceSoftware);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMesh(1, quadVerts, quadIndices);
        renderer.AddMaterial(10, builtInScene);
        renderer.AddMaterial(11, urpOctScene);
        renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(
            BaseColorLinear: new NumericsVector4(0.2f, 0.3f, 0.9f, 1f),
            EmissionColorLinear: NumericsVector4.Zero,
            UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.4f,
            IsDoubleSided: true));

        var leftWorld = NumericsMatrix4x4.CreateTranslation(-1.1f, 0f, 0f);
        var rightWorld = NumericsMatrix4x4.CreateTranslation(1.1f, 0f, 0f);
        var diagOptions = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableSkybox = false,
            EnableShadows = false,
            EnableFog = false,
            DiagnosticMode = Scene3DDiagnosticBufferMode.GBuffer
        };

        // Mixed Built-in Deferred (left) + Fallback PBR (right) + open sky (top-left corner).
        Scene3DShaderDraw[] builtInMixedDraws =
        [
            new(0, 10, 1, leftWorld, 4f, IsFallbackPbr: false),
            new(1, -1, 1, rightWorld, 4f, IsFallbackPbr: true)
        ];
        var builtInFrame = renderer.Render(
            builtInMixedDraws, view, proj, eye, width, height, 0f, CancellationToken.None,
            diagOptions, sceneLighting: lighting, cameraNear: near, cameraFar: far);

        // Q2 (bottom-left panel: x in [0, 80), y in [80, 160)) holds world normals.
        var skyQ2 = SampleRgba(builtInFrame.RgbaPixels, width, 4, 84);
        Assert.True(Math.Max(skyQ2.R, Math.Max(skyQ2.G, skyQ2.B)) <= 2,
            $"Cleared -2 GBuffer2 sentinel leaked onto sky pixel in Q2: ({skyQ2.R},{skyQ2.G},{skyQ2.B}).");

        var deferredQ2 = SampleRgba(builtInFrame.RgbaPixels, width, 24, 120);
        Assert.True(deferredQ2.R <= 8 && deferredQ2.G >= 245 && deferredQ2.B is >= 118 and <= 138,
            $"Built-in Unorm GBuffer2 normal was distorted/double-biased: got ({deferredQ2.R},{deferredQ2.G},{deferredQ2.B}), expected ~(0,255,128).");

        var fallbackQ0 = SampleRgba(builtInFrame.RgbaPixels, width, 56, 40);
        Assert.True(fallbackQ0.B > fallbackQ0.R + 40,
            $"Fallback PBR quad in Q0 was overwritten by deferred sentinel: got ({fallbackQ0.R},{fallbackQ0.G},{fallbackQ0.B}).");

        // Mixed URP Octahedral Deferred (left) + Fallback PBR (right) + open sky.
        Scene3DShaderDraw[] urpOctMixedDraws =
        [
            new(0, 11, 1, leftWorld, 4f, IsFallbackPbr: false),
            new(1, -1, 1, rightWorld, 4f, IsFallbackPbr: true)
        ];
        var urpOctFrame = renderer.Render(
            urpOctMixedDraws, view, proj, eye, width, height, 0f, CancellationToken.None,
            diagOptions, sceneLighting: lighting, cameraNear: near, cameraFar: far);

        var urpSkyQ2 = SampleRgba(urpOctFrame.RgbaPixels, width, 4, 84);
        Assert.True(Math.Max(urpSkyQ2.R, Math.Max(urpSkyQ2.G, urpSkyQ2.B)) <= 2,
            $"Cleared -2 GBuffer2 sentinel leaked onto URP sky pixel in Q2: ({urpSkyQ2.R},{urpSkyQ2.G},{urpSkyQ2.B}).");

        var urpOctQ2 = SampleRgba(urpOctFrame.RgbaPixels, width, 24, 120);
        Assert.True(urpOctQ2.R <= 8 && urpOctQ2.G is >= 118 and <= 138 && urpOctQ2.B is >= 118 and <= 138,
            $"URP Octahedral GBuffer2 normal (-1,0,0) decoded inaccurately: got ({urpOctQ2.R},{urpOctQ2.G},{urpOctQ2.B}), expected ~(0,128,128).");
    }

    private static (byte R, byte G, byte B, byte A) SampleRgba(byte[] rgba, int width, int x, int y)
    {
        int o = (y * width + x) * 4;
        return (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]);
    }

    private static ShaderPreviewScene BuildSyntheticDeferredScene(
        RenderPipelineKind pipelineKind,
        string lightMode,
        string[] keywords,
        NumericsVector4 albedo,
        NumericsVector4 gbuffer2Normal,
        NumericsVector4 emission)
    {
        byte[] vsDxbc = BuildDiagTransformPosVsDxbc();
        byte[] psDxbc = BuildDiagDeferredGBufferPsDxbc(albedo, gbuffer2Normal, emission);
        ShaderPreviewBuffer[] mvpBuffers =
        [
            new ShaderPreviewBuffer("UnityPerDraw", 0, 64,
                [new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)]),
            new ShaderPreviewBuffer("UnityPerFrame", 1, 64,
                [new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)])
        ];
        var pass = new LegacyShaderPreviewPass(
            "Synthetic/DeferredDiag",
            "DeferredPass",
            lightMode,
            keywords,
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            new ShaderPreviewStage(vsDxbc, mvpBuffers, []),
            new ShaderPreviewStage(psDxbc, [], []));
        var g0 = new ShaderPreviewRenderTarget("_GBuffer0", 160);
        var g1 = new ShaderPreviewRenderTarget("_GBuffer1", 160);
        var g2 = new ShaderPreviewRenderTarget("_GBuffer2", 160);
        var g3 = new ShaderPreviewRenderTarget("_GBuffer3", 160);
        var draw = new ShaderPreviewDraw(pass, default) { Output = g0, AdditionalOutputs = [g1, g2, g3] };
        return new ShaderPreviewScene(
            ShaderName: "Synthetic/DeferredDiag",
            Geometry: ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [draw],
            AmbientLinear: new NumericsVector3(0.2f, 0.2f, 0.2f),
            Lights: [],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = pipelineKind == RenderPipelineKind.Urp,
            PipelineKind = pipelineKind
        };
    }

    private static byte[] BuildDiagTransformPosVsDxbc()
    {
        static uint EncodeDst(uint regType, uint mask) => (1u << 20) | (regType << 12) | (mask << 4) | 2u;
        static uint EncodeSrc(uint regType, uint swizzle) => (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;
        static uint EncodeCbSrc(uint swizzle) => (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

        byte[] isgn = BuildDiagDxbcSig([("POSITION", 0, 0, 3, 0, 7)]);
        byte[] osgn = BuildDiagDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 4u,
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 1u, 4u,
            (3u << 24) | 95u, EncodeDst(1, 0x7), 0u,
            (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
            (2u << 24) | 104u, 2u,
            (8u << 24) | 56u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x00), 0u, EncodeCbSrc(0xE4), 0u, 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x55), 0u, EncodeCbSrc(0xE4), 0u, 1u, EncodeSrc(0, 0xE4), 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0xAA), 0u, EncodeCbSrc(0xE4), 0u, 2u, EncodeSrc(0, 0xE4), 0u,
            (8u << 24) | 0u, EncodeDst(0, 0xF), 0u, EncodeSrc(0, 0xE4), 0u, EncodeCbSrc(0xE4), 0u, 3u,
            (8u << 24) | 56u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0x00), 0u, EncodeCbSrc(0xE4), 1u, 0u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0x55), 0u, EncodeCbSrc(0xE4), 1u, 1u, EncodeSrc(0, 0xE4), 1u,
            (10u << 24) | 50u, EncodeDst(0, 0xF), 1u, EncodeSrc(0, 0xAA), 0u, EncodeCbSrc(0xE4), 1u, 2u, EncodeSrc(0, 0xE4), 1u,
            (10u << 24) | 50u, EncodeDst(2, 0xF), 0u, EncodeSrc(0, 0xFF), 0u, EncodeCbSrc(0xE4), 1u, 3u, EncodeSrc(0, 0xE4), 1u,
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDiagDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", DiagWordsToBytes(words))]);
    }

    private static byte[] BuildDiagDeferredGBufferPsDxbc(
        NumericsVector4 albedo,
        NumericsVector4 encodedNormal,
        NumericsVector4 emission)
    {
        static uint EncodeDst(uint regType, uint mask) => (1u << 20) | (regType << 12) | (mask << 4) | 2u;
        static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);

        byte[] isgn = BuildDiagDxbcSig([("SV_Position", 0, 1, 3, 0, 15)]);
        byte[] osgn = BuildDiagDxbcSig([
            ("SV_Target", 0, 0, 3, 0, 15),
            ("SV_Target", 1, 0, 3, 1, 15),
            ("SV_Target", 2, 0, 3, 2, 15),
            ("SV_Target", 3, 0, 3, 3, 15)
        ]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 2u,
            (3u << 24) | 101u, EncodeDst(2, 0xF), 3u,
            (8u << 24) | 54u, EncodeDst(2, 0xF), 0u, (2u << 0) | (4u << 12), Bits(albedo.X), Bits(albedo.Y), Bits(albedo.Z), Bits(albedo.W),
            (8u << 24) | 54u, EncodeDst(2, 0xF), 1u, (2u << 0) | (4u << 12), Bits(0.04f), Bits(0.04f), Bits(0.04f), Bits(0.5f),
            (8u << 24) | 54u, EncodeDst(2, 0xF), 2u, (2u << 0) | (4u << 12), Bits(encodedNormal.X), Bits(encodedNormal.Y), Bits(encodedNormal.Z), Bits(encodedNormal.W),
            (8u << 24) | 54u, EncodeDst(2, 0xF), 3u, (2u << 0) | (4u << 12), Bits(emission.X), Bits(emission.Y), Bits(emission.Z), Bits(emission.W),
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        return PackDiagDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", DiagWordsToBytes(words))]);
    }

    private static byte[] DiagWordsToBytes(uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static byte[] BuildDiagDxbcSig((string Name, uint Index, uint SysVal, uint CompType, uint Register, byte Mask)[] elements)
    {
        int headerBytes = 8 + elements.Length * 24;
        var strings = new List<byte>();
        var nameOffsets = new int[elements.Length];
        for (int i = 0; i < elements.Length; i++)
        {
            nameOffsets[i] = headerBytes + strings.Count;
            strings.AddRange(Encoding.ASCII.GetBytes(elements[i].Name));
            strings.Add(0);
        }
        while ((strings.Count & 3) != 0) strings.Add(0);
        var chunk = new byte[headerBytes + strings.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(0), (uint)elements.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), 8u);
        for (int i = 0; i < elements.Length; i++)
        {
            int off = 8 + i * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 0), (uint)nameOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 4), elements[i].Index);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 8), elements[i].SysVal);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 12), elements[i].CompType);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(off + 16), elements[i].Register);
            chunk[off + 20] = elements[i].Mask;
            chunk[off + 21] = elements[i].Mask;
        }
        strings.CopyTo(chunk, headerBytes);
        return chunk;
    }

    private static byte[] PackDiagDxbc((string Tag, byte[] Payload)[] chunks)
    {
        int offset = 32 + chunks.Length * 4;
        int total = offset;
        foreach (var (_, payload) in chunks) total += 8 + payload.Length;
        var dxbc = new byte[total];
        Encoding.ASCII.GetBytes("DXBC").CopyTo(dxbc, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28), (uint)chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32 + i * 4), (uint)offset);
            Encoding.ASCII.GetBytes(chunks[i].Tag).CopyTo(dxbc, offset);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(offset + 4), (uint)chunks[i].Payload.Length);
            chunks[i].Payload.CopyTo(dxbc, offset + 8);
            offset += 8 + chunks[i].Payload.Length;
        }
        UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, dxbc.AsSpan(4, 16));
        return dxbc;
    }

    private static string LocateVisualReferenceRoot() =>
        Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "VisualReference");

    private static VisualReferenceMetadata LoadReferenceMetadata(string path)
    {
        string json = File.ReadAllText(path);
        var metadata = System.Text.Json.JsonSerializer.Deserialize<VisualReferenceMetadata>(json, VisualComparisonReport.JsonOptions);
        Assert.NotNull(metadata);
        return metadata!;
    }

    private static BackendSelection ResolvePreferredBackend()
    {
        bool software = GraphicsTestProfile.Software;
        BackendSelection[] candidates = software
            ? [
                new(ShaderPreviewBackendKind.Direct3D11, true),
                new(ShaderPreviewBackendKind.Vulkan, true),
                new(ShaderPreviewBackendKind.OpenGL, true)
            ]
            : [
                new(ShaderPreviewBackendKind.Direct3D11, false),
                new(ShaderPreviewBackendKind.Vulkan, false),
                new(ShaderPreviewBackendKind.OpenGL, false),
                new(ShaderPreviewBackendKind.Direct3D11, true),
                new(ShaderPreviewBackendKind.Vulkan, true),
                new(ShaderPreviewBackendKind.OpenGL, true)
            ];

        foreach (var candidate in candidates)
        {
            if (candidate.Backend == ShaderPreviewBackendKind.Direct3D11 && !OperatingSystem.IsWindows())
            {
                continue;
            }
            if (Scene3DVisualCaptureService.IsBackendAvailable(candidate.Backend, candidate.ForceSoftware))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No live rendering backend (Direct3D11, Vulkan, or OpenGL) is available on this host.");
    }

    private static List<BackendSelection> EnumerateAllAvailableBackends()
    {
        bool software = GraphicsTestProfile.Software;
        var selected = new List<BackendSelection>();
        ShaderPreviewBackendKind[] order =
        [
            ShaderPreviewBackendKind.Direct3D11,
            ShaderPreviewBackendKind.Vulkan,
            ShaderPreviewBackendKind.OpenGL
        ];

        foreach (var kind in order)
        {
            if (kind == ShaderPreviewBackendKind.Direct3D11 && !OperatingSystem.IsWindows())
            {
                continue;
            }
            if (Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: software))
            {
                selected.Add(new BackendSelection(kind, software));
            }
            else if (!software && Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: true))
            {
                selected.Add(new BackendSelection(kind, true));
            }
        }

        return selected;
    }

    private static string? GetOptionalDiagArtifactRoot()
    {
        string? value = Environment.GetEnvironmentVariable(DiagOutputEnvVar);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static VisualCameraSettings OffsetCameraPosition(VisualCameraSettings camera, float dx, float dy, float dz) =>
        camera with
        {
            Position =
            [
                camera.Position[0] + dx,
                camera.Position[1] + dy,
                camera.Position[2] + dz
            ]
        };

    private static void AssertBuffersDistinct(
        Dictionary<Scene3DDiagnosticBufferMode, VisualCaptureResult> captures,
        Scene3DDiagnosticBufferMode modeA,
        Scene3DDiagnosticBufferMode modeB,
        double minMae)
    {
        var (metrics, _, _, _) = VisualImageMetrics.Compare(captures[modeA].Image, captures[modeB].Image);
        Assert.True(
            metrics.MaeRgb >= minMae,
            $"Expected buffers '{modeA}' and '{modeB}' to be distinct (MAE={metrics.MaeRgb:F4}, min={minMae:F2}).");
    }

    private static void AssertRoughnessSmoothnessComplementarity(
        VisualImageBuffer roughness,
        VisualImageBuffer smoothness,
        int[] objectIds)
    {
        int covered = 0;
        int withinTolerance = 0;
        double sumError = 0.0;

        for (int p = 0; p < objectIds.Length; p++)
        {
            if (objectIds[p] <= 0)
            {
                continue;
            }
            int o = p * 4;
            int sum = roughness.Rgba8[o] + smoothness.Rgba8[o];
            int err = Math.Abs(sum - 255);
            covered++;
            sumError += err;
            if (err <= 3)
            {
                withinTolerance++;
            }
        }

        Assert.True(covered > 100, $"Expected > 100 covered pixels for Roughness/Smoothness check, got {covered}.");
        double meanErr = sumError / covered;
        double matchRatio = (double)withinTolerance / covered;
        Assert.True(meanErr <= 2.0, $"Expected mean |Roughness + Smoothness - 255| <= 2.0, got {meanErr:F3}.");
        Assert.True(matchRatio >= 0.95, $"Expected >= 95% of covered pixels complementary within 3 LSB, got {matchRatio:P2}.");
    }

    private static void AssertGBufferQuadrantsPopulated(VisualImageBuffer image, string label)
    {
        int width = image.Width;
        int height = image.Height;
        int halfW = width / 2;
        int halfH = height / 2;
        const int margin = 3;

        var q0 = ExtractSubImage(image, 0, 0, halfW - margin, halfH - margin);
        var q1 = ExtractSubImage(image, halfW + margin, 0, width - (halfW + margin), halfH - margin);
        var q2 = ExtractSubImage(image, 0, halfH + margin, halfW - margin, height - (halfH + margin));
        var q3 = ExtractSubImage(image, halfW + margin, halfH + margin, width - (halfW + margin), height - (halfH + margin));

        VisualImageBuffer[] quads = [q0, q1, q2, q3];
        for (int q = 0; q < quads.Length; q++)
        {
            double ratio = ComputeNonBlackRatio(quads[q]);
            Assert.True(ratio > 0.02, $"{label} GBuffer quadrant {q} has insufficient non-black coverage ({ratio:F4}).");
        }

        int minW = quads.Min(static q => q.Width);
        int minH = quads.Min(static q => q.Height);
        var n0 = CropTopLeft(q0, minW, minH);
        var n1 = CropTopLeft(q1, minW, minH);
        var n2 = CropTopLeft(q2, minW, minH);
        var n3 = CropTopLeft(q3, minW, minH);

        Assert.True(VisualImageMetrics.Compare(n0, n1).FullFrame.MaeRgb > 2.0, $"{label} GBuffer Q0 and Q1 should differ.");
        Assert.True(VisualImageMetrics.Compare(n1, n2).FullFrame.MaeRgb > 2.0, $"{label} GBuffer Q1 and Q2 should differ.");
        Assert.True(VisualImageMetrics.Compare(n2, n3).FullFrame.MaeRgb > 2.0, $"{label} GBuffer Q2 and Q3 should differ.");
    }

    private static VisualImageBuffer ExtractSubImage(VisualImageBuffer source, int x0, int y0, int w, int h)
    {
        var pixels = new byte[checked(w * h * 4)];
        int srcRowBytes = source.Width * 4;
        int dstRowBytes = w * 4;
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(source.Rgba8, (y0 + y) * srcRowBytes + x0 * 4, pixels, y * dstRowBytes, dstRowBytes);
        }
        return new VisualImageBuffer(w, h, pixels);
    }

    private static VisualImageBuffer CropTopLeft(VisualImageBuffer source, int w, int h) =>
        source.Width == w && source.Height == h ? source : ExtractSubImage(source, 0, 0, w, h);

    private static int CountNonNeutralMotionPixels(VisualImageBuffer image, int tolerance)
    {
        var px = image.Rgba8;
        int count = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (Math.Abs(px[i] - 128) >= tolerance || Math.Abs(px[i + 1] - 128) >= tolerance)
            {
                count++;
            }
        }
        return count;
    }

    private static int FindDominantPositiveIdInRoi(int[] objectIds, int width, int height, VisualRegionOfInterest roi)
    {
        int x0 = Math.Clamp(roi.X, 0, width);
        int y0 = Math.Clamp(roi.Y, 0, height);
        int x1 = Math.Clamp(roi.X + roi.Width, x0, width);
        int y1 = Math.Clamp(roi.Y + roi.Height, y0, height);

        var counts = new Dictionary<int, int>();
        for (int y = y0; y < y1; y++)
        {
            int row = y * width;
            for (int x = x0; x < x1; x++)
            {
                int id = objectIds[row + x];
                if (id > 0)
                {
                    counts[id] = counts.TryGetValue(id, out int c) ? c + 1 : 1;
                }
            }
        }

        int bestId = 0;
        int bestCount = 0;
        foreach (var (id, count) in counts)
        {
            if (count > bestCount)
            {
                bestId = id;
                bestCount = count;
            }
        }
        return bestId;
    }

    private static bool RegionsOverlap(VisualDivergentRegion region, VisualRegionOfInterest roi) =>
        region.X < roi.X + roi.Width
        && region.X + region.Width > roi.X
        && region.Y < roi.Y + roi.Height
        && region.Y + region.Height > roi.Y;

    private static void WriteEncodedNormal(byte[] target, int offset, float x, float y, float z)
    {
        target[offset] = (byte)Math.Clamp((int)MathF.Round((x * 0.5f + 0.5f) * 255f), 0, 255);
        target[offset + 1] = (byte)Math.Clamp((int)MathF.Round((y * 0.5f + 0.5f) * 255f), 0, 255);
        target[offset + 2] = (byte)Math.Clamp((int)MathF.Round((z * 0.5f + 0.5f) * 255f), 0, 255);
        target[offset + 3] = 255;
    }

    private static int CountNonBlackPixels(VisualImageBuffer image)
    {
        var pixels = image.Rgba8;
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])) > 2)
            {
                count++;
            }
        }
        return count;
    }

    private static double ComputeNonBlackRatio(VisualImageBuffer image) =>
        (double)CountNonBlackPixels(image) / (image.Width * image.Height);

    private static VisualImageBuffer CreateVariedTestImage(int width, int height, int maxChannel)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                pixels[idx] = (byte)(((x * 7 + y * 3) * maxChannel) / (width * 7 + height * 3));
                pixels[idx + 1] = (byte)(((x * 2 + y * 11) * maxChannel) / (width * 2 + height * 11));
                pixels[idx + 2] = (byte)((((width - x) * 5 + y * 5) * maxChannel) / (width * 5 + height * 5));
                pixels[idx + 3] = 255;
            }
        }
        return new VisualImageBuffer(width, height, pixels);
    }
}
