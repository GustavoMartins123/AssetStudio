#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum VisualAnomalyKind
{
    UnexpectedBlackRegion,
    UnexpectedSaturationClipping,
    NanPixel,
    InfinityPixel,
    MissingGeometry,
    SubstitutedMaterial,
    IncompleteResource
}

public enum VisualAnomalySeverity
{
    Info,
    Warning,
    Critical
}

public sealed record VisualAnomalyDetectionOptions(
    byte BlackPixelMaxChannel = 2,
    double ReferenceLitMinLuminance = 24.0,
    byte LdrSaturationMinChannel = 254,
    double ReferenceUnsaturatedMaxChannel = 240.0,
    double HdrClipLuminanceThreshold = 1000.0,
    double HdrReferenceUnsaturatedMax = 50.0,
    int MinBlackRegionPixels = 16,
    int MinSaturationRegionPixels = 16,
    int MinMissingGeometryRegionPixels = 8,
    int MinSubstitutedMaterialPixels = 1,
    float DepthFarThreshold = 0.9999f);

public sealed record VisualAnomalyRegion(
    VisualAnomalyKind Kind,
    VisualAnomalySeverity Severity,
    int X,
    int Y,
    int Width,
    int Height,
    int PixelCount,
    double PixelRatio,
    string Description,
    IReadOnlyList<VisualDivergenceAttribution> Attributions);

