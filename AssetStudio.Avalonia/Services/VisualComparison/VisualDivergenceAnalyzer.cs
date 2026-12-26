#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public sealed record Scene3DTextureBindingAttribution(
    string SlotName,
    string TextureName,
    long TexturePathId,
    string? AssetCacheKey);

public sealed record Scene3DDrawAttribution(
    int ItemIndex,
    string GameObjectName,
    long GameObjectPathId,
    string HierarchyPath,
    string SourceFileName,
    int MaterialKey,
    string MaterialName,
    long MaterialPathId,
    string MaterialSourceFileName,
    bool IsFallbackPbr,
    IReadOnlyList<Scene3DTextureBindingAttribution> Textures,
    string ShaderName,
    long ShaderPathId,
    string RenderPipeline,
    string VariantKey,
    IReadOnlyList<string> Keywords,
    IReadOnlyList<string> Defines,
    string PassName,
    int PassIndex,
    string LightMode,
    int RenderQueue,
    ShaderExecutionMode ExecutionMode = ShaderExecutionMode.OriginalNative,
    string SourceIrFormat = "",
    string TargetBackend = "",
    string FallbackReason = "",
    IReadOnlyList<ShaderVariantIncompatibility>? Incompatibilities = null);

public enum VisualDivergenceChannel
{
    Color,
    Luminance,
    Alpha,
    Normal,
    Depth,
    GeometryCoverage,
    HdrLuminance,
    HdrHighlight
}

public sealed record VisualDivergenceAttribution(
    int DivergentPixelCount,
    double ShareOfRegionDivergentPixels,
    int ObjectId,
    int MaterialId,
    Scene3DDrawAttribution? Draw);

public sealed record VisualDivergentRegion(
    int RegionIndex,
    int X,
    int Y,
    int Width,
    int Height,
    int DivergentPixelCount,
    double RegionDivergenceRatio,
    double MeanError,
    double MaxError,
    double SeverityScore,
    VisualDivergenceChannel DominantChannel,
    IReadOnlyList<VisualDivergenceAttribution> Attributions);

public sealed record VisualDivergenceDetectionOptions(
    double ColorErrorThreshold = 16.0,
    double LuminanceErrorThreshold = 14.0,
    double AlphaErrorThreshold = 12.0,
    double NormalErrorDegreesThreshold = 12.0,
    double DepthErrorThreshold = 0.02,
    int MinRegionPixels = 16,
    int MergeGapPixels = 4);

public sealed record VisualHdrDivergenceDetectionOptions(
    double LogLuminanceStopsThreshold = 0.5,
    double LinearRgbErrorThreshold = 0.1,
    double HighlightDeltaThreshold = 0.25,
    double AlphaErrorThreshold = 0.05,
    double HighlightValueThreshold = 1.0,
    int MinRegionPixels = 16,
    int MergeGapPixels = 4);

public sealed record VisualDivergenceAnalysisReport(
    int Width,
    int Height,
    int TotalDivergentPixels,
    double DivergentPixelRatio,
    IReadOnlyList<VisualDivergentRegion> Regions,
    IReadOnlyList<VisualDivergenceAttribution> TopCulprits);

public static class VisualDivergenceAnalyzer
{
    private const double Bt709R = 0.2126;
    private const double Bt709G = 0.7152;
    private const double Bt709B = 0.0722;
    private const double MinCoverageMismatchScore = 2.0;
    private const double LogLuminanceFloor = 1e-6;
    private const int ChannelCount = 8;

    public static VisualDivergenceAnalysisReport Analyze(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        VisualImageBuffer? referenceNormals = null,
        VisualImageBuffer? actualNormals = null,
        float[]? referenceDepth = null,
        float[]? actualDepth = null,
        int[]? objectIdBuffer = null,
        int[]? materialIdBuffer = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey = null,
        VisualDivergenceDetectionOptions? options = null,
        float depthFarThreshold = 0.9999f)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        if (reference.Width != actual.Width || reference.Height != actual.Height)
        {
            throw new ArgumentException(
                $"Image dimensions do not match: reference is {reference.Width}x{reference.Height}, actual is {actual.Width}x{actual.Height}.");
        }

        int width = reference.Width;
        int height = reference.Height;
        int totalPixels = checked(width * height);

        bool hasNormals = referenceNormals != null || actualNormals != null;
        if (hasNormals)
        {
            if (referenceNormals == null || actualNormals == null)
            {
                throw new ArgumentException("Both referenceNormals and actualNormals must be supplied together.");
            }
            if (referenceNormals.Width != width || referenceNormals.Height != height
                || actualNormals.Width != width || actualNormals.Height != height)
            {
                throw new ArgumentException("Normal buffer dimensions must match the color image dimensions.");
            }
        }

