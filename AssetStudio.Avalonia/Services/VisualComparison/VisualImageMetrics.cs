#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public sealed record VisualImageBuffer
{
    public VisualImageBuffer(int width, int height, byte[] rgba8, Half[]? hdrRgba16 = null)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Image width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Image height must be positive.");
        }
        ArgumentNullException.ThrowIfNull(rgba8);

        int expectedLength = checked(width * height * 4);
        if (rgba8.Length != expectedLength)
        {
            throw new ArgumentException(
                $"RGBA8 buffer length {rgba8.Length} does not match expected length {expectedLength} for {width}x{height}.",
                nameof(rgba8));
        }

        if (hdrRgba16 != null && hdrRgba16.Length != expectedLength)
        {
            throw new ArgumentException(
                $"HDR RGBA16 buffer length {hdrRgba16.Length} does not match expected length {expectedLength} for {width}x{height}.",
                nameof(hdrRgba16));
        }

        Width = width;
        Height = height;
        Rgba8 = rgba8;
        HdrRgba16 = hdrRgba16;
    }

    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Rgba8 { get; init; }
    public Half[]? HdrRgba16 { get; init; }
}

public static class VisualImageMetrics
{
    private const double SsimC1 = (0.01 * 255.0) * (0.01 * 255.0);
    private const double SsimC2 = (0.03 * 255.0) * (0.03 * 255.0);
    private const double LabEpsilon = 216.0 / 24389.0;
    private const double LabKappa = 24389.0 / 27.0;
    private const double D65Xn = 0.95047;
    private const double D65Zn = 1.08883;
    private const int SsimBlockSize = 8;
    private const double Bt709R = 0.2126;
    private const double Bt709G = 0.7152;
    private const double Bt709B = 0.0722;
    private const double LogLuminanceFloor = 1e-6;
    private const double HighlightThreshold = 1.0;
    internal const double Rgba8NormalMinLengthSq = 1e-4;
    internal const double FloatNormalMinLengthSq = 1e-6;
    private const double DefaultRelativeDepthFloor = 1e-6;

    private static readonly ImmutableArray<double> SrgbToLinearLut = BuildSrgbToLinearLut();