public sealed record VisualAnomalyReport(
    int Width,
    int Height,
    int UnexpectedBlackPixelCount,
    int UnexpectedSaturationPixelCount,
    int NanChannelCount,
    int InfinityChannelCount,
    int MissingGeometryPixelCount,
    int SubstitutedMaterialPixelCount,
    int IncompleteResourceCount,
    bool HasCriticalAnomalies,
    IReadOnlyList<VisualAnomalyRegion> Regions,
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

public static class VisualAnomalyDetector
{
    private const double Bt709R = 0.2126;
    private const double Bt709G = 0.7152;
    private const double Bt709B = 0.0722;

    public static VisualAnomalyReport Detect(
        VisualImageBuffer actual,
        VisualImageBuffer? reference = null,
        VisualHdrBuffer? actualHdr = null,
        VisualHdrBuffer? referenceHdr = null,
        float[]? actualDepth = null,
        float[]? referenceDepth = null,
        int[]? actualObjectIds = null,
        int[]? referenceObjectIds = null,
        int[]? actualMaterialIds = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey = null,
        RendererPipelineTraceReport? pipelineTrace = null,
        VisualConditionEquivalenceReport? equivalence = null,
        VisualAnomalyDetectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(actual);
        int width = actual.Width;
        int height = actual.Height;
        int totalPixels = checked(width * height);

        if (reference != null && (reference.Width != width || reference.Height != height))
        {
            throw new ArgumentException($"Reference dimensions {reference.Width}x{reference.Height} do not match actual {width}x{height}.", nameof(reference));
        }
        if (actualHdr != null && (actualHdr.Width != width || actualHdr.Height != height))
        {
            throw new ArgumentException($"Actual HDR dimensions {actualHdr.Width}x{actualHdr.Height} do not match {width}x{height}.", nameof(actualHdr));
        }
        if (referenceHdr != null && (referenceHdr.Width != width || referenceHdr.Height != height))
        {
            throw new ArgumentException($"Reference HDR dimensions {referenceHdr.Width}x{referenceHdr.Height} do not match {width}x{height}.", nameof(referenceHdr));
        }
        if (actualDepth != null && actualDepth.Length != totalPixels)
        {
            throw new ArgumentException($"Actual depth length {actualDepth.Length} does not match {totalPixels}.", nameof(actualDepth));
        }
        if (referenceDepth != null && referenceDepth.Length != totalPixels)
        {
            throw new ArgumentException($"Reference depth length {referenceDepth.Length} does not match {totalPixels}.", nameof(referenceDepth));
        }
        if (actualObjectIds != null && actualObjectIds.Length != totalPixels)
        {
            throw new ArgumentException($"Actual object ID length {actualObjectIds.Length} does not match {totalPixels}.", nameof(actualObjectIds));
        }
        if (referenceObjectIds != null && referenceObjectIds.Length != totalPixels)
        {
            throw new ArgumentException($"Reference object ID length {referenceObjectIds.Length} does not match {totalPixels}.", nameof(referenceObjectIds));
        }
        if (actualMaterialIds != null && actualMaterialIds.Length != totalPixels)
        {
            throw new ArgumentException($"Actual material ID length {actualMaterialIds.Length} does not match {totalPixels}.", nameof(actualMaterialIds));
        }

        var opts = options ?? new VisualAnomalyDetectionOptions();
        var regions = new List<VisualAnomalyRegion>();
        var failureReasons = new List<string>();

        byte[] mask = ArrayPool<byte>.Shared.Rent(totalPixels);
        int[] labels = ArrayPool<int>.Shared.Rent(totalPixels);
        int[] queue = ArrayPool<int>.Shared.Rent(totalPixels);

        int blackPixels = 0;
        int satPixels = 0;
        int nanChannels = 0;
        int infChannels = 0;
        int missingGeoPixels = 0;
        int substitutedMatPixels = 0;
        int incompleteResources = 0;

        try
        {
            // Unexpected black pixels: dark in actual where reference is lit or geometry is covered.
            Array.Clear(mask, 0, totalPixels);
            for (int p = 0; p < totalPixels; p++)
            {
                int o = p * 4;
                byte ar = actual.Rgba8[o];
                byte ag = actual.Rgba8[o + 1];
                byte ab = actual.Rgba8[o + 2];
                if (Math.Max(ar, Math.Max(ag, ab)) > opts.BlackPixelMaxChannel)
                {
                    continue;
                }

                bool expectedLit = false;
                if (reference != null)
                {
                    double refLum = Bt709R * reference.Rgba8[o] + Bt709G * reference.Rgba8[o + 1] + Bt709B * reference.Rgba8[o + 2];
                    expectedLit = refLum >= opts.ReferenceLitMinLuminance;
                }
                else if (actualObjectIds != null && actualObjectIds[p] > 0)
                {
                    expectedLit = true;
                }
                else if (actualDepth != null && float.IsFinite(actualDepth[p]) && actualDepth[p] < opts.DepthFarThreshold && actualDepth[p] > 0f)
                {
                    expectedLit = true;
                }

                if (expectedLit)
                {
                    mask[p] = 1;
                    blackPixels++;
                }
            }
            CollectMaskRegions(
                mask, labels, queue, width, height, totalPixels,
                VisualAnomalyKind.UnexpectedBlackRegion,
                VisualAnomalySeverity.Critical,
                opts.MinBlackRegionPixels,
                actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                regions,
                static (count, ratio) => $"Unexpected completely black region covering {count} pixels ({ratio * 100.0:F2}% of frame).");

            // Unexpected saturation/clipping pixels in LDR or HDR.
            Array.Clear(mask, 0, totalPixels);
            for (int p = 0; p < totalPixels; p++)
            {
                bool clipped = false;
                if (actualHdr != null)
                {
                    ReadHdrChannels(actualHdr, p * 4, out double ar, out double ag, out double ab, out _);
                    if (double.IsFinite(ar) && double.IsFinite(ag) && double.IsFinite(ab))
                    {
                        double actMax = Math.Max(ar, Math.Max(ag, ab));
                        if (actMax >= opts.HdrClipLuminanceThreshold)
                        {
                            if (referenceHdr != null)
                            {
                                ReadHdrChannels(referenceHdr, p * 4, out double rr, out double rg, out double rb, out _);
                                double refMax = Math.Max(rr, Math.Max(rg, rb));
                                clipped = !double.IsFinite(refMax) || refMax <= opts.HdrReferenceUnsaturatedMax;
                            }
                            else
                            {
                                clipped = true;
                            }
                        }
                    }
                }

                if (!clipped)
                {
                    int o = p * 4;
                    byte ar = actual.Rgba8[o];
                    byte ag = actual.Rgba8[o + 1];
                    byte ab = actual.Rgba8[o + 2];
                    byte actMax = Math.Max(ar, Math.Max(ag, ab));
                    if (actMax >= opts.LdrSaturationMinChannel)
                    {
                        if (reference != null)
                        {
                            byte refMax = Math.Max(reference.Rgba8[o], Math.Max(reference.Rgba8[o + 1], reference.Rgba8[o + 2]));
                            clipped = refMax <= opts.ReferenceUnsaturatedMaxChannel;
                        }
                    }
                }

                if (clipped)
                {
                    mask[p] = 1;
                    satPixels++;
                }
            }
            CollectMaskRegions(
                mask, labels, queue, width, height, totalPixels,
                VisualAnomalyKind.UnexpectedSaturationClipping,
                VisualAnomalySeverity.Warning,
                opts.MinSaturationRegionPixels,
                actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                regions,
                static (count, ratio) => $"Unexpected saturated/clipped region covering {count} pixels ({ratio * 100.0:F2}% of frame).");

            // NaN and Infinity checks across HDR (actualHdr or actual.HdrRgba16) and depth buffers.
            Array.Clear(mask, 0, totalPixels);
            byte[] infMask = ArrayPool<byte>.Shared.Rent(totalPixels);
            try
            {
                Array.Clear(infMask, 0, totalPixels);
                for (int p = 0; p < totalPixels; p++)
                {
                    bool hasNan = false;
                    bool hasInf = false;
                    int o = p * 4;

                    if (actualHdr != null)
                    {
                        ReadHdrChannels(actualHdr, o, out double r, out double g, out double b, out double a);
                        AccumulateNonFinite(r, ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite(g, ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite(b, ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite(a, ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                    }
                    else if (actual.HdrRgba16 != null)
                    {
                        var hdr16 = actual.HdrRgba16;
                        AccumulateNonFinite((double)hdr16[o], ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite((double)hdr16[o + 1], ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite((double)hdr16[o + 2], ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                        AccumulateNonFinite((double)hdr16[o + 3], ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                    }

                    if (actualDepth != null)
                    {
                        AccumulateNonFinite(actualDepth[p], ref nanChannels, ref infChannels, ref hasNan, ref hasInf);
                    }

                    if (hasNan) mask[p] = 1;
                    if (hasInf) infMask[p] = 1;
                }

                if (nanChannels > 0)
                {
                    CollectMaskRegions(
                        mask, labels, queue, width, height, totalPixels,
                        VisualAnomalyKind.NanPixel,
                        VisualAnomalySeverity.Critical,
                        minRegionPixels: 1,
                        actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                        regions,
                        static (count, ratio) => $"NaN values detected across {count} pixel(s) ({ratio * 100.0:F4}% of frame).");
                }
                if (infChannels > 0)
                {
                    CollectMaskRegions(
                        infMask, labels, queue, width, height, totalPixels,
                        VisualAnomalyKind.InfinityPixel,
                        VisualAnomalySeverity.Critical,
                        minRegionPixels: 1,
                        actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                        regions,
                        static (count, ratio) => $"Infinity values detected across {count} pixel(s) ({ratio * 100.0:F4}% of frame).");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(infMask);
            }

            // Missing geometry detection from ObjectId or depth coverage mismatch.
            if ((referenceObjectIds != null && actualObjectIds != null)
                || (referenceDepth != null && actualDepth != null))
            {
                Array.Clear(mask, 0, totalPixels);
                for (int p = 0; p < totalPixels; p++)
                {
                    bool refCovered = referenceObjectIds != null
                        ? referenceObjectIds[p] > 0
                        : (referenceDepth != null && float.IsFinite(referenceDepth[p]) && referenceDepth[p] < opts.DepthFarThreshold);
                    bool actCovered = actualObjectIds != null
                        ? actualObjectIds[p] > 0
                        : (actualDepth != null && float.IsFinite(actualDepth[p]) && actualDepth[p] < opts.DepthFarThreshold);
                    if (refCovered && !actCovered)
                    {
                        mask[p] = 1;
                        missingGeoPixels++;
                    }
                }
                CollectMaskRegions(
                    mask, labels, queue, width, height, totalPixels,
                    VisualAnomalyKind.MissingGeometry,
                    VisualAnomalySeverity.Critical,
                    opts.MinMissingGeometryRegionPixels,
                    referenceObjectIds ?? actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                    regions,
                    static (count, ratio) => $"Missing geometry region covering {count} pixels ({ratio * 100.0:F2}% of frame).");
            }

            // Substituted material detection (fallback PBR or non-native substitution attributed to pixels or trace).
            var substitutedDraws = new HashSet<int>();
            var substitutedMaterialKeys = new HashSet<int>();
            if (drawAttributionsByItemIndex != null)
            {
                foreach (var (itemIdx, attr) in drawAttributionsByItemIndex)
                {
                    if (attr.IsFallbackPbr || attr.ExecutionMode is ShaderExecutionMode.UnsupportedFallback or ShaderExecutionMode.ApproximateInterpretation)
                    {
                        substitutedDraws.Add(itemIdx);
                        substitutedMaterialKeys.Add(attr.MaterialKey);
                    }
                }
            }
            if (drawAttributionsByMaterialKey != null)
            {
                foreach (var (matKey, attr) in drawAttributionsByMaterialKey)
                {
                    if (attr.IsFallbackPbr || attr.ExecutionMode is ShaderExecutionMode.UnsupportedFallback or ShaderExecutionMode.ApproximateInterpretation)
                    {
                        substitutedMaterialKeys.Add(matKey);
                    }
                }
            }

            if ((substitutedDraws.Count > 0 && actualObjectIds != null)
                || (substitutedMaterialKeys.Count > 0 && actualMaterialIds != null))
            {
                Array.Clear(mask, 0, totalPixels);
                for (int p = 0; p < totalPixels; p++)
                {
                    bool matched = false;
                    if (actualObjectIds != null && Scene3DDiagnosticIdCodec.TryDecodeObjectItemIndex(actualObjectIds[p], out int itemIdx)
                        && substitutedDraws.Contains(itemIdx))
                    {
                        matched = true;
                    }
                    else if (actualMaterialIds != null && Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(actualMaterialIds[p], out int matKey)
                        && substitutedMaterialKeys.Contains(matKey))
                    {
                        matched = true;
                    }

                    if (matched)
                    {
                        mask[p] = 1;
                        substitutedMatPixels++;
                    }
                }
                CollectMaskRegions(
                    mask, labels, queue, width, height, totalPixels,
                    VisualAnomalyKind.SubstitutedMaterial,
                    VisualAnomalySeverity.Warning,
                    opts.MinSubstitutedMaterialPixels,
                    actualObjectIds, actualMaterialIds, drawAttributionsByItemIndex, drawAttributionsByMaterialKey,
                    regions,
                    static (count, ratio) => $"Substituted/fallback material covers {count} pixel(s) ({ratio * 100.0:F2}% of frame).");
            }
            else if (pipelineTrace is { FallbackPbrDrawCount: > 0 })
            {
                var fallbackAttrs = BuildSummaryFallbackAttributions(drawAttributionsByItemIndex, drawAttributionsByMaterialKey);
                regions.Add(new VisualAnomalyRegion(
                    VisualAnomalyKind.SubstitutedMaterial,
                    VisualAnomalySeverity.Warning,
                    0, 0, width, height,
                    PixelCount: 0,
                    PixelRatio: 0.0,
                    Description: $"Pipeline trace recorded {pipelineTrace.FallbackPbrDrawCount} fallback PBR draw(s) without pixel ID attribution buffer.",
                    Attributions: fallbackAttrs));
            }

            // Incomplete resource detection (variant incompatibilities, unavailable features, missing textures/probes).
            var incompleteDescriptions = new List<string>();
            if (pipelineTrace?.Incompatibilities is { Count: > 0 } traceIncomp)
            {
                for (int i = 0; i < traceIncomp.Count; i++)
                {
                    var inc = traceIncomp[i];
                    incompleteDescriptions.Add($"Shader incompatibility [{inc.Kind}] ({inc.ResourceName}): {inc.Detail}");
                }
            }
            if (pipelineTrace?.UnavailableCustomFeatures is { Count: > 0 } unavailableFeatures)
            {
                for (int i = 0; i < unavailableFeatures.Count; i++)
                {
                    var f = unavailableFeatures[i];
                    incompleteDescriptions.Add($"Unavailable custom feature '{f.Name}' ({f.ClassName}): {f.Detail}");
                }
            }
            if (drawAttributionsByItemIndex != null)
            {
                var seenInc = new HashSet<string>(StringComparer.Ordinal);
                foreach (var attr in drawAttributionsByItemIndex.Values)
                {
                    if (attr.Incompatibilities is { Count: > 0 } drawIncomp)
                    {
                        for (int i = 0; i < drawIncomp.Count; i++)
                        {
                            var inc = drawIncomp[i];
                            string msg = $"Draw '{attr.GameObjectName}' shader incompatibility [{inc.Kind}] ({inc.ResourceName}): {inc.Detail}";
                            if (seenInc.Add(msg)) incompleteDescriptions.Add(msg);
                        }
                    }
                }
            }
            if (equivalence != null)
            {
                for (int i = 0; i < equivalence.Items.Count; i++)
                {
                    var item = equivalence.Items[i];
                    if (item.Condition.StartsWith("Probe.", StringComparison.Ordinal)
                        && item.Status == VisualConditionStatus.Mismatch)
                    {
                        incompleteDescriptions.Add($"Missing expected scene resource/probe '{item.Condition}' ({item.Detail ?? item.ActualValue}).");
                    }
                }
            }

            incompleteResources = incompleteDescriptions.Count;
            if (incompleteResources > 0)
            {
                regions.Add(new VisualAnomalyRegion(
                    VisualAnomalyKind.IncompleteResource,
                    VisualAnomalySeverity.Warning,
                    0, 0, width, height,
                    PixelCount: 0,
                    PixelRatio: 0.0,
                    Description: string.Join(" | ", incompleteDescriptions.Take(6)),
                    Attributions: Array.Empty<VisualDivergenceAttribution>()));
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<int>.Shared.Return(labels);
            ArrayPool<byte>.Shared.Return(mask);
        }

        bool hasCritical = false;
        for (int i = 0; i < regions.Count; i++)
        {
            if (regions[i].Severity == VisualAnomalySeverity.Critical)
            {
                hasCritical = true;
                failureReasons.Add($"[{regions[i].Kind}] ({regions[i].X},{regions[i].Y} {regions[i].Width}x{regions[i].Height}): {regions[i].Description}");
            }
        }

        return new VisualAnomalyReport(
            Width: width,
            Height: height,
            UnexpectedBlackPixelCount: blackPixels,
            UnexpectedSaturationPixelCount: satPixels,
            NanChannelCount: nanChannels,
            InfinityChannelCount: infChannels,
            MissingGeometryPixelCount: missingGeoPixels,
            SubstitutedMaterialPixelCount: substitutedMatPixels,
            IncompleteResourceCount: incompleteResources,
            HasCriticalAnomalies: hasCritical,
            Regions: regions,
            FailureReasons: failureReasons);
    }

    private static void AccumulateNonFinite(
        double value,
        ref int nanCount,
        ref int infCount,
        ref bool pixelHasNan,
        ref bool pixelHasInf)
    {
        if (double.IsNaN(value))
        {
            nanCount++;
            pixelHasNan = true;
        }
        else if (double.IsInfinity(value))
        {
            infCount++;
            pixelHasInf = true;
        }
    }

    private static void ReadHdrChannels(VisualHdrBuffer buffer, int offset, out double r, out double g, out double b, out double a)
    {
        if (buffer.Rgba32 != null)
        {
            var src = buffer.Rgba32;
            r = src[offset];
            g = src[offset + 1];
            b = src[offset + 2];
            a = src[offset + 3];
        }
        else
        {
            var src = buffer.Rgba16!;
            r = (double)src[offset];
            g = (double)src[offset + 1];
            b = (double)src[offset + 2];
            a = (double)src[offset + 3];
        }
    }

    private static void CollectMaskRegions(
        byte[] mask,
        int[] labels,
        int[] queue,
        int width,
        int height,
        int totalPixels,
        VisualAnomalyKind kind,
        VisualAnomalySeverity severity,
        int minRegionPixels,
        int[]? objectIds,
        int[]? materialIds,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByItem,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByMat,
        List<VisualAnomalyRegion> output,
        Func<int, double, string> describe)
    {
        Array.Clear(labels, 0, totalPixels);
        int nextLabel = 1;

        for (int start = 0; start < totalPixels; start++)
        {
            if (mask[start] == 0 || labels[start] != 0)
            {
                continue;
            }

            int label = nextLabel++;
            int head = 0;
            int tail = 0;
            labels[start] = label;
            queue[tail++] = start;

            int minX = start % width;
            int maxX = minX;
            int minY = start / width;
            int maxY = minY;
            var attrCounts = (objectIds != null || materialIds != null)
                ? new Dictionary<(int ObjId, int MatId), int>()
                : null;

            while (head < tail)
            {
                int cur = queue[head++];
                int cx = cur % width;
                int cy = cur / width;
                if (cx < minX) minX = cx;
                if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy;
                if (cy > maxY) maxY = cy;

                if (attrCounts != null)
                {
                    int oid = objectIds != null ? objectIds[cur] : 0;
                    int mid = materialIds != null ? materialIds[cur] : 0;
                    if (oid != 0 || mid != 0)
                    {
                        var key = (oid, mid);
                        attrCounts.TryGetValue(key, out int prev);
                        attrCounts[key] = prev + 1;
                    }
                }

                if (cx > 0)
                {
                    int n = cur - 1;
                    if (mask[n] != 0 && labels[n] == 0) { labels[n] = label; queue[tail++] = n; }
                }
                if (cx + 1 < width)
                {
                    int n = cur + 1;
                    if (mask[n] != 0 && labels[n] == 0) { labels[n] = label; queue[tail++] = n; }
                }
                if (cy > 0)
                {
                    int n = cur - width;
                    if (mask[n] != 0 && labels[n] == 0) { labels[n] = label; queue[tail++] = n; }
                }
                if (cy + 1 < height)
                {
                    int n = cur + width;
                    if (mask[n] != 0 && labels[n] == 0) { labels[n] = label; queue[tail++] = n; }
                }
            }

            if (tail < minRegionPixels)
            {
                continue;
            }

            double ratio = (double)tail / totalPixels;
            var attributions = BuildRegionAttributions(attrCounts, tail, drawByItem, drawByMat);
            output.Add(new VisualAnomalyRegion(
                Kind: kind,
                Severity: severity,
                X: minX,
                Y: minY,
                Width: maxX - minX + 1,
                Height: maxY - minY + 1,
                PixelCount: tail,
                PixelRatio: ratio,
                Description: describe(tail, ratio),
                Attributions: attributions));
        }
    }

    private static IReadOnlyList<VisualDivergenceAttribution> BuildRegionAttributions(
        Dictionary<(int ObjId, int MatId), int>? counts,
        int regionPixels,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByItem,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByMat)
    {
        if (counts == null || counts.Count == 0)
        {
            return Array.Empty<VisualDivergenceAttribution>();
        }

        return counts
            .OrderByDescending(static kv => kv.Value)
            .Select(kv =>
            {
                Scene3DDrawAttribution? draw = null;
                if (drawByItem != null && Scene3DDiagnosticIdCodec.TryDecodeObjectItemIndex(kv.Key.ObjId, out int itemIdx))
                {
                    drawByItem.TryGetValue(itemIdx, out draw);
                }
                if (draw == null && drawByMat != null && Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(kv.Key.MatId, out int matKey))
                {
                    drawByMat.TryGetValue(matKey, out draw);
                }
                return new VisualDivergenceAttribution(
                    DivergentPixelCount: kv.Value,
                    ShareOfRegionDivergentPixels: regionPixels > 0 ? (double)kv.Value / regionPixels : 0.0,
                    ObjectId: kv.Key.ObjId,
                    MaterialId: kv.Key.MatId,
                    Draw: draw);
            })
            .ToArray();
    }

    private static IReadOnlyList<VisualDivergenceAttribution> BuildSummaryFallbackAttributions(
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByItem,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawByMat)
    {
        var list = new List<VisualDivergenceAttribution>();
        if (drawByItem != null)
        {
            foreach (var attr in drawByItem.Values)
            {
                if (attr.IsFallbackPbr || attr.ExecutionMode is ShaderExecutionMode.UnsupportedFallback or ShaderExecutionMode.ApproximateInterpretation)
                {
                    list.Add(new VisualDivergenceAttribution(0, 0.0, (int)Scene3DDiagnosticIdCodec.EncodeObjectId(attr.ItemIndex), (int)Scene3DDiagnosticIdCodec.EncodeMaterialId(attr.MaterialKey), attr));
                }
            }
        }
        else if (drawByMat != null)
        {
            foreach (var attr in drawByMat.Values)
            {
                if (attr.IsFallbackPbr || attr.ExecutionMode is ShaderExecutionMode.UnsupportedFallback or ShaderExecutionMode.ApproximateInterpretation)
                {
                    list.Add(new VisualDivergenceAttribution(0, 0.0, 0, (int)Scene3DDiagnosticIdCodec.EncodeMaterialId(attr.MaterialKey), attr));
                }
            }
        }
        return list;
    }
}
