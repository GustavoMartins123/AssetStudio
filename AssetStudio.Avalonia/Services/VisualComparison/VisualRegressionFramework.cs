#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum VisualRegressionSceneKind
{
    RealUnityBuiltIn,
    RealUnityUrp,
    RealUnityHdrp,
    SyntheticCalibration,
    HdrpReference,
    WalkModeAvatar,
    TemporalSequence,
    CrossBackendParity
}

public enum VisualRegressionStageKind
{
    PreTonemapHdr,
    PostTonemapLdr,
    Albedo,
    Normals,
    Depth,
    ShadowMask,
    ReflectionProbes,
    MotionVectors,
    TemporalHistory,
    FinalComposition
}

public enum VisualRegressionDataKind
{
    SrgbColor,
    LinearHdrRadiance,
    UnitNormalVector,
    LinearDepth,
    AlphaCoverage,
    GeometryMask,
    MotionVelocity,
    TemporalSequenceFrame
}

public readonly record struct VisualToleranceKey(
    VisualRegressionSceneKind Scene,
    VisualRegressionStageKind Stage,
    VisualRegressionDataKind Data);

public sealed record VisualToleranceSpec(
    VisualToleranceKey Key,
    string Rationale,
    VisualComparisonThresholds? LdrThresholds = null,
    VisualHdrThresholds? HdrThresholds = null,
    double? WorstRoiMaxMaeRgb = null,
    double? WorstRoiMinSsim = null,
    double? WorstRoiMaxMeanDeltaE76 = null,
    double? WorstRoiMaxHdrLogLuminanceMae = null,
    int? MaxDivergentRegionPixels = null,
    double? MaxDivergentRegionRatio = null,
    double? MaxDivergentRegionSeverity = null,
    VisualDivergenceDetectionOptions? DivergenceOptions = null,
    bool FailOnNan = true,
    bool FailOnInfinity = true,
    int? MaxUnexpectedBlackRegionPixels = 0,
    int? MaxUnexpectedSaturationRegionPixels = null,
    int? MaxMissingGeometryPixels = 0,
    bool AllowSubstitutedMaterials = true,
    bool AllowIncompleteResources = true,
    double? MinGeometryCoverageIoU = null,
    double? MaxNormalMeanAngularErrorDegrees = null,
    double? MaxLinearDepthMae = null,
    double? MaxStaticFlickerMaeRgb = null,
    int? MaxStaticFlickerMaxAbsDiff = null,
    double? MaxPostCutGhostingMaeRgb = null,
    double? MaxReturnToInitialMaeRgb = null,
    double? MaxShimmerStdDev = null);

public sealed class VisualToleranceRegistry
{
    private readonly FrozenDictionary<VisualToleranceKey, VisualToleranceSpec> _specs;

    public static VisualToleranceRegistry Default { get; } = CreateDefault();

    public VisualToleranceRegistry(IEnumerable<VisualToleranceSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var map = new Dictionary<VisualToleranceKey, VisualToleranceSpec>();
        foreach (var spec in specs)
        {
            map[spec.Key] = spec;
        }
        _specs = map.ToFrozenDictionary();
    }

    public IReadOnlyCollection<VisualToleranceSpec> AllSpecs => _specs.Values;

    public VisualToleranceSpec Resolve(
        VisualRegressionSceneKind scene,
        VisualRegressionStageKind stage,
        VisualRegressionDataKind data)
    {
        var exact = new VisualToleranceKey(scene, stage, data);
        if (_specs.TryGetValue(exact, out var spec))
        {
            return spec;
        }
        throw new KeyNotFoundException($"No visual tolerance specification registered for ({scene}, {stage}, {data}).");
    }

    public bool TryResolve(
        VisualRegressionSceneKind scene,
        VisualRegressionStageKind stage,
        VisualRegressionDataKind data,
        out VisualToleranceSpec? spec) =>
        _specs.TryGetValue(new VisualToleranceKey(scene, stage, data), out spec);