        bool hasDepth = referenceDepth != null || actualDepth != null;
        if (hasDepth)
        {
            if (referenceDepth == null || actualDepth == null)
            {
                throw new ArgumentException("Both referenceDepth and actualDepth must be supplied together.");
            }
            if (referenceDepth.Length != totalPixels || actualDepth.Length != totalPixels)
            {
                throw new ArgumentException($"Depth buffer length must equal {totalPixels} for {width}x{height}.");
            }
        }

        if (objectIdBuffer != null && objectIdBuffer.Length != totalPixels)
        {
            throw new ArgumentException(
                $"Object ID buffer length {objectIdBuffer.Length} does not match expected length {totalPixels}.",
                nameof(objectIdBuffer));
        }
        if (materialIdBuffer != null && materialIdBuffer.Length != totalPixels)
        {
            throw new ArgumentException(
                $"Material ID buffer length {materialIdBuffer.Length} does not match expected length {totalPixels}.",
                nameof(materialIdBuffer));
        }
        if (!float.IsFinite(depthFarThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(depthFarThreshold), depthFarThreshold, "Depth far threshold must be finite.");
        }

        var opts = options ?? new VisualDivergenceDetectionOptions();
        ValidateOptions(opts);

        float[] pixelError = ArrayPool<float>.Shared.Rent(totalPixels);
        byte[] pixelChannel = ArrayPool<byte>.Shared.Rent(totalPixels);
        int[] labels = ArrayPool<int>.Shared.Rent(totalPixels);
        int[] queue = ArrayPool<int>.Shared.Rent(totalPixels);
        int[]? labelToRegion = null;

