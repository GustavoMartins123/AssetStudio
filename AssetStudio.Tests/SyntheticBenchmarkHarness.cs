#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.CLI;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Tests
{
    public sealed class SyntheticBenchmarkOptions
    {
        public int SerializedFileCount { get; init; } = 8;
        public int TextAssetsPerFile { get; init; } = 25;
        public int PayloadBytesPerTextAsset { get; init; } = 256;
        public int SyntheticMeshCount { get; init; } = 8;
        public int MeshGridSubdivisions { get; init; } = 16;
        public int WarmupIterations { get; init; } = 1;
        public int MeasuredIterations { get; init; } = 5;
        public bool IncludeBatchExport { get; init; } = true;
        public string? WorkingRootDirectory { get; init; }
    }

    public sealed class BenchmarkMetricStats
    {
        public string Name { get; init; } = string.Empty;
        public int Iterations { get; init; }
        public double MinMs { get; init; }
        public double MedianMs { get; init; }
        public double MeanMs { get; init; }
        public double P95Ms { get; init; }
        public double P99Ms { get; init; }
        public double MaxMs { get; init; }
        public double IqrMs { get; init; }
        public long? AllocatedBytesPerOperation { get; init; }
        public long? AllocatedBytesMean { get; init; }
        public double[] SamplesMs { get; init; } = Array.Empty<double>();
        public long[]? AllocatedBytesSamples { get; init; }

        public static BenchmarkMetricStats Compute(string name, IReadOnlyList<double> samplesMs) =>
            Compute(name, samplesMs, allocatedBytesSamples: null);

        public static BenchmarkMetricStats Compute(
            string name,
            IReadOnlyList<double> samplesMs,
            IReadOnlyList<long>? allocatedBytesSamples)
        {
            if (samplesMs == null || samplesMs.Count == 0)
            {
                return new BenchmarkMetricStats { Name = name };
            }

            var sorted = samplesMs.OrderBy(static x => x).ToArray();
            var median = Percentile(sorted, 0.50);
            var q1 = Percentile(sorted, 0.25);
            var q3 = Percentile(sorted, 0.75);
            var p95 = Percentile(sorted, 0.95);
            var p99 = Percentile(sorted, 0.99);
            var mean = sorted.Average();

            long? allocPerOp = null;
            long? allocMean = null;
            long[]? allocArray = null;
            if (allocatedBytesSamples != null && allocatedBytesSamples.Count > 0)
            {
                allocArray = allocatedBytesSamples.Select(static a => Math.Max(0L, a)).ToArray();
                var sortedAlloc = allocArray.OrderBy(static a => a).ToArray();
                allocPerOp = (long)Math.Round(PercentileLong(sortedAlloc, 0.50));
                allocMean = (long)Math.Round(sortedAlloc.Average());
            }

            return new BenchmarkMetricStats
            {
                Name = name,
                Iterations = sorted.Length,
                MinMs = Math.Round(sorted[0], 3),
                MedianMs = Math.Round(median, 3),
                MeanMs = Math.Round(mean, 3),
                P95Ms = Math.Round(p95, 3),
                P99Ms = Math.Round(p99, 3),
                MaxMs = Math.Round(sorted[^1], 3),
                IqrMs = Math.Round(Math.Max(0.0, q3 - q1), 3),
                AllocatedBytesPerOperation = allocPerOp,
                AllocatedBytesMean = allocMean,
                SamplesMs = samplesMs.Select(static s => Math.Round(s, 3)).ToArray(),
                AllocatedBytesSamples = allocArray
            };
        }

        private static double Percentile(double[] sorted, double p)
        {
            if (sorted.Length == 1)
            {
                return sorted[0];
            }

            var rank = p * (sorted.Length - 1);
            var lower = (int)Math.Floor(rank);
            var upper = (int)Math.Ceiling(rank);
            if (lower == upper)
            {
                return sorted[lower];
            }

            var weight = rank - lower;
            return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
        }

        private static double PercentileLong(long[] sorted, double p)
        {
            if (sorted.Length == 1)
            {
                return sorted[0];
            }

            var rank = p * (sorted.Length - 1);
            var lower = (int)Math.Floor(rank);
            var upper = (int)Math.Ceiling(rank);
            if (lower == upper)
            {
                return sorted[lower];
            }

            var weight = rank - lower;
            return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
        }
    }

    public sealed class BenchmarkEnvironmentInfo
    {
        public string OperatingSystem { get; init; } = string.Empty;
        public string Architecture { get; init; } = string.Empty;
        public int ProcessorCount { get; init; }
        public string DotNetRuntime { get; init; } = string.Empty;
        public string AppVersion { get; init; } = string.Empty;
        public string DisplayVersion { get; init; } = string.Empty;
        public string BuildChannel { get; init; } = string.Empty;
        public string CommitHash { get; init; } = string.Empty;
    }

    public sealed class BenchmarkDatasetSpec
    {
        public int SerializedFileCount { get; init; }
        public int TextAssetsPerFile { get; init; }
        public int TotalTextAssets { get; init; }
        public int PayloadBytesPerTextAsset { get; init; }
        public long DatasetTotalBytes { get; init; }
        public int SyntheticMeshCount { get; init; }
        public int VerticesPerMesh { get; init; }
        public int TrianglesPerMesh { get; init; }
        public int WarmupIterations { get; init; }
        public int MeasuredIterations { get; init; }
    }

    public sealed class BenchmarkMemoryTelemetrySnapshot
    {
        public long WorkingSetBytes { get; init; }
        public long PrivateMemoryBytes { get; init; }
        public long PeakWorkingSetBytes { get; init; }
        public long ManagedHeapBytes { get; init; }
        public long LargeObjectHeapBytes { get; init; }
        public long LargeObjectHeapFragmentationBytes { get; init; }
        public int ProcessHandleCount { get; init; }
        public long? VideoMemoryUsageBytes { get; init; }
        public long? VideoMemoryBudgetBytes { get; init; }
        public string? VideoMemoryAdapterName { get; init; }
        public bool? VideoMemoryIsSoftwareAdapter { get; init; }
    }

    public sealed class BenchmarkResourceUsage
    {
        public long PeakWorkingSetBytes { get; init; }
        public long MaxObservedWorkingSetBytes { get; init; }
        public long PrivateMemoryBytes { get; init; }
        public long ManagedHeapBytesBeforeWarmOpen { get; init; }
        public long ManagedHeapBytesAfterWarmOpen { get; init; }
        public long ManagedHeapDeltaBytes { get; init; }
        public long LargeObjectHeapBytes { get; init; }
        public long LargeObjectHeapFragmentationBytes { get; init; }
        public int ProcessHandleCount { get; init; }
        public long AllocatedBytesPerOperation { get; init; }
        public long? VideoMemoryUsageBytes { get; init; }
        public long? VideoMemoryBudgetBytes { get; init; }
        public long SqliteDatabaseBytes { get; init; }
        public long MmapSidecarBytes { get; init; }
        public long TotalCacheBytes { get; init; }
        public long ExportedOutputBytes { get; init; }
    }

    public sealed class BenchmarkIntegritySummary
    {
        public bool IntegrityVerified { get; init; }
        public int ExpectedIndexedAssets { get; init; }
        public int ColdIndexedAssets { get; init; }
        public int WarmReopenedAssets { get; init; }
        public int VerifiedPreviewMeshes { get; init; }
        public int ExpectedExportedAssets { get; init; }
        public int VerifiedExportedAssets { get; init; }
        public int ByteExactVerifiedFiles { get; init; }
        public int FailedExports { get; init; }
        public string? FailureReason { get; init; }
    }

    public sealed class SyntheticBenchmarkReport
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public int SchemaVersion { get; init; } = 1;
        public string TimestampUtc { get; init; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public BenchmarkEnvironmentInfo Environment { get; init; } = new();
        public BenchmarkDatasetSpec Dataset { get; init; } = new();
        public BenchmarkMetricStats ColdScanAndIndex { get; init; } = new();
        public BenchmarkMetricStats WarmReopenEndToEnd { get; init; } = new();
        public BenchmarkMetricStats WarmCacheLoadOnly { get; init; } = new();
        public BenchmarkMetricStats FirstPreviewGeometry { get; init; } = new();
        public BenchmarkMetricStats? BatchExportCli { get; init; }
        public double ColdToWarmSpeedup { get; init; }
        public BenchmarkResourceUsage Resources { get; init; } = new();
        public BenchmarkIntegritySummary Integrity { get; init; } = new();

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteJson(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToJson(), Utf8NoBom);
        }

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# AssetStudio Synthetic Benchmark Report");
            sb.AppendLine();
            sb.AppendLine("## Environment");
            sb.AppendLine();
            sb.AppendLine($"- **Timestamp (UTC):** {TimestampUtc}");
            sb.AppendLine($"- **Build:** `{Environment.DisplayVersion}` (`{Environment.BuildChannel}`" +
                (string.IsNullOrEmpty(Environment.CommitHash) ? ")" : $", commit `{Environment.CommitHash}`)"));
            sb.AppendLine($"- **Runtime:** {Environment.DotNetRuntime}");
            sb.AppendLine($"- **OS / Arch:** {Environment.OperatingSystem} ({Environment.Architecture})");
            sb.AppendLine($"- **Logical CPUs:** {Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture)}");
            sb.AppendLine();
            sb.AppendLine("## Synthetic Dataset");
            sb.AppendLine();
            sb.AppendLine($"- **Serialized files:** {Dataset.SerializedFileCount.ToString(CultureInfo.InvariantCulture)} ({CacheObservabilityService.FormatBytes(Dataset.DatasetTotalBytes)})");
            sb.AppendLine($"- **TextAssets:** {Dataset.TotalTextAssets.ToString(CultureInfo.InvariantCulture)} ({Dataset.TextAssetsPerFile.ToString(CultureInfo.InvariantCulture)}/file, {Dataset.PayloadBytesPerTextAsset.ToString(CultureInfo.InvariantCulture)} B each)");
            sb.AppendLine($"- **Synthetic meshes:** {Dataset.SyntheticMeshCount.ToString(CultureInfo.InvariantCulture)} ({Dataset.VerticesPerMesh.ToString(CultureInfo.InvariantCulture)} vertices, {Dataset.TrianglesPerMesh.ToString(CultureInfo.InvariantCulture)} triangles each)");
            sb.AppendLine($"- **Iterations:** {Dataset.WarmupIterations.ToString(CultureInfo.InvariantCulture)} warm-up + {Dataset.MeasuredIterations.ToString(CultureInfo.InvariantCulture)} measured");
            sb.AppendLine();
            sb.AppendLine("## Latency Summary (ms)");
            sb.AppendLine();
            sb.AppendLine("| Stage | Median (ms) | Min (ms) | P95 (ms) | P99 (ms) | Max (ms) | IQR (ms) | Alloc/op |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            AppendMetricRow(sb, ColdScanAndIndex);
            AppendMetricRow(sb, WarmReopenEndToEnd);
            AppendMetricRow(sb, WarmCacheLoadOnly);
            AppendMetricRow(sb, FirstPreviewGeometry);
            if (BatchExportCli != null)
            {
                AppendMetricRow(sb, BatchExportCli);
            }

            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Cold vs. Warm Reopen Speedup:** {ColdToWarmSpeedup:0.00}x"));
            sb.AppendLine();
            sb.AppendLine("## Memory & Disk Usage");
            sb.AppendLine();
            sb.AppendLine("| Metric | Value |");
            sb.AppendLine("| --- | ---: |");
            sb.AppendLine($"| Peak working set | {CacheObservabilityService.FormatBytes(Resources.PeakWorkingSetBytes)} |");
            sb.AppendLine($"| Private memory | {CacheObservabilityService.FormatBytes(Resources.PrivateMemoryBytes)} |");
            sb.AppendLine($"| Managed heap delta (warm open) | {CacheObservabilityService.FormatBytes(Resources.ManagedHeapDeltaBytes)} |");
            sb.AppendLine($"| Large object heap (LOH) | {CacheObservabilityService.FormatBytes(Resources.LargeObjectHeapBytes)} |");
            sb.AppendLine($"| LOH fragmentation | {CacheObservabilityService.FormatBytes(Resources.LargeObjectHeapFragmentationBytes)} |");
            sb.AppendLine($"| Process handle count | {Resources.ProcessHandleCount.ToString(CultureInfo.InvariantCulture)} |");
            sb.AppendLine($"| Allocated bytes / op (round median) | {CacheObservabilityService.FormatBytes(Resources.AllocatedBytesPerOperation)} |");
            sb.AppendLine($"| OS VRAM usage | {(Resources.VideoMemoryUsageBytes.HasValue ? CacheObservabilityService.FormatBytes(Resources.VideoMemoryUsageBytes.Value) : "N/A")} |");
            sb.AppendLine($"| OS VRAM budget | {(Resources.VideoMemoryBudgetBytes.HasValue ? CacheObservabilityService.FormatBytes(Resources.VideoMemoryBudgetBytes.Value) : "N/A")} |");
            sb.AppendLine($"| SQLite index DB bytes | {CacheObservabilityService.FormatBytes(Resources.SqliteDatabaseBytes)} |");
            sb.AppendLine($"| Mmap .idx sidecar bytes | {CacheObservabilityService.FormatBytes(Resources.MmapSidecarBytes)} |");
            sb.AppendLine($"| Total cache bytes | {CacheObservabilityService.FormatBytes(Resources.TotalCacheBytes)} |");
            sb.AppendLine($"| Exported output bytes | {CacheObservabilityService.FormatBytes(Resources.ExportedOutputBytes)} |");
            sb.AppendLine();
            sb.AppendLine("## Output Integrity Verification");
            sb.AppendLine();
            sb.AppendLine($"- **Integrity verified:** {(Integrity.IntegrityVerified ? "PASS" : "FAIL")}");
            sb.AppendLine($"- **Indexed assets (cold / warm / expected):** {Integrity.ColdIndexedAssets} / {Integrity.WarmReopenedAssets} / {Integrity.ExpectedIndexedAssets}");
            sb.AppendLine($"- **Preview meshes verified:** {Integrity.VerifiedPreviewMeshes}");
            sb.AppendLine($"- **Batch export verified (files / byte-exact / expected / failed):** {Integrity.VerifiedExportedAssets} / {Integrity.ByteExactVerifiedFiles} / {Integrity.ExpectedExportedAssets} / {Integrity.FailedExports}");
            if (!string.IsNullOrWhiteSpace(Integrity.FailureReason))
            {
                sb.AppendLine($"- **Failure detail:** {Integrity.FailureReason}");
            }

            return sb.ToString();
        }

        public void WriteMarkdown(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToMarkdown(), Utf8NoBom);
        }

        private static void AppendMetricRow(StringBuilder sb, BenchmarkMetricStats metric)
        {
            var allocText = metric.AllocatedBytesPerOperation.HasValue
                ? CacheObservabilityService.FormatBytes(metric.AllocatedBytesPerOperation.Value)
                : "N/A";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {metric.Name} | {metric.MedianMs:0.###} | {metric.MinMs:0.###} | {metric.P95Ms:0.###} | {metric.P99Ms:0.###} | {metric.MaxMs:0.###} | {metric.IqrMs:0.###} | {allocText} |"));
        }
    }

    /// <summary>
    /// 100% synthetic, deterministic, portable benchmark harness measuring cold project indexing,
    /// warm reopen from persistent SQLite + mmap sidecar cache, first preview geometry extraction,
    /// CLI batch export with byte-exact integrity verification, memory footprint, and cache disk usage.
    /// </summary>
    public static class SyntheticBenchmarkHarness
    {
        public static SyntheticBenchmarkReport Run(SyntheticBenchmarkOptions? options = null)
        {
            var opts = options ?? new SyntheticBenchmarkOptions();
            var serializedFileCount = Math.Max(1, opts.SerializedFileCount);
            var textAssetsPerFile = Math.Max(1, opts.TextAssetsPerFile);
            var payloadBytesPerAsset = Math.Max(16, opts.PayloadBytesPerTextAsset);
            var meshCount = Math.Max(1, opts.SyntheticMeshCount);
            var meshSubdivisions = Math.Clamp(opts.MeshGridSubdivisions, 2, 64);
            var warmupIterations = Math.Max(0, opts.WarmupIterations);
            var measuredIterations = Math.Max(1, opts.MeasuredIterations);

            var baseRoot = string.IsNullOrWhiteSpace(opts.WorkingRootDirectory)
                ? Path.GetTempPath()
                : opts.WorkingRootDirectory;
            var tempRoot = Path.Combine(baseRoot, "AssetStudio_SyntheticBench_" + Guid.NewGuid().ToString("N"));
            var datasetDir = Path.Combine(tempRoot, "SyntheticDataset");
            var cacheDir = Path.Combine(tempRoot, "IndexCache");
            var previewCacheDir = Path.Combine(tempRoot, "PreviewCache");
            var decompressedCacheDir = Path.Combine(tempRoot, "DecompressedCache");

            Directory.CreateDirectory(datasetDir);
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(previewCacheDir);
            Directory.CreateDirectory(decompressedCacheDir);

            try
            {
                // 1. Build deterministic synthetic Unity serialized dataset on disk (0 proprietary assets)
                var expectedPayloadsByFileName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                long datasetTotalBytes = 0;

                for (var fileIdx = 0; fileIdx < serializedFileCount; fileIdx++)
                {
                    var assets = new (long PathId, string Name, string Script)[textAssetsPerFile];
                    for (var assetIdx = 0; assetIdx < textAssetsPerFile; assetIdx++)
                    {
                        var pathId = (fileIdx * 10_000L) + assetIdx + 100L;
                        var name = $"asset_f{fileIdx:D3}_t{assetIdx:D4}";
                        var script = BuildDeterministicTextPayload(fileIdx, assetIdx, payloadBytesPerAsset);
                        assets[assetIdx] = (pathId, name, script);
                        expectedPayloadsByFileName[name + ".txt"] = Encoding.UTF8.GetBytes(script);
                    }

                    var serializedBytes = SyntheticSerializedFile.BuildTextAssets(assets, out _);
                    var filePath = Path.Combine(datasetDir, $"level{fileIdx}");
                    File.WriteAllBytes(filePath, serializedBytes);
                    datasetTotalBytes += serializedBytes.LongLength;
                }

                var expectedTotalAssets = serializedFileCount * textAssetsPerFile;

                // Build deterministic synthetic Meshes in memory for preview geometry extraction benchmarking
                var syntheticMeshes = new Mesh[meshCount];
                for (var m = 0; m < meshCount; m++)
                {
                    syntheticMeshes[m] = BuildSyntheticGridMesh($"SyntheticMesh_{m:D2}", meshSubdivisions, seedOffset: m * 0.25f);
                }

                var verticesPerMesh = syntheticMeshes[0].m_VertexCount;
                var trianglesPerMesh = syntheticMeshes[0].m_Indices.Count / 3;

                var coldSamples = new List<double>(measuredIterations);
                var coldAllocSamples = new List<long>(measuredIterations);
                var warmEndToEndSamples = new List<double>(measuredIterations);
                var warmEndToEndAllocSamples = new List<long>(measuredIterations);
                var warmCacheOnlySamples = new List<double>(measuredIterations);
                var warmCacheOnlyAllocSamples = new List<long>(measuredIterations);
                var previewSamples = new List<double>(measuredIterations);
                var previewAllocSamples = new List<long>(measuredIterations);
                var exportSamples = opts.IncludeBatchExport ? new List<double>(measuredIterations) : null;
                var exportAllocSamples = opts.IncludeBatchExport ? new List<long>(measuredIterations) : null;
                var roundTotalAllocSamples = new List<long>(measuredIterations);

                var coldIndexedAssets = 0;
                var warmReopenedAssets = 0;
                var verifiedPreviewMeshes = 0;
                var verifiedExportedAssets = 0;
                var byteExactVerifiedFiles = 0;
                var failedExports = 0;
                string? integrityFailure = null;

                long maxObservedWorkingSet = 0;
                long managedBeforeWarm = 0;
                long managedAfterWarm = 0;
                long managedDeltaBytes = 0;
                long sqliteDbBytes = 0;
                long sidecarBytes = 0;
                long totalCacheBytes = 0;
                long exportedOutputBytes = 0;

                var totalRounds = warmupIterations + measuredIterations;
                var observability = new CacheObservabilityService(cacheDir, previewCacheDir, decompressedCacheDir);

                for (var round = 0; round < totalRounds; round++)
                {
                    var isMeasured = round >= warmupIterations;

                    // --- Stage 1: Cold scan + lazy index + SQLite & mmap .idx persistence ---
                    SqliteConnection.ClearAllPools();
                    observability.SafeClearCache(clearIndexCache: true, clearPreviewCache: true, clearDecompressedCache: true);

                    long allocColdBefore = GC.GetAllocatedBytesForCurrentThread();
                    var swCold = Stopwatch.StartNew();
                    var coldScan = ProjectScanner.ScanFolder(datasetDir);
                    int coldCount;
                    string coldSignature;
                    using (var manager = new AssetsManager { LazyLoading = true, ProjectRoot = datasetDir })
                    using (var cache = new SQLiteProjectIndexCache(cacheDir))
                    {
                        manager.LoadFolder(datasetDir);
                        var handles = manager.ProjectIndex.GetHandles().ToList();
                        coldCount = handles.Count;
                        coldSignature = cache.GetFolderSignature(coldScan);
                        var saved = cache.SaveIndexCache(
                            datasetDir,
                            coldSignature,
                            coldScan,
                            "2022.3.20f1",
                            handles,
                            preserveSemanticRelations: false,
                            markIndexingCompleted: true);
                        if (!saved)
                        {
                            integrityFailure ??= "SQLiteProjectIndexCache.SaveIndexCache returned false during cold indexing.";
                        }
                    }
                    swCold.Stop();
                    long allocColdDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocColdBefore);

                    coldIndexedAssets = coldCount;
                    if (coldCount != expectedTotalAssets)
                    {
                        integrityFailure ??= $"Cold indexed asset count mismatch: expected {expectedTotalAssets}, got {coldCount}.";
                    }

                    long roundAllocTotal = allocColdDelta;
                    if (isMeasured)
                    {
                        coldSamples.Add(swCold.Elapsed.TotalMilliseconds);
                        coldAllocSamples.Add(allocColdDelta);
                    }

                    // Capture cache disk usage after cold save
                    if (round == totalRounds - 1)
                    {
                        var diskReport = observability.InspectDiskUsageAndHealth();
                        sqliteDbBytes = diskReport.SqliteIndexUsage.TotalBytes;
                        sidecarBytes = diskReport.MmapSidecarUsage.TotalBytes;
                        totalCacheBytes = diskReport.TotalBytes;
                    }

                    // --- Stage 2: Warm reopen from persistent cache (fresh cache instance & fresh ProjectIndex) ---
                    SqliteConnection.ClearAllPools();
                    if (round == totalRounds - 1)
                    {
                        ForceFullGc();
                        managedBeforeWarm = GC.GetTotalMemory(forceFullCollection: true);
                    }

                    long allocWarmE2eBefore = GC.GetAllocatedBytesForCurrentThread();
                    var swWarmEndToEnd = Stopwatch.StartNew();
                    var warmScan = ProjectScanner.ScanFolder(datasetDir);
                    int warmCount;
                    double warmLoadOnlyMs;
                    long allocWarmLoadOnlyDelta;
                    ProjectIndex? retainedWarmIndex = null;
                    using (var warmCache = new SQLiteProjectIndexCache(cacheDir))
                    {
                        var warmSig = warmCache.GetFolderSignature(warmScan);
                        var targetIndex = new ProjectIndex();

                        long allocWarmLoadOnlyBefore = GC.GetAllocatedBytesForCurrentThread();
                        var swWarmLoadOnly = Stopwatch.StartNew();
                        var loaded = warmCache.LoadIndexCacheIntoProjectIndex(datasetDir, warmSig, targetIndex, out var loadedSources);
                        swWarmLoadOnly.Stop();
                        allocWarmLoadOnlyDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmLoadOnlyBefore);
                        warmLoadOnlyMs = swWarmLoadOnly.Elapsed.TotalMilliseconds;

                        warmCount = targetIndex.Count;
                        if (!loaded || loadedSources == null || loadedSources.Count != serializedFileCount)
                        {
                            integrityFailure ??= "Warm cache reopen failed to hydrate expected source files from SQLite/mmap sidecar.";
                        }

                        retainedWarmIndex = targetIndex;
                    }
                    swWarmEndToEnd.Stop();
                    long allocWarmE2eDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocWarmE2eBefore);

                    if (round == totalRounds - 1)
                    {
                        ForceFullGc();
                        managedAfterWarm = GC.GetTotalMemory(forceFullCollection: true);
                        managedDeltaBytes = Math.Max(0L, managedAfterWarm - managedBeforeWarm);
                        GC.KeepAlive(retainedWarmIndex);
                    }

                    retainedWarmIndex?.Clear();
                    warmReopenedAssets = warmCount;
                    if (warmCount != expectedTotalAssets)
                    {
                        integrityFailure ??= $"Warm reopened asset count mismatch: expected {expectedTotalAssets}, got {warmCount}.";
                    }

                    roundAllocTotal += allocWarmE2eDelta;
                    if (isMeasured)
                    {
                        warmEndToEndSamples.Add(swWarmEndToEnd.Elapsed.TotalMilliseconds);
                        warmEndToEndAllocSamples.Add(allocWarmE2eDelta);
                        warmCacheOnlySamples.Add(warmLoadOnlyMs);
                        warmCacheOnlyAllocSamples.Add(allocWarmLoadOnlyDelta);
                    }

                    // --- Stage 3: First preview geometry extraction + geometry cache round-trip ---
                    long allocPreviewBefore = GC.GetAllocatedBytesForCurrentThread();
                    var swPreview = Stopwatch.StartNew();
                    var previewOkCount = 0;
                    for (var m = 0; m < syntheticMeshes.Length; m++)
                    {
                        var snapshot = MeshPreviewControl.BuildPreviewGeometrySnapshot(syntheticMeshes[m]);
                        var serializedPreview = MeshPreviewGeometryCacheSerializer.Serialize(new MeshPreviewGeometryCache
                        {
                            ModelMatrix = OpenTK.Mathematics.Matrix4.Identity,
                            Vertices = snapshot.Vertices,
                            Indices = snapshot.Indices,
                            Normals = snapshot.Normals,
                            Colors = snapshot.Colors,
                            Uvs = snapshot.Uvs,
                            SubMeshIndexCounts = snapshot.SubMeshIndexCounts
                        });
                        var deserializedPreview = MeshPreviewGeometryCacheSerializer.Deserialize(serializedPreview);
                        if (deserializedPreview.Vertices.Length == verticesPerMesh
                            && deserializedPreview.Indices.Length == trianglesPerMesh * 3
                            && deserializedPreview.Normals != null
                            && deserializedPreview.Uvs != null)
                        {
                            previewOkCount++;
                        }
                    }
                    swPreview.Stop();
                    long allocPreviewDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocPreviewBefore);

                    verifiedPreviewMeshes = previewOkCount;
                    if (previewOkCount != syntheticMeshes.Length)
                    {
                        integrityFailure ??= $"Preview geometry extraction verified {previewOkCount}/{syntheticMeshes.Length} synthetic meshes.";
                    }

                    roundAllocTotal += allocPreviewDelta;
                    if (isMeasured)
                    {
                        previewSamples.Add(swPreview.Elapsed.TotalMilliseconds);
                        previewAllocSamples.Add(allocPreviewDelta);
                    }

                    // --- Stage 4: Batch export via AssetStudio.CLI export --report + byte-exact verification ---
                    if (opts.IncludeBatchExport)
                    {
                        var exportOutDir = Path.Combine(tempRoot, $"ExportOut_{round}");
                        var reportPath = Path.Combine(tempRoot, $"ExportReport_{round}.json");

                        long allocExportBefore = GC.GetAllocatedBytesForCurrentThread();
                        var swExport = Stopwatch.StartNew();
                        int exitCode;
                        string stderrText;
                        using (var stdoutWriter = new StringWriter())
                        using (var stderrWriter = new StringWriter())
                        {
                            exitCode = CliRunner.Run(
                                new[]
                                {
                                    "export",
                                    "--no-local-profiles",
                                    "--no-decompression-cache",
                                    datasetDir,
                                    "--output",
                                    exportOutDir,
                                    "--type",
                                    "TextAsset",
                                    "--report",
                                    reportPath
                                },
                                stdoutWriter,
                                stderrWriter);
                            stderrText = stderrWriter.ToString();
                        }
                        swExport.Stop();
                        long allocExportDelta = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocExportBefore);

                        roundAllocTotal += allocExportDelta;
                        if (isMeasured)
                        {
                            exportSamples!.Add(swExport.Elapsed.TotalMilliseconds);
                            exportAllocSamples!.Add(allocExportDelta);
                        }

                        VerifyBatchExportOutputs(
                            exitCode,
                            stderrText,
                            exportOutDir,
                            reportPath,
                            expectedPayloadsByFileName,
                            out var exportedCount,
                            out var byteExactCount,
                            out var failedCount,
                            out var totalOutBytes,
                            out var exportError);

                        verifiedExportedAssets = exportedCount;
                        byteExactVerifiedFiles = byteExactCount;
                        failedExports = failedCount;
                        exportedOutputBytes = totalOutBytes;
                        if (!string.IsNullOrEmpty(exportError))
                        {
                            integrityFailure ??= exportError;
                        }

                        TryDeleteDirectory(exportOutDir);
                        TryDeleteFile(reportPath);
                    }

                    if (isMeasured)
                    {
                        roundTotalAllocSamples.Add(roundAllocTotal);
                    }

                    using (var proc = Process.GetCurrentProcess())
                    {
                        proc.Refresh();
                        if (proc.WorkingSet64 > maxObservedWorkingSet)
                        {
                            maxObservedWorkingSet = proc.WorkingSet64;
                        }
                    }
                }

                var finalTelemetry = CaptureMemoryTelemetry();
                long peakWorkingSetBytes = Math.Max(finalTelemetry.PeakWorkingSetBytes, maxObservedWorkingSet);

                var identity = ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);
                var coldStats = BenchmarkMetricStats.Compute("Cold scan + index + cache write", coldSamples, coldAllocSamples);
                var warmE2eStats = BenchmarkMetricStats.Compute("Warm reopen (scan + cache load)", warmEndToEndSamples, warmEndToEndAllocSamples);
                var warmOnlyStats = BenchmarkMetricStats.Compute("Warm cache load only (SQLite + .idx)", warmCacheOnlySamples, warmCacheOnlyAllocSamples);
                var previewStats = BenchmarkMetricStats.Compute("First preview geometry extraction", previewSamples, previewAllocSamples);
                var exportStats = exportSamples != null
                    ? BenchmarkMetricStats.Compute("Batch export (CLI export --report)", exportSamples, exportAllocSamples)
                    : null;

                long medianRoundAllocBytes = 0;
                if (roundTotalAllocSamples.Count > 0)
                {
                    var sortedRoundAllocs = roundTotalAllocSamples.OrderBy(static a => a).ToArray();
                    medianRoundAllocBytes = sortedRoundAllocs[sortedRoundAllocs.Length / 2];
                }

                var speedup = warmE2eStats.MedianMs > 0.0001
                    ? Math.Round(coldStats.MedianMs / warmE2eStats.MedianMs, 2)
                    : 0.0;

                var expectedExported = opts.IncludeBatchExport ? expectedTotalAssets : 0;
                var integrityOk = string.IsNullOrEmpty(integrityFailure)
                    && coldIndexedAssets == expectedTotalAssets
                    && warmReopenedAssets == expectedTotalAssets
                    && verifiedPreviewMeshes == meshCount
                    && (!opts.IncludeBatchExport
                        || (verifiedExportedAssets == expectedTotalAssets
                            && byteExactVerifiedFiles == expectedTotalAssets
                            && failedExports == 0));

                return new SyntheticBenchmarkReport
                {
                    TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Environment = new BenchmarkEnvironmentInfo
                    {
                        OperatingSystem = RuntimeInformation.OSDescription,
                        Architecture = RuntimeInformation.OSArchitecture.ToString(),
                        ProcessorCount = Environment.ProcessorCount,
                        DotNetRuntime = RuntimeInformation.FrameworkDescription,
                        AppVersion = identity.Version,
                        DisplayVersion = identity.DisplayVersion,
                        BuildChannel = identity.BuildChannel,
                        CommitHash = identity.CommitHash
                    },
                    Dataset = new BenchmarkDatasetSpec
                    {
                        SerializedFileCount = serializedFileCount,
                        TextAssetsPerFile = textAssetsPerFile,
                        TotalTextAssets = expectedTotalAssets,
                        PayloadBytesPerTextAsset = payloadBytesPerAsset,
                        DatasetTotalBytes = datasetTotalBytes,
                        SyntheticMeshCount = meshCount,
                        VerticesPerMesh = verticesPerMesh,
                        TrianglesPerMesh = trianglesPerMesh,
                        WarmupIterations = warmupIterations,
                        MeasuredIterations = measuredIterations
                    },
                    ColdScanAndIndex = coldStats,
                    WarmReopenEndToEnd = warmE2eStats,
                    WarmCacheLoadOnly = warmOnlyStats,
                    FirstPreviewGeometry = previewStats,
                    BatchExportCli = exportStats,
                    ColdToWarmSpeedup = speedup,
                    Resources = new BenchmarkResourceUsage
                    {
                        PeakWorkingSetBytes = peakWorkingSetBytes,
                        MaxObservedWorkingSetBytes = maxObservedWorkingSet,
                        PrivateMemoryBytes = finalTelemetry.PrivateMemoryBytes,
                        ManagedHeapBytesBeforeWarmOpen = managedBeforeWarm,
                        ManagedHeapBytesAfterWarmOpen = managedAfterWarm,
                        ManagedHeapDeltaBytes = managedDeltaBytes,
                        LargeObjectHeapBytes = finalTelemetry.LargeObjectHeapBytes,
                        LargeObjectHeapFragmentationBytes = finalTelemetry.LargeObjectHeapFragmentationBytes,
                        ProcessHandleCount = finalTelemetry.ProcessHandleCount,
                        AllocatedBytesPerOperation = medianRoundAllocBytes,
                        VideoMemoryUsageBytes = finalTelemetry.VideoMemoryUsageBytes,
                        VideoMemoryBudgetBytes = finalTelemetry.VideoMemoryBudgetBytes,
                        SqliteDatabaseBytes = sqliteDbBytes,
                        MmapSidecarBytes = sidecarBytes,
                        TotalCacheBytes = totalCacheBytes,
                        ExportedOutputBytes = exportedOutputBytes
                    },
                    Integrity = new BenchmarkIntegritySummary
                    {
                        IntegrityVerified = integrityOk,
                        ExpectedIndexedAssets = expectedTotalAssets,
                        ColdIndexedAssets = coldIndexedAssets,
                        WarmReopenedAssets = warmReopenedAssets,
                        VerifiedPreviewMeshes = verifiedPreviewMeshes,
                        ExpectedExportedAssets = expectedExported,
                        VerifiedExportedAssets = verifiedExportedAssets,
                        ByteExactVerifiedFiles = byteExactVerifiedFiles,
                        FailedExports = failedExports,
                        FailureReason = integrityFailure
                    }
                };
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        private static void VerifyBatchExportOutputs(
            int exitCode,
            string stderrText,
            string exportOutDir,
            string reportPath,
            Dictionary<string, byte[]> expectedPayloadsByFileName,
            out int verifiedExportedCount,
            out int byteExactCount,
            out int failedCount,
            out long totalOutputBytes,
            out string? error)
        {
            verifiedExportedCount = 0;
            byteExactCount = 0;
            failedCount = 0;
            totalOutputBytes = 0;
            error = null;

            if (exitCode != CliRunner.ExitSuccess)
            {
                error = $"CLI batch export exited with code {exitCode}: {stderrText}";
                return;
            }

            if (!File.Exists(reportPath))
            {
                error = "CLI batch export did not produce the expected JSON report file.";
                return;
            }

            using (var doc = JsonDocument.Parse(File.ReadAllText(reportPath, Encoding.UTF8)))
            {
                var root = doc.RootElement;
                var status = root.GetProperty("status").GetString();
                var reportExported = root.GetProperty("exportedCount").GetInt32();
                failedCount = root.GetProperty("failedCount").GetInt32();
                if (!string.Equals(status, "Completed", StringComparison.Ordinal))
                {
                    error = $"Export report status was '{status}' instead of 'Completed'.";
                    return;
                }

                if (reportExported != expectedPayloadsByFileName.Count || failedCount != 0)
                {
                    error = $"Export report counts mismatch: exported={reportExported}, expected={expectedPayloadsByFileName.Count}, failed={failedCount}.";
                    return;
                }
            }

            var exportedFiles = Directory.Exists(exportOutDir)
                ? Directory.GetFiles(exportOutDir, "*", SearchOption.AllDirectories)
                : Array.Empty<string>();
            verifiedExportedCount = exportedFiles.Length;

            if (verifiedExportedCount != expectedPayloadsByFileName.Count)
            {
                error = $"Exported file count mismatch: disk has {verifiedExportedCount}, expected {expectedPayloadsByFileName.Count}.";
                return;
            }

            foreach (var file in exportedFiles)
            {
                var fileName = Path.GetFileName(file);
                var actualBytes = File.ReadAllBytes(file);
                totalOutputBytes += actualBytes.LongLength;

                if (!expectedPayloadsByFileName.TryGetValue(fileName, out var expectedBytes))
                {
                    error = $"Unexpected exported file '{fileName}'.";
                    return;
                }

                if (!actualBytes.AsSpan().SequenceEqual(expectedBytes))
                {
                    error = $"Byte mismatch in exported file '{fileName}'.";
                    return;
                }

                byteExactCount++;
            }
        }

        private static string BuildDeterministicTextPayload(int fileIndex, int assetIndex, int targetLength)
        {
            var sb = new StringBuilder(targetLength + 32);
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"file={fileIndex:D3};asset={assetIndex:D4};"));
            var seq = 0;
            while (sb.Length < targetLength)
            {
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"k{seq:D2}={(fileIndex * 31 + assetIndex * 17 + seq) % 997:D3};"));
                seq++;
            }

            return sb.Length > targetLength ? sb.ToString(0, targetLength) : sb.ToString();
        }

        private static Mesh BuildSyntheticGridMesh(string name, int subdivisions, float seedOffset)
        {
            var vertsPerSide = subdivisions + 1;
            var vertexCount = vertsPerSide * vertsPerSide;
            var vertices = new float[vertexCount * 3];
            var normals = new float[vertexCount * 3];
            var uvs = new float[vertexCount * 2];

            for (var z = 0; z < vertsPerSide; z++)
            {
                for (var x = 0; x < vertsPerSide; x++)
                {
                    var idx = (z * vertsPerSide) + x;
                    var u = (float)x / subdivisions;
                    var v = (float)z / subdivisions;
                    vertices[idx * 3] = (u - 0.5f) * 4.0f + seedOffset;
                    vertices[idx * 3 + 1] = MathF.Sin((u + v + seedOffset) * MathF.PI) * 0.5f;
                    vertices[idx * 3 + 2] = (v - 0.5f) * 4.0f;

                    normals[idx * 3] = 0f;
                    normals[idx * 3 + 1] = 1f;
                    normals[idx * 3 + 2] = 0f;

                    uvs[idx * 2] = u;
                    uvs[idx * 2 + 1] = v;
                }
            }

            var indices = new List<uint>(subdivisions * subdivisions * 6);
            for (var z = 0; z < subdivisions; z++)
            {
                for (var x = 0; x < subdivisions; x++)
                {
                    var topLeft = (uint)((z * vertsPerSide) + x);
                    var topRight = topLeft + 1;
                    var bottomLeft = (uint)(((z + 1) * vertsPerSide) + x);
                    var bottomRight = bottomLeft + 1;

                    indices.Add(topLeft);
                    indices.Add(bottomLeft);
                    indices.Add(topRight);

                    indices.Add(topRight);
                    indices.Add(bottomLeft);
                    indices.Add(bottomRight);
                }
            }

            var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            subMesh.firstByte = 0;
            subMesh.indexCount = (uint)indices.Count;
            subMesh.topology = GfxPrimitiveType.Triangles;

            var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
            typeof(Mesh)
                .GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(mesh, true);
            mesh.m_Name = name;
            mesh.m_VertexCount = vertexCount;
            mesh.m_Vertices = vertices;
            mesh.m_Normals = normals;
            mesh.m_UV0 = uvs;
            mesh.m_Indices = indices;
            mesh.m_SubMeshes = new[] { subMesh };
            return mesh;
        }

        public static BenchmarkMemoryTelemetrySnapshot CaptureMemoryTelemetry(bool forceFullGcForManagedHeap = false)
        {
            if (forceFullGcForManagedHeap)
            {
                ForceFullGc();
            }

            long managedHeapBytes = GC.GetTotalMemory(forceFullCollection: forceFullGcForManagedHeap);
            var gcInfo = GC.GetGCMemoryInfo();
            long lohBytes = 0;
            long lohFragmentationBytes = 0;
            if (gcInfo.GenerationInfo.Length > 3)
            {
                var lohInfo = gcInfo.GenerationInfo[3];
                lohBytes = Math.Max(0L, lohInfo.SizeAfterBytes);
                lohFragmentationBytes = Math.Max(0L, lohInfo.FragmentationAfterBytes);
            }

            long workingSetBytes;
            long privateMemoryBytes;
            long peakWorkingSetBytes;
            int handleCount;
            using (var proc = Process.GetCurrentProcess())
            {
                proc.Refresh();
                workingSetBytes = Math.Max(0L, proc.WorkingSet64);
                privateMemoryBytes = Math.Max(0L, proc.PrivateMemorySize64);
                peakWorkingSetBytes = Math.Max(0L, proc.PeakWorkingSet64);
                handleCount = Math.Max(0, proc.HandleCount);
            }

            long? vramUsageBytes = null;
            long? vramBudgetBytes = null;
            string? adapterName = null;
            bool? isSoftwareAdapter = null;
            if (TryQueryWindowsVideoMemory(out var usage, out var budget, out var queriedAdapter, out var queriedSoftware))
            {
                vramUsageBytes = usage;
                vramBudgetBytes = budget;
                adapterName = queriedAdapter;
                isSoftwareAdapter = queriedSoftware;
            }

            return new BenchmarkMemoryTelemetrySnapshot
            {
                WorkingSetBytes = workingSetBytes,
                PrivateMemoryBytes = privateMemoryBytes,
                PeakWorkingSetBytes = peakWorkingSetBytes,
                ManagedHeapBytes = Math.Max(0L, managedHeapBytes),
                LargeObjectHeapBytes = lohBytes,
                LargeObjectHeapFragmentationBytes = lohFragmentationBytes,
                ProcessHandleCount = handleCount,
                VideoMemoryUsageBytes = vramUsageBytes,
                VideoMemoryBudgetBytes = vramBudgetBytes,
                VideoMemoryAdapterName = adapterName,
                VideoMemoryIsSoftwareAdapter = isSoftwareAdapter
            };
        }

        public static bool TryQueryWindowsVideoMemory(
            out long usageBytes,
            out long budgetBytes,
            out string? adapterName,
            out bool isSoftwareAdapter)
        {
            usageBytes = 0;
            budgetBytes = 0;
            adapterName = null;
            isSoftwareAdapter = false;

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            return DxgiVideoMemoryProbe.TryQuery(out usageBytes, out budgetBytes, out adapterName, out isSoftwareAdapter);
        }

        private static class DxgiVideoMemoryProbe
        {
            private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
            private const uint DxgiAdapterFlagSoftware = 0x2u;
            private const uint DxgiMemorySegmentGroupLocal = 0u;
            private const int AdapterDescBufferSize = 512;
            private const int QueryInterfaceSlot = 0;
            private const int ReleaseSlot = 2;
            private const int AdapterGetDesc1Slot = 10;
            private const int FactoryEnumAdapters1Slot = 12;
            private const int Adapter3QueryVideoMemoryInfoSlot = 14;

            private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
            private static readonly Guid IidDxgiAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");
            private static readonly byte[] ZeroBuffer = new byte[AdapterDescBufferSize];

            [DllImport("dxgi.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int CreateDXGIFactory1(ref Guid riid, out nint factory);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid riid, out nint ppvObject);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate uint ReleaseDelegate(nint thisPtr);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int EnumAdapters1Delegate(nint thisPtr, uint adapterIndex, out nint ppAdapter);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetDesc1Delegate(nint thisPtr, nint pDesc);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int QueryVideoMemoryInfoDelegate(
                nint thisPtr,
                uint nodeIndex,
                uint memorySegmentGroup,
                out DxgiQueryVideoMemoryInfo pVideoMemoryInfo);

            [StructLayout(LayoutKind.Sequential)]
            private struct DxgiQueryVideoMemoryInfo
            {
                public ulong Budget;
                public ulong CurrentUsage;
                public ulong AvailableForReservation;
                public ulong CurrentReservation;
            }

            public static bool TryQuery(
                out long usageBytes,
                out long budgetBytes,
                out string? adapterName,
                out bool isSoftwareAdapter)
            {
                usageBytes = 0;
                budgetBytes = 0;
                adapterName = null;
                isSoftwareAdapter = false;

                nint factory = 0;
                nint descBuffer = 0;
                try
                {
                    var factoryIid = IidDxgiFactory1;
                    if (CreateDXGIFactory1(ref factoryIid, out factory) < 0 || factory == 0)
                    {
                        return false;
                    }

                    descBuffer = Marshal.AllocHGlobal(AdapterDescBufferSize);
                    var enumAdapters = GetVtableDelegate<EnumAdapters1Delegate>(factory, FactoryEnumAdapters1Slot);
                    var flagsOffset = 256 + 16 + (3 * nint.Size) + 8;

                    bool hasFallbackSoftware = false;
                    long fallbackUsage = 0;
                    long fallbackBudget = 0;
                    string? fallbackName = null;

                    for (uint index = 0; ; index++)
                    {
                        nint adapter = 0;
                        int enumHr = enumAdapters(factory, index, out adapter);
                        if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapter == 0)
                        {
                            ReleaseCom(adapter);
                            break;
                        }

                        nint adapter3 = 0;
                        try
                        {
                            Marshal.Copy(ZeroBuffer, 0, descBuffer, AdapterDescBufferSize);
                            var getDesc1 = GetVtableDelegate<GetDesc1Delegate>(adapter, AdapterGetDesc1Slot);
                            if (getDesc1(adapter, descBuffer) < 0)
                            {
                                continue;
                            }

                            var flags = unchecked((uint)Marshal.ReadInt32(descBuffer, flagsOffset));
                            bool isSoftware = (flags & DxgiAdapterFlagSoftware) != 0;
                            var description = Marshal.PtrToStringUni(descBuffer, 128)?.TrimEnd('\0');

                            var adapter3Iid = IidDxgiAdapter3;
                            var queryInterface = GetVtableDelegate<QueryInterfaceDelegate>(adapter, QueryInterfaceSlot);
                            if (queryInterface(adapter, ref adapter3Iid, out adapter3) < 0 || adapter3 == 0)
                            {
                                continue;
                            }

                            var queryMem = GetVtableDelegate<QueryVideoMemoryInfoDelegate>(adapter3, Adapter3QueryVideoMemoryInfoSlot);
                            if (queryMem(adapter3, 0u, DxgiMemorySegmentGroupLocal, out var memInfo) < 0)
                            {
                                continue;
                            }

                            long currentUsage = (long)Math.Min(memInfo.CurrentUsage, (ulong)long.MaxValue);
                            long currentBudget = (long)Math.Min(memInfo.Budget, (ulong)long.MaxValue);

                            if (!isSoftware)
                            {
                                usageBytes = currentUsage;
                                budgetBytes = currentBudget;
                                adapterName = description;
                                isSoftwareAdapter = false;
                                return true;
                            }

                            if (!hasFallbackSoftware)
                            {
                                hasFallbackSoftware = true;
                                fallbackUsage = currentUsage;
                                fallbackBudget = currentBudget;
                                fallbackName = description;
                            }
                        }
                        finally
                        {
                            ReleaseCom(adapter3);
                            ReleaseCom(adapter);
                        }
                    }

                    if (hasFallbackSoftware)
                    {
                        usageBytes = fallbackUsage;
                        budgetBytes = fallbackBudget;
                        adapterName = fallbackName;
                        isSoftwareAdapter = true;
                        return true;
                    }

                    return false;
                }
                catch (Exception ex) when (ex is DllNotFoundException
                    or EntryPointNotFoundException
                    or BadImageFormatException
                    or InvalidOperationException
                    or ExternalException)
                {
                    return false;
                }
                finally
                {
                    if (descBuffer != 0)
                    {
                        Marshal.FreeHGlobal(descBuffer);
                    }

                    ReleaseCom(factory);
                }
            }

            private static TDelegate GetVtableDelegate<TDelegate>(nint comPtr, int slotIndex)
                where TDelegate : Delegate
            {
                nint vtable = Marshal.ReadIntPtr(comPtr);
                nint fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * nint.Size);
                return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
            }

            private static void ReleaseCom(nint comPtr)
            {
                if (comPtr != 0)
                {
                    GetVtableDelegate<ReleaseDelegate>(comPtr, ReleaseSlot)(comPtr);
                }
            }
        }

        private static void ForceFullGc()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