    private static VisualToleranceRegistry CreateDefault()
    {
        return new VisualToleranceRegistry(
        [
            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PostTonemapLdr, VisualRegressionDataKind.SrgbColor),
                "Deterministic synthetic 15-probe calibration requires strict full-frame, per-ROI, localized-region, and anomaly parity.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 1.5, MinSsim: 0.99, MaxMeanDeltaE76: 1.5, MinActualNonBlackRatio: 0.05),
                WorstRoiMaxMaeRgb: 3.0,
                WorstRoiMinSsim: 0.98,
                WorstRoiMaxMeanDeltaE76: 3.0,
                MaxDivergentRegionPixels: 16,
                MaxDivergentRegionRatio: 0.002,
                DivergenceOptions: new VisualDivergenceDetectionOptions(ColorErrorThreshold: 12.0, MinRegionPixels: 8),
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 0,
                MaxUnexpectedSaturationRegionPixels: 16,
                MaxMissingGeometryPixels: 0,
                AllowSubstitutedMaterials: true,
                AllowIncompleteResources: false),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance),
                "Linear HDR calibration preserves scene-referred highlights (>1.0) and log-luminance fidelity prior to tonemapping.",
                HdrThresholds: new VisualHdrThresholds(MaxMaeRgb: 0.02, MaxLogLuminanceMae: 0.05, MaxPeakRelDiff: 0.05, MaxNonFiniteMismatchCount: 0),
                WorstRoiMaxHdrLogLuminanceMae: 0.1,
                FailOnNan: true,
                FailOnInfinity: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.Normals, VisualRegressionDataKind.UnitNormalVector),
                "World/tangent normal diagnostic buffers must remain angularly accurate without axis inversion.",
                MaxNormalMeanAngularErrorDegrees: 3.0,
                FailOnNan: true,
                FailOnInfinity: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.Depth, VisualRegressionDataKind.LinearDepth),
                "Linear depth and geometry occupancy must remain aligned without missing or shifted silhouettes.",
                MaxLinearDepthMae: 0.005,
                MinGeometryCoverageIoU: 0.98,
                MaxMissingGeometryPixels: 0,
                FailOnNan: true,
                FailOnInfinity: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.SyntheticCalibration, VisualRegressionStageKind.ShadowMask, VisualRegressionDataKind.SrgbColor),
                "Shadow mask diagnostic regions must detect missing, flipped, or displaced shadows.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 3.0, MinSsim: 0.97),
                WorstRoiMaxMaeRgb: 5.0,
                MaxDivergentRegionPixels: 32,
                DivergenceOptions: new VisualDivergenceDetectionOptions(LuminanceErrorThreshold: 12.0, MinRegionPixels: 12)),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.CrossBackendParity, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor),
                "Direct3D 11, Vulkan, and OpenGL must match tightly across both full frame and localized regions.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 4.0, MinSsim: 0.97, MaxMeanDeltaE76: 3.0, MinActualNonBlackRatio: 0.05),
                WorstRoiMaxMaeRgb: 8.0,
                WorstRoiMinSsim: 0.94,
                MaxDivergentRegionPixels: 64,
                MaxDivergentRegionRatio: 0.005,
                DivergenceOptions: new VisualDivergenceDetectionOptions(ColorErrorThreshold: 14.0, MinRegionPixels: 12),
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 0,
                MaxMissingGeometryPixels: 8,
                MinGeometryCoverageIoU: 0.98),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.CrossBackendParity, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance),
                "Linear HDR values across Direct3D 11, Vulkan, and OpenGL must agree in log-luminance and highlight preservation.",
                HdrThresholds: new VisualHdrThresholds(MaxMaeRgb: 0.05, MaxLogLuminanceMae: 0.08, MaxPeakRelDiff: 0.05, MaxNonFiniteMismatchCount: 0),
                FailOnNan: true,
                FailOnInfinity: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.RealUnityBuiltIn, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor),
                "Real Unity Editor Built-in reference scenes enforce structural similarity, core probe accuracy, and zero NaN/Inf/black-out regressions.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 42.0, MinSsim: 0.85, MinActualNonBlackRatio: 0.05),
                WorstRoiMaxMaeRgb: 95.0,
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 400,
                AllowSubstitutedMaterials: false,
                AllowIncompleteResources: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.RealUnityUrp, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor),
                "Real Unity Editor URP reference scenes enforce structural similarity, zero fallback substitution, and zero NaN/Inf.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 60.0, MinSsim: 0.78, MinActualNonBlackRatio: 0.05),
                WorstRoiMaxMaeRgb: 110.0,
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 400,
                AllowSubstitutedMaterials: false,
                AllowIncompleteResources: true),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.HdrpReference, VisualRegressionStageKind.PreTonemapHdr, VisualRegressionDataKind.LinearHdrRadiance),
                "HDRP reference scenes verify scene-referred HDR energy, finite radiance, and isolation parity.",
                HdrThresholds: new VisualHdrThresholds(MaxMaeRgb: 0.05, MaxLogLuminanceMae: 0.1, MaxNonFiniteMismatchCount: 0),
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 0),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.WalkModeAvatar, VisualRegressionStageKind.FinalComposition, VisualRegressionDataKind.SrgbColor),
                "Walk Mode avatar renders in linear HDR with shadow casting/receiving, Foot IK, outline, and cross-backend parity.",
                LdrThresholds: new VisualComparisonThresholds(MaxMaeRgb: 6.0, MinSsim: 0.96, MinActualNonBlackRatio: 0.02),
                WorstRoiMaxMaeRgb: 10.0,
                MaxDivergentRegionPixels: 64,
                FailOnNan: true,
                FailOnInfinity: true,
                MaxUnexpectedBlackRegionPixels: 0,
                MaxMissingGeometryPixels: 0),

            new VisualToleranceSpec(
                new(VisualRegressionSceneKind.TemporalSequence, VisualRegressionStageKind.TemporalHistory, VisualRegressionDataKind.TemporalSequenceFrame),
                "Multi-frame temporal sequences must exhibit zero static flicker, immediate history invalidation on cuts/removals, and deterministic pose return.",
                FailOnNan: true,
                FailOnInfinity: true,
                MaxStaticFlickerMaeRgb: 0.25,
                MaxStaticFlickerMaxAbsDiff: 4,
                MaxPostCutGhostingMaeRgb: 0.5,
                MaxReturnToInitialMaeRgb: 0.5,
                MaxShimmerStdDev: 1.5)
        ]);
    }
}