        try
        {
            Array.Clear(labels, 0, totalPixels);

            int totalDivergentPixels = ComputePerPixelDivergence(
                reference,
                actual,
                referenceNormals,
                actualNormals,
                referenceDepth,
                actualDepth,
                opts,
                depthFarThreshold,
                totalPixels,
                pixelError,
                pixelChannel);

            if (totalDivergentPixels == 0)
            {
                return new VisualDivergenceAnalysisReport(
                    width,
                    height,
                    0,
                    0.0,
                    Array.Empty<VisualDivergentRegion>(),
                    Array.Empty<VisualDivergenceAttribution>());
            }

            return BuildReportFromDivergenceFields(
                width,
                height,
                totalPixels,
                totalDivergentPixels,
                pixelError,
                pixelChannel,
                labels,
                queue,
                opts.MinRegionPixels,
                opts.MergeGapPixels,
                objectIdBuffer,
                materialIdBuffer,
                drawAttributionsByItemIndex,
                drawAttributionsByMaterialKey);
        }
        finally
        {
            if (labelToRegion != null)
            {
                ArrayPool<int>.Shared.Return(labelToRegion);
            }
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<int>.Shared.Return(labels);
            ArrayPool<byte>.Shared.Return(pixelChannel);
            ArrayPool<float>.Shared.Return(pixelError);
        }
    }

    public static VisualDivergenceAnalysisReport AnalyzeHdrRegions(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        int[]? objectIdBuffer = null,
        int[]? materialIdBuffer = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex = null,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey = null,
        VisualHdrDivergenceDetectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(actual);
        if (reference.Width != actual.Width || reference.Height != actual.Height)
        {
            throw new ArgumentException(
                $"HDR image dimensions do not match: reference is {reference.Width}x{reference.Height}, actual is {actual.Width}x{actual.Height}.");
        }

        int width = reference.Width;
        int height = reference.Height;
        int totalPixels = checked(width * height);

        if (objectIdBuffer != null && objectIdBuffer.Length != totalPixels)
        {
            throw new ArgumentException(
                $"Object ID buffer length {objectIdBuffer.Length} does not match expected length {totalPixels}.",
                nameof(objectIdBuffer));
        }
        if (materialIdBuffer != null && materialIdBuffer.Length != totalPixels)
        {
            throw new ArgumentException(
                $"Material ID buffer length {materialIdBuffer.Length} does not match expected length {totalPixels}.",
                nameof(materialIdBuffer));
        }

        var opts = options ?? new VisualHdrDivergenceDetectionOptions();
        ValidateHdrOptions(opts);

        float[] pixelError = ArrayPool<float>.Shared.Rent(totalPixels);
        byte[] pixelChannel = ArrayPool<byte>.Shared.Rent(totalPixels);
        int[] labels = ArrayPool<int>.Shared.Rent(totalPixels);
        int[] queue = ArrayPool<int>.Shared.Rent(totalPixels);

        try
        {
            Array.Clear(labels, 0, totalPixels);

            int totalDivergentPixels = ComputePerPixelHdrDivergence(
                reference,
                actual,
                opts,
                totalPixels,
                pixelError,
                pixelChannel);

            if (totalDivergentPixels == 0)
            {
                return new VisualDivergenceAnalysisReport(
                    width,
                    height,
                    0,
                    0.0,
                    Array.Empty<VisualDivergentRegion>(),
                    Array.Empty<VisualDivergenceAttribution>());
            }

            return BuildReportFromDivergenceFields(
                width,
                height,
                totalPixels,
                totalDivergentPixels,
                pixelError,
                pixelChannel,
                labels,
                queue,
                opts.MinRegionPixels,
                opts.MergeGapPixels,
                objectIdBuffer,
                materialIdBuffer,
                drawAttributionsByItemIndex,
                drawAttributionsByMaterialKey);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<int>.Shared.Return(labels);
            ArrayPool<byte>.Shared.Return(pixelChannel);
            ArrayPool<float>.Shared.Return(pixelError);
        }
    }

    private static VisualDivergenceAnalysisReport BuildReportFromDivergenceFields(
        int width,
        int height,
        int totalPixels,
        int totalDivergentPixels,
        float[] pixelError,
        byte[] pixelChannel,
        int[] labels,
        int[] queue,
        int minRegionPixels,
        int mergeGapPixels,
        int[]? objectIdBuffer,
        int[]? materialIdBuffer,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey)
    {
        int[]? labelToRegion = null;
        try
        {
            var components = new List<ComponentStats>();
            int nextLabel = 1;
            Span<long> channelCounts = stackalloc long[ChannelCount];

            for (int startPixel = 0; startPixel < totalPixels; startPixel++)
            {
                if (pixelError[startPixel] <= 0f || labels[startPixel] != 0)
                {
                    continue;
                }

                int componentLabel = nextLabel++;
                int startX = startPixel % width;
                int startY = startPixel / width;
                int minX = startX;
                int maxX = startX;
                int minY = startY;
                int maxY = startY;
                int count = 0;
                double sumError = 0.0;
                double maxError = 0.0;
                channelCounts.Clear();

                int head = 0;
                int tail = 0;
                labels[startPixel] = componentLabel;
                queue[tail++] = startPixel;

                while (head < tail)
                {
                    int current = queue[head++];
                    int cx = current % width;
                    int cy = current / width;
                    float err = pixelError[current];
                    count++;
                    sumError += err;
                    if (err > maxError)
                    {
                        maxError = err;
                    }
                    channelCounts[pixelChannel[current]]++;

                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    int nyStart = cy > 0 ? cy - 1 : 0;
                    int nyEnd = cy + 1 < height ? cy + 1 : height - 1;
                    int nxStart = cx > 0 ? cx - 1 : 0;
                    int nxEnd = cx + 1 < width ? cx + 1 : width - 1;

                    for (int ny = nyStart; ny <= nyEnd; ny++)
                    {
                        int rowOffset = ny * width;
                        for (int nx = nxStart; nx <= nxEnd; nx++)
                        {
                            int neighbor = rowOffset + nx;
                            if (pixelError[neighbor] > 0f && labels[neighbor] == 0)
                            {
                                labels[neighbor] = componentLabel;
                                queue[tail++] = neighbor;
                            }
                        }
                    }
                }

                if (count >= minRegionPixels)
                {
                    components.Add(new ComponentStats(
                        componentLabel,
                        minX,
                        minY,
                        maxX,
                        maxY,
                        count,
                        sumError,
                        maxError,
                        channelCounts[0],
                        channelCounts[1],
                        channelCounts[2],
                        channelCounts[3],
                        channelCounts[4],
                        channelCounts[5],
                        channelCounts[6],
                        channelCounts[7]));
                }
            }

            if (components.Count == 0)
            {
                return new VisualDivergenceAnalysisReport(
                    width,
                    height,
                    totalDivergentPixels,
                    (double)totalDivergentPixels / totalPixels,
                    Array.Empty<VisualDivergentRegion>(),
                    Array.Empty<VisualDivergenceAttribution>());
            }

            var mergedGroups = MergeNearbyComponents(components, mergeGapPixels);
            mergedGroups.Sort(CompareMergedGroupsBySeverity);

            labelToRegion = ArrayPool<int>.Shared.Rent(nextLabel);
            Array.Fill(labelToRegion, -1, 0, nextLabel);
            for (int r = 0; r < mergedGroups.Count; r++)
            {
                var groupLabels = mergedGroups[r].ComponentLabels;
                for (int i = 0; i < groupLabels.Count; i++)
                {
                    labelToRegion[groupLabels[i]] = r;
                }
            }

            bool hasAttributionIds = objectIdBuffer != null || materialIdBuffer != null;
            List<Dictionary<AttributionKey, int>>? regionAttrMaps = null;
            Dictionary<AttributionKey, int>? globalAttrMap = null;
            int totalRegionDivergentPixels = 0;

            for (int r = 0; r < mergedGroups.Count; r++)
            {
                totalRegionDivergentPixels += mergedGroups[r].DivergentPixelCount;
            }

            if (hasAttributionIds)
            {
                regionAttrMaps = new List<Dictionary<AttributionKey, int>>(mergedGroups.Count);
                for (int r = 0; r < mergedGroups.Count; r++)
                {
                    regionAttrMaps.Add(new Dictionary<AttributionKey, int>());
                }
                globalAttrMap = new Dictionary<AttributionKey, int>();

                for (int p = 0; p < totalPixels; p++)
                {
                    int label = labels[p];
                    if (label == 0)
                    {
                        continue;
                    }
                    int regionIdx = labelToRegion[label];
                    if (regionIdx < 0)
                    {
                        continue;
                    }

                    int objectId = objectIdBuffer != null ? objectIdBuffer[p] : 0;
                    int materialId = materialIdBuffer != null ? materialIdBuffer[p] : 0;
                    var key = new AttributionKey(objectId, materialId);

                    var regionMap = regionAttrMaps[regionIdx];
                    regionMap[key] = regionMap.TryGetValue(key, out int rc) ? rc + 1 : 1;
                    globalAttrMap[key] = globalAttrMap.TryGetValue(key, out int gc) ? gc + 1 : 1;
                }
            }

            var regions = new List<VisualDivergentRegion>(mergedGroups.Count);
            for (int r = 0; r < mergedGroups.Count; r++)
            {
                var g = mergedGroups[r];
                int regionWidth = g.MaxX - g.MinX + 1;
                int regionHeight = g.MaxY - g.MinY + 1;
                double regionArea = (double)regionWidth * regionHeight;
                double meanError = g.SumError / g.DivergentPixelCount;
                double severity = g.DivergentPixelCount * meanError;

                var attributions = regionAttrMaps == null
                    ? (IReadOnlyList<VisualDivergenceAttribution>)Array.Empty<VisualDivergenceAttribution>()
                    : BuildRankedAttributions(
                        regionAttrMaps[r],
                        g.DivergentPixelCount,
                        drawAttributionsByItemIndex,
                        drawAttributionsByMaterialKey);

                regions.Add(new VisualDivergentRegion(
                    RegionIndex: r,
                    X: g.MinX,
                    Y: g.MinY,
                    Width: regionWidth,
                    Height: regionHeight,
                    DivergentPixelCount: g.DivergentPixelCount,
                    RegionDivergenceRatio: g.DivergentPixelCount / regionArea,
                    MeanError: meanError,
                    MaxError: g.MaxError,
                    SeverityScore: severity,
                    DominantChannel: g.GetDominantChannel(),
                    Attributions: attributions));
            }

            var topCulprits = globalAttrMap == null
                ? (IReadOnlyList<VisualDivergenceAttribution>)Array.Empty<VisualDivergenceAttribution>()
                : BuildRankedAttributions(
                    globalAttrMap,
                    totalRegionDivergentPixels,
                    drawAttributionsByItemIndex,
                    drawAttributionsByMaterialKey);

            return new VisualDivergenceAnalysisReport(
                Width: width,
                Height: height,
                TotalDivergentPixels: totalDivergentPixels,
                DivergentPixelRatio: (double)totalDivergentPixels / totalPixels,
                Regions: regions,
                TopCulprits: topCulprits);
        }
        finally
        {
            if (labelToRegion != null)
            {
                ArrayPool<int>.Shared.Return(labelToRegion);
            }
        }
    }

    private static int ComputePerPixelHdrDivergence(
        VisualHdrBuffer reference,
        VisualHdrBuffer actual,
        VisualHdrDivergenceDetectionOptions opts,
        int totalPixels,
        float[] pixelError,
        byte[] pixelChannel)
    {
        double invLogThresh = 1.0 / opts.LogLuminanceStopsThreshold;
        double invRgbThresh = 1.0 / opts.LinearRgbErrorThreshold;
        double invHiThresh = 1.0 / opts.HighlightDeltaThreshold;
        double invAlphaThresh = 1.0 / opts.AlphaErrorThreshold;
        double hiValueThresh = opts.HighlightValueThreshold;

        int divergentCount = 0;
        for (int p = 0; p < totalPixels; p++)
        {
            int idx = p * 4;
            VisualImageMetrics.ReadHdrPixel(reference, idx, out double rr, out double rg, out double rb, out double ra);
            VisualImageMetrics.ReadHdrPixel(actual, idx, out double ar, out double ag, out double ab, out double aa);

            bool nonFiniteMismatch = VisualImageMetrics.IsNonFiniteMismatch(rr, ar)
                || VisualImageMetrics.IsNonFiniteMismatch(rg, ag)
                || VisualImageMetrics.IsNonFiniteMismatch(rb, ab)
                || VisualImageMetrics.IsNonFiniteMismatch(ra, aa);

            if (nonFiniteMismatch)
            {
                pixelError[p] = (float)MinCoverageMismatchScore;
                pixelChannel[p] = (byte)VisualDivergenceChannel.HdrHighlight;
                divergentCount++;
                continue;
            }

            double bestNorm = 0.0;
            VisualDivergenceChannel dominant = VisualDivergenceChannel.Color;

            bool refRgbFinite = double.IsFinite(rr) && double.IsFinite(rg) && double.IsFinite(rb);
            bool actRgbFinite = double.IsFinite(ar) && double.IsFinite(ag) && double.IsFinite(ab);
            if (refRgbFinite && actRgbFinite)
            {
                double maxRgbDiff = Math.Max(Math.Abs(rr - ar), Math.Max(Math.Abs(rg - ag), Math.Abs(rb - ab)));
                double refPeak = Math.Max(rr, Math.Max(rg, rb));
                double actPeak = Math.Max(ar, Math.Max(ag, ab));
                bool refHi = refPeak > hiValueThresh;
                bool actHi = actPeak > hiValueThresh;

                if (refHi || actHi)
                {
                    double hiNorm = maxRgbDiff * invHiThresh;
                    if (refHi != actHi)
                    {
                        hiNorm = Math.Max(hiNorm, MinCoverageMismatchScore);
                    }
                    if (hiNorm >= 1.0 && hiNorm > bestNorm)
                    {
                        bestNorm = hiNorm;
                        dominant = VisualDivergenceChannel.HdrHighlight;
                    }
                }

                double lumRef = Bt709R * rr + Bt709G * rg + Bt709B * rb;
                double lumAct = Bt709R * ar + Bt709G * ag + Bt709B * ab;
                double logDiff = Math.Abs(Math.Log2(Math.Max(lumAct, LogLuminanceFloor)) - Math.Log2(Math.Max(lumRef, LogLuminanceFloor)));
                double logNorm = logDiff * invLogThresh;
                if (logNorm >= 1.0 && logNorm > bestNorm)
                {
                    bestNorm = logNorm;
                    dominant = VisualDivergenceChannel.HdrLuminance;
                }

                if (!(refHi || actHi))
                {
                    double rgbNorm = maxRgbDiff * invRgbThresh;
                    if (rgbNorm >= 1.0 && rgbNorm > bestNorm)
                    {
                        bestNorm = rgbNorm;
                        dominant = VisualDivergenceChannel.Color;
                    }
                }
            }

            if (double.IsFinite(ra) && double.IsFinite(aa))
            {
                double alphaNorm = Math.Abs(ra - aa) * invAlphaThresh;
                if (alphaNorm >= 1.0 && alphaNorm > bestNorm)
                {
                    bestNorm = alphaNorm;
                    dominant = VisualDivergenceChannel.Alpha;
                }
            }

            if (bestNorm >= 1.0)
            {
                pixelError[p] = (float)bestNorm;
                pixelChannel[p] = (byte)dominant;
                divergentCount++;
            }
            else
            {
                pixelError[p] = 0f;
                pixelChannel[p] = 0;
            }
        }

        return divergentCount;
    }

    private static void ValidateHdrOptions(VisualHdrDivergenceDetectionOptions options)
    {
        ValidatePositiveThreshold(options.LogLuminanceStopsThreshold, nameof(options.LogLuminanceStopsThreshold));
        ValidatePositiveThreshold(options.LinearRgbErrorThreshold, nameof(options.LinearRgbErrorThreshold));
        ValidatePositiveThreshold(options.HighlightDeltaThreshold, nameof(options.HighlightDeltaThreshold));
        ValidatePositiveThreshold(options.AlphaErrorThreshold, nameof(options.AlphaErrorThreshold));
        if (!double.IsFinite(options.HighlightValueThreshold) || options.HighlightValueThreshold < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.HighlightValueThreshold,
                "HighlightValueThreshold must be finite and non-negative.");
        }
        if (options.MinRegionPixels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinRegionPixels, "MinRegionPixels must be at least 1.");
        }
        if (options.MergeGapPixels < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MergeGapPixels, "MergeGapPixels must be non-negative.");
        }
    }

    private static int ComputePerPixelDivergence(
        VisualImageBuffer reference,
        VisualImageBuffer actual,
        VisualImageBuffer? referenceNormals,
        VisualImageBuffer? actualNormals,
        float[]? referenceDepth,
        float[]? actualDepth,
        VisualDivergenceDetectionOptions opts,
        float depthFarThreshold,
        int totalPixels,
        float[] pixelError,
        byte[] pixelChannel)
    {
        var refPx = reference.Rgba8;
        var actPx = actual.Rgba8;
        var refNormPx = referenceNormals?.Rgba8;
        var actNormPx = actualNormals?.Rgba8;
        bool hasNormals = refNormPx != null && actNormPx != null;
        bool hasDepth = referenceDepth != null && actualDepth != null;

        double invColorThresh = 1.0 / opts.ColorErrorThreshold;
        double invLumThresh = 1.0 / opts.LuminanceErrorThreshold;
        double invAlphaThresh = 1.0 / opts.AlphaErrorThreshold;
        double invNormalThresh = 1.0 / opts.NormalErrorDegreesThreshold;
        double invDepthThresh = 1.0 / opts.DepthErrorThreshold;

        int divergentCount = 0;
        for (int p = 0; p < totalPixels; p++)
        {
            int idx = p * 4;
            int dr = Math.Abs(refPx[idx] - actPx[idx]);
            int dg = Math.Abs(refPx[idx + 1] - actPx[idx + 1]);
            int db = Math.Abs(refPx[idx + 2] - actPx[idx + 2]);
            int da = Math.Abs(refPx[idx + 3] - actPx[idx + 3]);

            double bestNorm = 0.0;
            VisualDivergenceChannel dominant = VisualDivergenceChannel.Color;

            double colorNorm = Math.Max(dr, Math.Max(dg, db)) * invColorThresh;
            if (colorNorm >= 1.0 && colorNorm > bestNorm)
            {
                bestNorm = colorNorm;
                dominant = VisualDivergenceChannel.Color;
            }

            double lumRef = Bt709R * refPx[idx] + Bt709G * refPx[idx + 1] + Bt709B * refPx[idx + 2];
            double lumAct = Bt709R * actPx[idx] + Bt709G * actPx[idx + 1] + Bt709B * actPx[idx + 2];
            double lumNorm = Math.Abs(lumAct - lumRef) * invLumThresh;
            if (lumNorm >= 1.0 && lumNorm > bestNorm)
            {
                bestNorm = lumNorm;
                dominant = VisualDivergenceChannel.Luminance;
            }

            double alphaNorm = da * invAlphaThresh;
            if (alphaNorm >= 1.0 && alphaNorm > bestNorm)
            {
                bestNorm = alphaNorm;
                dominant = VisualDivergenceChannel.Alpha;
            }

            if (hasNormals)
            {
                bool refValid = VisualImageMetrics.TryDecodeRgba8Normal(refNormPx!, idx, out double rx, out double ry, out double rz);
                bool actValid = VisualImageMetrics.TryDecodeRgba8Normal(actNormPx!, idx, out double ax, out double ay, out double az);
                if (refValid && actValid)
                {
                    double angleDeg = VisualImageMetrics.ComputeNormalAngleDegrees(rx, ry, rz, ax, ay, az);
                    double normalNorm = angleDeg * invNormalThresh;
                    if (normalNorm >= 1.0 && normalNorm > bestNorm)
                    {
                        bestNorm = normalNorm;
                        dominant = VisualDivergenceChannel.Normal;
                    }
                }
                else if (refValid != actValid && !hasDepth)
                {
                    bestNorm = Math.Max(bestNorm, MinCoverageMismatchScore);
                    dominant = VisualDivergenceChannel.GeometryCoverage;
                }
            }

            if (hasDepth)
            {
                float dRef = referenceDepth![p];
                float dAct = actualDepth![p];
                bool refCovered = VisualImageMetrics.IsValidDepthSample(dRef, depthFarThreshold);
                bool actCovered = VisualImageMetrics.IsValidDepthSample(dAct, depthFarThreshold);
                if (refCovered && actCovered)
                {
                    double depthNorm = Math.Abs((double)dAct - dRef) * invDepthThresh;
                    if (depthNorm >= 1.0 && depthNorm > bestNorm)
                    {
                        bestNorm = depthNorm;
                        dominant = VisualDivergenceChannel.Depth;
                    }
                }
                else if (refCovered != actCovered)
                {
                    bestNorm = Math.Max(bestNorm, MinCoverageMismatchScore);
                    dominant = VisualDivergenceChannel.GeometryCoverage;
                }
            }

            if (bestNorm >= 1.0)
            {
                pixelError[p] = (float)bestNorm;
                pixelChannel[p] = (byte)dominant;
                divergentCount++;
            }
            else
            {
                pixelError[p] = 0f;
                pixelChannel[p] = 0;
            }
        }

        return divergentCount;
    }

    private static List<MergedGroup> MergeNearbyComponents(List<ComponentStats> components, int mergeGapPixels)
    {
        var groups = new List<MergedGroup>(components.Count);
        for (int i = 0; i < components.Count; i++)
        {
            groups.Add(new MergedGroup(components[i]));
        }

        long pad = (long)mergeGapPixels + 1L;
        bool mergedAny;
        do
        {
            mergedAny = false;
            groups.Sort(static (a, b) =>
            {
                int cmp = a.MinX.CompareTo(b.MinX);
                return cmp != 0 ? cmp : a.MinY.CompareTo(b.MinY);
            });

            for (int i = 0; i < groups.Count; i++)
            {
                var a = groups[i];
                if (a.Removed)
                {
                    continue;
                }

                for (int j = i + 1; j < groups.Count; j++)
                {
                    var b = groups[j];
                    if (b.Removed)
                    {
                        continue;
                    }

                    if ((long)b.MinX > (long)a.MaxX + pad)
                    {
                        break;
                    }

                    if ((long)a.MinY <= (long)b.MaxY + pad && (long)a.MaxY + pad >= (long)b.MinY)
                    {
                        a.MergeFrom(b);
                        b.Removed = true;
                        mergedAny = true;
                    }
                }
            }

            if (mergedAny)
            {
                int write = 0;
                for (int i = 0; i < groups.Count; i++)
                {
                    if (!groups[i].Removed)
                    {
                        groups[write++] = groups[i];
                    }
                }
                groups.RemoveRange(write, groups.Count - write);
            }
        }
        while (mergedAny);

        return groups;
    }

    private static IReadOnlyList<VisualDivergenceAttribution> BuildRankedAttributions(
        Dictionary<AttributionKey, int> counts,
        int denominatorPixels,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByItemIndex,
        IReadOnlyDictionary<int, Scene3DDrawAttribution>? drawAttributionsByMaterialKey)
    {
        if (counts.Count == 0)
        {
            return Array.Empty<VisualDivergenceAttribution>();
        }

        double invDenom = denominatorPixels > 0 ? 1.0 / denominatorPixels : 0.0;
        var list = new List<VisualDivergenceAttribution>(counts.Count);
        foreach (var (key, pixelCount) in counts)
        {
            Scene3DDrawAttribution? draw = null;
            if (Scene3DDiagnosticIdCodec.TryDecodeObjectItemIndex(key.ObjectId, out int itemIndex)
                && drawAttributionsByItemIndex != null
                && drawAttributionsByItemIndex.TryGetValue(itemIndex, out var byItem))
            {
                draw = byItem;
            }
            else if (Scene3DDiagnosticIdCodec.TryDecodeMaterialKey(key.MaterialId, out int materialKey)
                && drawAttributionsByMaterialKey != null
                && drawAttributionsByMaterialKey.TryGetValue(materialKey, out var byMaterial))
            {
                draw = byMaterial;
            }

            list.Add(new VisualDivergenceAttribution(
                DivergentPixelCount: pixelCount,
                ShareOfRegionDivergentPixels: pixelCount * invDenom,
                ObjectId: key.ObjectId,
                MaterialId: key.MaterialId,
                Draw: draw));
        }

        list.Sort(static (a, b) =>
        {
            int cmp = b.DivergentPixelCount.CompareTo(a.DivergentPixelCount);
            if (cmp != 0) return cmp;
            cmp = a.ObjectId.CompareTo(b.ObjectId);
            if (cmp != 0) return cmp;
            return a.MaterialId.CompareTo(b.MaterialId);
        });
        return list;
    }

    private static int CompareMergedGroupsBySeverity(MergedGroup a, MergedGroup b)
    {
        double severityA = a.SumError;
        double severityB = b.SumError;
        int cmp = severityB.CompareTo(severityA);
        if (cmp != 0) return cmp;
        cmp = b.MaxError.CompareTo(a.MaxError);
        if (cmp != 0) return cmp;
        cmp = a.MinY.CompareTo(b.MinY);
        if (cmp != 0) return cmp;
        return a.MinX.CompareTo(b.MinX);
    }

    private static void ValidateOptions(VisualDivergenceDetectionOptions options)
    {
        ValidatePositiveThreshold(options.ColorErrorThreshold, nameof(options.ColorErrorThreshold));
        ValidatePositiveThreshold(options.LuminanceErrorThreshold, nameof(options.LuminanceErrorThreshold));
        ValidatePositiveThreshold(options.AlphaErrorThreshold, nameof(options.AlphaErrorThreshold));
        ValidatePositiveThreshold(options.NormalErrorDegreesThreshold, nameof(options.NormalErrorDegreesThreshold));
        ValidatePositiveThreshold(options.DepthErrorThreshold, nameof(options.DepthErrorThreshold));
        if (options.MinRegionPixels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinRegionPixels, "MinRegionPixels must be at least 1.");
        }
        if (options.MergeGapPixels < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MergeGapPixels, "MergeGapPixels must be non-negative.");
        }
    }

    private static void ValidatePositiveThreshold(double value, string name)
    {
        if (!double.IsFinite(value) || value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and positive.");
        }
    }

    private readonly record struct AttributionKey(int ObjectId, int MaterialId);

    private readonly record struct ComponentStats(
        int Label,
        int MinX,
        int MinY,
        int MaxX,
        int MaxY,
        int DivergentPixelCount,
        double SumError,
        double MaxError,
        long ColorCount,
        long LuminanceCount,
        long AlphaCount,
        long NormalCount,
        long DepthCount,
        long CoverageCount,
        long HdrLuminanceCount,
        long HdrHighlightCount);

    private sealed class MergedGroup
    {
        public MergedGroup(ComponentStats initial)
        {
            MinX = initial.MinX;
            MinY = initial.MinY;
            MaxX = initial.MaxX;
            MaxY = initial.MaxY;
            DivergentPixelCount = initial.DivergentPixelCount;
            SumError = initial.SumError;
            MaxError = initial.MaxError;
            ColorCount = initial.ColorCount;
            LuminanceCount = initial.LuminanceCount;
            AlphaCount = initial.AlphaCount;
            NormalCount = initial.NormalCount;
            DepthCount = initial.DepthCount;
            CoverageCount = initial.CoverageCount;
            HdrLuminanceCount = initial.HdrLuminanceCount;
            HdrHighlightCount = initial.HdrHighlightCount;
            ComponentLabels = new List<int> { initial.Label };
        }

        public int MinX { get; private set; }
        public int MinY { get; private set; }
        public int MaxX { get; private set; }
        public int MaxY { get; private set; }
        public int DivergentPixelCount { get; private set; }
        public double SumError { get; private set; }
        public double MaxError { get; private set; }
        public long ColorCount { get; private set; }
        public long LuminanceCount { get; private set; }
        public long AlphaCount { get; private set; }
        public long NormalCount { get; private set; }
        public long DepthCount { get; private set; }
        public long CoverageCount { get; private set; }
        public long HdrLuminanceCount { get; private set; }
        public long HdrHighlightCount { get; private set; }
        public List<int> ComponentLabels { get; }
        public bool Removed { get; set; }

        public void MergeFrom(MergedGroup other)
        {
            if (other.MinX < MinX) MinX = other.MinX;
            if (other.MinY < MinY) MinY = other.MinY;
            if (other.MaxX > MaxX) MaxX = other.MaxX;
            if (other.MaxY > MaxY) MaxY = other.MaxY;
            DivergentPixelCount += other.DivergentPixelCount;
            SumError += other.SumError;
            if (other.MaxError > MaxError) MaxError = other.MaxError;
            ColorCount += other.ColorCount;
            LuminanceCount += other.LuminanceCount;
            AlphaCount += other.AlphaCount;
            NormalCount += other.NormalCount;
            DepthCount += other.DepthCount;
            CoverageCount += other.CoverageCount;
            HdrLuminanceCount += other.HdrLuminanceCount;
            HdrHighlightCount += other.HdrHighlightCount;
            ComponentLabels.AddRange(other.ComponentLabels);
        }

        public VisualDivergenceChannel GetDominantChannel()
        {
            VisualDivergenceChannel best = VisualDivergenceChannel.Color;
            long bestCount = ColorCount;
            if (LuminanceCount > bestCount) { bestCount = LuminanceCount; best = VisualDivergenceChannel.Luminance; }
            if (AlphaCount > bestCount) { bestCount = AlphaCount; best = VisualDivergenceChannel.Alpha; }
            if (NormalCount > bestCount) { bestCount = NormalCount; best = VisualDivergenceChannel.Normal; }
            if (DepthCount > bestCount) { bestCount = DepthCount; best = VisualDivergenceChannel.Depth; }
            if (CoverageCount > bestCount) { bestCount = CoverageCount; best = VisualDivergenceChannel.GeometryCoverage; }
            if (HdrLuminanceCount > bestCount) { bestCount = HdrLuminanceCount; best = VisualDivergenceChannel.HdrLuminance; }
            if (HdrHighlightCount > bestCount) { best = VisualDivergenceChannel.HdrHighlight; }
            return best;
        }
    }
}
