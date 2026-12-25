#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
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
            VisualComparisonThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        EnsureMatchingDimensions(reference, actual);

        var fullMetrics = ComputeRegionMetrics(reference, actual, 0, 0, reference.Width, reference.Height);
        var fullFailures = EvaluateThresholds(fullMetrics, thresholds, "FullFrame");

        var regionResults = regions == null || regions.Count == 0
            ? (IReadOnlyList<VisualRegionComparisonResult>)Array.Empty<VisualRegionComparisonResult>()
            : EvaluateRegions(reference, actual, regions, thresholds);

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

    private static List<VisualRegionComparisonResult> EvaluateRegions(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        IReadOnlyList<VisualRegionOfInterest> regions,
        VisualComparisonThresholds? thresholds)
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

            var metrics = ComputeRegionMetrics(reference, actual, x0, y0, clampedWidth, clampedHeight);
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
        int regionHeight)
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
        long sumSqRgb = 0;
        int maxAbsDiffRgb = 0;
        double sumLinearAbsRgb = 0.0;
        double sumDeltaE = 0.0;
        int within2 = 0;
        int within8 = 0;
        int within16 = 0;
        int refNonBlack = 0;
        int actNonBlack = 0;
        double hdrLinearAbsSum = 0.0;
        double hdrPeakRef = 0.0;
        double hdrPeakAct = 0.0;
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
                    sumSqRgb += (long)dr * dr + (long)dg * dg + (long)db * db;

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
                            if (double.IsFinite(hvRef) && hvRef > hdrPeakRef)
                            {
                                hdrPeakRef = hvRef;
                            }
                            if (double.IsFinite(hvAct) && hvAct > hdrPeakAct)
                            {
                                hdrPeakAct = hvAct;
                            }

                            if (double.IsFinite(hvRef) && double.IsFinite(hvAct))
                            {
                                hdrLinearAbsSum += Math.Abs(hvRef - hvAct);
                            }
                            else if (!hvRef.Equals(hvAct))
                            {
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
            double psnrDb = mseRgb == 0.0 ? double.PositiveInfinity : 20.0 * Math.Log10(255.0 / rmseRgb);
            double ssim = ComputeWindowedLuminanceSsim(refPx, actPx, width, startX, startY, regionWidth, regionHeight);
            double meanDeltaE = sumDeltaE * invPixels;
            int p95Rank = Math.Clamp((int)Math.Ceiling(0.95 * pixelCount) - 1, 0, pixelCount - 1);
            double p95DeltaE = SelectKthSmallest(deltaEs.AsSpan(0, pixelCount), p95Rank);
            double linearMaeRgb = sumLinearAbsRgb / (3.0 * pixelCount);
            double hdrLinearMaeRgb = hasHdr
                ? (hdrNonFiniteMismatch ? double.PositiveInfinity : hdrLinearAbsSum / (3.0 * pixelCount))
                : 0.0;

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
                HdrPeakValueRef: hasHdr ? hdrPeakRef : 0.0,
                HdrPeakValueActual: hasHdr ? hdrPeakAct : 0.0);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(deltaEs);
        }
    }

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
        if (thresholds.MinPsnrDb.HasValue && (double.IsNaN(metrics.PsnrDb) || metrics.PsnrDb < thresholds.MinPsnrDb.Value))
        {
            failures.Add($"{scope}: PSNR {FormatDouble(metrics.PsnrDb)} dB fell below minimum {FormatDouble(thresholds.MinPsnrDb.Value)} dB.");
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
        if (thresholds.MaxHdrLinearMaeRgb.HasValue && metrics.HasHdrComparison
            && (!double.IsFinite(metrics.HdrLinearMaeRgb) || metrics.HdrLinearMaeRgb > thresholds.MaxHdrLinearMaeRgb.Value))
        {
            failures.Add($"{scope}: HDR Linear MAE RGB {FormatDouble(metrics.HdrLinearMaeRgb)} exceeded maximum {FormatDouble(thresholds.MaxHdrLinearMaeRgb.Value)}.");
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

    private static void EnsureMatchingDimensions(VisualImageBuffer reference, VisualImageBuffer actual)
    {
        if (reference.Width != actual.Width || reference.Height != actual.Height)
        {
            throw new ArgumentException(
                $"Image dimensions do not match: reference is {reference.Width}x{reference.Height}, actual is {actual.Width}x{actual.Height}.");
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

    private static string FormatDouble(double value) =>
        double.IsPositiveInfinity(value) ? "Inf" : value.ToString("F4", CultureInfo.InvariantCulture);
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