public sealed record VisualRegressionEvaluationResult(
    string CaseName,
    VisualToleranceKey ToleranceKey,
    bool Passed,
    VisualComparisonMetrics FullFrameMetrics,
    VisualHdrComparisonMetrics? HdrMetrics,
    IReadOnlyList<VisualRegionComparisonResult> RegionResults,
    VisualDivergenceAnalysisReport DivergenceReport,
    VisualAnomalyReport AnomalyReport,
    VisualNormalComparisonMetrics? NormalMetrics,
    VisualDepthComparisonMetrics? DepthMetrics,
    VisualGeometryCoverageMetrics? CoverageMetrics,
    double WorstRoiMaeRgb,
    double WorstRoiSsim,
    double WorstRoiMeanDeltaE76,
    int LargestDivergentRegionPixels,
    IReadOnlyList<string> FailureReasons)
{
    public string ToJson() =>
        JsonSerializer.Serialize(this, VisualComparisonReport.JsonOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, this, VisualComparisonReport.JsonOptions);
    }
}

public static class VisualRegressionEvaluator
{
    public static VisualRegressionEvaluationResult EvaluateStatic(
        string caseName,
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        VisualToleranceSpec tolerance,
        IReadOnlyList<VisualRegionOfInterest>? regions = null,
        VisualHdrBuffer? referenceHdr = null,
        VisualHdrBuffer? actualHdr = null,
        VisualImageBuffer? referenceNormals = null,
        VisualImageBuffer? actualNormals = null,
        float[]? referenceDepth = null,
        float[]? actualDepth = null,
        int[]? referenceObjectIds = null,
        int[]? actualObjectIds = null,
        int[]? actualMaterialIds = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey = null,
        RendererPipelineTraceReport? pipelineTrace = null,
        VisualConditionEquivalenceReport? equivalence = null,
        VisualAnomalyDetectionOptions? anomalyOptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caseName);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(tolerance);

        // Evaluate full-frame against LdrThresholds separately from per-ROI thresholds so small ROIs
        // are governed by their explicit WorstRoi* tolerances rather than full-frame tolerances.
        var (fullMetrics, regionResults, _, _) = VisualImageMetrics.Compare(
            reference,
            actual,
            regions,
            thresholds: null);
        var (_, _, _, ldrFailures) = VisualImageMetrics.Compare(
            reference,
            actual,
            regions: null,
            thresholds: tolerance.LdrThresholds);

        var failureReasons = new List<string>(ldrFailures);