    public static (
        VisualComparisonMetrics FullFrame,
        IReadOnlyList<VisualRegionComparisonResult> RegionResults,
        bool Passed,
        IReadOnlyList<string> FailureReasons)
        Compare(
            VisualImageBuffer reference,
            VisualImageBuffer actual,
            IReadOnlyList<VisualRegionOfInterest>? regions = null,
            VisualComparisonThresholds? thresholds = null,
            bool psnrApplicable = true)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);

        var fullMetrics = ComputeRegionMetrics(reference, actual, 0, 0, reference.Width, reference.Height, psnrApplicable);
        var fullFailures = EvaluateThresholds(fullMetrics, thresholds, "FullFrame");

        var regionResults = regions == null || regions.Count == 0
            ? (IReadOnlyList<VisualRegionComparisonResult>)Array.Empty<VisualRegionComparisonResult>()
            : EvaluateRegions(reference, actual, regions, thresholds, psnrApplicable);

        var allFailures = new List<string>(fullFailures);
        for (int i = 0; i < regionResults.Count; i++)
        {
            var r = regionResults[i];
            if (!r.Skipped && !r.Passed)
            {
                for (int j = 0; j < r.FailureReasons.Count; j++)
                {
                    allFailures.Add(r.FailureReasons[j]);
                }
            }
        }

        return (fullMetrics, regionResults, allFailures.Count == 0, allFailures);
    }

    public static VisualHdrComparisonMetrics CompareHdr(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        VisualRegionOfInterest? roi = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);

        int x0 = 0;
        int y0 = 0;
        int regionWidth = reference.Width;
        int regionHeight = reference.Height;
        if (roi != null)
        {
            x0 = Math.Clamp(roi.X, 0, reference.Width);
            y0 = Math.Clamp(roi.Y, 0, reference.Height);
            long requestedX1 = (long)roi.X + Math.Max(0, roi.Width);
            long requestedY1 = (long)roi.Y + Math.Max(0, roi.Height);
            int x1 = (int)Math.Clamp(requestedX1, 0, reference.Width);
            int y1 = (int)Math.Clamp(requestedY1, 0, reference.Height);
            regionWidth = Math.Max(0, x1 - x0);
            regionHeight = Math.Max(0, y1 - y0);
        }

        if (regionWidth <= 0 || regionHeight <= 0)
        {
            return new VisualHdrComparisonMetrics(
                PixelCount: 0,
                MaeRgb: 0.0,
                MaeR: 0.0,
                MaeG: 0.0,
                MaeB: 0.0,
                RmseRgb: 0.0,
                MaxAbsDiffRgb: 0.0,
                AlphaMae: 0.0,
                AlphaRmse: 0.0,
                AlphaMaxAbsDiff: 0.0,
                LinearLuminanceMae: 0.0,
                LinearLuminanceRmse: 0.0,
                LinearLuminanceBias: 0.0,
                LogLuminanceMae: 0.0,
                LogLuminanceRmse: 0.0,
                PeakValueRef: double.NaN,
                PeakValueActual: double.NaN,
                PeakAbsDiff: double.NaN,
                PeakRelDiff: double.NaN,
                HighlightPixelRatioRef: 0.0,
                HighlightPixelRatioActual: 0.0,
                HighlightPixelRatioDiff: 0.0,
                HighlightPreservationRatio: 1.0,
                TransparentRgbMae: 0.0,
                TransparentRgbMaxAbsDiff: 0.0,
                TransparentPixelCount: 0,
                NonFiniteRefCount: 0,
                NonFiniteActualCount: 0,
                NonFiniteMismatchCount: 0,
                ExposureStateRef: reference.ExposureState,
                ExposureStateActual: actual.ExposureState,
                StageRef: reference.Stage,
                StageActual: actual.Stage);
        }

        return ComputeHdrRegionMetrics(reference, actual, x0, y0, regionWidth, regionHeight);
    }

    public static VisualHdrComparisonReport EvaluateHdr(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        IReadOnlyList<VisualRegionOfInterest>? regions = null,
        VisualHdrThresholds? thresholds = null,
        VisualDivergenceAnalysisReport? divergenceAnalysis = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);

        var effectiveThresholds = thresholds ?? new VisualHdrThresholds();
        var fullMetrics = ComputeHdrRegionMetrics(reference, actual, 0, 0, reference.Width, reference.Height);
        var fullFailures = EvaluateHdrThresholds(fullMetrics, effectiveThresholds, "FullFrame HDR");

        var regionResults = regions == null || regions.Count == 0
            ? (IReadOnlyList<VisualHdrRegionComparisonResult>)Array.Empty<VisualHdrRegionComparisonResult>()
            : EvaluateHdrRegions(reference, actual, regions, effectiveThresholds);

        var allFailures = new List<string>(fullFailures);
        for (int i = 0; i < regionResults.Count; i++)
        {
            var r = regionResults[i];
            if (!r.Skipped && !r.Passed)
            {
                for (int j = 0; j < r.FailureReasons.Count; j++)
                {
                    allFailures.Add(r.FailureReasons[j]);
                }
            }
        }

        var warnings = new List<string>();
        if (reference.ExposureState != VisualHdrExposureState.Unknown
            && actual.ExposureState != VisualHdrExposureState.Unknown
            && reference.ExposureState != actual.ExposureState)
        {
            warnings.Add(
                $"HDR exposure state mismatch: reference is {reference.ExposureState}, actual is {actual.ExposureState}.");
        }
        if (reference.Stage != actual.Stage)
        {
            warnings.Add(
                $"HDR stage mismatch: reference is {reference.Stage}, actual is {actual.Stage}.");
        }
        if (fullMetrics.NonFiniteMismatchCount > 0 && !effectiveThresholds.MaxNonFiniteMismatchCount.HasValue)
        {
            warnings.Add(
                $"HDR comparison detected {fullMetrics.NonFiniteMismatchCount} non-finite channel mismatches (ref={fullMetrics.NonFiniteRefCount}, actual={fullMetrics.NonFiniteActualCount}).");
        }

        return new VisualHdrComparisonReport(
            Stage: actual.Stage,
            ReferenceExposureState: reference.ExposureState,
            ActualExposureState: actual.ExposureState,
            Thresholds: effectiveThresholds,
            FullFrameMetrics: fullMetrics,
            RegionResults: regionResults,
            Passed: allFailures.Count == 0,
            FailureReasons: allFailures,
            Warnings: warnings,
            DivergenceAnalysis: divergenceAnalysis);
    }

    public static (
        VisualComparisonMetrics PostTonemapFullFrame,
        IReadOnlyList<VisualRegionComparisonResult> PostTonemapRegions,
        bool PostTonemapPassed,
        IReadOnlyList<string> PostTonemapFailures,
        VisualHdrComparisonReport? PreTonemapHdrReport,
        VisualStageDivergenceKind StageDivergence,
        string StageDivergenceDiagnosis)
        CompareDualStage(
            VisualImageBuffer referenceLdr,
            VisualImageBuffer actualLdr,
            VisualHdrBuffer? referenceHdr = null,
            VisualHdrBuffer? actualHdr = null,
            IReadOnlyList<VisualRegionOfInterest>? regions = null,
            VisualComparisonThresholds? ldrThresholds = null,
            VisualHdrThresholds? hdrThresholds = null,
            bool psnrApplicable = true)
    {
        ArgumentNullException.ThrowIfNull(referenceLdr);
        ArgumentNullException.ThrowIfNull(actualLdr);

        var (ldrMetrics, ldrRegions, ldrPassed, ldrFailures) = Compare(
            referenceLdr,
            actualLdr,
            regions,
            ldrThresholds,
            psnrApplicable);

        VisualHdrComparisonReport? hdrReport = null;
        if (referenceHdr != null && actualHdr != null)
        {
            hdrReport = EvaluateHdr(referenceHdr, actualHdr, regions, hdrThresholds);
        }

        bool hasLdrThresholds = HasAnyLdrThreshold(ldrThresholds);
        bool ldrDiverged = hasLdrThresholds
            ? !ldrPassed
            : (ldrMetrics.MaxAbsDiffRgb > 0 || ldrMetrics.AlphaMaxAbsDiff > 0 || ldrMetrics.TransparentRgbMaxAbsDiff > 0.0);

        if (hdrReport == null)
        {
            return (
                ldrMetrics,
                ldrRegions,
                ldrPassed,
                ldrFailures,
                null,
                ldrDiverged ? VisualStageDivergenceKind.PostTonemapOnly : VisualStageDivergenceKind.None,
                ldrDiverged
                    ? "Post-tonemapping LDR diverged; pre-tonemapping HDR buffers were not available on both sides."
                    : "Post-tonemapping LDR matched; pre-tonemapping HDR buffers were not available on both sides.");
        }

        bool hasHdrThresholds = HasAnyHdrThreshold(hdrThresholds);
        var hm = hdrReport.FullFrameMetrics;
        bool hdrDiverged = hasHdrThresholds
            ? !hdrReport.Passed
            : (hm.MaxAbsDiffRgb > 0.0
                || hm.AlphaMaxAbsDiff > 0.0
                || hm.TransparentRgbMaxAbsDiff > 0.0
                || hm.NonFiniteMismatchCount > 0);

        var (stageKind, diagnosis) = (hdrDiverged, ldrDiverged) switch
        {
            (false, false) => (
                VisualStageDivergenceKind.None,
                "Pre-tonemapping HDR and post-tonemapping LDR stages both matched."),
            (true, false) => (
                VisualStageDivergenceKind.PreTonemapOnly,
                "Divergence localized to pre-tonemapping HDR stage (lighting, shading, emission, or HDR highlight precision compressed by tonemapping)."),
            (false, true) => (
                VisualStageDivergenceKind.PostTonemapOnly,
                "Divergence localized to post-tonemapping LDR stage (tonemapper, exposure, bloom composite, color grading, gamma/sRGB encoding, or presentation)."),
            (true, true) => (
                VisualStageDivergenceKind.BothStages,
                "Divergence detected in both pre-tonemapping HDR and post-tonemapping LDR stages (upstream lighting, shading, emission, or precision differences propagate into final output).")
        };

        return (ldrMetrics, ldrRegions, ldrPassed, ldrFailures, hdrReport, stageKind, diagnosis);
    }

    public static VisualImageBuffer GenerateHdrLogLuminanceDiffMap(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        float maxLogStops = 4f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);
        if (!float.IsFinite(maxLogStops) || maxLogStops <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLogStops), maxLogStops, "Max log stops must be finite and positive.");
        }

        int width = reference.Width;
        int height = reference.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        double invStops = 1.0 / maxLogStops;

        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int pixelIndex = rowBase + x;
                int idx = pixelIndex * 4;
                ReadHdrPixel(reference, idx, out double rr, out double rg, out double rb, out _);
                ReadHdrPixel(actual, idx, out double ar, out double ag, out double ab, out _);

                if (!double.IsFinite(rr) || !double.IsFinite(rg) || !double.IsFinite(rb)
                    || !double.IsFinite(ar) || !double.IsFinite(ag) || !double.IsFinite(ab))
                {
                    bool mismatch = IsNonFiniteMismatch(rr, ar) || IsNonFiniteMismatch(rg, ag) || IsNonFiniteMismatch(rb, ab);
                    if (mismatch)
                    {
                        output[idx] = 255;
                        output[idx + 1] = 0;
                        output[idx + 2] = 255;
                        output[idx + 3] = 255;
                        continue;
                    }
                    output[idx] = 0;
                    output[idx + 1] = 0;
                    output[idx + 2] = 0;
                    output[idx + 3] = 255;
                    continue;
                }

                double lumRef = Math.Max(Bt709R * rr + Bt709G * rg + Bt709B * rb, LogLuminanceFloor);
                double lumAct = Math.Max(Bt709R * ar + Bt709G * ag + Bt709B * ab, LogLuminanceFloor);
                double diffStops = Math.Log2(lumAct) - Math.Log2(lumRef);
                if (diffStops == 0.0)
                {
                    output[idx] = 0;
                    output[idx + 1] = 0;
                    output[idx + 2] = 0;
                    output[idx + 3] = 255;
                    continue;
                }

                float mag = Math.Clamp((float)(Math.Abs(diffStops) * invStops), 0f, 1f);
                byte primary = (byte)Math.Clamp((int)MathF.Round(mag * 255f), 0, 255);
                byte secondary = (byte)Math.Clamp((int)MathF.Round(mag * mag * 112f), 0, 255);
                if (diffStops > 0.0)
                {
                    output[idx] = primary;
                    output[idx + 1] = secondary;
                    output[idx + 2] = 0;
                }
                else
                {
                    output[idx] = 0;
                    output[idx + 1] = secondary;
                    output[idx + 2] = primary;
                }
                output[idx + 3] = 255;
            }
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateHdrHighlightMaskDiffMap(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        float highlightThreshold = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);
        if (!float.IsFinite(highlightThreshold) || highlightThreshold < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(highlightThreshold), highlightThreshold, "Highlight threshold must be finite and non-negative.");
        }

        int width = reference.Width;
        int height = reference.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));

        for (int y = 0; y < height; y++)
        {
            int rowBase = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = (rowBase + x) * 4;
                ReadHdrPixel(reference, idx, out double rr, out double rg, out double rb, out _);
                ReadHdrPixel(actual, idx, out double ar, out double ag, out double ab, out _);

                bool refFinite = double.IsFinite(rr) && double.IsFinite(rg) && double.IsFinite(rb);
                bool actFinite = double.IsFinite(ar) && double.IsFinite(ag) && double.IsFinite(ab);
                if ((!refFinite || !actFinite)
                    && (IsNonFiniteMismatch(rr, ar) || IsNonFiniteMismatch(rg, ag) || IsNonFiniteMismatch(rb, ab)))
                {
                    output[idx] = 255;
                    output[idx + 1] = 0;
                    output[idx + 2] = 255;
                    output[idx + 3] = 255;
                    continue;
                }

                bool refHi = refFinite && Math.Max(rr, Math.Max(rg, rb)) > highlightThreshold;
                bool actHi = actFinite && Math.Max(ar, Math.Max(ag, ab)) > highlightThreshold;
                if (refHi && actHi)
                {
                    output[idx] = 48;
                    output[idx + 1] = 220;
                    output[idx + 2] = 96;
                }
                else if (refHi)
                {
                    output[idx] = 240;
                    output[idx + 1] = 48;
                    output[idx + 2] = 48;
                }
                else if (actHi)
                {
                    output[idx] = 0;
                    output[idx + 1] = 210;
                    output[idx + 2] = 245;
                }
                else
                {
                    double refLum = refFinite ? Math.Max(0.0, Bt709R * rr + Bt709G * rg + Bt709B * rb) : 0.0;
                    double actLum = actFinite ? Math.Max(0.0, Bt709R * ar + Bt709G * ag + Bt709B * ab) : 0.0;
                    byte ctx = (byte)Math.Clamp((int)Math.Round(Math.Clamp(Math.Max(refLum, actLum), 0.0, 1.0) * 48.0), 0, 48);
                    output[idx] = ctx;
                    output[idx + 1] = ctx;
                    output[idx + 2] = ctx;
                }
                output[idx + 3] = 255;
            }
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualNormalComparisonMetrics CompareNormals(
        VisualImageBuffer referenceNormals,
        VisualImageBuffer actualNormals)
    {
        ArgumentNullException.ThrowIfNull(referenceNormals);
        ArgumentNullException.ThrowIfNull(actualNormals);
        EnsureMatchingDimensions(referenceNormals, actualNormals);

        int totalPixels = checked(referenceNormals.Width * referenceNormals.Height);
        var refPx = referenceNormals.Rgba8;
        var actPx = actualNormals.Rgba8;
        float[] errors = ArrayPool<float>.Shared.Rent(totalPixels);
        try
        {
            int validCount = 0;
            double sumDeg = 0.0;
            double maxDeg = 0.0;

            for (int p = 0; p < totalPixels; p++)
            {
                int idx = p * 4;
                if (!TryDecodeRgba8Normal(refPx, idx, out double rx, out double ry, out double rz)
                    || !TryDecodeRgba8Normal(actPx, idx, out double ax, out double ay, out double az))
                {
                    continue;
                }

                double angleDeg = ComputeNormalAngleDegrees(rx, ry, rz, ax, ay, az);
                errors[validCount++] = (float)angleDeg;
                sumDeg += angleDeg;
                if (angleDeg > maxDeg)
                {
                    maxDeg = angleDeg;
                }
            }

            return FinalizeNormalMetrics(errors, validCount, totalPixels, sumDeg, maxDeg);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(errors);
        }
    }

    public static VisualNormalComparisonMetrics CompareNormals(
        int width,
        int height,
        ReadOnlySpan<float> referenceNormals,
        ReadOnlySpan<float> actualNormals,
        int channelCount = 4)
    {
        ValidateDimensions(width, height);
        if (channelCount is not (3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount, "Normal buffer channel count must be 3 or 4.");
        }

        int totalPixels = checked(width * height);
        int expectedLength = checked(totalPixels * channelCount);
        ValidateBufferLength(referenceNormals.Length, expectedLength, nameof(referenceNormals));
        ValidateBufferLength(actualNormals.Length, expectedLength, nameof(actualNormals));

        float[] errors = ArrayPool<float>.Shared.Rent(totalPixels);
        try
        {
            int validCount = 0;
            double sumDeg = 0.0;
            double maxDeg = 0.0;

            for (int p = 0; p < totalPixels; p++)
            {
                int idx = p * channelCount;
                if (!TryDecodeFloatNormal(referenceNormals, idx, channelCount, out double rx, out double ry, out double rz)
                    || !TryDecodeFloatNormal(actualNormals, idx, channelCount, out double ax, out double ay, out double az))
                {
                    continue;
                }

                double angleDeg = ComputeNormalAngleDegrees(rx, ry, rz, ax, ay, az);
                errors[validCount++] = (float)angleDeg;
                sumDeg += angleDeg;
                if (angleDeg > maxDeg)
                {
                    maxDeg = angleDeg;
                }
            }

            return FinalizeNormalMetrics(errors, validCount, totalPixels, sumDeg, maxDeg);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(errors);
        }
    }

    public static VisualDepthComparisonMetrics CompareDepth(
        int width,
        int height,
        ReadOnlySpan<float> referenceLinearDepth,
        ReadOnlySpan<float> actualLinearDepth,
        float farThreshold = 0.9999f)
    {
        ValidateDimensions(width, height);
        if (!float.IsFinite(farThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(farThreshold), farThreshold, "Far threshold must be finite.");
        }

        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceLinearDepth.Length, totalPixels, nameof(referenceLinearDepth));
        ValidateBufferLength(actualLinearDepth.Length, totalPixels, nameof(actualLinearDepth));

        int validCount = 0;
        double sumAbs = 0.0;
        double sumSq = 0.0;
        double maxAbs = 0.0;
        double sumRel = 0.0;

        for (int p = 0; p < totalPixels; p++)
        {
            float dr = referenceLinearDepth[p];
            float da = actualLinearDepth[p];
            if (!IsValidDepthSample(dr, farThreshold) || !IsValidDepthSample(da, farThreshold))
            {
                continue;
            }

            double absDiff = Math.Abs((double)da - dr);
            sumAbs += absDiff;
            sumSq += absDiff * absDiff;
            if (absDiff > maxAbs)
            {
                maxAbs = absDiff;
            }
            sumRel += absDiff / Math.Max(Math.Abs((double)dr), DefaultRelativeDepthFloor);
            validCount++;
        }

        return FinalizeDepthMetrics(validCount, totalPixels, sumAbs, sumSq, maxAbs, sumRel);
    }

    public static VisualDepthComparisonMetrics CompareRawDepth(
        int width,
        int height,
        ReadOnlySpan<float> referenceRawDepth,
        ReadOnlySpan<float> actualRawDepth,
        float nearClip,
        float farClip,
        bool reversedZ = false,
        float farThreshold = 0.9999f)
    {
        ValidateDimensions(width, height);
        if (!float.IsFinite(nearClip) || nearClip <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(nearClip), nearClip, "Near clip must be finite and positive.");
        }
        if (!float.IsFinite(farClip) || farClip <= nearClip)
        {
            throw new ArgumentOutOfRangeException(nameof(farClip), farClip, "Far clip must be finite and greater than near clip.");
        }
        if (!float.IsFinite(farThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(farThreshold), farThreshold, "Far threshold must be finite.");
        }

        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceRawDepth.Length, totalPixels, nameof(referenceRawDepth));
        ValidateBufferLength(actualRawDepth.Length, totalPixels, nameof(actualRawDepth));

        int validCount = 0;
        double sumAbs = 0.0;
        double sumSq = 0.0;
        double maxAbs = 0.0;
        double sumRel = 0.0;

        for (int p = 0; p < totalPixels; p++)
        {
            float rawRef = referenceRawDepth[p];
            float rawAct = actualRawDepth[p];
            if (!float.IsFinite(rawRef) || !float.IsFinite(rawAct))
            {
                continue;
            }

            float zRef = reversedZ ? (1f - rawRef) : rawRef;
            float zAct = reversedZ ? (1f - rawAct) : rawAct;
            if (zRef >= farThreshold || zAct >= farThreshold)
            {
                continue;
            }

            double linRef = LinearizeDepth01(zRef, nearClip, farClip);
            double linAct = LinearizeDepth01(zAct, nearClip, farClip);
            double absDiff = Math.Abs(linAct - linRef);
            sumAbs += absDiff;
            sumSq += absDiff * absDiff;
            if (absDiff > maxAbs)
            {
                maxAbs = absDiff;
            }
            sumRel += absDiff / Math.Max(Math.Abs(linRef), DefaultRelativeDepthFloor);
            validCount++;
        }

        return FinalizeDepthMetrics(validCount, totalPixels, sumAbs, sumSq, maxAbs, sumRel);
    }

    public static VisualGeometryCoverageMetrics CompareGeometryCoverage(
        int width,
        int height,
        ReadOnlySpan<bool> referenceCovered,
        ReadOnlySpan<bool> actualCovered)
    {
        ValidateDimensions(width, height);
        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceCovered.Length, totalPixels, nameof(referenceCovered));
        ValidateBufferLength(actualCovered.Length, totalPixels, nameof(actualCovered));

        int coveredRef = 0;
        int coveredAct = 0;
        int intersection = 0;
        int missing = 0;
        int extra = 0;

        for (int p = 0; p < totalPixels; p++)
        {
            bool r = referenceCovered[p];
            bool a = actualCovered[p];
            if (r) coveredRef++;
            if (a) coveredAct++;
            if (r && a) intersection++;
            else if (r) missing++;
            else if (a) extra++;
        }

        return FinalizeCoverageMetrics(totalPixels, coveredRef, coveredAct, intersection, missing, extra);
    }

    public static VisualGeometryCoverageMetrics CompareGeometryCoverageFromDepth(
        int width,
        int height,
        ReadOnlySpan<float> referenceDepth,
        ReadOnlySpan<float> actualDepth,
        float farThreshold = 0.9999f)
    {
        ValidateDimensions(width, height);
        if (!float.IsFinite(farThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(farThreshold), farThreshold, "Far threshold must be finite.");
        }

        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceDepth.Length, totalPixels, nameof(referenceDepth));
        ValidateBufferLength(actualDepth.Length, totalPixels, nameof(actualDepth));

        int coveredRef = 0;
        int coveredAct = 0;
        int intersection = 0;
        int missing = 0;
        int extra = 0;

        for (int p = 0; p < totalPixels; p++)
        {
            bool r = IsValidDepthSample(referenceDepth[p], farThreshold);
            bool a = IsValidDepthSample(actualDepth[p], farThreshold);
            if (r) coveredRef++;
            if (a) coveredAct++;
            if (r && a) intersection++;
            else if (r) missing++;
            else if (a) extra++;
        }

        return FinalizeCoverageMetrics(totalPixels, coveredRef, coveredAct, intersection, missing, extra);
    }

    public static VisualGeometryCoverageMetrics CompareGeometryCoverageFromObjectIds(
        int width,
        int height,
        ReadOnlySpan<int> referenceObjectIds,
        ReadOnlySpan<int> actualObjectIds)
    {
        ValidateDimensions(width, height);
        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceObjectIds.Length, totalPixels, nameof(referenceObjectIds));
        ValidateBufferLength(actualObjectIds.Length, totalPixels, nameof(actualObjectIds));

        int coveredRef = 0;
        int coveredAct = 0;
        int intersection = 0;
        int missing = 0;
        int extra = 0;

        for (int p = 0; p < totalPixels; p++)
        {
            bool r = referenceObjectIds[p] > 0;
            bool a = actualObjectIds[p] > 0;
            if (r) coveredRef++;
            if (a) coveredAct++;
            if (r && a) intersection++;
            else if (r) missing++;
            else if (a) extra++;
        }

        return FinalizeCoverageMetrics(totalPixels, coveredRef, coveredAct, intersection, missing, extra);
    }

    public static VisualImageBuffer GenerateAmplifiedDiffMap(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        float amplification = 4f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);
        if (!float.IsFinite(amplification) || amplification < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(amplification), amplification, "Amplification must be finite and non-negative.");
        }

        int width = reference.Width;
        int height = reference.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var refPx = reference.Rgba8;
        var actPx = actual.Rgba8;

        for (int i = 0; i < output.Length; i += 4)
        {
            int dr = Math.Abs(refPx[i] - actPx[i]);
            int dg = Math.Abs(refPx[i + 1] - actPx[i + 1]);
            int db = Math.Abs(refPx[i + 2] - actPx[i + 2]);
            int maxDiff = Math.Max(dr, Math.Max(dg, db));
            float scaled = Math.Clamp(maxDiff * amplification / 255f, 0f, 1f);
            MapHeatColor(scaled, out output[i], out output[i + 1], out output[i + 2]);
            output[i + 3] = 255;
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateSideBySideComposite(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        float diffAmplification = 4f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);

        var diffMap = GenerateAmplifiedDiffMap(reference, actual, diffAmplification);
        int width = reference.Width;
        int height = reference.Height;
        int outWidth = checked(width * 3);
        int rowBytes = checked(width * 4);
        int outRowBytes = checked(outWidth * 4);
        var output = GC.AllocateUninitializedArray<byte>(checked(outRowBytes * height));

        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowBytes;
            int dstRow = y * outRowBytes;
            Buffer.BlockCopy(reference.Rgba8, srcOffset, output, dstRow, rowBytes);
            Buffer.BlockCopy(actual.Rgba8, srcOffset, output, dstRow + rowBytes, rowBytes);
            Buffer.BlockCopy(diffMap.Rgba8, srcOffset, output, dstRow + rowBytes * 2, rowBytes);
        }

        return new VisualImageBuffer(outWidth, height, output);
    }

    public static VisualImageBuffer GenerateLuminanceDiffMap(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        float amplification = 4f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);
        ValidateAmplification(amplification);

        int width = reference.Width;
        int height = reference.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var refPx = reference.Rgba8;
        var actPx = actual.Rgba8;

        for (int i = 0; i < output.Length; i += 4)
        {
            double lumRef = Bt709R * refPx[i] + Bt709G * refPx[i + 1] + Bt709B * refPx[i + 2];
            double lumAct = Bt709R * actPx[i] + Bt709G * actPx[i + 1] + Bt709B * actPx[i + 2];
            double diff = lumAct - lumRef;
            if (diff == 0.0)
            {
                output[i] = 0;
                output[i + 1] = 0;
                output[i + 2] = 0;
                output[i + 3] = 255;
                continue;
            }

            float mag = Math.Clamp((float)(Math.Abs(diff) * amplification / 255.0), 0f, 1f);
            byte primary = (byte)Math.Clamp((int)MathF.Round(mag * 255f), 0, 255);
            byte secondary = (byte)Math.Clamp((int)MathF.Round(mag * mag * 96f), 0, 255);
            if (diff > 0.0)
            {
                output[i] = primary;
                output[i + 1] = secondary;
                output[i + 2] = 0;
            }
            else
            {
                output[i] = 0;
                output[i + 1] = secondary;
                output[i + 2] = primary;
            }
            output[i + 3] = 255;
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateAlphaDiffMap(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        float amplification = 4f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);
        ValidateAmplification(amplification);

        int width = reference.Width;
        int height = reference.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var refPx = reference.Rgba8;
        var actPx = actual.Rgba8;

        for (int i = 0; i < output.Length; i += 4)
        {
            int da = Math.Abs(refPx[i + 3] - actPx[i + 3]);
            float scaled = Math.Clamp(da * amplification / 255f, 0f, 1f);
            MapHeatColor(scaled, out output[i], out output[i + 1], out output[i + 2]);
            output[i + 3] = 255;
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateNormalAngularErrorMap(
        VisualImageBuffer referenceNormals,
        VisualImageBuffer actualNormals,
        float maxAngleDegrees = 90f)
    {
        ArgumentNullException.ThrowIfNull(referenceNormals);
        ArgumentNullException.ThrowIfNull(actualNormals);
        EnsureMatchingDimensions(referenceNormals, actualNormals);
        if (!float.IsFinite(maxAngleDegrees) || maxAngleDegrees <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAngleDegrees), maxAngleDegrees, "Max angle must be finite and positive.");
        }

        int width = referenceNormals.Width;
        int height = referenceNormals.Height;
        var output = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var refPx = referenceNormals.Rgba8;
        var actPx = actualNormals.Rgba8;

        for (int i = 0; i < output.Length; i += 4)
        {
            bool refValid = TryDecodeRgba8Normal(refPx, i, out double rx, out double ry, out double rz);
            bool actValid = TryDecodeRgba8Normal(actPx, i, out double ax, out double ay, out double az);
            if (!refValid && !actValid)
            {
                output[i] = 0;
                output[i + 1] = 0;
                output[i + 2] = 0;
                output[i + 3] = 255;
                continue;
            }
            if (refValid != actValid)
            {
                output[i] = 255;
                output[i + 1] = 0;
                output[i + 2] = 255;
                output[i + 3] = 255;
                continue;
            }

            double angleDeg = ComputeNormalAngleDegrees(rx, ry, rz, ax, ay, az);
            float t = Math.Clamp((float)(angleDeg / maxAngleDegrees), 0f, 1f);
            MapNormalErrorColor(t, out output[i], out output[i + 1], out output[i + 2]);
            output[i + 3] = 255;
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateDepthDiffMap(
        int width,
        int height,
        ReadOnlySpan<float> referenceDepth,
        ReadOnlySpan<float> actualDepth,
        float amplification = 10f,
        float farThreshold = 0.9999f)
    {
        ValidateDimensions(width, height);
        ValidateAmplification(amplification);
        if (!float.IsFinite(farThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(farThreshold), farThreshold, "Far threshold must be finite.");
        }

        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceDepth.Length, totalPixels, nameof(referenceDepth));
        ValidateBufferLength(actualDepth.Length, totalPixels, nameof(actualDepth));

        var output = GC.AllocateUninitializedArray<byte>(checked(totalPixels * 4));
        for (int p = 0; p < totalPixels; p++)
        {
            int idx = p * 4;
            float dr = referenceDepth[p];
            float da = actualDepth[p];
            bool refValid = IsValidDepthSample(dr, farThreshold);
            bool actValid = IsValidDepthSample(da, farThreshold);
            if (!refValid && !actValid)
            {
                output[idx] = 0;
                output[idx + 1] = 0;
                output[idx + 2] = 0;
                output[idx + 3] = 255;
                continue;
            }

            float scaled = refValid != actValid
                ? 1f
                : Math.Clamp(MathF.Abs(dr - da) * amplification, 0f, 1f);
            MapHeatColor(scaled, out output[idx], out output[idx + 1], out output[idx + 2]);
            output[idx + 3] = 255;
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateGeometryCoverageDiffMap(
        int width,
        int height,
        ReadOnlySpan<bool> referenceCovered,
        ReadOnlySpan<bool> actualCovered)
    {
        ValidateDimensions(width, height);
        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceCovered.Length, totalPixels, nameof(referenceCovered));
        ValidateBufferLength(actualCovered.Length, totalPixels, nameof(actualCovered));

        var output = GC.AllocateUninitializedArray<byte>(checked(totalPixels * 4));
        for (int p = 0; p < totalPixels; p++)
        {
            WriteCoveragePixel(output, p * 4, referenceCovered[p], actualCovered[p]);
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateGeometryCoverageDiffMap(
        int width,
        int height,
        ReadOnlySpan<int> referenceObjectIds,
        ReadOnlySpan<int> actualObjectIds)
    {
        ValidateDimensions(width, height);
        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceObjectIds.Length, totalPixels, nameof(referenceObjectIds));
        ValidateBufferLength(actualObjectIds.Length, totalPixels, nameof(actualObjectIds));

        var output = GC.AllocateUninitializedArray<byte>(checked(totalPixels * 4));
        for (int p = 0; p < totalPixels; p++)
        {
            WriteCoveragePixel(output, p * 4, referenceObjectIds[p] > 0, actualObjectIds[p] > 0);
        }

        return new VisualImageBuffer(width, height, output);
    }

    public static VisualImageBuffer GenerateGeometryCoverageDiffMap(
        int width,
        int height,
        ReadOnlySpan<float> referenceDepth,
        ReadOnlySpan<float> actualDepth,
        float farThreshold = 0.9999f)
    {
        ValidateDimensions(width, height);
        if (!float.IsFinite(farThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(farThreshold), farThreshold, "Far threshold must be finite.");
        }

        int totalPixels = checked(width * height);
        ValidateBufferLength(referenceDepth.Length, totalPixels, nameof(referenceDepth));
        ValidateBufferLength(actualDepth.Length, totalPixels, nameof(actualDepth));

        var output = GC.AllocateUninitializedArray<byte>(checked(totalPixels * 4));
        for (int p = 0; p < totalPixels; p++)
        {
            WriteCoveragePixel(
                output,
                p * 4,
                IsValidDepthSample(referenceDepth[p], farThreshold),
                IsValidDepthSample(actualDepth[p], farThreshold));
        }

        return new VisualImageBuffer(width, height, output);
    }

    private static List<VisualRegionComparisonResult> EvaluateRegions(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        IReadOnlyList<VisualRegionOfInterest> regions,
        VisualComparisonThresholds? thresholds,
        bool psnrApplicable)
    {
        var results = new List<VisualRegionComparisonResult>(regions.Count);
        for (int i = 0; i < regions.Count; i++)
        {
            var roi = regions[i];
            int x0 = Math.Clamp(roi.X, 0, reference.Width);
            int y0 = Math.Clamp(roi.Y, 0, reference.Height);
            long requestedX1 = (long)roi.X + Math.Max(0, roi.Width);
            long requestedY1 = (long)roi.Y + Math.Max(0, roi.Height);
            int x1 = (int)Math.Clamp(requestedX1, 0, reference.Width);
            int y1 = (int)Math.Clamp(requestedY1, 0, reference.Height);
            int clampedWidth = Math.Max(0, x1 - x0);
            int clampedHeight = Math.Max(0, y1 - y0);
            bool clamped = x0 != roi.X || y0 != roi.Y || clampedWidth != roi.Width || clampedHeight != roi.Height;

            if (clampedWidth <= 0 || clampedHeight <= 0)
            {
                results.Add(new VisualRegionComparisonResult(
                    Name: roi.Name,
                    ProbeKind: roi.ProbeKind,
                    X: x0,
                    Y: y0,
                    Width: clampedWidth,
                    Height: clampedHeight,
                    Clamped: clamped,
                    Skipped: true,
                    SkipReason: "Region of interest is empty after clamping to image bounds.",
                    Metrics: null,
                    Passed: true,
                    FailureReasons: Array.Empty<string>()));
                continue;
            }

            var metrics = ComputeRegionMetrics(reference, actual, x0, y0, clampedWidth, clampedHeight, psnrApplicable);
            var failures = EvaluateThresholds(metrics, thresholds, $"Region '{roi.Name}'");
            results.Add(new VisualRegionComparisonResult(
                Name: roi.Name,
                ProbeKind: roi.ProbeKind,
                X: x0,
                Y: y0,
                Width: clampedWidth,
                Height: clampedHeight,
                Clamped: clamped,
                Skipped: false,
                SkipReason: null,
                Metrics: metrics,
                Passed: failures.Count == 0,
                FailureReasons: failures));
        }

        return results;
    }

    private static VisualComparisonMetrics ComputeRegionMetrics(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        int startX,
        int startY,
        int regionWidth,
        int regionHeight,
        bool psnrApplicable)
    {
        int width = reference.Width;
        int pixelCount = checked(regionWidth * regionHeight);
        var refPx = reference.Rgba8;
        var actPx = actual.Rgba8;
        var refHdr = reference.HdrRgba16;
        var actHdr = actual.HdrRgba16;
        bool hasHdr = refHdr != null && actHdr != null;

        long sumAbsR = 0;
        long sumAbsG = 0;
        long sumAbsB = 0;
        long sumAbsA = 0;
        long sumSqAlpha = 0;
        int alphaMaxAbsDiff = 0;
        long sumSqRgb = 0;
        int maxAbsDiffRgb = 0;
        double sumLumAbs = 0.0;
        double sumLumSq = 0.0;
        double sumLumSigned = 0.0;
        double sumLinearAbsRgb = 0.0;
        double sumDeltaE = 0.0;
        int within2 = 0;
        int within8 = 0;
        int within16 = 0;
        int refNonBlack = 0;
        int actNonBlack = 0;
        long transparentRgbAbsSum = 0;
        int transparentRgbMaxAbsDiff = 0;
        int transparentPixelCount = 0;
        double hdrLinearAbsSum = 0.0;
        double hdrPeakRef = double.NegativeInfinity;
        double hdrPeakAct = double.NegativeInfinity;
        bool hasFiniteHdrRef = false;
        bool hasFiniteHdrAct = false;
        bool hdrNonFiniteMismatch = false;

        float[] deltaEs = ArrayPool<float>.Shared.Rent(pixelCount);
        try
        {
            int deltaIndex = 0;
            for (int y = startY; y < startY + regionHeight; y++)
            {
                int rowPixelOffset = y * width;
                for (int x = startX; x < startX + regionWidth; x++)
                {
                    int idx = (rowPixelOffset + x) * 4;
                    byte rr = refPx[idx];
                    byte rg = refPx[idx + 1];
                    byte rb = refPx[idx + 2];
                    byte ra = refPx[idx + 3];
                    byte ar = actPx[idx];
                    byte ag = actPx[idx + 1];
                    byte ab = actPx[idx + 2];
                    byte aa = actPx[idx + 3];

                    int dr = Math.Abs(rr - ar);
                    int dg = Math.Abs(rg - ag);
                    int db = Math.Abs(rb - ab);
                    int da = Math.Abs(ra - aa);

                    sumAbsR += dr;
                    sumAbsG += dg;
                    sumAbsB += db;
                    sumAbsA += da;
                    sumSqAlpha += (long)da * da;
                    if (da > alphaMaxAbsDiff)
                    {
                        alphaMaxAbsDiff = da;
                    }
                    sumSqRgb += (long)dr * dr + (long)dg * dg + (long)db * db;

                    double lumRef = Bt709R * rr + Bt709G * rg + Bt709B * rb;
                    double lumAct = Bt709R * ar + Bt709G * ag + Bt709B * ab;
                    double lumDiff = lumAct - lumRef;
                    sumLumSigned += lumDiff;
                    sumLumAbs += Math.Abs(lumDiff);
                    sumLumSq += lumDiff * lumDiff;

                    int maxCh = Math.Max(dr, Math.Max(dg, db));
                    if (maxCh > maxAbsDiffRgb)
                    {
                        maxAbsDiffRgb = maxCh;
                    }
                    if (maxCh <= 2)
                    {
                        within2++;
                        within8++;
                        within16++;
                    }
                    else if (maxCh <= 8)
                    {
                        within8++;
                        within16++;
                    }
                    else if (maxCh <= 16)
                    {
                        within16++;
                    }

                    if (Math.Max(rr, Math.Max(rg, rb)) > 2)
                    {
                        refNonBlack++;
                    }
                    if (Math.Max(ar, Math.Max(ag, ab)) > 2)
                    {
                        actNonBlack++;
                    }
                    if (ra == 0 && aa == 0)
                    {
                        transparentPixelCount++;
                        transparentRgbAbsSum += dr + dg + db;
                        if (maxCh > transparentRgbMaxAbsDiff)
                        {
                            transparentRgbMaxAbsDiff = maxCh;
                        }
                    }

                    double lrr = SrgbToLinearLut[rr];
                    double lrg = SrgbToLinearLut[rg];
                    double lrb = SrgbToLinearLut[rb];
                    double lar = SrgbToLinearLut[ar];
                    double lag = SrgbToLinearLut[ag];
                    double lab = SrgbToLinearLut[ab];
                    sumLinearAbsRgb += Math.Abs(lrr - lar) + Math.Abs(lrg - lag) + Math.Abs(lrb - lab);

                    double dE = ComputeDeltaE76(lrr, lrg, lrb, lar, lag, lab);
                    deltaEs[deltaIndex++] = (float)dE;
                    sumDeltaE += dE;

                    if (hasHdr)
                    {
                        for (int c = 0; c < 3; c++)
                        {
                            double hvRef = (double)refHdr![idx + c];
                            double hvAct = (double)actHdr![idx + c];
                            if (double.IsFinite(hvRef))
                            {
                                hasFiniteHdrRef = true;
                                if (hvRef > hdrPeakRef)
                                {
                                    hdrPeakRef = hvRef;
                                }
                            }
                            if (double.IsFinite(hvAct))
                            {
                                hasFiniteHdrAct = true;
                                if (hvAct > hdrPeakAct)
                                {
                                    hdrPeakAct = hvAct;
                                }
                            }

                            if (double.IsFinite(hvRef) && double.IsFinite(hvAct))
                            {
                                hdrLinearAbsSum += Math.Abs(hvRef - hvAct);
                            }
                            else if (double.IsNaN(hvRef) || double.IsNaN(hvAct) || hvRef != hvAct)
                            {
                                // Paired NaNs must count as a mismatch rather than comparing equal.
                                hdrNonFiniteMismatch = true;
                            }
                        }
                    }
                }
            }

            double invPixels = 1.0 / pixelCount;
            double maeR = sumAbsR * invPixels;
            double maeG = sumAbsG * invPixels;
            double maeB = sumAbsB * invPixels;
            double maeA = sumAbsA * invPixels;
            double maeRgb = (maeR + maeG + maeB) / 3.0;
            double mseRgb = sumSqRgb / (3.0 * pixelCount);
            double rmseRgb = Math.Sqrt(mseRgb);
            double psnrDb = !psnrApplicable
                ? double.NaN
                : (mseRgb == 0.0 ? double.PositiveInfinity : 20.0 * Math.Log10(255.0 / rmseRgb));
            double ssim = ComputeWindowedLuminanceSsim(refPx, actPx, width, startX, startY, regionWidth, regionHeight);
            double meanDeltaE = sumDeltaE * invPixels;
            int p95Rank = Math.Clamp((int)Math.Ceiling(0.95 * pixelCount) - 1, 0, pixelCount - 1);
            double p95DeltaE = SelectKthSmallest(deltaEs.AsSpan(0, pixelCount), p95Rank);
            double linearMaeRgb = sumLinearAbsRgb / (3.0 * pixelCount);
            double hdrLinearMaeRgb = hasHdr
                ? (hdrNonFiniteMismatch ? double.PositiveInfinity : hdrLinearAbsSum / (3.0 * pixelCount))
                : 0.0;
            double luminanceMae = sumLumAbs * invPixels;
            double luminanceRmse = Math.Sqrt(sumLumSq * invPixels);
            double luminanceBias = sumLumSigned * invPixels;
            double alphaRmse = Math.Sqrt(sumSqAlpha * invPixels);

            return new VisualComparisonMetrics(
                PixelCount: pixelCount,
                MaeRgb: maeRgb,
                MaeR: maeR,
                MaeG: maeG,
                MaeB: maeB,
                MaeA: maeA,
                RmseRgb: rmseRgb,
                MaxAbsDiffRgb: maxAbsDiffRgb,
                PsnrDb: psnrDb,
                Ssim: ssim,
                MeanDeltaE76: meanDeltaE,
                P95DeltaE76: p95DeltaE,
                LinearMaeRgb: linearMaeRgb,
                PercentWithin2: within2 * 100.0 * invPixels,
                PercentWithin8: within8 * 100.0 * invPixels,
                PercentWithin16: within16 * 100.0 * invPixels,
                ReferenceNonBlackRatio: refNonBlack * invPixels,
                ActualNonBlackRatio: actNonBlack * invPixels,
                HasHdrComparison: hasHdr,
                HdrLinearMaeRgb: hdrLinearMaeRgb,
                HdrPeakValueRef: hasHdr ? (hasFiniteHdrRef ? hdrPeakRef : double.NaN) : 0.0,
                HdrPeakValueActual: hasHdr ? (hasFiniteHdrAct ? hdrPeakAct : double.NaN) : 0.0,
                PsnrApplicable: psnrApplicable,
                LuminanceMae: luminanceMae,
                LuminanceRmse: luminanceRmse,
                LuminanceBias: luminanceBias,
                AlphaMae: maeA,
                AlphaRmse: alphaRmse,
                AlphaMaxAbsDiff: alphaMaxAbsDiff,
                TransparentRgbMae: transparentPixelCount > 0 ? transparentRgbAbsSum / (3.0 * transparentPixelCount) : 0.0,
                TransparentRgbMaxAbsDiff: transparentRgbMaxAbsDiff,
                TransparentPixelCount: transparentPixelCount);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(deltaEs);
        }
    }

    private static List<VisualHdrRegionComparisonResult> EvaluateHdrRegions(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        IReadOnlyList<VisualRegionOfInterest> regions,
        VisualHdrThresholds thresholds)
    {
        var results = new List<VisualHdrRegionComparisonResult>(regions.Count);
        for (int i = 0; i < regions.Count; i++)
        {
            var roi = regions[i];
            int x0 = Math.Clamp(roi.X, 0, reference.Width);
            int y0 = Math.Clamp(roi.Y, 0, reference.Height);
            long requestedX1 = (long)roi.X + Math.Max(0, roi.Width);
            long requestedY1 = (long)roi.Y + Math.Max(0, roi.Height);
            int x1 = (int)Math.Clamp(requestedX1, 0, reference.Width);
            int y1 = (int)Math.Clamp(requestedY1, 0, reference.Height);
            int clampedWidth = Math.Max(0, x1 - x0);
            int clampedHeight = Math.Max(0, y1 - y0);
            bool clamped = x0 != roi.X || y0 != roi.Y || clampedWidth != roi.Width || clampedHeight != roi.Height;

            if (clampedWidth <= 0 || clampedHeight <= 0)
            {
                results.Add(new VisualHdrRegionComparisonResult(
                    Name: roi.Name,
                    ProbeKind: roi.ProbeKind,
                    X: x0,
                    Y: y0,
                    Width: clampedWidth,
                    Height: clampedHeight,
                    Clamped: clamped,
                    Skipped: true,
                    SkipReason: "Region of interest is empty after clamping to HDR image bounds.",
                    Metrics: null,
                    Passed: true,
                    FailureReasons: Array.Empty<string>()));
                continue;
            }

            var metrics = ComputeHdrRegionMetrics(reference, actual, x0, y0, clampedWidth, clampedHeight);
            var failures = EvaluateHdrThresholds(metrics, thresholds, $"Region '{roi.Name}' HDR");
            results.Add(new VisualHdrRegionComparisonResult(
                Name: roi.Name,
                ProbeKind: roi.ProbeKind,
                X: x0,
                Y: y0,
                Width: clampedWidth,
                Height: clampedHeight,
                Clamped: clamped,
                Skipped: false,
                SkipReason: null,
                Metrics: metrics,
                Passed: failures.Count == 0,
                FailureReasons: failures));
        }

        return results;
    }

    private static VisualHdrComparisonMetrics ComputeHdrRegionMetrics(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        int startX,
        int startY,
        int regionWidth,
        int regionHeight)
    {
        int width = reference.Width;
        int pixelCount = checked(regionWidth * regionHeight);

        double sumAbsR = 0.0;
        double sumAbsG = 0.0;
        double sumAbsB = 0.0;
        double sumSqRgb = 0.0;
        double maxAbsDiffRgb = 0.0;
        long finiteCountR = 0;
        long finiteCountG = 0;
        long finiteCountB = 0;

        double sumAbsA = 0.0;
        double sumSqA = 0.0;
        double alphaMaxAbsDiff = 0.0;
        long finiteCountA = 0;

        double sumLumAbs = 0.0;
        double sumLumSq = 0.0;
        double sumLumBias = 0.0;
        double sumLogLumAbs = 0.0;
        double sumLogLumSq = 0.0;
        long finiteLumPixels = 0;

        double peakRef = double.NegativeInfinity;
        double peakAct = double.NegativeInfinity;
        bool hasFinitePeakRef = false;
        bool hasFinitePeakAct = false;

        int highlightRefCount = 0;
        int highlightActCount = 0;
        int highlightPreservedCount = 0;

        double transparentRgbAbsSum = 0.0;
        double transparentRgbMaxAbsDiff = 0.0;
        int transparentPixelCount = 0;
        long transparentFiniteRgbSamples = 0;

        int nonFiniteRefCount = 0;
        int nonFiniteActualCount = 0;
        int nonFiniteMismatchCount = 0;

        for (int y = startY; y < startY + regionHeight; y++)
        {
            int rowBase = y * width;
            for (int x = startX; x < startX + regionWidth; x++)
            {
                int idx = (rowBase + x) * 4;
                ReadHdrPixel(reference, idx, out double rr, out double rg, out double rb, out double ra);
                ReadHdrPixel(actual, idx, out double ar, out double ag, out double ab, out double aa);

                bool rrF = double.IsFinite(rr);
                bool rgF = double.IsFinite(rg);
                bool rbF = double.IsFinite(rb);
                bool raF = double.IsFinite(ra);
                bool arF = double.IsFinite(ar);
                bool agF = double.IsFinite(ag);
                bool abF = double.IsFinite(ab);
                bool aaF = double.IsFinite(aa);

                if (!rrF) nonFiniteRefCount++;
                if (!rgF) nonFiniteRefCount++;
                if (!rbF) nonFiniteRefCount++;
                if (!raF) nonFiniteRefCount++;
                if (!arF) nonFiniteActualCount++;
                if (!agF) nonFiniteActualCount++;
                if (!abF) nonFiniteActualCount++;
                if (!aaF) nonFiniteActualCount++;

                if (IsNonFiniteMismatch(rr, ar)) nonFiniteMismatchCount++;
                if (IsNonFiniteMismatch(rg, ag)) nonFiniteMismatchCount++;
                if (IsNonFiniteMismatch(rb, ab)) nonFiniteMismatchCount++;
                if (IsNonFiniteMismatch(ra, aa)) nonFiniteMismatchCount++;

                if (rrF && arF)
                {
                    double dr = Math.Abs(rr - ar);
                    sumAbsR += dr;
                    sumSqRgb += dr * dr;
                    if (dr > maxAbsDiffRgb) maxAbsDiffRgb = dr;
                    finiteCountR++;
                }
                if (rgF && agF)
                {
                    double dg = Math.Abs(rg - ag);
                    sumAbsG += dg;
                    sumSqRgb += dg * dg;
                    if (dg > maxAbsDiffRgb) maxAbsDiffRgb = dg;
                    finiteCountG++;
                }
                if (rbF && abF)
                {
                    double db = Math.Abs(rb - ab);
                    sumAbsB += db;
                    sumSqRgb += db * db;
                    if (db > maxAbsDiffRgb) maxAbsDiffRgb = db;
                    finiteCountB++;
                }
                if (raF && aaF)
                {
                    double da = Math.Abs(ra - aa);
                    sumAbsA += da;
                    sumSqA += da * da;
                    if (da > alphaMaxAbsDiff) alphaMaxAbsDiff = da;
                    finiteCountA++;
                }

                bool refRgbFinite = rrF && rgF && rbF;
                bool actRgbFinite = arF && agF && abF;
                bool refHi = false;
                bool actHi = false;
                if (refRgbFinite)
                {
                    double pRef = Math.Max(rr, Math.Max(rg, rb));
                    hasFinitePeakRef = true;
                    if (pRef > peakRef) peakRef = pRef;
                    if (pRef > HighlightThreshold)
                    {
                        refHi = true;
                        highlightRefCount++;
                    }
                }
                if (actRgbFinite)
                {
                    double pAct = Math.Max(ar, Math.Max(ag, ab));
                    hasFinitePeakAct = true;
                    if (pAct > peakAct) peakAct = pAct;
                    if (pAct > HighlightThreshold)
                    {
                        actHi = true;
                        highlightActCount++;
                    }
                }
                if (refHi && actHi)
                {
                    highlightPreservedCount++;
                }

                if (refRgbFinite && actRgbFinite)
                {
                    double lumRef = Bt709R * rr + Bt709G * rg + Bt709B * rb;
                    double lumAct = Bt709R * ar + Bt709G * ag + Bt709B * ab;
                    double lumDiff = lumAct - lumRef;
                    sumLumBias += lumDiff;
                    sumLumAbs += Math.Abs(lumDiff);
                    sumLumSq += lumDiff * lumDiff;

                    double logDiff = Math.Log2(Math.Max(lumAct, LogLuminanceFloor)) - Math.Log2(Math.Max(lumRef, LogLuminanceFloor));
                    sumLogLumAbs += Math.Abs(logDiff);
                    sumLogLumSq += logDiff * logDiff;
                    finiteLumPixels++;
                }

                if (raF && aaF && ra == 0.0 && aa == 0.0)
                {
                    transparentPixelCount++;
                    if (rrF && arF)
                    {
                        double dr = Math.Abs(rr - ar);
                        transparentRgbAbsSum += dr;
                        transparentFiniteRgbSamples++;
                        if (dr > transparentRgbMaxAbsDiff) transparentRgbMaxAbsDiff = dr;
                    }
                    if (rgF && agF)
                    {
                        double dg = Math.Abs(rg - ag);
                        transparentRgbAbsSum += dg;
                        transparentFiniteRgbSamples++;
                        if (dg > transparentRgbMaxAbsDiff) transparentRgbMaxAbsDiff = dg;
                    }
                    if (rbF && abF)
                    {
                        double db = Math.Abs(rb - ab);
                        transparentRgbAbsSum += db;
                        transparentFiniteRgbSamples++;
                        if (db > transparentRgbMaxAbsDiff) transparentRgbMaxAbsDiff = db;
                    }
                }
            }
        }

        long totalFiniteRgb = finiteCountR + finiteCountG + finiteCountB;
        double maeR = finiteCountR > 0 ? sumAbsR / finiteCountR : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double maeG = finiteCountG > 0 ? sumAbsG / finiteCountG : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double maeB = finiteCountB > 0 ? sumAbsB / finiteCountB : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double maeRgb = totalFiniteRgb > 0 ? (sumAbsR + sumAbsG + sumAbsB) / totalFiniteRgb : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double rmseRgb = totalFiniteRgb > 0 ? Math.Sqrt(sumSqRgb / totalFiniteRgb) : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double alphaMae = finiteCountA > 0 ? sumAbsA / finiteCountA : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double alphaRmse = finiteCountA > 0 ? Math.Sqrt(sumSqA / finiteCountA) : (nonFiniteMismatchCount > 0 ? double.PositiveInfinity : 0.0);
        double lumMae = finiteLumPixels > 0 ? sumLumAbs / finiteLumPixels : 0.0;
        double lumRmse = finiteLumPixels > 0 ? Math.Sqrt(sumLumSq / finiteLumPixels) : 0.0;
        double lumBias = finiteLumPixels > 0 ? sumLumBias / finiteLumPixels : 0.0;
        double logLumMae = finiteLumPixels > 0 ? sumLogLumAbs / finiteLumPixels : 0.0;
        double logLumRmse = finiteLumPixels > 0 ? Math.Sqrt(sumLogLumSq / finiteLumPixels) : 0.0;

        double finalPeakRef = hasFinitePeakRef ? peakRef : double.NaN;
        double finalPeakAct = hasFinitePeakAct ? peakAct : double.NaN;
        double peakAbsDiff = hasFinitePeakRef && hasFinitePeakAct ? Math.Abs(peakAct - peakRef) : double.NaN;
        double peakRelDiff = hasFinitePeakRef && hasFinitePeakAct
            ? (Math.Abs(peakRef) > LogLuminanceFloor ? peakAbsDiff / Math.Abs(peakRef) : peakAbsDiff)
            : double.NaN;

        double invPixels = 1.0 / pixelCount;
        double hiRatioRef = highlightRefCount * invPixels;
        double hiRatioAct = highlightActCount * invPixels;
        double hiRatioDiff = Math.Abs(hiRatioAct - hiRatioRef);
        double hiPreservation = highlightRefCount > 0
            ? highlightPreservedCount / (double)highlightRefCount
            : (highlightActCount == 0 ? 1.0 : 0.0);

        return new VisualHdrComparisonMetrics(
            PixelCount: pixelCount,
            MaeRgb: maeRgb,
            MaeR: maeR,
            MaeG: maeG,
            MaeB: maeB,
            RmseRgb: rmseRgb,
            MaxAbsDiffRgb: maxAbsDiffRgb,
            AlphaMae: alphaMae,
            AlphaRmse: alphaRmse,
            AlphaMaxAbsDiff: alphaMaxAbsDiff,
            LinearLuminanceMae: lumMae,
            LinearLuminanceRmse: lumRmse,
            LinearLuminanceBias: lumBias,
            LogLuminanceMae: logLumMae,
            LogLuminanceRmse: logLumRmse,
            PeakValueRef: finalPeakRef,
            PeakValueActual: finalPeakAct,
            PeakAbsDiff: peakAbsDiff,
            PeakRelDiff: peakRelDiff,
            HighlightPixelRatioRef: hiRatioRef,
            HighlightPixelRatioActual: hiRatioAct,
            HighlightPixelRatioDiff: hiRatioDiff,
            HighlightPreservationRatio: hiPreservation,
            TransparentRgbMae: transparentFiniteRgbSamples > 0 ? transparentRgbAbsSum / transparentFiniteRgbSamples : 0.0,
            TransparentRgbMaxAbsDiff: transparentRgbMaxAbsDiff,
            TransparentPixelCount: transparentPixelCount,
            NonFiniteRefCount: nonFiniteRefCount,
            NonFiniteActualCount: nonFiniteActualCount,
            NonFiniteMismatchCount: nonFiniteMismatchCount,
            ExposureStateRef: reference.ExposureState,
            ExposureStateActual: actual.ExposureState,
            StageRef: reference.Stage,
            StageActual: actual.Stage);
    }

    private static List<string> EvaluateHdrThresholds(
        VisualHdrComparisonMetrics metrics,
        VisualHdrThresholds? thresholds,
        string scope)
    {
        var failures = new List<string>();
        if (thresholds == null)
        {
            return failures;
        }

        if (thresholds.MaxMaeRgb.HasValue && (!double.IsFinite(metrics.MaeRgb) || metrics.MaeRgb > thresholds.MaxMaeRgb.Value))
        {
            failures.Add($"{scope}: MAE RGB {FormatDouble(metrics.MaeRgb)} exceeded maximum {FormatDouble(thresholds.MaxMaeRgb.Value)}.");
        }
        if (thresholds.MaxRmseRgb.HasValue && (!double.IsFinite(metrics.RmseRgb) || metrics.RmseRgb > thresholds.MaxRmseRgb.Value))
        {
            failures.Add($"{scope}: RMSE RGB {FormatDouble(metrics.RmseRgb)} exceeded maximum {FormatDouble(thresholds.MaxRmseRgb.Value)}.");
        }
        if (thresholds.MaxLogLuminanceMae.HasValue && (!double.IsFinite(metrics.LogLuminanceMae) || metrics.LogLuminanceMae > thresholds.MaxLogLuminanceMae.Value))
        {
            failures.Add($"{scope}: Log2 Luminance MAE {FormatDouble(metrics.LogLuminanceMae)} exceeded maximum {FormatDouble(thresholds.MaxLogLuminanceMae.Value)}.");
        }
        if (thresholds.MaxAlphaMae.HasValue && (!double.IsFinite(metrics.AlphaMae) || metrics.AlphaMae > thresholds.MaxAlphaMae.Value))
        {
            failures.Add($"{scope}: Alpha MAE {FormatDouble(metrics.AlphaMae)} exceeded maximum {FormatDouble(thresholds.MaxAlphaMae.Value)}.");
        }
        if (thresholds.MaxPeakRelDiff.HasValue && (!double.IsFinite(metrics.PeakRelDiff) || metrics.PeakRelDiff > thresholds.MaxPeakRelDiff.Value))
        {
            failures.Add($"{scope}: Peak relative diff {FormatDouble(metrics.PeakRelDiff)} exceeded maximum {FormatDouble(thresholds.MaxPeakRelDiff.Value)}.");
        }
        if (thresholds.MaxHighlightPixelRatioDiff.HasValue && (!double.IsFinite(metrics.HighlightPixelRatioDiff) || metrics.HighlightPixelRatioDiff > thresholds.MaxHighlightPixelRatioDiff.Value))
        {
            failures.Add($"{scope}: Highlight pixel ratio diff {FormatDouble(metrics.HighlightPixelRatioDiff)} exceeded maximum {FormatDouble(thresholds.MaxHighlightPixelRatioDiff.Value)}.");
        }
        if (thresholds.MaxTransparentRgbMae.HasValue && (!double.IsFinite(metrics.TransparentRgbMae) || metrics.TransparentRgbMae > thresholds.MaxTransparentRgbMae.Value))
        {
            failures.Add($"{scope}: Transparent RGB MAE {FormatDouble(metrics.TransparentRgbMae)} exceeded maximum {FormatDouble(thresholds.MaxTransparentRgbMae.Value)}.");
        }
        if (thresholds.MaxNonFiniteMismatchCount.HasValue && metrics.NonFiniteMismatchCount > thresholds.MaxNonFiniteMismatchCount.Value)
        {
            failures.Add($"{scope}: Non-finite mismatch count {metrics.NonFiniteMismatchCount} exceeded maximum {thresholds.MaxNonFiniteMismatchCount.Value}.");
        }

        return failures;
    }

    internal static void ReadHdrPixel(
        VisualHdrBuffer buffer,
        int offset,
        out double r,
        out double g,
        out double b,
        out double a)
    {
        if (buffer.Rgba32 is { } f32)
        {
            r = f32[offset];
            g = f32[offset + 1];
            b = f32[offset + 2];
            a = f32[offset + 3];
            return;
        }

        var f16 = buffer.Rgba16!;
        r = (double)f16[offset];
        g = (double)f16[offset + 1];
        b = (double)f16[offset + 2];
        a = (double)f16[offset + 3];
    }

    internal static bool IsNonFiniteMismatch(double referenceValue, double actualValue)
    {
        bool refFinite = double.IsFinite(referenceValue);
        bool actFinite = double.IsFinite(actualValue);
        if (refFinite && actFinite)
        {
            return false;
        }
        return double.IsNaN(referenceValue) || double.IsNaN(actualValue) || referenceValue != actualValue;
    }

    private static bool HasAnyLdrThreshold(VisualComparisonThresholds? thresholds) =>
        thresholds != null && (
            thresholds.MaxMaeRgb.HasValue
            || thresholds.MaxRmseRgb.HasValue
            || thresholds.MinPsnrDb.HasValue
            || thresholds.MinSsim.HasValue
            || thresholds.MaxMeanDeltaE76.HasValue
            || thresholds.MaxP95DeltaE76.HasValue
            || thresholds.MaxLinearMaeRgb.HasValue
            || thresholds.MinPercentWithin8.HasValue
            || thresholds.MaxHdrLinearMaeRgb.HasValue
            || thresholds.MinActualNonBlackRatio.HasValue);

    private static bool HasAnyHdrThreshold(VisualHdrThresholds? thresholds) =>
        thresholds != null && (
            thresholds.MaxMaeRgb.HasValue
            || thresholds.MaxRmseRgb.HasValue
            || thresholds.MaxLogLuminanceMae.HasValue
            || thresholds.MaxAlphaMae.HasValue
            || thresholds.MaxPeakRelDiff.HasValue
            || thresholds.MaxHighlightPixelRatioDiff.HasValue
            || thresholds.MaxTransparentRgbMae.HasValue
            || thresholds.MaxNonFiniteMismatchCount.HasValue);

    private static double ComputeWindowedLuminanceSsim(
        byte[] refPx,
        byte[] actPx,
        int imageWidth,
        int startX,
        int startY,
        int regionWidth,
        int regionHeight)
    {
        int xEnd = startX + regionWidth;
        int yEnd = startY + regionHeight;
        double ssimSum = 0.0;
        int blockCount = 0;

        for (int by = startY; by < yEnd; by += SsimBlockSize)
        {
            int blockYEnd = Math.Min(by + SsimBlockSize, yEnd);
            for (int bx = startX; bx < xEnd; bx += SsimBlockSize)
            {
                int blockXEnd = Math.Min(bx + SsimBlockSize, xEnd);
                int count = 0;
                double sumX = 0.0;
                double sumY = 0.0;
                double sumXX = 0.0;
                double sumYY = 0.0;
                double sumXY = 0.0;

                for (int y = by; y < blockYEnd; y++)
                {
                    int rowPixelOffset = y * imageWidth;
                    for (int x = bx; x < blockXEnd; x++)
                    {
                        int idx = (rowPixelOffset + x) * 4;
                        double lx = 0.299 * refPx[idx] + 0.587 * refPx[idx + 1] + 0.114 * refPx[idx + 2];
                        double ly = 0.299 * actPx[idx] + 0.587 * actPx[idx + 1] + 0.114 * actPx[idx + 2];
                        sumX += lx;
                        sumY += ly;
                        sumXX += lx * lx;
                        sumYY += ly * ly;
                        sumXY += lx * ly;
                        count++;
                    }
                }

                if (count == 0)
                {
                    continue;
                }

                double invN = 1.0 / count;
                double muX = sumX * invN;
                double muY = sumY * invN;
                double varX = Math.Max(0.0, sumXX * invN - muX * muX);
                double varY = Math.Max(0.0, sumYY * invN - muY * muY);
                double covXY = sumXY * invN - muX * muY;

                double numerator = (2.0 * muX * muY + SsimC1) * (2.0 * covXY + SsimC2);
                double denominator = (muX * muX + muY * muY + SsimC1) * (varX + varY + SsimC2);
                double blockSsim = denominator == 0.0 ? 1.0 : numerator / denominator;
                ssimSum += Math.Clamp(blockSsim, -1.0, 1.0);
                blockCount++;
            }
        }

        return blockCount == 0 ? 1.0 : Math.Clamp(ssimSum / blockCount, -1.0, 1.0);
    }

    private static List<string> EvaluateThresholds(
        VisualComparisonMetrics metrics,
        VisualComparisonThresholds? thresholds,
        string scope)
    {
        var failures = new List<string>();
        if (thresholds == null)
        {
            return failures;
        }

        if (thresholds.MaxMaeRgb.HasValue && (!double.IsFinite(metrics.MaeRgb) || metrics.MaeRgb > thresholds.MaxMaeRgb.Value))
        {
            failures.Add($"{scope}: MAE RGB {FormatDouble(metrics.MaeRgb)} exceeded maximum {FormatDouble(thresholds.MaxMaeRgb.Value)}.");
        }
        if (thresholds.MaxRmseRgb.HasValue && (!double.IsFinite(metrics.RmseRgb) || metrics.RmseRgb > thresholds.MaxRmseRgb.Value))
        {
            failures.Add($"{scope}: RMSE RGB {FormatDouble(metrics.RmseRgb)} exceeded maximum {FormatDouble(thresholds.MaxRmseRgb.Value)}.");
        }
        if (thresholds.MinPsnrDb.HasValue)
        {
            if (!metrics.PsnrApplicable)
            {
                failures.Add($"{scope}: PSNR threshold requested but PSNR is not applicable for this comparison.");
            }
            else if (double.IsNaN(metrics.PsnrDb) || metrics.PsnrDb < thresholds.MinPsnrDb.Value)
            {
                failures.Add($"{scope}: PSNR {FormatDouble(metrics.PsnrDb)} dB fell below minimum {FormatDouble(thresholds.MinPsnrDb.Value)} dB.");
            }
        }
        if (thresholds.MinSsim.HasValue && (!double.IsFinite(metrics.Ssim) || metrics.Ssim < thresholds.MinSsim.Value))
        {
            failures.Add($"{scope}: SSIM {FormatDouble(metrics.Ssim)} fell below minimum {FormatDouble(thresholds.MinSsim.Value)}.");
        }
        if (thresholds.MaxMeanDeltaE76.HasValue && (!double.IsFinite(metrics.MeanDeltaE76) || metrics.MeanDeltaE76 > thresholds.MaxMeanDeltaE76.Value))
        {
            failures.Add($"{scope}: Mean DeltaE76 {FormatDouble(metrics.MeanDeltaE76)} exceeded maximum {FormatDouble(thresholds.MaxMeanDeltaE76.Value)}.");
        }
        if (thresholds.MaxP95DeltaE76.HasValue && (!double.IsFinite(metrics.P95DeltaE76) || metrics.P95DeltaE76 > thresholds.MaxP95DeltaE76.Value))
        {
            failures.Add($"{scope}: P95 DeltaE76 {FormatDouble(metrics.P95DeltaE76)} exceeded maximum {FormatDouble(thresholds.MaxP95DeltaE76.Value)}.");
        }
        if (thresholds.MaxLinearMaeRgb.HasValue && (!double.IsFinite(metrics.LinearMaeRgb) || metrics.LinearMaeRgb > thresholds.MaxLinearMaeRgb.Value))
        {
            failures.Add($"{scope}: Linear MAE RGB {FormatDouble(metrics.LinearMaeRgb)} exceeded maximum {FormatDouble(thresholds.MaxLinearMaeRgb.Value)}.");
        }
        if (thresholds.MinPercentWithin8.HasValue && (!double.IsFinite(metrics.PercentWithin8) || metrics.PercentWithin8 < thresholds.MinPercentWithin8.Value))
        {
            failures.Add($"{scope}: PercentWithin8 {FormatDouble(metrics.PercentWithin8)}% fell below minimum {FormatDouble(thresholds.MinPercentWithin8.Value)}%.");
        }
        if (thresholds.MaxHdrLinearMaeRgb.HasValue)
        {
            if (!metrics.HasHdrComparison)
            {
                failures.Add($"{scope}: HDR threshold requested but no HDR buffers were supplied.");
            }
            else if (!double.IsFinite(metrics.HdrLinearMaeRgb) || metrics.HdrLinearMaeRgb > thresholds.MaxHdrLinearMaeRgb.Value)
            {
                failures.Add($"{scope}: HDR Linear MAE RGB {FormatDouble(metrics.HdrLinearMaeRgb)} exceeded maximum {FormatDouble(thresholds.MaxHdrLinearMaeRgb.Value)}.");
            }
        }
        if (thresholds.MinActualNonBlackRatio.HasValue && (!double.IsFinite(metrics.ActualNonBlackRatio) || metrics.ActualNonBlackRatio < thresholds.MinActualNonBlackRatio.Value))
        {
            failures.Add($"{scope}: ActualNonBlackRatio {FormatDouble(metrics.ActualNonBlackRatio)} fell below minimum {FormatDouble(thresholds.MinActualNonBlackRatio.Value)}.");
        }

        return failures;
    }

    private static double ComputeDeltaE76(
        double lr1, double lg1, double lb1,
        double lr2, double lg2, double lb2)
    {
        LinearRgbToLab(lr1, lg1, lb1, out double l1, out double a1, out double b1);
        LinearRgbToLab(lr2, lg2, lb2, out double l2, out double a2, out double b2);
        double dl = l1 - l2;
        double da = a1 - a2;
        double db = b1 - b2;
        return Math.Sqrt(dl * dl + da * da + db * db);
    }

    private static void LinearRgbToLab(
        double r,
        double g,
        double b,
        out double l,
        out double a,
        out double labB)
    {
        double x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / D65Xn;
        double y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
        double z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / D65Zn;

        double fx = LabF(x);
        double fy = LabF(y);
        double fz = LabF(z);

        l = 116.0 * fy - 16.0;
        a = 500.0 * (fx - fy);
        labB = 200.0 * (fy - fz);
    }

    private static double LabF(double t) =>
        t > LabEpsilon ? Math.Cbrt(t) : (LabKappa * t + 16.0) / 116.0;

    private static float SelectKthSmallest(Span<float> values, int k)
    {
        int left = 0;
        int right = values.Length - 1;
        while (left < right)
        {
            int mid = left + ((right - left) >> 1);
            float pivot = MedianOfThree(values[left], values[mid], values[right]);

            int lt = left;
            int i = left;
            int gt = right;
            while (i <= gt)
            {
                float current = values[i];
                if (current < pivot)
                {
                    (values[lt], values[i]) = (current, values[lt]);
                    lt++;
                    i++;
                }
                else if (current > pivot)
                {
                    (values[i], values[gt]) = (values[gt], current);
                    gt--;
                }
                else
                {
                    i++;
                }
            }

            if (k < lt)
            {
                right = lt - 1;
            }
            else if (k > gt)
            {
                left = gt + 1;
            }
            else
            {
                return pivot;
            }
        }

        return values[left];
    }

    private static float MedianOfThree(float a, float b, float c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return b;
    }

    private static void MapHeatColor(float t, out byte r, out byte g, out byte b)
    {
        if (t <= 0f)
        {
            r = 0;
            g = 0;
            b = 0;
            return;
        }
        if (t < 0.25f)
        {
            float s = t / 0.25f;
            r = 0;
            g = (byte)Math.Clamp((int)MathF.Round(s * 128f), 0, 255);
            b = (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
            return;
        }
        if (t < 0.5f)
        {
            float s = (t - 0.25f) / 0.25f;
            r = 0;
            g = (byte)Math.Clamp((int)MathF.Round(128f + s * 127f), 0, 255);
            b = (byte)Math.Clamp((int)MathF.Round(255f * (1f - s)), 0, 255);
            return;
        }
        if (t < 0.75f)
        {
            float s = (t - 0.5f) / 0.25f;
            r = (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
            g = 255;
            b = 0;
            return;
        }

        float h = (t - 0.75f) / 0.25f;
        r = 255;
        g = (byte)Math.Clamp((int)MathF.Round(255f * (1f - h)), 0, 255);
        b = (byte)Math.Clamp((int)MathF.Round(h * 192f), 0, 255);
    }

    internal static bool TryDecodeRgba8Normal(byte[] pixels, int offset, out double nx, out double ny, out double nz)
    {
        if (pixels[offset + 3] == 0)
        {
            nx = ny = nz = 0.0;
            return false;
        }

        double x = (pixels[offset] / 255.0) * 2.0 - 1.0;
        double y = (pixels[offset + 1] / 255.0) * 2.0 - 1.0;
        double z = (pixels[offset + 2] / 255.0) * 2.0 - 1.0;
        double lenSq = x * x + y * y + z * z;
        if (!double.IsFinite(lenSq) || lenSq <= Rgba8NormalMinLengthSq)
        {
            nx = ny = nz = 0.0;
            return false;
        }

        double invLen = 1.0 / Math.Sqrt(lenSq);
        nx = x * invLen;
        ny = y * invLen;
        nz = z * invLen;
        return true;
    }

    private static bool TryDecodeFloatNormal(
        ReadOnlySpan<float> values,
        int offset,
        int channelCount,
        out double nx,
        out double ny,
        out double nz)
    {
        if (channelCount == 4 && (!float.IsFinite(values[offset + 3]) || values[offset + 3] <= 0f))
        {
            nx = ny = nz = 0.0;
            return false;
        }

        double x = values[offset];
        double y = values[offset + 1];
        double z = values[offset + 2];
        double lenSq = x * x + y * y + z * z;
        if (!double.IsFinite(lenSq) || lenSq <= FloatNormalMinLengthSq)
        {
            nx = ny = nz = 0.0;
            return false;
        }

        double invLen = 1.0 / Math.Sqrt(lenSq);
        nx = x * invLen;
        ny = y * invLen;
        nz = z * invLen;
        return true;
    }

    internal static double ComputeNormalAngleDegrees(double rx, double ry, double rz, double ax, double ay, double az)
    {
        double dot = Math.Clamp(rx * ax + ry * ay + rz * az, -1.0, 1.0);
        return Math.Acos(dot) * (180.0 / Math.PI);
    }

    internal static bool IsValidDepthSample(float depth, float farThreshold) =>
        float.IsFinite(depth) && depth < farThreshold;

    private static double LinearizeDepth01(float zNdc, float nearClip, float farClip)
    {
        double denom = farClip - (double)zNdc * (farClip - nearClip);
        double eyeDepth = denom <= 1e-8 ? farClip : ((double)nearClip * farClip) / denom;
        return eyeDepth / farClip;
    }

    private static VisualNormalComparisonMetrics FinalizeNormalMetrics(
        float[] errors,
        int validCount,
        int totalPixels,
        double sumDeg,
        double maxDeg)
    {
        if (validCount == 0)
        {
            return new VisualNormalComparisonMetrics(0.0, 0.0, 0.0, 0, 0.0);
        }

        int p95Rank = Math.Clamp((int)Math.Ceiling(0.95 * validCount) - 1, 0, validCount - 1);
        double p95Deg = SelectKthSmallest(errors.AsSpan(0, validCount), p95Rank);
        return new VisualNormalComparisonMetrics(
            MeanAngularErrorDegrees: sumDeg / validCount,
            P95AngularErrorDegrees: p95Deg,
            MaxAngularErrorDegrees: maxDeg,
            ValidNormalPixelCount: validCount,
            ValidNormalRatio: (double)validCount / totalPixels);
    }

    private static VisualDepthComparisonMetrics FinalizeDepthMetrics(
        int validCount,
        int totalPixels,
        double sumAbs,
        double sumSq,
        double maxAbs,
        double sumRel)
    {
        if (validCount == 0)
        {
            return new VisualDepthComparisonMetrics(0.0, 0.0, 0.0, 0.0, 0, 0.0);
        }

        double invValid = 1.0 / validCount;
        return new VisualDepthComparisonMetrics(
            LinearDepthMae: sumAbs * invValid,
            LinearDepthRmse: Math.Sqrt(sumSq * invValid),
            LinearDepthMaxAbsDiff: maxAbs,
            RelativeDepthMae: sumRel * invValid,
            ValidDepthPixelCount: validCount,
            ValidDepthRatio: (double)validCount / totalPixels);
    }

    private static VisualGeometryCoverageMetrics FinalizeCoverageMetrics(
        int totalPixels,
        int coveredRef,
        int coveredAct,
        int intersection,
        int missing,
        int extra)
    {
        int union = coveredRef + coveredAct - intersection;
        double invTotal = 1.0 / totalPixels;
        return new VisualGeometryCoverageMetrics(
            ReferenceCoverageRatio: coveredRef * invTotal,
            ActualCoverageRatio: coveredAct * invTotal,
            IntersectionOverUnion: union == 0 ? 1.0 : (double)intersection / union,
            CoveredReferencePixels: coveredRef,
            CoveredActualPixels: coveredAct,
            IntersectionPixels: intersection,
            MissingGeometryPixels: missing,
            ExtraGeometryPixels: extra,
            CoverageMismatchRatio: (missing + extra) * invTotal);
    }

    private static void MapNormalErrorColor(float t, out byte r, out byte g, out byte b)
    {
        if (t <= 0f)
        {
            r = 0;
            g = 0;
            b = 0;
            return;
        }
        if (t < 0.25f)
        {
            float s = t / 0.25f;
            r = 0;
            g = (byte)Math.Clamp((int)MathF.Round(24f + s * 176f), 0, 255);
            b = (byte)Math.Clamp((int)MathF.Round(140f + s * -60f), 0, 255);
            return;
        }
        if (t < 0.5f)
        {
            float s = (t - 0.25f) / 0.25f;
            r = (byte)Math.Clamp((int)MathF.Round(s * 240f), 0, 255);
            g = (byte)Math.Clamp((int)MathF.Round(200f + s * 30f), 0, 255);
            b = (byte)Math.Clamp((int)MathF.Round(80f * (1f - s)), 0, 255);
            return;
        }
        if (t < 0.75f)
        {
            float s = (t - 0.5f) / 0.25f;
            r = (byte)Math.Clamp((int)MathF.Round(240f + s * 15f), 0, 255);
            g = (byte)Math.Clamp((int)MathF.Round(230f + s * -182f), 0, 255);
            b = 0;
            return;
        }

        float h = (t - 0.75f) / 0.25f;
        r = 255;
        g = (byte)Math.Clamp((int)MathF.Round(48f * (1f - h)), 0, 255);
        b = (byte)Math.Clamp((int)MathF.Round(h * 255f), 0, 255);
    }

    private static void WriteCoveragePixel(byte[] output, int offset, bool refCovered, bool actCovered)
    {
        if (refCovered && actCovered)
        {
            output[offset] = 32;
            output[offset + 1] = 200;
            output[offset + 2] = 64;
        }
        else if (refCovered)
        {
            output[offset] = 235;
            output[offset + 1] = 48;
            output[offset + 2] = 48;
        }
        else if (actCovered)
        {
            output[offset] = 0;
            output[offset + 1] = 220;
            output[offset + 2] = 240;
        }
        else
        {
            output[offset] = 28;
            output[offset + 1] = 32;
            output[offset + 2] = 40;
        }
        output[offset + 3] = 255;
    }

    private static void ValidateDimensions(int width, int height)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Image width must be positive.");
        }
        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Image height must be positive.");
        }
    }

    private static void ValidateBufferLength(int actualLength, int expectedLength, string paramName)
    {
        if (actualLength != expectedLength)
        {
            throw new ArgumentException(
                $"Buffer length {actualLength} does not match expected length {expectedLength}.",
                paramName);
        }
    }

    private static void ValidateAmplification(float amplification)
    {
        if (!float.IsFinite(amplification) || amplification < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(amplification), amplification, "Amplification must be finite and non-negative.");
        }
    }

    private static void EnsureMatchingDimensions(VisualImageBuffer reference, VisualImageBuffer actual)
    {
        if (reference.Width != actual.Width || reference.Height != actual.Height)
        {
            throw new ArgumentException(
                $"Image dimensions do not match: reference is {reference.Width}x{reference.Height}, actual is {actual.Width}x{actual.Height}.");
        }
    }

    private static void EnsureMatchingDimensions(VisualHdrBuffer reference, VisualHdrBuffer actual)
    {
        if (reference.Width != actual.Width || reference.Height != actual.Height)
        {
            throw new ArgumentException(
                $"HDR image dimensions do not match: reference is {reference.Width}x{reference.Height}, actual is {actual.Width}x{actual.Height}.");
        }
    }

    private static ImmutableArray<double> BuildSrgbToLinearLut()
    {
        var builder = ImmutableArray.CreateBuilder<double>(256);
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            builder.Add(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
        }
        return builder.MoveToImmutable();
    }

    private static string FormatDouble(double value)
    {
        if (double.IsPositiveInfinity(value)) return "Inf";
        if (double.IsNegativeInfinity(value)) return "-Inf";
        if (double.IsNaN(value)) return "NaN";
        return value.ToString("F4", CultureInfo.InvariantCulture);
    }
}

