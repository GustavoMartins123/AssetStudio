#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class VisualComparisonInfrastructureTests(ITestOutputHelper output)
{
    private const string DiffOutputEnvVar = "ASSETSTUDIO_VISUAL_DIFF_OUT";
    private const double MinValidNonBlackRatio = 0.05;

    private static readonly VisualReferenceProbeKind[] AllProbes = Enum.GetValues<VisualReferenceProbeKind>();
    private static readonly RendererPipelineStageKind[] AllPipelineStages = Enum.GetValues<RendererPipelineStageKind>();

    private static readonly HashSet<string> StrictCoreConditionNames = new(StringComparer.Ordinal)
    {
        "Resolution",
        "Camera.Position",
        "Camera.Forward",
        "Camera.Up",
        "Camera.Orthographic",
        "Camera.FieldOfView",
        "Camera.OrthographicSize",
        "Camera.ProjectionParameter",
        "Camera.NearClip",
        "Camera.FarClip",
        "AnimationTimeSeconds",
        "ParticleSimulationTimeSeconds",
        "ColorSpace",
        "PostProcessing.Enabled",
        "PostProcessing.TonemappingMode",
        "Shadows.Enabled",
        "Skybox.Enabled",
        "FogEnabled"
    };

    private static readonly HashSet<string> DocumentedEngineCaptureGapConditions = new(StringComparer.Ordinal)
    {
        "RenderPipeline",
        "Shadows.Cascades",
        "RenderTarget.ColorFormat",
        "RenderTarget.DepthFormat"
    };

    private readonly ITestOutputHelper _output = output;

    private readonly record struct BackendSelection(ShaderPreviewBackendKind Backend, bool ForceSoftware);

    [Fact]
    public void VisualReferenceCorpus_ManifestAndMetadata_MatchSha256AndCoverAll15ProbesAnd13MetadataFields()
    {
        string corpusRoot = LocateVisualReferenceRoot();
        string manifestPath = Path.Combine(corpusRoot, "manifest.json");
        Assert.True(File.Exists(manifestPath), $"Visual reference manifest not found at '{manifestPath}'.");

        var manifest = VisualReferenceManifest.ReadJson(manifestPath);
        Assert.False(string.IsNullOrWhiteSpace(manifest.SchemaVersion));
        Assert.True(manifest.Entries.Count >= 4, $"Expected at least 4 manifest entries, found {manifest.Entries.Count}.");

        var seenReferenceIds = new HashSet<string>(StringComparer.Ordinal);
        var listedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targetProbeCoverage = new Dictionary<string, HashSet<VisualReferenceProbeKind>>(StringComparer.OrdinalIgnoreCase);
        var targetRoiCoverage = new Dictionary<string, HashSet<VisualReferenceProbeKind>>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.ReferenceId));
            Assert.True(seenReferenceIds.Add(entry.ReferenceId), $"Duplicate referenceId '{entry.ReferenceId}' in manifest.");
            Assert.Equal(VisualReferenceSourceKind.RealUnityEditor, entry.SourceKind);
            Assert.False(string.IsNullOrWhiteSpace(entry.SceneName));
            Assert.False(string.IsNullOrWhiteSpace(entry.ViewName));
            Assert.False(string.IsNullOrWhiteSpace(entry.MetadataPath));
            Assert.False(string.IsNullOrWhiteSpace(entry.ImagePath));
            Assert.False(string.IsNullOrWhiteSpace(entry.BundlePath));

            string metadataRel = NormalizeRelativePath(entry.MetadataPath);
            string imageRel = NormalizeRelativePath(entry.ImagePath);
            string bundleRel = NormalizeRelativePath(entry.BundlePath!);
            listedRelativePaths.Add(metadataRel);
            listedRelativePaths.Add(imageRel);
            listedRelativePaths.Add(bundleRel);

            string metadataFullPath = ResolveContainedPath(corpusRoot, entry.MetadataPath);
            string imageFullPath = ResolveContainedPath(corpusRoot, entry.ImagePath);
            string bundleFullPath = ResolveContainedPath(corpusRoot, entry.BundlePath!);

            Assert.True(File.Exists(metadataFullPath), $"Metadata file missing: '{metadataFullPath}'.");
            Assert.True(File.Exists(imageFullPath), $"Image file missing: '{imageFullPath}'.");
            Assert.True(File.Exists(bundleFullPath), $"Bundle file missing: '{bundleFullPath}'.");

            VerifyLowercaseSha256(metadataFullPath, entry.MetadataSha256, $"metadata '{entry.MetadataPath}'");
            VerifyLowercaseSha256(imageFullPath, entry.ImageSha256, $"image '{entry.ImagePath}'");
            VerifyLowercaseSha256(bundleFullPath, entry.BundleSha256!, $"bundle '{entry.BundlePath}'");

            var metadata = LoadReferenceMetadata(metadataFullPath);
            Assert.Equal(VisualReferenceSourceKind.RealUnityEditor, metadata.SourceKind);
            Assert.Equal(entry.ReferenceId, metadata.ReferenceId);
            Assert.Equal(entry.SceneName, metadata.SceneName);
            Assert.Equal(entry.ViewName, metadata.ViewName);
            Assert.Equal(entry.ImageSha256, metadata.ReferenceImageSha256);
            Assert.Equal(entry.BundleSha256, metadata.BundleSha256);

            AssertAllMetadataDomainsPopulated(metadata);

            var image = VisualPngCodec.LoadRgba8(imageFullPath);
            Assert.Equal(metadata.Resolution.Width, image.Width);
            Assert.Equal(metadata.Resolution.Height, image.Height);

            double nonBlackRatio = ComputeNonBlackRatio(image);
            _output.WriteLine($"{entry.ReferenceId}: {image.Width}x{image.Height}, nonBlack={nonBlackRatio:F4}, probes={metadata.IncludedProbes.Count}, rois={metadata.RegionsOfInterest.Count}");
            Assert.True(
                nonBlackRatio > MinValidNonBlackRatio,
                $"Reference image '{entry.ImagePath}' has insufficient non-black coverage ({nonBlackRatio:F4}).");

            foreach (var roi in metadata.RegionsOfInterest)
            {
                Assert.False(string.IsNullOrWhiteSpace(roi.Name));
                Assert.True(roi.Width > 0 && roi.Height > 0, $"ROI '{roi.Name}' in '{entry.ReferenceId}' must have positive dimensions.");
                Assert.True(
                    roi.X >= 0 && roi.Y >= 0 && roi.X + roi.Width <= image.Width && roi.Y + roi.Height <= image.Height,
                    $"ROI '{roi.Name}' ({roi.X},{roi.Y} {roi.Width}x{roi.Height}) exceeds image bounds {image.Width}x{image.Height} in '{entry.ReferenceId}'.");
            }

            string targetKey = GetTargetFolderKey(metadataRel);
            if (!targetProbeCoverage.TryGetValue(targetKey, out var probeSet))
            {
                probeSet = new HashSet<VisualReferenceProbeKind>();
                targetProbeCoverage[targetKey] = probeSet;
            }
            foreach (var probe in metadata.IncludedProbes)
            {
                probeSet.Add(probe);
            }

            if (!targetRoiCoverage.TryGetValue(targetKey, out var roiSet))
            {
                roiSet = new HashSet<VisualReferenceProbeKind>();
                targetRoiCoverage[targetKey] = roiSet;
            }
            foreach (var roi in metadata.RegionsOfInterest)
            {
                roiSet.Add(roi.ProbeKind);
            }
        }

        var actualFiles = Directory.EnumerateFiles(corpusRoot, "*", SearchOption.AllDirectories)
            .Select(p => NormalizeRelativePath(Path.GetRelativePath(corpusRoot, p)))
            .Where(rel => !string.Equals(rel, "manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var unlistedFiles = actualFiles.Where(rel => !listedRelativePaths.Contains(rel)).OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(
            unlistedFiles.Count == 0,
            $"Found unlisted file(s) under '{corpusRoot}': {string.Join(", ", unlistedFiles)}");

        Assert.Equal(15, AllProbes.Length);
        Assert.NotEmpty(targetProbeCoverage);
        foreach (var (targetKey, probes) in targetProbeCoverage)
        {
            var missingProbes = AllProbes.Where(p => !probes.Contains(p)).ToArray();
            Assert.True(
                missingProbes.Length == 0,
                $"Target '{targetKey}' is missing IncludedProbes coverage for: {string.Join(", ", missingProbes)}");

            var rois = targetRoiCoverage[targetKey];
            var missingRois = AllProbes.Where(p => !rois.Contains(p)).ToArray();
            Assert.True(
                missingRois.Length == 0,
                $"Target '{targetKey}' is missing RegionsOfInterest coverage for: {string.Join(", ", missingRois)}");
        }
    }

    [Fact]
    public void VisualImageMetrics_ComputesExactPsnrSsimDeltaELinearAndHdrMetrics()
    {
        const int width = 32;
        const int height = 32;

        var baseline = CreateVariedTestImage(width, height, maxChannel: 200);
        var identical = new VisualImageBuffer(width, height, (byte[])baseline.Rgba8.Clone());

        var (exactMetrics, exactRegions, exactPassed, exactFailures) = VisualImageMetrics.Compare(baseline, identical);
        Assert.True(exactPassed, string.Join("; ", exactFailures));
        Assert.Empty(exactRegions);
        Assert.Equal(width * height, exactMetrics.PixelCount);
        Assert.Equal(0.0, exactMetrics.MaeRgb, precision: 12);
        Assert.Equal(0.0, exactMetrics.MaeR, precision: 12);
        Assert.Equal(0.0, exactMetrics.MaeG, precision: 12);
        Assert.Equal(0.0, exactMetrics.MaeB, precision: 12);
        Assert.Equal(0.0, exactMetrics.MaeA, precision: 12);
        Assert.Equal(0.0, exactMetrics.RmseRgb, precision: 12);
        Assert.Equal(0, exactMetrics.MaxAbsDiffRgb);
        Assert.True(double.IsPositiveInfinity(exactMetrics.PsnrDb));
        Assert.Equal(1.0, exactMetrics.Ssim, precision: 12);
        Assert.Equal(0.0, exactMetrics.MeanDeltaE76, precision: 12);
        Assert.Equal(0.0, exactMetrics.P95DeltaE76, precision: 12);
        Assert.Equal(0.0, exactMetrics.LinearMaeRgb, precision: 12);
        Assert.Equal(100.0, exactMetrics.PercentWithin2, precision: 12);
        Assert.Equal(100.0, exactMetrics.PercentWithin8, precision: 12);
        Assert.Equal(100.0, exactMetrics.PercentWithin16, precision: 12);
        Assert.False(exactMetrics.HasHdrComparison);

        byte[] shiftedBytes = (byte[])baseline.Rgba8.Clone();
        for (int i = 0; i < shiftedBytes.Length; i += 4)
        {
            shiftedBytes[i] = (byte)(shiftedBytes[i] + 10);
            shiftedBytes[i + 1] = (byte)(shiftedBytes[i + 1] + 10);
            shiftedBytes[i + 2] = (byte)(shiftedBytes[i + 2] + 10);
        }
        var shifted = new VisualImageBuffer(width, height, shiftedBytes);

        var (shiftedMetrics, _, _, _) = VisualImageMetrics.Compare(baseline, shifted);
        double expectedPsnr = 20.0 * Math.Log10(255.0 / 10.0);
        Assert.Equal(10.0, shiftedMetrics.MaeRgb, precision: 9);
        Assert.Equal(10.0, shiftedMetrics.MaeR, precision: 9);
        Assert.Equal(10.0, shiftedMetrics.MaeG, precision: 9);
        Assert.Equal(10.0, shiftedMetrics.MaeB, precision: 9);
        Assert.Equal(0.0, shiftedMetrics.MaeA, precision: 9);
        Assert.Equal(10.0, shiftedMetrics.RmseRgb, precision: 9);
        Assert.Equal(10, shiftedMetrics.MaxAbsDiffRgb);
        Assert.Equal(expectedPsnr, shiftedMetrics.PsnrDb, precision: 6);
        Assert.True(shiftedMetrics.MeanDeltaE76 > 0.0);
        Assert.True(shiftedMetrics.P95DeltaE76 >= shiftedMetrics.MeanDeltaE76);
        Assert.True(shiftedMetrics.Ssim < 1.0);
        Assert.True(shiftedMetrics.LinearMaeRgb > 0.0);
        Assert.Equal(0.0, shiftedMetrics.PercentWithin8, precision: 12);
        Assert.Equal(100.0, shiftedMetrics.PercentWithin16, precision: 12);

        byte[] roiBytes = (byte[])baseline.Rgba8.Clone();
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                int offset = (y * width + x) * 4;
                roiBytes[offset] = (byte)(roiBytes[offset] + 40);
                roiBytes[offset + 1] = (byte)(roiBytes[offset + 1] + 40);
                roiBytes[offset + 2] = (byte)(roiBytes[offset + 2] + 40);
            }
        }
        var roiDivergent = new VisualImageBuffer(width, height, roiBytes);
        VisualRegionOfInterest[] rois =
        [
            new("ModifiedTopLeft", VisualReferenceProbeKind.ColorChart, 0, 0, 16, 16),
            new("UnmodifiedBottomRight", VisualReferenceProbeKind.LinearGradients, 16, 16, 16, 16)
        ];
        var roiThresholds = new VisualComparisonThresholds(MaxMaeRgb: 1.0, MinSsim: 0.99);
        var (_, roiResults, roiPassed, _) = VisualImageMetrics.Compare(baseline, roiDivergent, rois, roiThresholds);
        Assert.False(roiPassed);
        Assert.Equal(2, roiResults.Count);
        Assert.False(roiResults[0].Passed);
        Assert.NotNull(roiResults[0].Metrics);
        Assert.Equal(40.0, roiResults[0].Metrics!.MaeRgb, precision: 9);
        Assert.True(roiResults[1].Passed);
        Assert.NotNull(roiResults[1].Metrics);
        Assert.Equal(0.0, roiResults[1].Metrics!.MaeRgb, precision: 12);
        Assert.Equal(1.0, roiResults[1].Metrics!.Ssim, precision: 12);

        var refHdr = new Half[width * height * 4];
        var actHdr = new Half[width * height * 4];
        for (int i = 0; i < refHdr.Length; i += 4)
        {
            refHdr[i] = (Half)2.5f;
            refHdr[i + 1] = (Half)1.25f;
            refHdr[i + 2] = (Half)0.5f;
            refHdr[i + 3] = (Half)1.0f;

            actHdr[i] = (Half)3.0f;
            actHdr[i + 1] = (Half)1.75f;
            actHdr[i + 2] = (Half)1.0f;
            actHdr[i + 3] = (Half)1.0f;
        }
        var hdrRefImg = new VisualImageBuffer(width, height, (byte[])baseline.Rgba8.Clone(), refHdr);
        var hdrActImg = new VisualImageBuffer(width, height, (byte[])baseline.Rgba8.Clone(), actHdr);
        var (hdrMetrics, _, _, _) = VisualImageMetrics.Compare(hdrRefImg, hdrActImg);
        Assert.True(hdrMetrics.HasHdrComparison);
        Assert.True(hdrMetrics.HdrPeakValueRef > 1.0);
        Assert.True(hdrMetrics.HdrPeakValueActual > hdrMetrics.HdrPeakValueRef);
        Assert.True(hdrMetrics.HdrLinearMaeRgb > 0.0);
        Assert.InRange(hdrMetrics.HdrLinearMaeRgb, 0.49, 0.51);

        var zeroDiffMap = VisualImageMetrics.GenerateAmplifiedDiffMap(baseline, identical, amplification: 4f);
        Assert.Equal(width, zeroDiffMap.Width);
        Assert.Equal(height, zeroDiffMap.Height);
        for (int i = 0; i < zeroDiffMap.Rgba8.Length; i += 4)
        {
            Assert.Equal(0, zeroDiffMap.Rgba8[i]);
            Assert.Equal(0, zeroDiffMap.Rgba8[i + 1]);
            Assert.Equal(0, zeroDiffMap.Rgba8[i + 2]);
            Assert.Equal(255, zeroDiffMap.Rgba8[i + 3]);
        }

        var shiftedDiffMap = VisualImageMetrics.GenerateAmplifiedDiffMap(baseline, shifted, amplification: 4f);
        Assert.Contains(shiftedDiffMap.Rgba8.Where((_, idx) => idx % 4 != 3), static v => v > 0);

        var composite = VisualImageMetrics.GenerateSideBySideComposite(baseline, shifted, diffAmplification: 4f);
        Assert.Equal(width * 3, composite.Width);
        Assert.Equal(height, composite.Height);
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * width * 4;
            int dstRow = y * composite.Width * 4;
            int rowBytes = width * 4;
            Assert.Equal(baseline.Rgba8.AsSpan(srcRow, rowBytes).ToArray(), composite.Rgba8.AsSpan(dstRow, rowBytes).ToArray());
            Assert.Equal(shifted.Rgba8.AsSpan(srcRow, rowBytes).ToArray(), composite.Rgba8.AsSpan(dstRow + rowBytes, rowBytes).ToArray());
            Assert.Equal(shiftedDiffMap.Rgba8.AsSpan(srcRow, rowBytes).ToArray(), composite.Rgba8.AsSpan(dstRow + rowBytes * 2, rowBytes).ToArray());
        }

        byte[] encodedPng = VisualPngCodec.EncodeRgba8(baseline);
        var decodedMem = VisualPngCodec.DecodeRgba8(encodedPng);
        var (memRoundTripMetrics, _, _, _) = VisualImageMetrics.Compare(baseline, decodedMem);
        Assert.Equal(0.0, memRoundTripMetrics.MaeRgb, precision: 12);
        Assert.Equal(0.0, memRoundTripMetrics.MaeA, precision: 12);
        Assert.Equal(0, memRoundTripMetrics.MaxAbsDiffRgb);

        string tempDir = Path.Combine(Path.GetTempPath(), $"assetstudio-vis-codec-{Guid.NewGuid():N}");
        try
        {
            string pngPath = Path.Combine(tempDir, "roundtrip.png");
            VisualPngCodec.SaveRgba8(pngPath, baseline);
            var decodedFile = VisualPngCodec.LoadRgba8(pngPath);
            var (fileRoundTripMetrics, _, _, _) = VisualImageMetrics.Compare(baseline, decodedFile);
            Assert.Equal(0.0, fileRoundTripMetrics.MaeRgb, precision: 12);
            Assert.Equal(0.0, fileRoundTripMetrics.MaeA, precision: 12);
            Assert.Equal(0, fileRoundTripMetrics.MaxAbsDiffRgb);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void VisualConditionEquivalence_DistinguishesExactExpectedLimitationsAndStrictMismatches()
    {
        var (reference, exactActual) = CreateMatchingMetadataAndConditions();

        var exactReport = VisualConditionEquivalenceEvaluator.Evaluate(reference, exactActual);
        Assert.True(exactReport.AllStrictConditionsMatched);
        Assert.Equal(0, exactReport.MismatchCount);
        Assert.Equal(0, exactReport.ExpectedLimitationCount);
        Assert.True(exactReport.ExactCount > 0);

        var expectedLimitRef = reference with
        {
            AntialiasingSettings = new VisualAntialiasingSettings("MSAA", MsaaSampleCount: 4, TaaJitterEnabled: true)
        };
        var expectedLimitActual = exactActual with
        {
            AntialiasingSettings = new VisualAntialiasingSettings("None", MsaaSampleCount: 1, TaaJitterEnabled: false),
            CollectedProbes = exactActual.CollectedProbes
                .Where(p => p is not VisualReferenceProbeKind.WorldSpaceUi3D and not VisualReferenceProbeKind.Particles)
                .ToArray(),
            UncollectedProbes =
            [
                VisualReferenceProbeKind.WorldSpaceUi3D,
                VisualReferenceProbeKind.Particles
            ]
        };

        var limitReport = VisualConditionEquivalenceEvaluator.Evaluate(expectedLimitRef, expectedLimitActual);
        Assert.True(limitReport.AllStrictConditionsMatched);
        Assert.Equal(0, limitReport.MismatchCount);
        Assert.True(limitReport.ExpectedLimitationCount >= 3, $"Expected at least 3 expected limitations, got {limitReport.ExpectedLimitationCount}.");

        var limitNames = limitReport.Items
            .Where(i => i.Status == VisualConditionStatus.ExpectedLimitation)
            .Select(i => i.Condition)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Antialiasing.Mode", limitNames);
        Assert.Contains("Antialiasing.MsaaSampleCount", limitNames);
        Assert.Contains("Antialiasing.TaaJitterEnabled", limitNames);
        Assert.Contains("Probe.WorldSpaceUi3D", limitNames);
        Assert.Contains("Probe.Particles", limitNames);

        var mismatchActual = exactActual with
        {
            Resolution = new VisualResolution(reference.Resolution.Width + 16, reference.Resolution.Height + 16),
            CameraSettings = reference.CameraSettings with
            {
                Position = [reference.CameraSettings.Position[0] + 1.5f, reference.CameraSettings.Position[1], reference.CameraSettings.Position[2]],
                FieldOfView = reference.CameraSettings.FieldOfView + 15f
            },
            ColorSpace = "Gamma",
            AnimationTimeSeconds = reference.AnimationTime.AnimationTimeSeconds + 0.75f
        };

        var mismatchReport = VisualConditionEquivalenceEvaluator.Evaluate(reference, mismatchActual);
        Assert.False(mismatchReport.AllStrictConditionsMatched);
        Assert.True(mismatchReport.MismatchCount >= 5, $"Expected at least 5 strict mismatches, got {mismatchReport.MismatchCount}.");

        var mismatchNames = mismatchReport.Items
            .Where(i => i.Status == VisualConditionStatus.Mismatch)
            .Select(i => i.Condition)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Resolution", mismatchNames);
        Assert.Contains("Camera.Position", mismatchNames);
        Assert.Contains("Camera.FieldOfView", mismatchNames);
        Assert.Contains("ColorSpace", mismatchNames);
        Assert.Contains("AnimationTimeSeconds", mismatchNames);
    }

    [Fact]
    public void VisualComparisonProvenance_StrictlySeparatesRealUnitySyntheticAndCrossBackendReports()
    {
        var (baseMetadata, baseConditions) = CreateMatchingMetadataAndConditions();
        var equivalence = VisualConditionEquivalenceEvaluator.Evaluate(baseMetadata, baseConditions);
        var image = CreateVariedTestImage(16, 16, maxChannel: 200);
        var (fullMetrics, _, _, _) = VisualImageMetrics.Compare(image, image);

        var trace = RendererPipelineTracer.CaptureSceneTrace(
            backendKind: ShaderPreviewBackendKind.Direct3D11,
            deviceName: "TestAdapter",
            isSoftwareBackend: false,
            sceneLighting: null,
            enableShadows: true,
            enableSkybox: true,
            enableFog: false,
            unifiedMode: true,
            captureHdrPixels: false,
            colorSpace: "Linear",
            renderPipeline: "URP",
            realShaderDrawCount: 4,
            fallbackPbrDrawCount: 2,
            hasActiveReflections: true,
            hasPlanarReflections: false,
            shadowCascades: 4,
            hasActiveParticles: true,
            hasActiveTerrain: true,
            hasActiveWorldSpaceUi: true,
            hasActivePostProcessing: true,
            tonemappingMode: "ACES");

        Assert.Equal(11, AllPipelineStages.Length);
        Assert.Equal(11, trace.Stages.Count);
        var recordedStages = trace.Stages.Select(s => s.Stage).ToHashSet();
        foreach (var stage in AllPipelineStages)
        {
            Assert.Contains(stage, recordedStages);
        }
        foreach (var stageRecord in trace.Stages)
        {
            Assert.False(string.IsNullOrWhiteSpace(stageRecord.PrimaryComponents));
            Assert.False(string.IsNullOrWhiteSpace(stageRecord.ActiveMode));
            Assert.False(string.IsNullOrWhiteSpace(stageRecord.InputsSummary));
            Assert.False(string.IsNullOrWhiteSpace(stageRecord.OutputsSummary));
        }

        VisualReferenceSourceKind[] allKinds =
        [
            VisualReferenceSourceKind.RealUnityEditor,
            VisualReferenceSourceKind.RealUnityPlayer,
            VisualReferenceSourceKind.Synthetic,
            VisualReferenceSourceKind.CrossBackendInternal
        ];

        foreach (var kind in allKinds)
        {
            var report = new VisualComparisonReport(
                ReportId: $"provenance-{kind}",
                GeneratedUtc: DateTimeOffset.UtcNow,
                Reference: baseMetadata with { ReferenceId = $"ref-{kind}", SourceKind = kind },
                ActualConditions: baseConditions,
                Equivalence: equivalence,
                PipelineTrace: trace,
                Thresholds: new VisualComparisonThresholds(),
                FullFrameMetrics: fullMetrics,
                RegionResults: Array.Empty<VisualRegionComparisonResult>(),
                Passed: true,
                FailureReasons: Array.Empty<string>(),
                Warnings: Array.Empty<string>());

            string json = report.ToJson();
            var roundTripped = VisualComparisonReport.FromJson(json);
            Assert.Equal(kind, roundTripped.Reference.SourceKind);
            Assert.NotNull(roundTripped.PipelineTrace);
            Assert.Equal(11, roundTripped.PipelineTrace!.Stages.Count);
            Assert.True(double.IsPositiveInfinity(roundTripped.FullFrameMetrics.PsnrDb));

            string markdown = roundTripped.FormatMarkdownSummary();
            Assert.Contains($"({kind},", markdown, StringComparison.Ordinal);
            foreach (var otherKind in allKinds)
            {
                if (otherKind != kind)
                {
                    Assert.DoesNotContain($"({otherKind},", markdown, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void SyntheticReferenceScene_All15Probes_RendersDeterministicallyWithHdrAndProbeCalibration()
    {
        var preferred = ResolvePreferredBackend();
        _output.WriteLine($"Synthetic capture backend: {preferred.Backend} (software={preferred.ForceSoftware})");

        var service = new Scene3DVisualCaptureService();
        var scene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width: 640, height: 360, animationTimeSeconds: 0.5f);
        Assert.Equal(15, scene.IncludedProbes.Count);
        Assert.Equal(15, scene.RegionsOfInterest.Count);

        var request = new VisualCaptureRequest(
            Backend: preferred.Backend,
            ForceSoftware: preferred.ForceSoftware,
            Width: 640,
            Height: 360,
            Camera: scene.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            CaptureHdrPixels: true,
            AnimationTimeSeconds: scene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: scene.ParticleSimulationTimeSeconds);

        var first = service.CaptureSyntheticScene(scene, request);
        var second = service.CaptureSyntheticScene(scene, request);

        Assert.Equal(VisualReferenceSourceKind.Synthetic, scene.Metadata.SourceKind);
        Assert.True(first.RenderedDrawCount > 0);
        Assert.Equal(11, first.PipelineTrace.Stages.Count);
        Assert.NotNull(first.Image.HdrRgba16);
        Assert.NotNull(second.Image.HdrRgba16);

        string? diffRoot = GetOptionalArtifactRoot();
        string? syntheticOutDir = diffRoot != null ? Path.Combine(diffRoot, "synthetic") : null;
        var baselineMetadata = scene.Metadata with
        {
            RenderTargetFormat = first.Conditions.RenderTargetFormat
        };
        var determinismReport = service.CompareReferenceImage(
            baselineMetadata,
            first.Image,
            second,
            new VisualComparisonThresholds(MaxMaeRgb: 0.0, MinActualNonBlackRatio: MinValidNonBlackRatio),
            syntheticOutDir);

        Assert.Equal(VisualReferenceSourceKind.Synthetic, determinismReport.Reference.SourceKind);
        Assert.True(determinismReport.Equivalence.AllStrictConditionsMatched, FormatEquivalenceSummary(determinismReport.Equivalence));
        Assert.Equal(0.0, determinismReport.FullFrameMetrics.MaeRgb, precision: 12);
        Assert.True(double.IsPositiveInfinity(determinismReport.FullFrameMetrics.PsnrDb));
        Assert.True(determinismReport.FullFrameMetrics.ActualNonBlackRatio > MinValidNonBlackRatio);
        Assert.True(determinismReport.Passed, string.Join("; ", determinismReport.FailureReasons));

        var hdrRoi = scene.RegionsOfInterest.Single(r => r.ProbeKind == VisualReferenceProbeKind.HdrEmissiveMaterials);
        float hdrPeak = MeasureHdrPeakRgbInRoi(first.Image, hdrRoi);
        _output.WriteLine($"Synthetic HdrEmissiveMaterials ROI peak linear RGB: {hdrPeak:F4}");
        Assert.True(hdrPeak > 1.5f, $"Expected HDR peak radiance > 1.5 inside HdrEmissiveMaterials ROI, got {hdrPeak:F4}.");

        foreach (byte channelValue in first.Image.Rgba8)
        {
            Assert.InRange(channelValue, (byte)0, (byte)255);
        }

        // Linear gradients calibration: left-to-right luminance increases monotonically across the gradient strip.
        var gradientScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.LinearGradients, width: 256, height: 256);
        var gradientCapture = service.CaptureSyntheticScene(gradientScene, BuildCalibrationRequest(preferred, gradientScene));
        var gradientRoi = gradientScene.RegionsOfInterest[0];
        const int gradientBins = 5;
        var binLuminances = MeasureHorizontalBinLuminances(gradientCapture.Image, gradientRoi, gradientBins);
        _output.WriteLine($"LinearGradients bin luminances: [{string.Join(", ", binLuminances.Select(static v => v.ToString("F2", CultureInfo.InvariantCulture)))}]");
        for (int i = 0; i < gradientBins - 1; i++)
        {
            Assert.True(
                binLuminances[i + 1] > binLuminances[i],
                $"LinearGradients luminance did not increase monotonically from bin {i} ({binLuminances[i]:F2}) to bin {i + 1} ({binLuminances[i + 1]:F2}).");
        }

        // Asymmetric normal maps calibration: quadrant bevels produce distinct left/right and top/bottom lit shading.
        var normalScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.AsymmetricNormalMaps, width: 256, height: 256);
        var normalCapture = service.CaptureSyntheticScene(normalScene, BuildCalibrationRequest(preferred, normalScene));
        var (topLeftLum, topRightLum, bottomLeftLum, bottomRightLum) = MeasureQuadrantLuminances(normalCapture.Image, normalScene.RegionsOfInterest[0]);
        double leftHalfLum = (topLeftLum + bottomLeftLum) * 0.5;
        double rightHalfLum = (topRightLum + bottomRightLum) * 0.5;
        double topHalfLum = (topLeftLum + topRightLum) * 0.5;
        double bottomHalfLum = (bottomLeftLum + bottomRightLum) * 0.5;
        double[] quadLums = [topLeftLum, topRightLum, bottomLeftLum, bottomRightLum];
        double quadSpread = quadLums.Max() - quadLums.Min();
        _output.WriteLine($"AsymmetricNormalMaps quadrants TL={topLeftLum:F2}, TR={topRightLum:F2}, BL={bottomLeftLum:F2}, BR={bottomRightLum:F2} (spread={quadSpread:F2})");
        Assert.True(
            Math.Abs(leftHalfLum - rightHalfLum) > 1.0,
            $"Expected asymmetric left/right shading on normal map probe (left={leftHalfLum:F2}, right={rightHalfLum:F2}).");
        Assert.True(
            Math.Abs(topHalfLum - bottomHalfLum) > 1.0,
            $"Expected asymmetric top/bottom shading on normal map probe (top={topHalfLum:F2}, bottom={bottomHalfLum:F2}).");
        Assert.True(quadSpread > 5.0, $"Expected quadrant luminance spread > 5.0, got {quadSpread:F2}.");

        // Animated characters calibration: t=0.0 vs t=0.5 produces measurable pose change.
        var animSceneT0 = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.AnimatedCharacters, width: 256, height: 256, animationTimeSeconds: 0.0f);
        var animSceneT05 = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.AnimatedCharacters, width: 256, height: 256, animationTimeSeconds: 0.5f);
        var animCaptureT0 = service.CaptureSyntheticScene(animSceneT0, BuildCalibrationRequest(preferred, animSceneT0));
        var animCaptureT05 = service.CaptureSyntheticScene(animSceneT05, BuildCalibrationRequest(preferred, animSceneT05));
        var (animMetrics, _, _, _) = VisualImageMetrics.Compare(animCaptureT0.Image, animCaptureT05.Image);
        _output.WriteLine($"AnimatedCharacters t=0.0 vs t=0.5: MAE={animMetrics.MaeRgb:F4}, SSIM={animMetrics.Ssim:F5}");
        Assert.True(
            animMetrics.MaeRgb > 0.25,
            $"Expected animated character pose delta MAE > 0.25 between t=0.0 and t=0.5, got {animMetrics.MaeRgb:F4}.");

        // Overlapping transparencies calibration: distinct red, green, and blue blended regions appear inside the ROI.
        var overlapScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(VisualReferenceProbeKind.OverlappingTransparencies, width: 256, height: 256);
        var overlapCapture = service.CaptureSyntheticScene(overlapScene, BuildCalibrationRequest(preferred, overlapScene));
        var (redDom, greenDom, blueDom, distinctBuckets) = CountChromaticRegionsInRoi(overlapCapture.Image, overlapScene.RegionsOfInterest[0]);
        _output.WriteLine($"OverlappingTransparencies ROI: redDom={redDom}, greenDom={greenDom}, blueDom={blueDom}, distinctBuckets={distinctBuckets}");
        Assert.True(redDom > 20, $"Expected >20 red-dominant pixels in OverlappingTransparencies ROI, got {redDom}.");
        Assert.True(greenDom > 20, $"Expected >20 green-dominant pixels in OverlappingTransparencies ROI, got {greenDom}.");
        Assert.True(blueDom > 20, $"Expected >20 blue-dominant pixels in OverlappingTransparencies ROI, got {blueDom}.");
        Assert.True(distinctBuckets >= 6, $"Expected >=6 distinct blended color buckets in OverlappingTransparencies ROI, got {distinctBuckets}.");

        if (syntheticOutDir != null)
        {
            Directory.CreateDirectory(syntheticOutDir);
            VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, "linear-gradients.png"), gradientCapture.Image);
            VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, "asymmetric-normal-maps.png"), normalCapture.Image);
            VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, "animated-t0.png"), animCaptureT0.Image);
            VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, "animated-t05.png"), animCaptureT05.Image);
            VisualPngCodec.SaveRgba8(Path.Combine(syntheticOutDir, "overlapping-transparencies.png"), overlapCapture.Image);
        }
    }

    [Fact]
    public void FogAndBloom_IsolationControlsTheRenderedFrameAndLinearHdr()
    {
        const int width = 192, height = 108;
        var scene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.NightLighting, width, height);
        var service = new Scene3DVisualCaptureService();
        foreach (var backend in new[] { ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.OpenGL })
        {
            VisualCaptureResult Capture(PostFxIsolationMask mask, bool fog) =>
                service.CaptureSyntheticScene(scene, new VisualCaptureRequest(backend, Width: width, Height: height,
                    EnableFog: fog, CaptureHdrPixels: true) { PostFxIsolationMask = mask, CapturePreTonemapHdr = true });

            var clear = Capture(PostFxIsolationMask.None, false);
            var excluded = Capture(PostFxIsolationMask.None, true);
            Assert.True(clear.RenderedDrawCount > 0);
            Assert.False(excluded.Conditions.FogEnabled);
            Assert.False(excluded.Conditions.PostProcessingEnabled);
            Assert.True(clear.Image.Rgba8.AsSpan().SequenceEqual(excluded.Image.Rgba8), $"{backend} leaked fog with all effects disabled.");
            var bloom = Capture(PostFxIsolationMask.Solo(PostFxEffectFlags.Bloom), false);
            var bloomWithFog = Capture(PostFxIsolationMask.Solo(PostFxEffectFlags.Bloom), true);
            Assert.True(bloom.Image.Rgba8.AsSpan().SequenceEqual(bloomWithFog.Image.Rgba8), $"{backend} leaked fog into isolated Bloom.");
            var hdr = Assert.IsType<Half[]>(bloom.PreTonemapHdr?.Rgba16);
            var clearHdr = Assert.IsType<Half[]>(clear.PreTonemapHdr?.Rgba16);
            Assert.True(hdr.All(Half.IsFinite));
            Assert.Contains(hdr, value => (float)value > 1f);
            Assert.False(hdr.AsSpan().SequenceEqual(clearHdr), $"{backend} captured linear HDR before Bloom.");
            Assert.True(hdr.AsSpan().SequenceEqual(bloomWithFog.PreTonemapHdr!.Rgba16));
            var fog = Capture(PostFxIsolationMask.Solo(PostFxEffectFlags.Fog), true);
            Assert.True(fog.Conditions.FogEnabled);
            Assert.False(excluded.Image.Rgba8.AsSpan().SequenceEqual(fog.Image.Rgba8), $"{backend} did not render isolated fog.");
            var composed = Capture(PostFxIsolationMask.All, true);
            Assert.False(fog.Image.Rgba8.AsSpan().SequenceEqual(composed.Image.Rgba8));
            Assert.False(bloom.Image.Rgba8.AsSpan().SequenceEqual(composed.Image.Rgba8));
        }
    }

    [Fact]
    public void BuiltInScene_NoAuthoredTonemapping_CapturingHdrLeavesDisplayUnchanged()
    {
        var root = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(root, "manifest.json"));
        var views = manifest.Entries.Where(e => e.ReferenceId.EndsWith("-BuiltIn-Linear-OverviewMain", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(views);
        var service = new Scene3DVisualCaptureService();
        var backend = ResolvePreferredBackend();
        foreach (var entry in views)
        {
            var metadata = LoadReferenceMetadata(ResolveContainedPath(root, entry.MetadataPath));
            Assert.False(metadata.VolumeSettings.HasVolume);
            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles([ResolveContainedPath(root, entry.BundlePath!)]);
            var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(manager.assetsFileList, metadata.SceneName);
            var request = new VisualCaptureRequest(backend.Backend, ForceSoftware: backend.ForceSoftware,
                Width: metadata.Resolution.Width, Height: metadata.Resolution.Height,
                Camera: metadata.CameraSettings, ColorSpaceOverride: metadata.ColorSpace);
            var plain = service.CaptureLoadedSnapshot(manager, snapshot, request);
            var withHdr = service.CaptureLoadedSnapshot(manager, snapshot,
                request with { CapturePreTonemapHdr = true, CaptureHdrPixels = true });
            var disabled = service.CaptureLoadedSnapshot(manager, snapshot, request with { SkipPostProcessing = true });
            Assert.True(plain.RenderedDrawCount > 0);
            Assert.False(plain.Conditions.PostProcessingEnabled);
            Assert.Equal("None", plain.Conditions.TonemappingMode);
            Assert.NotNull(withHdr.PreTonemapHdr?.Rgba16);
            Assert.True(plain.Image.Rgba8.AsSpan().SequenceEqual(withHdr.Image.Rgba8), entry.ReferenceId);
            Assert.True(plain.Image.Rgba8.AsSpan().SequenceEqual(disabled.Image.Rgba8), entry.ReferenceId);
        }
    }

    [Fact]
    public void UnitySceneBundle_CameraAndGlobalVolume_DriveIsolatedBloomAndAces()
    {
        var root = LocateVisualReferenceRoot();
        var entry = VisualReferenceManifest.ReadJson(Path.Combine(root, "manifest.json")).Entries
            .Single(e => e.ReferenceId.EndsWith("-Urp-Linear-CloseupColorMaterials", StringComparison.Ordinal));
        var metadata = LoadReferenceMetadata(ResolveContainedPath(root, entry.MetadataPath));
        var camera = metadata.CameraSettings;
        var context = camera.GetUrpVolumeContext();
        Assert.True(context.HasValue);
        Assert.Equal(metadata.RenderPipelineVersion, context.Value.Version.ToString());
        using var manager = new AssetsManager { LazyLoading = false };
        manager.LoadFiles([ResolveContainedPath(root, entry.BundlePath!)]);
        var snapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(manager.assetsFileList, metadata.SceneName, context);
        var env = Assert.IsType<Scene3DEnvironmentInfo>(snapshot.Environment);
        Assert.Null(env.OriginalShaderError);
        var probe = Assert.Single(snapshot.ReflectionProbes);
        Assert.True(probe.IsHdr);
        Assert.Equal(probe.CustomBakedTexture, probe.EffectiveTexture);
        using (var session = new Scene3DShaderAssetSession(manager, _ => null))
        {
            var cube = session.TryPrepareTexture(probe.EffectiveTexture, true, ShaderPreviewSceneCache.Shared,
                CancellationToken.None, out var format, out int usage);
            Assert.NotNull(cube);
            Assert.Equal(TextureFormat.RGBA32, format);
            Assert.Equal(0, usage);
            Assert.Equal(usage, cube.UnityTextureUsage);
            var identity = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
            Assert.Equal(identity, DrawConstantResolver.ComputeTextureHdrDecodeParams(cube, isLinear: true));
            Assert.Equal(identity, DrawConstantResolver.ComputeTextureHdrDecodeParams(cube, isLinear: false));
            var rgbm = cube with { UnityTextureUsage = 5 };
            Assert.Equal(new System.Numerics.Vector4(34.493242f, 2.2f, 0f, 1f),
                DrawConstantResolver.ComputeTextureHdrDecodeParams(rgbm, isLinear: true));
            Assert.Equal(identity, DrawConstantResolver.ComputeTextureHdrDecodeParams(
                rgbm with { Format = PreviewTextureFormat.Rgba16Float }, isLinear: true));
            var entryLdr = SceneReflectionProbes.ConvertReflectionProbeToGpuEntry(probe, cube, format, out _);
            Assert.False(entryLdr.IsHdr);
            Assert.Same(probe, entryLdr.SourceProbeInfo);
            Assert.True(SceneReflectionProbes.IsHdrCubemap(format, cube with { UnityTextureUsage = 5 }));
            Assert.True(SceneReflectionProbes.IsHdrCubemap(TextureFormat.RGBAHalf, cube));
        }
        var sourceCamera = Assert.Single(env.Cameras, candidate => candidate.Name == camera.Name);
        Assert.True(sourceCamera.RenderPostProcessing);
        Assert.NotNull(sourceCamera.Grading);
        var stack = Assert.IsType<Scene3DCameraVolumeStack>(env.CameraVolumes);
        var volume = Assert.Single(stack.Volumes);
        Assert.True(volume.IsGlobal);
        Assert.Equal(Scene3DTonemapping.Aces, volume.Tonemapping);
        Assert.Equal(metadata.VolumeSettings.BloomIntensity, volume.Bloom?.Intensity);
        Assert.Equal(metadata.VolumeSettings.BloomThreshold, volume.Bloom?.Threshold);
        Assert.Equal(metadata.VolumeSettings.BloomScatter, volume.Bloom?.Scatter);
        Assert.Equal(context.Value.HdrGrading, stack.HdrGrading);
        Assert.Equal(context.Value.Version.Major, stack.PipelineMajorVersion);
        var service = new Scene3DVisualCaptureService();
        var preferred = ResolvePreferredBackend();
        Assert.Throws<InvalidDataException>(() => (camera with { UrpColorGradingMode = null }).GetUrpVolumeContext());
        Assert.Throws<InvalidDataException>(() => service.CaptureLoadedSnapshot(manager, snapshot,
            new VisualCaptureRequest(preferred.Backend, Camera: camera with { Name = string.Empty })));
        VisualCaptureResult Capture(PostFxIsolationMask mask) => service.CaptureLoadedSnapshot(manager, snapshot,
            new VisualCaptureRequest(preferred.Backend, ForceSoftware: preferred.ForceSoftware, Width: 320, Height: 180,
                Camera: camera, ColorSpaceOverride: metadata.ColorSpace, CaptureHdrPixels: true)
            { PostFxIsolationMask = mask, CapturePreTonemapHdr = true });
        var clear = Capture(PostFxIsolationMask.None);
        var bloom = Capture(PostFxIsolationMask.Solo(PostFxEffectFlags.Bloom));
        var aces = Capture(PostFxIsolationMask.Solo(PostFxEffectFlags.Tonemapping));
        Assert.True(clear.RenderedDrawCount > 0);
        Assert.False(clear.Conditions.PostProcessingEnabled);
        Assert.True(bloom.Conditions.PostProcessingEnabled);
        Assert.Equal("None", bloom.Conditions.TonemappingMode);
        Assert.Equal("ACES", aces.Conditions.TonemappingMode, ignoreCase: true);
        var hdr = Assert.IsType<Half[]>(clear.PreTonemapHdr?.Rgba16);
        Assert.False(hdr.AsSpan().SequenceEqual(bloom.PreTonemapHdr!.Rgba16));
        Assert.True(hdr.AsSpan().SequenceEqual(aces.PreTonemapHdr!.Rgba16));
        Assert.False(clear.Image.Rgba8.AsSpan().SequenceEqual(aces.Image.Rgba8));
        var combined = Capture(PostFxIsolationMask.All);
        Assert.False(combined.Image.Rgba8.AsSpan().SequenceEqual(aces.Image.Rgba8));
        Assert.False(combined.Image.Rgba8.AsSpan().SequenceEqual(bloom.Image.Rgba8));
    }

    [Fact]
    public void RealUnityReferences_CaptureAndAutomatedValidation_ExecutesAgainstCommittedUnityFrames()
    {
        var preferred = ResolvePreferredBackend();
        var corpusRoot = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));
        var selectedEntries = SelectValidationEntries(manifest);
        Assert.NotEmpty(selectedEntries);

        var service = new Scene3DVisualCaptureService();
        string? diffRoot = GetOptionalArtifactRoot();
        var baselineThresholds = new VisualComparisonThresholds(MinActualNonBlackRatio: MinValidNonBlackRatio);

        foreach (var entry in selectedEntries)
        {
            string metadataPath = ResolveContainedPath(corpusRoot, entry.MetadataPath);
            string imagePath = ResolveContainedPath(corpusRoot, entry.ImagePath);
            string bundlePath = ResolveContainedPath(corpusRoot, entry.BundlePath!);

            var metadata = LoadReferenceMetadata(metadataPath) with
            {
                ReferenceImagePath = imagePath,
                BundlePath = bundlePath
            };
            var refImage = VisualPngCodec.LoadRgba8(imagePath);

            var request = new VisualCaptureRequest(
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
                ColorSpaceOverride: metadata.ColorSpace);

            var capture = service.CaptureUnityBundleScene(bundlePath, request);
            string? artifactDir = diffRoot != null ? Path.Combine(diffRoot, entry.ReferenceId) : null;
            var report = service.CompareReferenceImage(metadata, refImage, capture, baselineThresholds, artifactDir);

            _output.WriteLine(
                $"[{entry.ReferenceId}] backend={preferred.Backend} (sw={preferred.ForceSoftware}) draws={capture.RenderedDrawCount} (real={capture.RealShaderDrawCount}, fallback={capture.FallbackPbrDrawCount}) " +
                $"MAE={report.FullFrameMetrics.MaeRgb:F3} RMSE={report.FullFrameMetrics.RmseRgb:F3} PSNR={FormatPsnr(report.FullFrameMetrics.PsnrDb)} " +
                $"SSIM={report.FullFrameMetrics.Ssim:F4} dE76={report.FullFrameMetrics.MeanDeltaE76:F3} nonBlackRef={report.FullFrameMetrics.ReferenceNonBlackRatio:F3} nonBlackAct={report.FullFrameMetrics.ActualNonBlackRatio:F3}");
            _output.WriteLine($"  Equivalence: {FormatEquivalenceSummary(report.Equivalence)}");
            foreach (var region in report.RegionResults)
            {
                if (region.Metrics != null)
                {
                    _output.WriteLine(
                        $"  ROI {region.Name} ({region.ProbeKind}): MAE={region.Metrics.MaeRgb:F3}, SSIM={region.Metrics.Ssim:F4}, dE76={region.Metrics.MeanDeltaE76:F3}, PSNR={FormatPsnr(region.Metrics.PsnrDb)}");
                }
            }

            Assert.Equal(VisualReferenceSourceKind.RealUnityEditor, report.Reference.SourceKind);
            Assert.True(capture.RenderedDrawCount > 0, $"{entry.ReferenceId}: expected RenderedDrawCount > 0.");
            Assert.True(report.FullFrameMetrics.ReferenceNonBlackRatio > MinValidNonBlackRatio, $"{entry.ReferenceId}: reference image is mostly black.");
            Assert.True(report.FullFrameMetrics.ActualNonBlackRatio > MinValidNonBlackRatio, $"{entry.ReferenceId}: captured image is mostly black ({report.FullFrameMetrics.ActualNonBlackRatio:F4}).");
            Assert.NotNull(report.PipelineTrace);
            Assert.Equal(11, report.PipelineTrace!.Stages.Count);

            AssertFiniteMetrics(report.FullFrameMetrics, entry.ReferenceId);
            foreach (var region in report.RegionResults)
            {
                if (!region.Skipped)
                {
                    Assert.NotNull(region.Metrics);
                    AssertFiniteMetrics(region.Metrics!, $"{entry.ReferenceId}/{region.Name}");
                }
            }

            var unexpectedMismatches = report.Equivalence.Items
                .Where(i => i.Status == VisualConditionStatus.Mismatch && (StrictCoreConditionNames.Contains(i.Condition) || !IsKnownRealBundleGap(i.Condition)))
                .ToList();
            Assert.True(
                unexpectedMismatches.Count == 0,
                $"{entry.ReferenceId}: unexpected strict condition mismatch(es): " +
                string.Join("; ", unexpectedMismatches.Select(i => $"{i.Condition} (ref={i.ReferenceValue}, act={i.ActualValue})")));
        }
    }

    [Fact]
    public void CrossBackendInternalComparison_MatchesAcrossAvailableGpuBackends()
    {
        var backends = EnumerateAvailableBackends();
        _output.WriteLine("Available backends: " + string.Join(", ", backends.Select(b => $"{b.Backend}(sw={b.ForceSoftware})")));
        Assert.True(
            backends.Count >= 2,
            $"Cross-backend comparison requires at least 2 available backends, found {backends.Count}.");

        var service = new Scene3DVisualCaptureService();
        var baseline = backends[0];
        var syntheticScene = SyntheticVisualReferenceBuilder.BuildReferenceScene(width: 640, height: 360, animationTimeSeconds: 0.5f);
        string? diffRoot = GetOptionalArtifactRoot();

        var corpusRoot = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));
        var realEntry = SelectNewestOverviewEntry(manifest);
        var realMetadata = LoadReferenceMetadata(ResolveContainedPath(corpusRoot, realEntry.MetadataPath));
        string realBundlePath = ResolveContainedPath(corpusRoot, realEntry.BundlePath!);

        for (int i = 1; i < backends.Count; i++)
        {
            var candidate = backends[i];
            string pairLabel = $"{baseline.Backend}_vs_{candidate.Backend}";

            var synthBaseReq = new VisualCaptureRequest(
                Backend: baseline.Backend,
                ForceSoftware: baseline.ForceSoftware,
                Width: 640,
                Height: 360,
                Camera: syntheticScene.Camera,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: false,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: syntheticScene.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: syntheticScene.ParticleSimulationTimeSeconds);
            var synthCandReq = synthBaseReq with
            {
                Backend = candidate.Backend,
                ForceSoftware = candidate.ForceSoftware
            };

            double minSsim = baseline.Backend == ShaderPreviewBackendKind.Direct3D11 && candidate.Backend == ShaderPreviewBackendKind.Vulkan
                ? 0.90
                : 0.80;
            double maxMae = baseline.Backend == ShaderPreviewBackendKind.Direct3D11 && candidate.Backend == ShaderPreviewBackendKind.Vulkan
                ? 12.0
                : 20.0;

            var synthThresholds = new VisualComparisonThresholds(
                MaxMaeRgb: maxMae,
                MinSsim: minSsim,
                MinActualNonBlackRatio: MinValidNonBlackRatio);
            string? synthArtifactDir = diffRoot != null ? Path.Combine(diffRoot, $"cross-backend-synthetic-{pairLabel}") : null;
            var synthReport = service.CompareBackends(
                syntheticScene,
                synthBaseReq,
                synthCandReq,
                synthThresholds,
                synthArtifactDir);

            _output.WriteLine(
                $"[Synthetic {pairLabel}] MAE={synthReport.FullFrameMetrics.MaeRgb:F3} (max {maxMae:F1}), " +
                $"SSIM={synthReport.FullFrameMetrics.Ssim:F4} (min {minSsim:F2}), PSNR={FormatPsnr(synthReport.FullFrameMetrics.PsnrDb)}, " +
                $"dE76={synthReport.FullFrameMetrics.MeanDeltaE76:F3}, nonBlackRef={synthReport.FullFrameMetrics.ReferenceNonBlackRatio:F3}, nonBlackAct={synthReport.FullFrameMetrics.ActualNonBlackRatio:F3}");

            Assert.Equal(VisualReferenceSourceKind.CrossBackendInternal, synthReport.Reference.SourceKind);
            Assert.True(synthReport.Equivalence.AllStrictConditionsMatched, FormatEquivalenceSummary(synthReport.Equivalence));
            Assert.True(synthReport.FullFrameMetrics.ReferenceNonBlackRatio > MinValidNonBlackRatio);
            Assert.True(synthReport.FullFrameMetrics.ActualNonBlackRatio > MinValidNonBlackRatio);
            Assert.True(
                synthReport.FullFrameMetrics.Ssim >= minSsim,
                $"Synthetic {pairLabel}: SSIM {synthReport.FullFrameMetrics.Ssim:F4} fell below {minSsim:F2}.");
            Assert.True(
                synthReport.FullFrameMetrics.MaeRgb <= maxMae,
                $"Synthetic {pairLabel}: MAE RGB {synthReport.FullFrameMetrics.MaeRgb:F3} exceeded {maxMae:F1}.");

            var realBaseReq = new VisualCaptureRequest(
                Backend: baseline.Backend,
                ForceSoftware: baseline.ForceSoftware,
                Width: realMetadata.Resolution.Width,
                Height: realMetadata.Resolution.Height,
                Camera: realMetadata.CameraSettings,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: realMetadata.VolumeSettings.FogEnabled,
                CaptureHdrPixels: false,
                AnimationTimeSeconds: realMetadata.AnimationTime.AnimationTimeSeconds,
                ParticleSimulationTimeSeconds: realMetadata.AnimationTime.ParticleSimulationTimeSeconds,
                ColorSpaceOverride: realMetadata.ColorSpace);
            var realCandReq = realBaseReq with
            {
                Backend = candidate.Backend,
                ForceSoftware = candidate.ForceSoftware
            };

            string? realArtifactDir = diffRoot != null ? Path.Combine(diffRoot, $"cross-backend-unity-{pairLabel}") : null;
            var realReport = service.CompareBackends(
                realBundlePath,
                realBaseReq,
                realCandReq,
                new VisualComparisonThresholds(MinActualNonBlackRatio: MinValidNonBlackRatio),
                realArtifactDir);

            _output.WriteLine(
                $"[RealUnity {realEntry.ReferenceId} {pairLabel}] MAE={realReport.FullFrameMetrics.MaeRgb:F3}, " +
                $"SSIM={realReport.FullFrameMetrics.Ssim:F4}, PSNR={FormatPsnr(realReport.FullFrameMetrics.PsnrDb)}, " +
                $"dE76={realReport.FullFrameMetrics.MeanDeltaE76:F3}, nonBlackRef={realReport.FullFrameMetrics.ReferenceNonBlackRatio:F3}, nonBlackAct={realReport.FullFrameMetrics.ActualNonBlackRatio:F3}");

            Assert.Equal(VisualReferenceSourceKind.CrossBackendInternal, realReport.Reference.SourceKind);
            Assert.True(realReport.Equivalence.AllStrictConditionsMatched, FormatEquivalenceSummary(realReport.Equivalence));
            Assert.True(realReport.FullFrameMetrics.ReferenceNonBlackRatio > MinValidNonBlackRatio);
            Assert.True(realReport.FullFrameMetrics.ActualNonBlackRatio > MinValidNonBlackRatio);
            AssertFiniteMetrics(realReport.FullFrameMetrics, $"RealUnity {pairLabel}");
        }
    }

    [Fact]
    public void SingleAssetMaterialPreview_And_DefaultZeroHdrReadbackOverhead_VerifyCleanDisposal()
    {
        var preferred = ResolvePreferredBackend();
        var corpusRoot = LocateVisualReferenceRoot();
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));
        var newestEntry = SelectNewestOverviewEntry(manifest);
        string bundlePath = ResolveContainedPath(corpusRoot, newestEntry.BundlePath!);

        Assert.False(Scene3DShaderRenderOptions.UnifiedDefault.CaptureHdrPixels);

        var service = new Scene3DVisualCaptureService();
        var materialPreview = service.CaptureSingleMaterialPreview(
            bundlePath,
            materialNameFilter: null,
            backend: preferred.Backend,
            size: 256,
            forceSoftware: preferred.ForceSoftware);

        double matNonBlack = ComputeNonBlackRatio(materialPreview.Image);
        _output.WriteLine($"Single material preview ({newestEntry.ReferenceId}, {preferred.Backend}): {materialPreview.Image.Width}x{materialPreview.Image.Height}, nonBlack={matNonBlack:F4}");
        Assert.Equal(256, materialPreview.Image.Width);
        Assert.Equal(256, materialPreview.Image.Height);
        Assert.Equal(1, materialPreview.RenderedDrawCount);
        Assert.Null(materialPreview.Image.HdrRgba16);
        Assert.True(matNonBlack > MinValidNonBlackRatio, $"Material preview has insufficient non-black coverage ({matNonBlack:F4}).");

        var synthScene = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(
            VisualReferenceProbeKind.ColorChart,
            width: 160,
            height: 120);
        var defaultHdrOffRequest = new VisualCaptureRequest(
            Backend: preferred.Backend,
            ForceSoftware: preferred.ForceSoftware,
            Width: 160,
            Height: 120,
            Camera: synthScene.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            CaptureHdrPixels: false,
            AnimationTimeSeconds: synthScene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: synthScene.ParticleSimulationTimeSeconds);

        VisualImageBuffer? firstCapture = null;
        for (int cycle = 0; cycle < 3; cycle++)
        {
            var result = service.CaptureSyntheticScene(synthScene, defaultHdrOffRequest);
            Assert.Null(result.Image.HdrRgba16);
            Assert.False(result.Conditions.HdrCaptureEnabled);
            Assert.True(ComputeNonBlackRatio(result.Image) > MinValidNonBlackRatio);
            if (firstCapture == null)
            {
                firstCapture = result.Image;
            }
            else
            {
                var (metrics, _, _, _) = VisualImageMetrics.Compare(firstCapture, result.Image);
                Assert.Equal(0.0, metrics.MaeRgb, precision: 12);
            }
        }

        using var telemetryHub = new GpuMemoryTelemetryHub();
        using var devicePool = new SharedPreviewDevicePool(
            () => Scene3DVisualCaptureService.CreateHeadlessDevice(preferred.Backend, preferred.ForceSoftware));
        devicePool.AttachTelemetryHub(telemetryHub);

        var (viewRh, projGl, eyeRh) = Scene3DVisualCaptureService.BuildSceneRendererCamera(synthScene.Camera, 160, 120);
        var (viewUnity, projUnity, eyeUnity) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var draws = synthScene.Draws
            .Select(d => new Scene3DShaderDraw(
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

        for (int cycle = 0; cycle < 3; cycle++)
        {
            using (var lease = devicePool.AcquireLease())
            {
                Assert.Equal(1, devicePool.ActiveLeaseCount);
                Assert.Equal(1, telemetryHub.RegisteredDeviceCount);

                using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(lease.Device);
                foreach (var mesh in synthScene.Meshes)
                {
                    renderer.AddMesh(mesh.MeshKey, mesh.Vertices, mesh.Indices);
                }
                foreach (var mat in synthScene.Materials)
                {
                    renderer.SetFallbackMaterial(mat.MaterialKey, mat.Data);
                }

                var frame = renderer.Render(
                    draws,
                    viewUnity,
                    projUnity,
                    eyeUnity,
                    160,
                    120,
                    synthScene.AnimationTimeSeconds,
                    CancellationToken.None,
                    Scene3DShaderRenderOptions.UnifiedDefault,
                    sceneLighting: synthScene.EffectiveLighting,
                    cameraNear: synthScene.Camera.NearClip,
                    cameraFar: synthScene.Camera.FarClip);

                Assert.Null(frame.HdrRgbaPixels);
                Assert.True(frame.RenderedItemIndices.Count > 0);
            }

            Assert.Equal(0, devicePool.ActiveLeaseCount);
        }

        Assert.Equal(1, devicePool.DeviceCreationCount);
        Assert.Equal(2, devicePool.LeaseReuseCount);
        Assert.Equal(0, devicePool.ActiveLeaseCount);

        devicePool.TrimIdleUnreferencedResources(aggressive: true);
        Assert.Equal(0, devicePool.ActiveLeaseCount);
        Assert.Equal(0, devicePool.PooledDeviceCount);
        Assert.Equal(0, telemetryHub.RegisteredDeviceCount);
    }

    private static string LocateVisualReferenceRoot() =>
        Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "VisualReference");

    private static string ResolveContainedPath(string rootDir, string relativePath)
    {
        string normalizedRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        bool inside = candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        Assert.True(inside, $"Manifest path '{relativePath}' escapes fixture root '{normalizedRoot}'.");
        return candidate;
    }

    private static string NormalizeRelativePath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static string GetTargetFolderKey(string normalizedRelativePath)
    {
        int slashIdx = normalizedRelativePath.LastIndexOf('/');
        return slashIdx > 0 ? normalizedRelativePath[..slashIdx] : string.Empty;
    }

    private static void VerifyLowercaseSha256(string filePath, string expectedSha256, string label)
    {
        Assert.False(string.IsNullOrWhiteSpace(expectedSha256), $"Missing expected SHA-256 for {label}.");
        Assert.Equal(64, expectedSha256.Length);
        Assert.Equal(expectedSha256.ToLowerInvariant(), expectedSha256);

        string actual = VisualReferenceManifest.ComputeFileSha256(filePath);
        Assert.Equal(expectedSha256, actual);
    }

    private static VisualReferenceMetadata LoadReferenceMetadata(string path)
    {
        string json = File.ReadAllText(path);
        var metadata = JsonSerializer.Deserialize<VisualReferenceMetadata>(json, VisualComparisonReport.JsonOptions);
        Assert.NotNull(metadata);
        return metadata!;
    }

    private static void AssertAllMetadataDomainsPopulated(VisualReferenceMetadata metadata)
    {
        Assert.False(string.IsNullOrWhiteSpace(metadata.UnityVersion));
        Assert.False(string.IsNullOrWhiteSpace(metadata.RenderPipeline));
        Assert.False(string.IsNullOrWhiteSpace(metadata.RenderPipelineVersion));
        Assert.False(string.IsNullOrWhiteSpace(metadata.Platform));
        Assert.False(string.IsNullOrWhiteSpace(metadata.GraphicsApi));

        Assert.NotNull(metadata.Resolution);
        Assert.True(metadata.Resolution.Width > 0 && metadata.Resolution.Height > 0);
        Assert.False(string.IsNullOrWhiteSpace(metadata.ColorSpace));

        Assert.NotNull(metadata.QualitySettings);
        Assert.False(string.IsNullOrWhiteSpace(metadata.QualitySettings.ShadowResolution));
        Assert.True(metadata.QualitySettings.ShadowCascades >= 0);
        Assert.True(metadata.QualitySettings.ShadowDistance >= 0f && float.IsFinite(metadata.QualitySettings.ShadowDistance));
        Assert.True(metadata.QualitySettings.AntiAliasingSamples >= 0);
        Assert.True(metadata.QualitySettings.PixelLightCount >= 0);
        Assert.False(string.IsNullOrWhiteSpace(metadata.QualitySettings.AnisotropicFiltering));

        Assert.NotNull(metadata.CameraSettings);
        Assert.False(string.IsNullOrWhiteSpace(metadata.CameraSettings.Name));
        AssertValidVector3(metadata.CameraSettings.Position, "CameraSettings.Position");
        AssertValidVector3(metadata.CameraSettings.Forward, "CameraSettings.Forward");
        AssertValidVector3(metadata.CameraSettings.Up, "CameraSettings.Up");
        Assert.True(metadata.CameraSettings.NearClip > 0f && float.IsFinite(metadata.CameraSettings.NearClip));
        Assert.True(metadata.CameraSettings.FarClip > metadata.CameraSettings.NearClip && float.IsFinite(metadata.CameraSettings.FarClip));

        Assert.NotNull(metadata.LightingSettings);
        Assert.False(string.IsNullOrWhiteSpace(metadata.LightingSettings.AmbientMode));
        Assert.NotNull(metadata.LightingSettings.Lights);
        Assert.True(metadata.LightingSettings.Lights.Count >= 1, $"Expected >=1 light in '{metadata.ReferenceId}'.");

        Assert.NotNull(metadata.VolumeSettings);
        Assert.NotNull(metadata.VolumeSettings.TonemappingMode);
        Assert.NotNull(metadata.VolumeSettings.FogColor);

        Assert.NotNull(metadata.AnimationTime);
        Assert.True(float.IsFinite(metadata.AnimationTime.AnimationTimeSeconds));
        Assert.True(float.IsFinite(metadata.AnimationTime.ParticleSimulationTimeSeconds));
        Assert.True(metadata.AnimationTime.FrameRate > 0f && float.IsFinite(metadata.AnimationTime.FrameRate));

        Assert.NotNull(metadata.AntialiasingSettings);
        Assert.False(string.IsNullOrWhiteSpace(metadata.AntialiasingSettings.Mode));
        Assert.True(metadata.AntialiasingSettings.MsaaSampleCount >= 0);

        Assert.NotNull(metadata.RenderTargetFormat);
        Assert.False(string.IsNullOrWhiteSpace(metadata.RenderTargetFormat.ColorFormat));
        Assert.False(string.IsNullOrWhiteSpace(metadata.RenderTargetFormat.DepthFormat));
        Assert.False(string.IsNullOrWhiteSpace(metadata.RenderTargetFormat.OutputEncoding));
    }

    private static void AssertValidVector3(float[]? values, string label)
    {
        Assert.NotNull(values);
        Assert.Equal(3, values!.Length);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(float.IsFinite(values[i]), $"{label}[{i}] must be finite.");
        }
    }

    private static bool IsKnownRealBundleGap(string conditionName) =>
        DocumentedEngineCaptureGapConditions.Contains(conditionName)
        || conditionName.StartsWith("Probe.", StringComparison.Ordinal);

    private static List<VisualReferenceManifestEntry> SelectValidationEntries(VisualReferenceManifest manifest)
    {
        var grouped = manifest.Entries
            .GroupBy(e => GetTargetFolderKey(NormalizeRelativePath(e.MetadataPath)), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.NotEmpty(grouped);
        var selected = new List<VisualReferenceManifestEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in grouped)
        {
            var overview = group.FirstOrDefault(e => string.Equals(e.ViewName, "OverviewMain", StringComparison.OrdinalIgnoreCase))
                ?? group.First();
            if (seen.Add(overview.ReferenceId))
            {
                selected.Add(overview);
            }
        }

        var newestGroup = grouped[^1];
        foreach (var entry in newestGroup.OrderBy(e => e.ViewName, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Add(entry.ReferenceId))
            {
                selected.Add(entry);
            }
        }

        return selected;
    }

    private static VisualReferenceManifestEntry SelectNewestOverviewEntry(VisualReferenceManifest manifest)
    {
        var newestGroup = manifest.Entries
            .GroupBy(e => GetTargetFolderKey(NormalizeRelativePath(e.MetadataPath)), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Last();

        return newestGroup.FirstOrDefault(e => string.Equals(e.ViewName, "OverviewMain", StringComparison.OrdinalIgnoreCase))
            ?? newestGroup.First();
    }

    private static BackendSelection ResolvePreferredBackend()
    {
        BackendSelection[] candidates =
        [
            new(ShaderPreviewBackendKind.Direct3D11, false),
            new(ShaderPreviewBackendKind.Vulkan, false),
            new(ShaderPreviewBackendKind.OpenGL, false),
            new(ShaderPreviewBackendKind.Vulkan, true),
            new(ShaderPreviewBackendKind.OpenGL, true)
        ];

        foreach (var candidate in candidates)
        {
            if (Scene3DVisualCaptureService.IsBackendAvailable(candidate.Backend, candidate.ForceSoftware))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No live rendering backend (Direct3D11, Vulkan, or OpenGL) is available on this host.");
    }

    private static List<BackendSelection> EnumerateAvailableBackends()
    {
        var selected = new List<BackendSelection>();
        var seenKinds = new HashSet<ShaderPreviewBackendKind>();

        ShaderPreviewBackendKind[] hardwareOrder =
        [
            ShaderPreviewBackendKind.Direct3D11,
            ShaderPreviewBackendKind.Vulkan,
            ShaderPreviewBackendKind.OpenGL
        ];

        foreach (var kind in hardwareOrder)
        {
            if (Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: false))
            {
                selected.Add(new BackendSelection(kind, false));
                seenKinds.Add(kind);
            }
        }

        if (selected.Count < 2)
        {
            ShaderPreviewBackendKind[] softwareOrder =
            [
                ShaderPreviewBackendKind.Vulkan,
                ShaderPreviewBackendKind.OpenGL
            ];
            foreach (var kind in softwareOrder)
            {
                if (!seenKinds.Contains(kind) && Scene3DVisualCaptureService.IsBackendAvailable(kind, forceSoftware: true))
                {
                    selected.Add(new BackendSelection(kind, true));
                    seenKinds.Add(kind);
                }
            }
        }

        return selected;
    }

    private static VisualCaptureRequest BuildCalibrationRequest(BackendSelection backend, SyntheticVisualReferenceScene scene) =>
        new(
            Backend: backend.Backend,
            ForceSoftware: backend.ForceSoftware,
            Width: scene.Metadata.Resolution.Width,
            Height: scene.Metadata.Resolution.Height,
            Camera: scene.Camera,
            EnableShadows: true,
            EnableSkybox: true,
            EnableFog: false,
            CaptureHdrPixels: false,
            AnimationTimeSeconds: scene.AnimationTimeSeconds,
            ParticleSimulationTimeSeconds: scene.ParticleSimulationTimeSeconds);

    private static string? GetOptionalArtifactRoot()
    {
        string? value = Environment.GetEnvironmentVariable(DiffOutputEnvVar);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static void AssertFiniteMetrics(VisualComparisonMetrics metrics, string scope)
    {
        Assert.True(double.IsFinite(metrics.MaeRgb), $"{scope}: MaeRgb must be finite.");
        Assert.True(double.IsFinite(metrics.RmseRgb), $"{scope}: RmseRgb must be finite.");
        Assert.True(!double.IsNaN(metrics.PsnrDb) && !double.IsNegativeInfinity(metrics.PsnrDb), $"{scope}: PsnrDb must be finite or +Inf.");
        Assert.True(double.IsFinite(metrics.Ssim), $"{scope}: Ssim must be finite.");
        Assert.True(double.IsFinite(metrics.MeanDeltaE76), $"{scope}: MeanDeltaE76 must be finite.");
        Assert.True(double.IsFinite(metrics.P95DeltaE76), $"{scope}: P95DeltaE76 must be finite.");
        Assert.True(double.IsFinite(metrics.LinearMaeRgb), $"{scope}: LinearMaeRgb must be finite.");
    }

    private static string FormatPsnr(double psnrDb) =>
        double.IsPositiveInfinity(psnrDb) ? "Inf" : $"{psnrDb:F2}dB";

    private static string FormatEquivalenceSummary(VisualConditionEquivalenceReport report) =>
        $"allStrict={report.AllStrictConditionsMatched}, exact={report.ExactCount}, equivalent={report.EquivalentCount}, expectedLimitation={report.ExpectedLimitationCount}, mismatch={report.MismatchCount}";

    private static double ComputeNonBlackRatio(VisualImageBuffer image)
    {
        var pixels = image.Rgba8;
        int totalPixels = image.Width * image.Height;
        int nonBlack = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])) > 2)
            {
                nonBlack++;
            }
        }
        return (double)nonBlack / totalPixels;
    }

    private static float MeasureHdrPeakRgbInRoi(VisualImageBuffer image, VisualRegionOfInterest roi)
    {
        Assert.NotNull(image.HdrRgba16);
        var hdr = image.HdrRgba16!;
        int x0 = Math.Clamp(roi.X, 0, image.Width);
        int y0 = Math.Clamp(roi.Y, 0, image.Height);
        int x1 = Math.Clamp(roi.X + roi.Width, x0, image.Width);
        int y1 = Math.Clamp(roi.Y + roi.Height, y0, image.Height);

        float peak = 0f;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * image.Width + x) * 4;
                float r = (float)hdr[idx];
                float g = (float)hdr[idx + 1];
                float b = (float)hdr[idx + 2];
                if (float.IsFinite(r) && r > peak) peak = r;
                if (float.IsFinite(g) && g > peak) peak = g;
                if (float.IsFinite(b) && b > peak) peak = b;
            }
        }
        return peak;
    }

    private static double[] MeasureHorizontalBinLuminances(VisualImageBuffer image, VisualRegionOfInterest roi, int bins)
    {
        int padX = Math.Max(2, roi.Width / 8);
        int padY = Math.Max(2, roi.Height / 6);
        int x0 = Math.Clamp(roi.X + padX, 0, image.Width - 1);
        int x1 = Math.Clamp(roi.X + roi.Width - padX, x0 + bins, image.Width);
        int y0 = Math.Clamp(roi.Y + padY, 0, image.Height - 1);
        int y1 = Math.Clamp(roi.Y + roi.Height - padY, y0 + 1, image.Height);

        var averages = new double[bins];
        int span = x1 - x0;
        for (int bin = 0; bin < bins; bin++)
        {
            int bx0 = x0 + (bin * span) / bins;
            int bx1 = x0 + ((bin + 1) * span) / bins;
            double sum = 0.0;
            int count = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = bx0; x < bx1; x++)
                {
                    int idx = (y * image.Width + x) * 4;
                    sum += 0.2126 * image.Rgba8[idx] + 0.7152 * image.Rgba8[idx + 1] + 0.0722 * image.Rgba8[idx + 2];
                    count++;
                }
            }
            averages[bin] = count > 0 ? sum / count : 0.0;
        }
        return averages;
    }

    private static (double TopLeft, double TopRight, double BottomLeft, double BottomRight) MeasureQuadrantLuminances(
        VisualImageBuffer image,
        VisualRegionOfInterest roi)
    {
        int padX = Math.Max(4, roi.Width / 8);
        int padY = Math.Max(4, roi.Height / 8);
        int x0 = Math.Clamp(roi.X + padX, 0, image.Width - 1);
        int x1 = Math.Clamp(roi.X + roi.Width - padX, x0 + 2, image.Width);
        int y0 = Math.Clamp(roi.Y + padY, 0, image.Height - 1);
        int y1 = Math.Clamp(roi.Y + roi.Height - padY, y0 + 2, image.Height);
        int midX = (x0 + x1) / 2;
        int midY = (y0 + y1) / 2;
        int gap = Math.Max(2, Math.Min(x1 - x0, y1 - y0) / 10);

        double tl = MeanLuminance(image, x0, y0, Math.Max(x0 + 1, midX - gap), Math.Max(y0 + 1, midY - gap));
        double tr = MeanLuminance(image, Math.Min(x1 - 1, midX + gap), y0, x1, Math.Max(y0 + 1, midY - gap));
        double bl = MeanLuminance(image, x0, Math.Min(y1 - 1, midY + gap), Math.Max(x0 + 1, midX - gap), y1);
        double br = MeanLuminance(image, Math.Min(x1 - 1, midX + gap), Math.Min(y1 - 1, midY + gap), x1, y1);
        return (tl, tr, bl, br);
    }

    private static double MeanLuminance(VisualImageBuffer image, int x0, int y0, int x1, int y1)
    {
        double sum = 0.0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * image.Width + x) * 4;
                sum += 0.2126 * image.Rgba8[idx] + 0.7152 * image.Rgba8[idx + 1] + 0.0722 * image.Rgba8[idx + 2];
                count++;
            }
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static (int RedDominant, int GreenDominant, int BlueDominant, int DistinctBuckets) CountChromaticRegionsInRoi(
        VisualImageBuffer image,
        VisualRegionOfInterest roi)
    {
        int x0 = Math.Clamp(roi.X, 0, image.Width);
        int y0 = Math.Clamp(roi.Y, 0, image.Height);
        int x1 = Math.Clamp(roi.X + roi.Width, x0, image.Width);
        int y1 = Math.Clamp(roi.Y + roi.Height, y0, image.Height);

        int redDom = 0;
        int greenDom = 0;
        int blueDom = 0;
        var buckets = new HashSet<int>();

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int idx = (y * image.Width + x) * 4;
                byte r = image.Rgba8[idx];
                byte g = image.Rgba8[idx + 1];
                byte b = image.Rgba8[idx + 2];

                if (r > g + 24 && r > b + 24) redDom++;
                else if (g > r + 24 && g > b + 24) greenDom++;
                else if (b > r + 24 && b > g + 24) blueDom++;

                int bucket = ((r / 32) << 6) | ((g / 32) << 3) | (b / 32);
                buckets.Add(bucket);
            }
        }

        return (redDom, greenDom, blueDom, buckets.Count);
    }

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

    private static (VisualReferenceMetadata Metadata, VisualCaptureConditions Conditions) CreateMatchingMetadataAndConditions()
    {
        var camera = new VisualCameraSettings(
            Name: "TestCamera",
            Position: [0f, 1.5f, -5f],
            RotationEuler: [10f, 0f, 0f],
            Forward: [0f, -0.173648f, 0.984808f],
            Up: [0f, 0.984808f, 0.173648f],
            FieldOfView: 45f,
            Orthographic: false,
            OrthographicSize: 5f,
            NearClip: 0.1f,
            FarClip: 100f,
            ClearFlags: "Skybox",
            BackgroundColor: [0.1f, 0.12f, 0.16f, 1f],
            AllowHdr: true,
            AllowMsaa: false);

        var aa = new VisualAntialiasingSettings("None", 1, false);
        var rt = new VisualRenderTargetFormat("Rgba8Unorm", "Depth32Float", "sRGB");

        var metadata = new VisualReferenceMetadata(
            ReferenceId: "unit-test-reference",
            SourceKind: VisualReferenceSourceKind.RealUnityEditor,
            SceneName: "ReferenceScene",
            ViewName: "Overview",
            UnityVersion: "6000.0.0f1",
            RenderPipeline: "BuiltIn",
            RenderPipelineVersion: "6000.0.0f1",
            Platform: "StandaloneWindows64",
            GraphicsApi: "Direct3D11",
            Resolution: new VisualResolution(640, 360),
            ColorSpace: "Linear",
            QualitySettings: new VisualQualitySettings("High", 4, 50f, 0, 4, "Enable", 0, true),
            CameraSettings: camera,
            LightingSettings: new VisualLightingSettings(
                AmbientMode: "Trilight",
                AmbientSkyColor: [0.3f, 0.4f, 0.5f, 1f],
                AmbientEquatorColor: [0.2f, 0.2f, 0.2f, 1f],
                AmbientGroundColor: [0.1f, 0.1f, 0.1f, 1f],
                AmbientIntensity: 1f,
                ReflectionIntensity: 1f,
                SkyboxShaderName: "Skybox/Cubemap",
                Lights:
                [
                    new VisualLightSettings(
                        "KeyDirectional", "Directional",
                        [0f, 5f, -5f], [45f, 0f, 0f], [0f, -0.707107f, 0.707107f],
                        [1f, 0.96f, 0.9f, 1f], 6500f, false, 1.5f, 100f, 30f, "Soft", 0.02f, 0.2f)
                ]),
            VolumeSettings: new VisualVolumeSettings(
                HasVolume: false, TonemappingMode: "ACES",
                BloomEnabled: false, BloomThreshold: 0f, BloomIntensity: 0f, BloomScatter: 0f,
                PostExposure: 0f, Contrast: 0f, Saturation: 0f, VignetteIntensity: 0f,
                FogEnabled: false, FogMode: "None", FogColor: [0.5f, 0.5f, 0.5f, 1f],
                FogDensity: 0f, FogStartDistance: 0f, FogEndDistance: 300f),
            AnimationTime: new VisualAnimationTiming(0.5f, 1.25f, "Idle", 24f),
            AntialiasingSettings: aa,
            RenderTargetFormat: rt,
            IncludedProbes: AllProbes,
            RegionsOfInterest: Array.Empty<VisualRegionOfInterest>(),
            ReferenceImagePath: null,
            ReferenceImageSha256: null,
            BundlePath: null,
            BundleSha256: null,
            CapturedUtc: DateTimeOffset.UnixEpoch);

        var conditions = new VisualCaptureConditions(
            BackendKind: ShaderPreviewBackendKind.Direct3D11,
            BackendDeviceName: "Direct3D11",
            IsSoftwareBackend: false,
            RenderPipeline: "Built-in",
            Resolution: metadata.Resolution,
            ColorSpace: metadata.ColorSpace,
            CameraSettings: camera,
            ShadowsEnabled: true,
            ShadowCascades: 4,
            SkyboxEnabled: true,
            FogEnabled: false,
            PostProcessingEnabled: false,
            TonemappingMode: "ACES",
            AnimationTimeSeconds: 0.5f,
            ParticleSimulationTimeSeconds: 1.25f,
            AntialiasingSettings: aa,
            RenderTargetFormat: rt,
            HdrCaptureEnabled: false,
            CollectedProbes: AllProbes,
            UncollectedProbes: Array.Empty<VisualReferenceProbeKind>());

        return (metadata, conditions);
    }
}