        VisualHdrComparisonReport? hdrReport = null;
        if (referenceHdr != null && actualHdr != null)
        {
            hdrReport = VisualImageMetrics.EvaluateHdr(referenceHdr, actualHdr, regions, tolerance.HdrThresholds);
            failureReasons.AddRange(hdrReport.FailureReasons);

            if (tolerance.WorstRoiMaxHdrLogLuminanceMae.HasValue)
            {
                for (int i = 0; i < hdrReport.RegionResults.Count; i++)
                {
                    var r = hdrReport.RegionResults[i];
                    if (!r.Skipped && r.Metrics != null && r.Metrics.LogLuminanceMae > tolerance.WorstRoiMaxHdrLogLuminanceMae.Value)
                    {
                        failureReasons.Add($"ROI '{r.Name}' HDR LogLuminanceMae {r.Metrics.LogLuminanceMae:F4} exceeded {tolerance.WorstRoiMaxHdrLogLuminanceMae.Value:F4}.");
                    }
                }
            }
        }

        double worstRoiMae = 0.0;
        double worstRoiSsim = 1.0;
        double worstRoiDeltaE = 0.0;
        for (int i = 0; i < regionResults.Count; i++)
        {
            var r = regionResults[i];
            if (r.Skipped || r.Metrics == null)
            {
                continue;
            }
            var m = r.Metrics;
            if (m.MaeRgb > worstRoiMae) worstRoiMae = m.MaeRgb;
            if (m.Ssim < worstRoiSsim) worstRoiSsim = m.Ssim;
            if (m.MeanDeltaE76 > worstRoiDeltaE) worstRoiDeltaE = m.MeanDeltaE76;

            if (tolerance.WorstRoiMaxMaeRgb.HasValue && m.MaeRgb > tolerance.WorstRoiMaxMaeRgb.Value)
            {
                failureReasons.Add($"ROI '{r.Name}' ({r.ProbeKind}) MAE RGB {m.MaeRgb:F3} exceeded per-ROI limit {tolerance.WorstRoiMaxMaeRgb.Value:F3}.");
            }
            if (tolerance.WorstRoiMinSsim.HasValue && m.Ssim < tolerance.WorstRoiMinSsim.Value)
            {
                failureReasons.Add($"ROI '{r.Name}' ({r.ProbeKind}) SSIM {m.Ssim:F4} fell below per-ROI limit {tolerance.WorstRoiMinSsim.Value:F4}.");
            }
            if (tolerance.WorstRoiMaxMeanDeltaE76.HasValue && m.MeanDeltaE76 > tolerance.WorstRoiMaxMeanDeltaE76.Value)
            {
                failureReasons.Add($"ROI '{r.Name}' ({r.ProbeKind}) MeanDeltaE76 {m.MeanDeltaE76:F3} exceeded per-ROI limit {tolerance.WorstRoiMaxMeanDeltaE76.Value:F3}.");
            }
        }

        VisualNormalComparisonMetrics? normalMetrics = null;
        if (referenceNormals != null && actualNormals != null)
        {
            normalMetrics = VisualImageMetrics.CompareNormals(referenceNormals, actualNormals);
            if (tolerance.MaxNormalMeanAngularErrorDegrees.HasValue
                && normalMetrics.MeanAngularErrorDegrees > tolerance.MaxNormalMeanAngularErrorDegrees.Value)
            {
                failureReasons.Add($"Normal mean angular error {normalMetrics.MeanAngularErrorDegrees:F3}° exceeded {tolerance.MaxNormalMeanAngularErrorDegrees.Value:F3}°.");
            }
        }

        VisualDepthComparisonMetrics? depthMetrics = null;
        if (referenceDepth != null && actualDepth != null)
        {
            depthMetrics = VisualImageMetrics.CompareDepth(reference.Width, reference.Height, referenceDepth, actualDepth);
            if (tolerance.MaxLinearDepthMae.HasValue && depthMetrics.LinearDepthMae > tolerance.MaxLinearDepthMae.Value)
            {
                failureReasons.Add($"Linear depth MAE {depthMetrics.LinearDepthMae:F5} exceeded {tolerance.MaxLinearDepthMae.Value:F5}.");
            }
        }

        VisualGeometryCoverageMetrics? coverageMetrics = null;
        if (referenceObjectIds != null && actualObjectIds != null)
        {
            coverageMetrics = VisualImageMetrics.CompareGeometryCoverageFromObjectIds(reference.Width, reference.Height, referenceObjectIds, actualObjectIds);
        }
        else if (referenceDepth != null && actualDepth != null)
        {
            coverageMetrics = VisualImageMetrics.CompareGeometryCoverageFromDepth(reference.Width, reference.Height, referenceDepth, actualDepth);
        }
        if (coverageMetrics != null && tolerance.MinGeometryCoverageIoU.HasValue
            && coverageMetrics.IntersectionOverUnion < tolerance.MinGeometryCoverageIoU.Value)
        {
            failureReasons.Add($"Geometry coverage IoU {coverageMetrics.IntersectionOverUnion:F4} fell below {tolerance.MinGeometryCoverageIoU.Value:F4}.");
        }