public static class VisualPngCodec
{
    public static VisualImageBuffer LoadRgba8(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SkiaGraphicsLifecycle.MarkUsed();

        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidDataException($"Failed to decode PNG image at '{path}'.");
        return DecodeCodecToRgba8(codec, path);
    }

    public static unsafe VisualImageBuffer DecodeRgba8(ReadOnlySpan<byte> pngBytes)
    {
        if (pngBytes.IsEmpty)
        {
            throw new InvalidDataException("PNG payload is empty.");
        }
        SkiaGraphicsLifecycle.MarkUsed();

        fixed (byte* ptr = pngBytes)
        {
            using var stream = new UnmanagedMemoryStream(ptr, pngBytes.Length);
            using var codec = SKCodec.Create(stream)
                ?? throw new InvalidDataException("Failed to decode PNG bytes.");
            return DecodeCodecToRgba8(codec, "<memory>");
        }
    }

    public static byte[] EncodeRgba8(VisualImageBuffer buffer)
    {
        using var data = EncodeToPngData(buffer);
        return data.ToArray();
    }

    public static void SaveRgba8(string path, VisualImageBuffer buffer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        using var data = EncodeToPngData(buffer);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }

    private static VisualImageBuffer DecodeCodecToRgba8(SKCodec codec, string sourceLabel)
    {
        int width = codec.Info.Width;
        int height = codec.Info.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"Decoded PNG image '{sourceLabel}' has invalid dimensions {width}x{height}.");
        }

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        var result = codec.GetPixels(info, pixels);
        if (result != SKCodecResult.Success)
        {
            throw new InvalidDataException($"Failed to decode pixels from PNG image '{sourceLabel}' ({result}).");
        }

        return new VisualImageBuffer(width, height, pixels);
    }

    private static SKData EncodeToPngData(VisualImageBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        SkiaGraphicsLifecycle.MarkUsed();

        var info = new SKImageInfo(buffer.Width, buffer.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var handle = GCHandle.Alloc(buffer.Rgba8, GCHandleType.Pinned);
        try
        {
            using var bitmap = new SKBitmap();
            if (!bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), info.RowBytes))
            {
                throw new InvalidOperationException(
                    $"Failed to wrap RGBA8 image buffer ({buffer.Width}x{buffer.Height}) for PNG encoding.");
            }

            using var image = SKImage.FromBitmap(bitmap)
                ?? throw new InvalidOperationException(
                    $"Failed to create SKImage for PNG encoding ({buffer.Width}x{buffer.Height}).");
            return image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException(
                    $"Failed to encode RGBA8 image ({buffer.Width}x{buffer.Height}) as PNG.");
        }
        finally
        {
            handle.Free();
        }
    }
}