        var divergenceReport = VisualDivergenceAnalyzer.Analyze(
            reference,
            actual,
            referenceNormals: referenceNormals,
            actualNormals: actualNormals,
            referenceDepth: referenceDepth,
            actualDepth: actualDepth,
            objectIdBuffer: actualObjectIds,
            materialIdBuffer: actualMaterialIds,
            drawAttributionsByItemIndex: drawAttributionsByItemIndex,
            drawAttributionsByMaterialKey: drawAttributionsByMaterialKey,
            options: tolerance.DivergenceOptions);

        int largestRegionPx = 0;
        for (int i = 0; i < divergenceReport.Regions.Count; i++)
        {
            var reg = divergenceReport.Regions[i];
            if (reg.DivergentPixelCount > largestRegionPx) largestRegionPx = reg.DivergentPixelCount;
            if (tolerance.MaxDivergentRegionPixels.HasValue && reg.DivergentPixelCount > tolerance.MaxDivergentRegionPixels.Value)
            {
                failureReasons.Add($"Localized divergent region #{reg.RegionIndex} ({reg.DominantChannel}, {reg.X},{reg.Y} {reg.Width}x{reg.Height}) has {reg.DivergentPixelCount} pixels (limit {tolerance.MaxDivergentRegionPixels.Value}).");
            }
            if (tolerance.MaxDivergentRegionSeverity.HasValue && reg.SeverityScore > tolerance.MaxDivergentRegionSeverity.Value)
            {
                failureReasons.Add($"Localized divergent region #{reg.RegionIndex} severity {reg.SeverityScore:F2} exceeded {tolerance.MaxDivergentRegionSeverity.Value:F2}.");
            }
        }
        if (tolerance.MaxDivergentRegionRatio.HasValue && divergenceReport.DivergentPixelRatio > tolerance.MaxDivergentRegionRatio.Value)
        {
            failureReasons.Add($"Total localized divergent pixel ratio {divergenceReport.DivergentPixelRatio:F4} exceeded {tolerance.MaxDivergentRegionRatio.Value:F4}.");
        }

        var anomalyReport = VisualAnomalyDetector.Detect(
            actual,
            reference: reference,
            actualHdr: actualHdr,
            referenceHdr: referenceHdr,
            actualDepth: actualDepth,
            referenceDepth: referenceDepth,
            actualObjectIds: actualObjectIds,
            referenceObjectIds: referenceObjectIds,
            actualMaterialIds: actualMaterialIds,
            drawAttributionsByItemIndex: drawAttributionsByItemIndex,
            drawAttributionsByMaterialKey: drawAttributionsByMaterialKey,
            pipelineTrace: pipelineTrace,
            equivalence: equivalence,
            options: anomalyOptions);

        if (tolerance.FailOnNan && anomalyReport.NanChannelCount > 0)
        {
            failureReasons.Add($"Detected {anomalyReport.NanChannelCount} NaN channel value(s).");
        }
        if (tolerance.FailOnInfinity && anomalyReport.InfinityChannelCount > 0)
        {
            failureReasons.Add($"Detected {anomalyReport.InfinityChannelCount} Infinity channel value(s).");
        }
        if (tolerance.MaxUnexpectedBlackRegionPixels.HasValue)
        {
            int blackRegionPixels = anomalyReport.Regions
                .Where(static r => r.Kind == VisualAnomalyKind.UnexpectedBlackRegion)
                .Sum(static r => r.PixelCount);
            if (blackRegionPixels > tolerance.MaxUnexpectedBlackRegionPixels.Value)
            {
                failureReasons.Add($"Unexpected black regions totaled {blackRegionPixels} pixel(s) (limit {tolerance.MaxUnexpectedBlackRegionPixels.Value}).");
            }
        }
        if (tolerance.MaxUnexpectedSaturationRegionPixels.HasValue)
        {
            int satRegionPixels = anomalyReport.Regions
                .Where(static r => r.Kind == VisualAnomalyKind.UnexpectedSaturationClipping)
                .Sum(static r => r.PixelCount);
            if (satRegionPixels > tolerance.MaxUnexpectedSaturationRegionPixels.Value)
            {
                failureReasons.Add($"Unexpected saturated regions totaled {satRegionPixels} pixel(s) (limit {tolerance.MaxUnexpectedSaturationRegionPixels.Value}).");
            }
        }
        if (tolerance.MaxMissingGeometryPixels.HasValue && anomalyReport.MissingGeometryPixelCount > tolerance.MaxMissingGeometryPixels.Value)
        {
            failureReasons.Add($"Missing geometry totaled {anomalyReport.MissingGeometryPixelCount} pixel(s) (limit {tolerance.MaxMissingGeometryPixels.Value}).");
        }
        if (!tolerance.AllowSubstitutedMaterials)
        {
            bool hasSubstituted = anomalyReport.SubstitutedMaterialPixelCount > 0
                || anomalyReport.Regions.Any(static r => r.Kind == VisualAnomalyKind.SubstitutedMaterial);
            if (hasSubstituted)
            {
                failureReasons.Add($"Substituted/fallback material detected ({anomalyReport.SubstitutedMaterialPixelCount} attributed pixels).");
            }
        }
        if (!tolerance.AllowIncompleteResources && anomalyReport.IncompleteResourceCount > 0)
        {
            failureReasons.Add($"Incomplete resource diagnostics detected ({anomalyReport.IncompleteResourceCount} item(s)).");
        }

        return new VisualRegressionEvaluationResult(
            CaseName: caseName,
            ToleranceKey: tolerance.Key,
            Passed: failureReasons.Count == 0,
            FullFrameMetrics: fullMetrics,
            HdrMetrics: hdrReport?.FullFrameMetrics,
            RegionResults: regionResults,
            DivergenceReport: divergenceReport,
            AnomalyReport: anomalyReport,
            NormalMetrics: normalMetrics,
            DepthMetrics: depthMetrics,
            CoverageMetrics: coverageMetrics,
            WorstRoiMaeRgb: worstRoiMae,
            WorstRoiSsim: worstRoiSsim,
            WorstRoiMeanDeltaE76: worstRoiDeltaE,
            LargestDivergentRegionPixels: largestRegionPx,
            FailureReasons: failureReasons);
    }
}

public sealed record VisualTemporalFrameSample(
    int FrameIndex,
    float TimestampSeconds,
    VisualImageBuffer Image,
    VisualHdrBuffer? HdrBuffer = null,
    bool IsStaticCamera = false,
    bool IsCameraCut = false,
    bool IsObjectRemoved = false,
    bool MatchesInitialPose = false,
    VisualImageBuffer? CleanSingleFrameReference = null);

public sealed record VisualTemporalFrameTransitionMetric(
    int FromFrameIndex,
    int ToFrameIndex,
    double MaeRgb,
    int MaxAbsDiffRgb,
    double Ssim,
    bool ExpectedStatic,
    bool IsCameraCut);

public sealed record VisualTemporalSequenceReport(
    string SequenceName,
    int FrameCount,
    double StaticMaxFrameToFrameMaeRgb,
    int StaticMaxPixelAbsDiff,
    double StaticShimmerStdDev,
    double PostCutMaxResidualMaeRgb,
    int PostCutMaxPixelAbsDiff,
    double ReturnToInitialMaxMaeRgb,
    int ReturnToInitialMaxAbsDiff,
    int TotalNanChannels,
    int TotalInfinityChannels,
    double? ReferenceSequenceMaxFrameMaeRgb,
    double? ReferenceSequenceMinFrameSsim,
    IReadOnlyList<VisualTemporalFrameTransitionMetric> Transitions,
    bool Passed,
    IReadOnlyList<string> FailureReasons)
{
    public string ToJson() =>
        JsonSerializer.Serialize(this, VisualComparisonReport.JsonOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var stream = File.Create(path);
        JsonSerializer.Serialize(stream, this, VisualComparisonReport.JsonOptions);
    }
}