public static class VisualHdrCodec
{
    public const string PreTonemapSidecarSuffix = ".pre-tonemap.exr";

    public static void SaveExr(
        string path,
        VisualHdrBuffer buffer,
        ExrPixelFormat? pixelFormat = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(buffer);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = File.Create(path);
        SaveExr(stream, buffer, pixelFormat);
    }

    public static void SaveExr(
        Stream stream,
        VisualHdrBuffer buffer,
        ExrPixelFormat? pixelFormat = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(buffer);

        var resolvedFormat = pixelFormat ?? (buffer.IsFloat32 ? ExrPixelFormat.Float32 : ExrPixelFormat.HalfFloat);
        if (resolvedFormat != ExrPixelFormat.HalfFloat && resolvedFormat != ExrPixelFormat.Float32)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelFormat), resolvedFormat, "Unsupported OpenEXR pixel format.");
        }

        if (buffer.Rgba32 is { } f32)
        {
            HdrTextureExporter.WriteExr(stream, f32, buffer.Width, buffer.Height, resolvedFormat);
            return;
        }

        WriteExrFromHalfStreaming(stream, buffer.Rgba16!, buffer.Width, buffer.Height, resolvedFormat);
    }

    public static VisualHdrBuffer LoadExr(
        string path,
        VisualHdrExposureState exposureState = VisualHdrExposureState.Unknown,
        VisualHdrStage stage = VisualHdrStage.PrePostProcessing,
        bool asHalf = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return LoadExr(stream, exposureState, stage, asHalf, path);
    }

    public static VisualHdrBuffer LoadExr(
        Stream stream,
        VisualHdrExposureState exposureState = VisualHdrExposureState.Unknown,
        VisualHdrStage stage = VisualHdrStage.PrePostProcessing,
        bool asHalf = false,
        string sourceLabel = "<stream>")
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!HdrTextureExporter.TryReadExrForValidation(stream, out int width, out int height, out float[] rgbaFloats))
        {
            throw new InvalidDataException($"Failed to decode OpenEXR HDR image from '{sourceLabel}'.");
        }

        if (asHalf)
        {
            var halfPixels = GC.AllocateUninitializedArray<Half>(rgbaFloats.Length);
            for (int i = 0; i < rgbaFloats.Length; i++)
            {
                halfPixels[i] = (Half)rgbaFloats[i];
            }
            return new VisualHdrBuffer(width, height, rgba16: halfPixels, exposureState: exposureState, stage: stage);
        }

        return new VisualHdrBuffer(width, height, rgba32: rgbaFloats, exposureState: exposureState, stage: stage);
    }

    private static void WriteExrFromHalfStreaming(
        Stream stream,
        Half[] rgba16,
        int width,
        int height,
        ExrPixelFormat pixelFormat)
    {
        int bytesPerSample = pixelFormat == ExrPixelFormat.HalfFloat ? 2 : 4;
        long scanlinePixelDataSizeLong = (long)width * 4L * bytesPerSample;
        if (scanlinePixelDataSizeLong > int.MaxValue)
        {
            throw new InvalidOperationException($"Scanline byte size ({scanlinePixelDataSizeLong}) exceeds OpenEXR scanline header range.");
        }
        int scanlinePixelDataSize = (int)scanlinePixelDataSizeLong;

        byte[] headerBytes;
        using (var headerMs = new MemoryStream(512))
        {
            WriteUInt32LE(headerMs, HdrTextureExporter.ExrMagicNumber);
            WriteUInt32LE(headerMs, HdrTextureExporter.ExrVersion2SinglePartScanline);
            WriteChannelsAttribute(headerMs, (int)pixelFormat);
            WriteAttributeHeader(headerMs, "compression", "compression", 1);
            headerMs.WriteByte(0);
            WriteBox2iAttribute(headerMs, "dataWindow", 0, 0, width - 1, height - 1);
            WriteBox2iAttribute(headerMs, "displayWindow", 0, 0, width - 1, height - 1);
            WriteAttributeHeader(headerMs, "lineOrder", "lineOrder", 1);
            headerMs.WriteByte(0);
            WriteAttributeHeader(headerMs, "pixelAspectRatio", "float", 4);
            WriteSingleLE(headerMs, 1.0f);
            WriteAttributeHeader(headerMs, "screenWindowCenter", "v2f", 8);
            WriteSingleLE(headerMs, 0.0f);
            WriteSingleLE(headerMs, 0.0f);
            WriteAttributeHeader(headerMs, "screenWindowWidth", "float", 4);
            WriteSingleLE(headerMs, 1.0f);
            headerMs.WriteByte(0);
            headerBytes = headerMs.ToArray();
        }

        stream.Write(headerBytes, 0, headerBytes.Length);

        long offsetTableBytes = (long)height * 8L;
        long firstScanlineOffset = headerBytes.Length + offsetTableBytes;
        long scanlineBlockStride = 8L + scanlinePixelDataSize;

        Span<byte> offsetScratch = stackalloc byte[8];
        for (int y = 0; y < height; y++)
        {
            ulong scanlineOffset = (ulong)(firstScanlineOffset + (long)y * scanlineBlockStride);
            BinaryPrimitives.WriteUInt64LittleEndian(offsetScratch, scanlineOffset);
            stream.Write(offsetScratch);
        }

        int scanlineBlockLength = 8 + scanlinePixelDataSize;
        byte[] scanlineBuffer = ArrayPool<byte>.Shared.Rent(scanlineBlockLength);
        float[]? rowFloatScratch = pixelFormat == ExrPixelFormat.Float32
            ? ArrayPool<float>.Shared.Rent(checked(width * 4))
            : null;
        int planeBytes = width * bytesPerSample;
        int offsetA = 8;
        int offsetB = offsetA + planeBytes;
        int offsetG = offsetB + planeBytes;
        int offsetR = offsetG + planeBytes;

        try
        {
            for (int y = 0; y < height; y++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(scanlineBuffer.AsSpan(0, 4), y);
                BinaryPrimitives.WriteInt32LittleEndian(scanlineBuffer.AsSpan(4, 4), scanlinePixelDataSize);

                int rowBase = y * width * 4;
                if (pixelFormat == ExrPixelFormat.HalfFloat)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int p = rowBase + x * 4;
                        int xOff = x * 2;
                        BinaryPrimitives.WriteHalfLittleEndian(scanlineBuffer.AsSpan(offsetA + xOff, 2), rgba16[p + 3]);
                        BinaryPrimitives.WriteHalfLittleEndian(scanlineBuffer.AsSpan(offsetB + xOff, 2), rgba16[p + 2]);
                        BinaryPrimitives.WriteHalfLittleEndian(scanlineBuffer.AsSpan(offsetG + xOff, 2), rgba16[p + 1]);
                        BinaryPrimitives.WriteHalfLittleEndian(scanlineBuffer.AsSpan(offsetR + xOff, 2), rgba16[p]);
                    }
                }
                else
                {
                    var rowFloats = rowFloatScratch!;
                    int rowFloatCount = width * 4;
                    for (int i = 0; i < rowFloatCount; i++)
                    {
                        rowFloats[i] = (float)rgba16[rowBase + i];
                    }
                    for (int x = 0; x < width; x++)
                    {
                        int p = x * 4;
                        int xOff = x * 4;
                        BinaryPrimitives.WriteSingleLittleEndian(scanlineBuffer.AsSpan(offsetA + xOff, 4), rowFloats[p + 3]);
                        BinaryPrimitives.WriteSingleLittleEndian(scanlineBuffer.AsSpan(offsetB + xOff, 4), rowFloats[p + 2]);
                        BinaryPrimitives.WriteSingleLittleEndian(scanlineBuffer.AsSpan(offsetG + xOff, 4), rowFloats[p + 1]);
                        BinaryPrimitives.WriteSingleLittleEndian(scanlineBuffer.AsSpan(offsetR + xOff, 4), rowFloats[p]);
                    }
                }

                stream.Write(scanlineBuffer, 0, scanlineBlockLength);
            }
        }
        finally
        {
            if (rowFloatScratch != null)
            {
                ArrayPool<float>.Shared.Return(rowFloatScratch);
            }
            ArrayPool<byte>.Shared.Return(scanlineBuffer);
        }
    }

    private static void WriteChannelsAttribute(Stream stream, int pixelType)
    {
        ReadOnlySpan<char> channelNames = ['A', 'B', 'G', 'R'];
        const int chlistSize = 4 * 18 + 1;
        WriteAttributeHeader(stream, "channels", "chlist", chlistSize);
        Span<byte> entry = stackalloc byte[16];
        entry.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(0, 4), pixelType);
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(8, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(12, 4), 1);
        for (int i = 0; i < channelNames.Length; i++)
        {
            stream.WriteByte((byte)channelNames[i]);
            stream.WriteByte(0);
            stream.Write(entry);
        }
        stream.WriteByte(0);
    }

    private static void WriteBox2iAttribute(Stream stream, string name, int xMin, int yMin, int xMax, int yMax)
    {
        WriteAttributeHeader(stream, name, "box2i", 16);
        WriteInt32LE(stream, xMin);
        WriteInt32LE(stream, yMin);
        WriteInt32LE(stream, xMax);
        WriteInt32LE(stream, yMax);
    }

    private static void WriteAttributeHeader(Stream stream, string name, string type, int size)
    {
        WriteNullTerminatedAscii(stream, name);
        WriteNullTerminatedAscii(stream, type);
        WriteInt32LE(stream, size);
    }

    private static void WriteNullTerminatedAscii(Stream stream, string value)
    {
        Span<byte> stackBuf = stackalloc byte[64];
        int byteCount = Encoding.ASCII.GetByteCount(value);
        if (byteCount <= stackBuf.Length)
        {
            Encoding.ASCII.GetBytes(value, stackBuf);
            stream.Write(stackBuf.Slice(0, byteCount));
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                Encoding.ASCII.GetBytes(value, rented);
                stream.Write(rented, 0, byteCount);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        stream.WriteByte(0);
    }

    private static void WriteInt32LE(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32LE(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteSingleLE(Stream stream, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        stream.Write(buf);
    }
}