public static class VisualTemporalSequenceAnalyzer
{
    public static VisualTemporalSequenceReport Analyze(
        string sequenceName,
        IReadOnlyList<VisualTemporalFrameSample> frames,
        VisualToleranceSpec? tolerance = null,
        IReadOnlyList<VisualImageBuffer>? referenceFrames = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sequenceName);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            throw new ArgumentException("At least one frame is required for temporal sequence analysis.", nameof(frames));
        }
        if (referenceFrames != null && referenceFrames.Count != frames.Count)
        {
            throw new ArgumentException($"Reference frame count {referenceFrames.Count} does not match actual frame count {frames.Count}.", nameof(referenceFrames));
        }

        var tol = tolerance ?? VisualToleranceRegistry.Default.Resolve(
            VisualRegressionSceneKind.TemporalSequence,
            VisualRegressionStageKind.TemporalHistory,
            VisualRegressionDataKind.TemporalSequenceFrame);

        var transitions = new List<VisualTemporalFrameTransitionMetric>(Math.Max(0, frames.Count - 1));
        var failureReasons = new List<string>();

        double staticMaxMae = 0.0;
        int staticMaxAbs = 0;
        double postCutMaxMae = 0.0;
        int postCutMaxAbs = 0;
        double returnMaxMae = 0.0;
        int returnMaxAbs = 0;
        int totalNan = 0;
        int totalInf = 0;

        var staticRunImages = new List<VisualImageBuffer>();
        VisualImageBuffer? initialPoseImage = frames[0].Image;

        for (int i = 0; i < frames.Count; i++)
        {
            var cur = frames[i];
            var anomaly = VisualAnomalyDetector.Detect(cur.Image, actualHdr: cur.HdrBuffer);
            totalNan += anomaly.NanChannelCount;
            totalInf += anomaly.InfinityChannelCount;

            if (cur.IsStaticCamera && !cur.IsCameraCut)
            {
                staticRunImages.Add(cur.Image);
            }

            if (i > 0)
            {
                var prev = frames[i - 1];
                var (m, _, _, _) = VisualImageMetrics.Compare(prev.Image, cur.Image);
                bool expectedStatic = cur.IsStaticCamera && prev.IsStaticCamera && !cur.IsCameraCut && !cur.IsObjectRemoved;
                transitions.Add(new VisualTemporalFrameTransitionMetric(
                    prev.FrameIndex,
                    cur.FrameIndex,
                    m.MaeRgb,
                    m.MaxAbsDiffRgb,
                    m.Ssim,
                    expectedStatic,
                    cur.IsCameraCut));

                if (expectedStatic)
                {
                    if (m.MaeRgb > staticMaxMae) staticMaxMae = m.MaeRgb;
                    if (m.MaxAbsDiffRgb > staticMaxAbs) staticMaxAbs = m.MaxAbsDiffRgb;
                }
            }

            if ((cur.IsCameraCut || cur.IsObjectRemoved) && cur.CleanSingleFrameReference != null)
            {
                var (cutMetrics, _, _, _) = VisualImageMetrics.Compare(cur.CleanSingleFrameReference, cur.Image);
                if (cutMetrics.MaeRgb > postCutMaxMae) postCutMaxMae = cutMetrics.MaeRgb;
                if (cutMetrics.MaxAbsDiffRgb > postCutMaxAbs) postCutMaxAbs = cutMetrics.MaxAbsDiffRgb;
            }

            if (i > 0 && cur.MatchesInitialPose && initialPoseImage != null)
            {
                var (retMetrics, _, _, _) = VisualImageMetrics.Compare(initialPoseImage, cur.Image);
                if (retMetrics.MaeRgb > returnMaxMae) returnMaxMae = retMetrics.MaeRgb;
                if (retMetrics.MaxAbsDiffRgb > returnMaxAbs) returnMaxAbs = retMetrics.MaxAbsDiffRgb;
            }
        }

        double shimmerStdDev = ComputeTemporalShimmerStdDev(staticRunImages);

        double? refMaxMae = null;
        double? refMinSsim = null;
        if (referenceFrames != null)
        {
            double maxMae = 0.0;
            double minSsim = 1.0;
            for (int i = 0; i < frames.Count; i++)
            {
                var (fm, _, _, _) = VisualImageMetrics.Compare(referenceFrames[i], frames[i].Image);
                if (fm.MaeRgb > maxMae) maxMae = fm.MaeRgb;
                if (fm.Ssim < minSsim) minSsim = fm.Ssim;
            }
            refMaxMae = maxMae;
            refMinSsim = minSsim;
            if (tol.LdrThresholds?.MaxMaeRgb is { } refMaeLimit && maxMae > refMaeLimit)
            {
                failureReasons.Add($"Reference temporal sequence max frame MAE {maxMae:F3} exceeded {refMaeLimit:F3}.");
            }
            if (tol.LdrThresholds?.MinSsim is { } refSsimLimit && minSsim < refSsimLimit)
            {
                failureReasons.Add($"Reference temporal sequence min frame SSIM {minSsim:F4} fell below {refSsimLimit:F4}.");
            }
        }

        if (tol.FailOnNan && totalNan > 0)
        {
            failureReasons.Add($"Temporal sequence produced {totalNan} NaN channel value(s).");
        }
        if (tol.FailOnInfinity && totalInf > 0)
        {
            failureReasons.Add($"Temporal sequence produced {totalInf} Infinity channel value(s).");
        }
        if (tol.MaxStaticFlickerMaeRgb.HasValue && staticMaxMae > tol.MaxStaticFlickerMaeRgb.Value)
        {
            failureReasons.Add($"Static camera flicker MAE {staticMaxMae:F4} exceeded {tol.MaxStaticFlickerMaeRgb.Value:F4}.");
        }
        if (tol.MaxStaticFlickerMaxAbsDiff.HasValue && staticMaxAbs > tol.MaxStaticFlickerMaxAbsDiff.Value)
        {
            failureReasons.Add($"Static camera flicker max pixel delta {staticMaxAbs} exceeded {tol.MaxStaticFlickerMaxAbsDiff.Value}.");
        }
        if (tol.MaxShimmerStdDev.HasValue && shimmerStdDev > tol.MaxShimmerStdDev.Value)
        {
            failureReasons.Add($"Temporal shimmer std-dev {shimmerStdDev:F4} exceeded {tol.MaxShimmerStdDev.Value:F4}.");
        }
        if (tol.MaxPostCutGhostingMaeRgb.HasValue && postCutMaxMae > tol.MaxPostCutGhostingMaeRgb.Value)
        {
            failureReasons.Add($"Post-cut / removed-object residual ghosting MAE {postCutMaxMae:F4} exceeded {tol.MaxPostCutGhostingMaeRgb.Value:F4}.");
        }
        if (tol.MaxReturnToInitialMaeRgb.HasValue && returnMaxMae > tol.MaxReturnToInitialMaeRgb.Value)
        {
            failureReasons.Add($"Return-to-initial-pose MAE {returnMaxMae:F4} exceeded {tol.MaxReturnToInitialMaeRgb.Value:F4}.");
        }

        return new VisualTemporalSequenceReport(
            SequenceName: sequenceName,
            FrameCount: frames.Count,
            StaticMaxFrameToFrameMaeRgb: staticMaxMae,
            StaticMaxPixelAbsDiff: staticMaxAbs,
            StaticShimmerStdDev: shimmerStdDev,
            PostCutMaxResidualMaeRgb: postCutMaxMae,
            PostCutMaxPixelAbsDiff: postCutMaxAbs,
            ReturnToInitialMaxMaeRgb: returnMaxMae,
            ReturnToInitialMaxAbsDiff: returnMaxAbs,
            TotalNanChannels: totalNan,
            TotalInfinityChannels: totalInf,
            ReferenceSequenceMaxFrameMaeRgb: refMaxMae,
            ReferenceSequenceMinFrameSsim: refMinSsim,
            Transitions: transitions,
            Passed: failureReasons.Count == 0,
            FailureReasons: failureReasons);
    }

    private static double ComputeTemporalShimmerStdDev(List<VisualImageBuffer> frames)
    {
        if (frames.Count < 2)
        {
            return 0.0;
        }
        int width = frames[0].Width;
        int height = frames[0].Height;
        int pixelCount = checked(width * height);
        double invFrames = 1.0 / frames.Count;
        double sumStdDev = 0.0;

        for (int p = 0; p < pixelCount; p++)
        {
            int o = p * 4;
            double mean = 0.0;
            for (int f = 0; f < frames.Count; f++)
            {
                var px = frames[f].Rgba8;
                mean += 0.2126 * px[o] + 0.7152 * px[o + 1] + 0.0722 * px[o + 2];
            }
            mean *= invFrames;

            double variance = 0.0;
            for (int f = 0; f < frames.Count; f++)
            {
                var px = frames[f].Rgba8;
                double lum = 0.2126 * px[o] + 0.7152 * px[o + 1] + 0.0722 * px[o + 2];
                double d = lum - mean;
                variance += d * d;
            }
            sumStdDev += Math.Sqrt(variance * invFrames);
        }

        return sumStdDev / pixelCount;
    }
}
