#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using AssetStudio;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Analysis
{
    public enum BenchmarkScalePreset
    {
        Small = 0,
        Medium = 1,
        Large = 2,
        Custom = 3
    }

    public sealed record BenchmarkDatasetFileEntry(
        string RelativePath,
        long SizeBytes,
        string Sha256);

    public sealed class BenchmarkDatasetManifest
    {
        public string Name { get; init; } = string.Empty;
        public BenchmarkScalePreset Scale { get; init; } = BenchmarkScalePreset.Custom;
        public int FileCount { get; init; }
        public long TotalBytes { get; init; }
        public string ManifestSha256 { get; init; } = string.Empty;
        public IReadOnlyList<BenchmarkDatasetFileEntry> Files { get; init; } = Array.Empty<BenchmarkDatasetFileEntry>();

        public static BenchmarkDatasetManifest ComputeForDirectory(
            string datasetDirectory,
            string? name = null,
            BenchmarkScalePreset scale = BenchmarkScalePreset.Custom,
            IReadOnlyList<string>? explicitFiles = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(datasetDirectory))
            {
                throw new ArgumentException("Dataset directory must not be empty.", nameof(datasetDirectory));
            }

            var fullRoot = Path.GetFullPath(datasetDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(fullRoot))
            {
                throw new DirectoryNotFoundException($"Benchmark dataset directory not found: {datasetDirectory}");
            }

            IEnumerable<string> rawFiles = explicitFiles != null && explicitFiles.Count > 0
                ? explicitFiles.Select(Path.GetFullPath)
                : Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories);

            var entries = new List<BenchmarkDatasetFileEntry>();
            long totalBytes = 0;
            foreach (var file in rawFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(file))
                {
                    throw new FileNotFoundException($"Benchmark dataset file not found: {file}", file);
                }

                var info = new FileInfo(file);
                var relPath = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
                var sha256 = CacheLifecycleManager.ComputeFileSha256(file);
                entries.Add(new BenchmarkDatasetFileEntry(relPath, info.Length, sha256));
                totalBytes += info.Length;
            }

            entries.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));

            using var manifestHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var sb = new StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                sb.Clear();
                sb.Append(e.RelativePath).Append('|')
                  .Append(e.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(e.Sha256).Append('\n');
                manifestHash.AppendData(Encoding.UTF8.GetBytes(sb.ToString()));
            }

            var manifestDigest = Convert.ToHexStringLower(manifestHash.GetHashAndReset());
            var effectiveName = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(fullRoot) : name.Trim();

            return new BenchmarkDatasetManifest
            {
                Name = effectiveName,
                Scale = scale,
                FileCount = entries.Count,
                TotalBytes = totalBytes,
                ManifestSha256 = manifestDigest,
                Files = entries
            };
        }
    }

    public sealed class BenchmarkEnvironmentMetadata
    {
        public string OperatingSystem { get; init; } = string.Empty;
        public string Architecture { get; init; } = string.Empty;
        public string DotNetRuntime { get; init; } = string.Empty;
        public int ProcessorCount { get; init; }
        public string BuildConfiguration { get; init; } = string.Empty;
        public string ApplicationVersion { get; init; } = string.Empty;
        public string TimestampUtc { get; init; } = string.Empty;

        public static BenchmarkEnvironmentMetadata Capture()
        {
            var asm = typeof(PerformanceBenchmarkSuite).Assembly;
            var configAttr = asm.GetCustomAttribute<AssemblyConfigurationAttribute>();
            var infoVerAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            var version = !string.IsNullOrWhiteSpace(infoVerAttr?.InformationalVersion)
                ? infoVerAttr.InformationalVersion
                : asm.GetName().Version?.ToString() ?? "0.0.0";

            return new BenchmarkEnvironmentMetadata
            {
                OperatingSystem = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                DotNetRuntime = RuntimeInformation.FrameworkDescription,
                ProcessorCount = Environment.ProcessorCount,
                BuildConfiguration = string.IsNullOrWhiteSpace(configAttr?.Configuration) ? "Unknown" : configAttr.Configuration,
                ApplicationVersion = version,
                TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
        }
    }

    public sealed class BenchmarkStageMetrics
    {
        public string StageName { get; init; } = string.Empty;
        public int Iterations { get; init; }
        public double MinMs { get; init; }
        public double MedianMs { get; init; }
        public double MeanMs { get; init; }
        public double P95Ms { get; init; }
        public double MaxMs { get; init; }
        public double StdDevMs { get; init; }
        public double IqrMs { get; init; }
        public long AllocatedBytesMedian { get; init; }
        public long AllocatedBytesMean { get; init; }
        public double[] SamplesMs { get; init; } = Array.Empty<double>();
        public long[] AllocatedBytesSamples { get; init; } = Array.Empty<long>();

        public static BenchmarkStageMetrics Compute(
            string stageName,
            IReadOnlyList<double> samplesMs,
            IReadOnlyList<long> allocatedBytesSamples)
        {
            if (samplesMs == null || samplesMs.Count == 0)
            {
                return new BenchmarkStageMetrics { StageName = stageName };
            }

            var sortedMs = samplesMs.OrderBy(static x => x).ToArray();
            var meanMs = sortedMs.Average();
            var medianMs = Percentile(sortedMs, 0.50);
            var q1Ms = Percentile(sortedMs, 0.25);
            var q3Ms = Percentile(sortedMs, 0.75);
            var p95Ms = Percentile(sortedMs, 0.95);

            double variance = 0.0;
            for (int i = 0; i < sortedMs.Length; i++)
            {
                double diff = sortedMs[i] - meanMs;
                variance += diff * diff;
            }
            double stdDevMs = Math.Sqrt(variance / sortedMs.Length);

            long allocMedian = 0;
            long allocMean = 0;
            long[] allocSamples = allocatedBytesSamples != null && allocatedBytesSamples.Count > 0
                ? allocatedBytesSamples.ToArray()
                : Array.Empty<long>();
            if (allocSamples.Length > 0)
            {
                var sortedAlloc = allocSamples.OrderBy(static x => x).ToArray();
                allocMedian = sortedAlloc[sortedAlloc.Length / 2];
                allocMean = (long)Math.Round(sortedAlloc.Average());
            }

            return new BenchmarkStageMetrics
            {
                StageName = stageName,
                Iterations = sortedMs.Length,
                MinMs = Math.Round(sortedMs[0], 3),
                MedianMs = Math.Round(medianMs, 3),
                MeanMs = Math.Round(meanMs, 3),
                P95Ms = Math.Round(p95Ms, 3),
                MaxMs = Math.Round(sortedMs[^1], 3),
                StdDevMs = Math.Round(stdDevMs, 3),
                IqrMs = Math.Round(Math.Max(0.0, q3Ms - q1Ms), 3),
                AllocatedBytesMedian = allocMedian,
                AllocatedBytesMean = allocMean,
                SamplesMs = samplesMs.Select(static s => Math.Round(s, 3)).ToArray(),
                AllocatedBytesSamples = allocSamples
            };
        }

        private static double Percentile(double[] sorted, double p)
        {
            if (sorted.Length == 1)
            {
                return sorted[0];
            }

            double rank = p * (sorted.Length - 1);
            int lower = (int)Math.Floor(rank);
            int upper = (int)Math.Ceiling(rank);
            if (lower == upper)
            {
                return sorted[lower];
            }

            return sorted[lower] + ((sorted[upper] - sorted[lower]) * (rank - lower));
        }
    }

    public sealed class BenchmarkMemoryMetrics
    {
        public long PeakWorkingSetBytes { get; init; }
        public long WorkingSetBeforeBytes { get; init; }
        public long WorkingSetAfterBytes { get; init; }
        public long TotalAllocatedBytes { get; init; }
        public long ManagedHeapBytesAfterGc { get; init; }
        public int Gen0Collections { get; init; }
        public int Gen1Collections { get; init; }
        public int Gen2Collections { get; init; }
        public long DiskCacheBytes { get; init; }
        public long SqliteDatabaseBytes { get; init; }
        public long MmapSidecarBytes { get; init; }
        public long MemoryBudgetPeakReservedBytes { get; init; }
        public long MemoryBudgetPooledReuses { get; init; }
        public long MemoryBudgetBackpressureWaits { get; init; }
    }

    public sealed class BenchmarkIntegrityVerification
    {
        public bool Passed { get; init; }
        public bool VerifiedBeforeRecording { get; init; }
        public int ColdIndexedAssetCount { get; init; }
        public int WarmIndexedAssetCount { get; init; }
        public int QueryHitCount { get; init; }
        public int ExportedFileCount { get; init; }
        public int DecodedTextureCount { get; init; }
        public string ExportedFilesChecksumSha256 { get; init; } = string.Empty;
        public string? FailureReason { get; init; }
    }

    public sealed record BenchmarkIntegrityContext(
        int ColdIndexedAssetCount,
        int WarmIndexedAssetCount,
        int QueryHitCount,
        int ExportedFileCount,
        int DecodedTextureCount,
        string ExportedFilesChecksumSha256);

    public sealed class BenchmarkScenarioOptions
    {
        public string ScenarioName { get; init; } = "default";
        public BenchmarkScalePreset Scale { get; init; } = BenchmarkScalePreset.Custom;
        public string DatasetDirectory { get; init; } = string.Empty;
        public IReadOnlyList<string>? InputFiles { get; init; }
        public int WarmupIterations { get; init; } = 1;
        public int MeasuredIterations { get; init; } = 3;
        public string? QueryText { get; init; }
        public bool IncludeBatchExport { get; init; } = true;
        public int MaxBatchExportAssets { get; init; } = 64;
        public MemoryBudgetPolicy? MemoryBudgetPolicy { get; init; }
        public string? WorkingDirectory { get; init; }
        public Func<BenchmarkIntegrityContext, string?>? CustomIntegrityVerifier { get; init; }
        public bool ThrowOnIntegrityFailure { get; init; }
    }

    public sealed class BenchmarkRunReport
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; init; } = 1;
        public string ScenarioName { get; init; } = string.Empty;
        public bool IsValid { get; init; }
        public bool PerformanceRecorded { get; init; }
        public BenchmarkEnvironmentMetadata Environment { get; init; } = new();
        public BenchmarkDatasetManifest DatasetManifest { get; init; } = new();
        public BenchmarkIntegrityVerification Integrity { get; init; } = new();
        public BenchmarkStageMetrics? ColdOpenAndIndex { get; init; }
        public BenchmarkStageMetrics? WarmReopenFromCache { get; init; }
        public BenchmarkStageMetrics? QuerySearch { get; init; }
        public BenchmarkStageMetrics? ArenaFilter { get; init; }
        public BenchmarkStageMetrics? ArenaIncrementalRefinement { get; init; }
        public BenchmarkStageMetrics? ArenaSort { get; init; }
        public BenchmarkStageMetrics? QueryUnicode { get; init; }
        public BenchmarkStageMetrics? QueryRegex { get; init; }
        public BenchmarkStageMetrics? BatchExport { get; init; }
        public double ColdToWarmSpeedup { get; init; }
        public BenchmarkMemoryMetrics? Memory { get; init; }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteJson(string outputPath)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path must not be empty.", nameof(outputPath));
            }

            var fullPath = Path.GetFullPath(outputPath);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToJson(), Utf8NoBom);
        }

        public static BenchmarkRunReport FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new ArgumentException("JSON payload must not be empty.", nameof(json));
            }

            return JsonSerializer.Deserialize<BenchmarkRunReport>(json, JsonOptions)
                ?? throw new InvalidDataException("Unable to deserialize benchmark run report.");
        }

        public static BenchmarkRunReport ReadJson(string inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath))
            {
                throw new ArgumentException("Input path must not be empty.", nameof(inputPath));
            }

            return FromJson(File.ReadAllText(inputPath, Encoding.UTF8));
        }
    }

    /// <summary>
    /// Configurable ratio-based regression tolerance bounds applied when comparing a candidate
    /// benchmark report against a previously captured baseline measurement.
    /// </summary>
    public sealed class BenchmarkRegressionTolerance
    {
        private readonly double _maxLatencyRatio = 1.35;
        private readonly double _minLatencyFloorMs = 5.0;
        private readonly double _maxAllocationRatio = 1.25;
        private readonly long _minAllocationFloorBytes = 64 * 1024;
        private readonly double _maxPeakWorkingSetRatio = 1.25;
        private readonly double _maxDiskCacheRatio = 1.25;

        public double MaxLatencyRatio
        {
            get => _maxLatencyRatio;
            init => _maxLatencyRatio = ValidateRatio(value, nameof(MaxLatencyRatio));
        }

        public double MinLatencyFloorMs
        {
            get => _minLatencyFloorMs;
            init => _minLatencyFloorMs = ValidateNonNegative(value, nameof(MinLatencyFloorMs));
        }

        public double MaxAllocationRatio
        {
            get => _maxAllocationRatio;
            init => _maxAllocationRatio = ValidateRatio(value, nameof(MaxAllocationRatio));
        }

        public long MinAllocationFloorBytes
        {
            get => _minAllocationFloorBytes;
            init
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(MinAllocationFloorBytes), value, "Allocation floor must be non-negative.");
                }
                _minAllocationFloorBytes = value;
            }
        }

        public double MaxPeakWorkingSetRatio
        {
            get => _maxPeakWorkingSetRatio;
            init => _maxPeakWorkingSetRatio = ValidateRatio(value, nameof(MaxPeakWorkingSetRatio));
        }

        public double MaxDiskCacheRatio
        {
            get => _maxDiskCacheRatio;
            init => _maxDiskCacheRatio = ValidateRatio(value, nameof(MaxDiskCacheRatio));
        }

        public bool RequireDatasetManifestMatch { get; init; } = true;

        private static double ValidateRatio(double value, string paramName)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 1.0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be >= 1.0.");
            }
            return value;
        }

        private static double ValidateNonNegative(double value, string paramName)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
            {
                throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be non-negative.");
            }
            return value;
        }
    }

    public sealed record BenchmarkMetricDelta(
        string MetricName,
        double BaselineValue,
        double CandidateValue,
        double Ratio,
        double AllowedRatio,
        bool Regressed,
        string Summary);

    public sealed class BenchmarkComparisonResult
    {
        public bool Passed { get; init; }
        public bool ManifestMatched { get; init; }
        public string? FailureReason { get; init; }
        public IReadOnlyList<BenchmarkMetricDelta> MetricDeltas { get; init; } = Array.Empty<BenchmarkMetricDelta>();
        public IReadOnlyList<BenchmarkMetricDelta> Regressions { get; init; } = Array.Empty<BenchmarkMetricDelta>();
    }

    /// <summary>
    /// Reproducible, headless benchmark and memory-regression runner covering cold open/indexing,
    /// warm SQLite+mmap reopen, query/search, and verified batch export on real or synthetic Unity datasets.
    /// </summary>
    public static class PerformanceBenchmarkSuite
    {
        public static BenchmarkRunReport Run(
            BenchmarkScenarioOptions options,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (string.IsNullOrWhiteSpace(options.DatasetDirectory))
            {
                throw new ArgumentException("DatasetDirectory must be provided.", nameof(options));
            }

            int warmupIterations = Math.Max(0, options.WarmupIterations);
            int measuredIterations = Math.Max(1, options.MeasuredIterations);
            int totalRounds = warmupIterations + measuredIterations;

            var envMeta = BenchmarkEnvironmentMetadata.Capture();
            var manifest = BenchmarkDatasetManifest.ComputeForDirectory(
                options.DatasetDirectory,
                options.ScenarioName,
                options.Scale,
                options.InputFiles,
                cancellationToken);

            var explicitInputFiles = options.InputFiles != null && options.InputFiles.Count > 0
                ? options.InputFiles.Select(Path.GetFullPath).ToArray()
                : null;

            var baseWorkDir = string.IsNullOrWhiteSpace(options.WorkingDirectory)
                ? Path.GetTempPath()
                : options.WorkingDirectory;
            var tempRoot = Path.Combine(baseWorkDir, "AssetStudio_PerfBench_" + Guid.NewGuid().ToString("N"));
            var cacheDir = Path.Combine(tempRoot, "IndexCache");
            var previewCacheDir = Path.Combine(tempRoot, "PreviewCache");
            var decompressedCacheDir = Path.Combine(tempRoot, "DecompressedCache");

            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(previewCacheDir);
            Directory.CreateDirectory(decompressedCacheDir);

            try
            {
                var coldMs = new List<double>(measuredIterations);
                var coldAlloc = new List<long>(measuredIterations);
                var warmMs = new List<double>(measuredIterations);
                var warmAlloc = new List<long>(measuredIterations);
                var queryMs = new List<double>(measuredIterations);
                var queryAlloc = new List<long>(measuredIterations);
                var arenaFilterMs = new List<double>(measuredIterations);
                var arenaFilterAlloc = new List<long>(measuredIterations);
                var arenaIncrementalMs = new List<double>(measuredIterations);
                var arenaIncrementalAlloc = new List<long>(measuredIterations);
                var arenaSortMs = new List<double>(measuredIterations);
                var arenaSortAlloc = new List<long>(measuredIterations);
                var unicodeQueryMs = new List<double>(measuredIterations);
                var unicodeQueryAlloc = new List<long>(measuredIterations);
                var regexQueryMs = new List<double>(measuredIterations);
                var regexQueryAlloc = new List<long>(measuredIterations);
                var exportMs = options.IncludeBatchExport ? new List<double>(measuredIterations) : null;
                var exportAlloc = options.IncludeBatchExport ? new List<long>(measuredIterations) : null;
                var arenaQueryDelegates = CachedAssetListQueryDelegates.Value;

                var observability = new CacheObservabilityService(cacheDir, previewCacheDir, decompressedCacheDir);
                using var budgetTracker = new MemoryBudgetTracker(options.MemoryBudgetPolicy ?? MemoryBudgetPolicy.Default);

                long workingSetBefore = 0;
                long workingSetAfter = 0;
                long maxObservedWorkingSet = 0;
                long totalAllocStart = 0;
                long totalAllocDelta = 0;
                int gen0Start = 0;
                int gen1Start = 0;
                int gen2Start = 0;
                int gen0Delta = 0;
                int gen1Delta = 0;
                int gen2Delta = 0;
                long sqliteDbBytes = 0;
                long sidecarBytes = 0;
                long diskCacheBytes = 0;

                int verifiedColdCount = 0;
                int verifiedWarmCount = 0;
                int verifiedQueryHits = 0;
                int verifiedExportedFiles = 0;
                int verifiedDecodedTextures = 0;
                string? referenceExportChecksum = null;
                string? integrityFailure = null;
                string resolvedQueryText = options.QueryText?.Trim() ?? string.Empty;

                for (int round = 0; round < totalRounds; round++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool isMeasured = round >= warmupIterations;

                    if (round == warmupIterations)
                    {
                        ForceFullGc();
                        using (var p = Process.GetCurrentProcess())
                        {
                            p.Refresh();
                            workingSetBefore = p.WorkingSet64;
                            maxObservedWorkingSet = Math.Max(maxObservedWorkingSet, p.WorkingSet64);
                        }

                        totalAllocStart = GC.GetTotalAllocatedBytes(precise: false);
                        gen0Start = GC.CollectionCount(0);
                        gen1Start = GC.CollectionCount(1);
                        gen2Start = GC.CollectionCount(2);
                    }

                    // --- Stage 1: Cold Open + Indexing + Persistent Cache Save ---
                    SqliteConnection.ClearAllPools();
                    observability.SafeClearCache(clearIndexCache: true, clearPreviewCache: true, clearDecompressedCache: true);

                    long allocBeforeCold = GC.GetTotalAllocatedBytes(precise: false);
                    var swCold = Stopwatch.StartNew();
                    var coldScan = ProjectScanner.ScanFolder(options.DatasetDirectory, cancellationToken);
                    int roundColdCount;
                    string coldSignature;
                    string? discoveredAssetName = null;
                    using (var manager = new AssetsManager
                    {
                        LazyLoading = true,
                        ProjectRoot = Path.GetFullPath(options.DatasetDirectory),
                        MemoryBudget = budgetTracker
                    })
                    using (var cache = new SQLiteProjectIndexCache(cacheDir))
                    {
                        if (explicitInputFiles != null)
                        {
                            manager.LoadFiles(explicitInputFiles, cancellationToken);
                        }
                        else
                        {
                            manager.LoadFolder(options.DatasetDirectory, cancellationToken);
                        }

                        var arena = manager.ProjectIndex.Arena;
                        roundColdCount = arena.Count;
                        discoveredAssetName = FindFirstNonEmptyAssetName(arena);
                        coldSignature = cache.GetFolderSignature(coldScan);
                        var unityVer = manager.assetsFileList.FirstOrDefault()?.unityVersion ?? string.Empty;
                        bool saved = cache.SaveIndexCache(
                            options.DatasetDirectory,
                            coldSignature,
                            coldScan,
                            unityVer,
                            arena,
                            preserveSemanticRelations: false,
                            markIndexingCompleted: true);
                        if (!saved)
                        {
                            integrityFailure ??= "SQLiteProjectIndexCache.SaveIndexCache returned false during cold indexing.";
                        }
                    }
                    swCold.Stop();
                    long allocColdDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeCold);

                    if (string.IsNullOrEmpty(resolvedQueryText))
                    {
                        resolvedQueryText = !string.IsNullOrWhiteSpace(discoveredAssetName)
                            ? discoveredAssetName
                            : "type:Texture2D";
                    }

                    if (roundColdCount <= 0)
                    {
                        integrityFailure ??= "Cold indexing discovered 0 assets in the benchmark dataset.";
                    }
                    else if (verifiedColdCount > 0 && verifiedColdCount != roundColdCount)
                    {
                        integrityFailure ??= $"Non-deterministic cold indexed asset count: round {round} had {roundColdCount}, expected {verifiedColdCount}.";
                    }
                    else
                    {
                        verifiedColdCount = roundColdCount;
                    }

                    if (isMeasured)
                    {
                        coldMs.Add(swCold.Elapsed.TotalMilliseconds);
                        coldAlloc.Add(allocColdDelta);
                    }

                    if (round == totalRounds - 1)
                    {
                        var diskReport = observability.InspectDiskUsageAndHealth();
                        sqliteDbBytes = diskReport.SqliteIndexUsage.TotalBytes;
                        sidecarBytes = diskReport.MmapSidecarUsage.TotalBytes;
                        diskCacheBytes = diskReport.TotalBytes;
                    }

                    // --- Stage 2: Warm Reopen from SQLite/mmap Cache ---
                    SqliteConnection.ClearAllPools();
                    long allocBeforeWarm = GC.GetTotalAllocatedBytes(precise: false);
                    var swWarm = Stopwatch.StartNew();
                    var warmScan = ProjectScanner.ScanFolder(options.DatasetDirectory, cancellationToken);
                    var warmIndex = new ProjectIndex();
                    int roundWarmCount;
                    string warmSignature;
                    using (var warmCache = new SQLiteProjectIndexCache(cacheDir))
                    {
                        warmSignature = warmCache.GetFolderSignature(warmScan);
                        bool loaded = warmCache.LoadIndexCacheIntoProjectIndex(options.DatasetDirectory, warmSignature, warmIndex, out _);
                        roundWarmCount = warmIndex.Count;
                        if (!loaded)
                        {
                            integrityFailure ??= "Warm cache reopen failed to hydrate index from SQLite/mmap sidecar.";
                        }
                    }
                    swWarm.Stop();
                    long allocWarmDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeWarm);

                    verifiedWarmCount = roundWarmCount;
                    if (roundWarmCount != roundColdCount)
                    {
                        integrityFailure ??= $"Warm reopen asset count ({roundWarmCount}) did not match cold indexed count ({roundColdCount}).";
                    }

                    if (isMeasured)
                    {
                        warmMs.Add(swWarm.Elapsed.TotalMilliseconds);
                        warmAlloc.Add(allocWarmDelta);
                    }

                    // Query and search on hydrated ProjectIndex
                    long allocBeforeQuery = GC.GetTotalAllocatedBytes(precise: false);
                    var swQuery = Stopwatch.StartNew();
                    var queryResult = GlobalProjectQueryService.SearchAssets(
                        new GlobalSearchQuery
                        {
                            QueryText = resolvedQueryText,
                            MaxResults = 500
                        },
                        warmIndex,
                        ct: cancellationToken);
                    swQuery.Stop();
                    long allocQueryDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeQuery);

                    if (!string.IsNullOrEmpty(queryResult.ErrorMessage))
                    {
                        integrityFailure ??= $"Query stage returned error: {queryResult.ErrorMessage}";
                    }
                    verifiedQueryHits = queryResult.Hits.Count;

                    if (warmIndex.Count > 0)
                    {
                        var warmArena = warmIndex.Arena;
                        var arenaProbeQuery = !string.IsNullOrWhiteSpace(discoveredAssetName)
                            ? discoveredAssetName.Trim()
                            : (resolvedQueryText.StartsWith("type:", StringComparison.OrdinalIgnoreCase) ? "a" : resolvedQueryText);
                        var unicodeProbeQuery = ContainsNonAscii(arenaProbeQuery) ? arenaProbeQuery : "café_日本語";
                        var regexProbePattern = BuildRegexProbePattern(arenaProbeQuery);

                        if (arenaQueryDelegates != null)
                        {
                            var allIndices = new int[warmArena.Count];
                            for (int i = 0; i < allIndices.Length; i++)
                            {
                                allIndices[i] = i;
                            }

                            long allocBeforeArenaFilter = GC.GetTotalAllocatedBytes(precise: false);
                            var swArenaFilter = Stopwatch.StartNew();
                            _ = arenaQueryDelegates.FilterArena(warmArena, allIndices, allIndices.Length, null, null, arenaProbeQuery, cancellationToken);
                            swArenaFilter.Stop();
                            long allocArenaFilterDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeArenaFilter);

                            var prefixLengths = BuildArenaPrefixLengths(arenaProbeQuery);
                            long allocBeforeIncremental = GC.GetTotalAllocatedBytes(precise: false);
                            var swIncremental = Stopwatch.StartNew();
                            int[] narrowed = allIndices;
                            for (int i = 0; i < prefixLengths.Count; i++)
                            {
                                var prefix = arenaProbeQuery.Substring(0, prefixLengths[i]);
                                narrowed = arenaQueryDelegates.FilterArena(warmArena, narrowed, narrowed.Length, null, null, prefix, cancellationToken);
                            }
                            swIncremental.Stop();
                            long allocIncrementalDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeIncremental);

                            var sortByNameIndices = (int[])allIndices.Clone();
                            var sortByPathIdIndices = (int[])allIndices.Clone();
                            long allocBeforeSort = GC.GetTotalAllocatedBytes(precise: false);
                            var swSort = Stopwatch.StartNew();
                            arenaQueryDelegates.SortArenaInPlace(warmArena, sortByNameIndices, sortByNameIndices.Length, "Name", false);
                            arenaQueryDelegates.SortArenaInPlace(warmArena, sortByPathIdIndices, sortByPathIdIndices.Length, "PathID", true);
                            swSort.Stop();
                            long allocSortDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeSort);

                            if (isMeasured)
                            {
                                arenaFilterMs.Add(swArenaFilter.Elapsed.TotalMilliseconds);
                                arenaFilterAlloc.Add(allocArenaFilterDelta);
                                arenaIncrementalMs.Add(swIncremental.Elapsed.TotalMilliseconds);
                                arenaIncrementalAlloc.Add(allocIncrementalDelta);
                                arenaSortMs.Add(swSort.Elapsed.TotalMilliseconds);
                                arenaSortAlloc.Add(allocSortDelta);
                            }
                        }

                        long allocBeforeUnicode = GC.GetTotalAllocatedBytes(precise: false);
                        var swUnicode = Stopwatch.StartNew();
                        var unicodeResult = GlobalProjectQueryService.SearchAssets(
                            new GlobalSearchQuery
                            {
                                QueryText = unicodeProbeQuery,
                                MaxResults = 500
                            },
                            warmIndex,
                            ct: cancellationToken);
                        swUnicode.Stop();
                        long allocUnicodeDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeUnicode);
                        if (!string.IsNullOrEmpty(unicodeResult.ErrorMessage))
                        {
                            integrityFailure ??= $"Unicode query probe returned error: {unicodeResult.ErrorMessage}";
                        }

                        long allocBeforeRegex = GC.GetTotalAllocatedBytes(precise: false);
                        var swRegex = Stopwatch.StartNew();
                        var regexResult = GlobalProjectQueryService.SearchAssets(
                            new GlobalSearchQuery
                            {
                                QueryText = regexProbePattern,
                                UseRegex = true,
                                MaxResults = 500
                            },
                            warmIndex,
                            ct: cancellationToken);
                        swRegex.Stop();
                        long allocRegexDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeRegex);
                        if (!string.IsNullOrEmpty(regexResult.ErrorMessage))
                        {
                            integrityFailure ??= $"Regex query probe returned error: {regexResult.ErrorMessage}";
                        }

                        if (isMeasured)
                        {
                            unicodeQueryMs.Add(swUnicode.Elapsed.TotalMilliseconds);
                            unicodeQueryAlloc.Add(allocUnicodeDelta);
                            regexQueryMs.Add(swRegex.Elapsed.TotalMilliseconds);
                            regexQueryAlloc.Add(allocRegexDelta);
                        }
                    }

                    warmIndex.Clear();

                    if (isMeasured)
                    {
                        queryMs.Add(swQuery.Elapsed.TotalMilliseconds);
                        queryAlloc.Add(allocQueryDelta);
                    }

                    if (options.IncludeBatchExport)
                    {
                        var exportOutDir = Path.Combine(tempRoot, $"Export_{round}");
                        Directory.CreateDirectory(exportOutDir);
                        try
                        {
                            long allocBeforeExport = GC.GetTotalAllocatedBytes(precise: false);
                            var swExport = Stopwatch.StartNew();
                            var exportOutcome = RunVerifiedBatchExport(
                                options.DatasetDirectory,
                                explicitInputFiles,
                                exportOutDir,
                                options.MaxBatchExportAssets,
                                budgetTracker,
                                cancellationToken);
                            swExport.Stop();
                            long allocExportDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBeforeExport);

                            verifiedExportedFiles = exportOutcome.ExportedFileCount;
                            verifiedDecodedTextures = exportOutcome.DecodedTextureCount;

                            if (exportOutcome.ExportedFileCount <= 0)
                            {
                                integrityFailure ??= "Batch export produced 0 output files.";
                            }
                            else if (exportOutcome.EmptyFileCount > 0)
                            {
                                integrityFailure ??= $"Batch export produced {exportOutcome.EmptyFileCount} empty file(s).";
                            }
                            else if (referenceExportChecksum == null)
                            {
                                referenceExportChecksum = exportOutcome.AggregateSha256;
                            }
                            else if (!string.Equals(referenceExportChecksum, exportOutcome.AggregateSha256, StringComparison.Ordinal))
                            {
                                integrityFailure ??= $"Batch export output checksum mismatch across rounds ({referenceExportChecksum} vs {exportOutcome.AggregateSha256}).";
                            }

                            if (isMeasured)
                            {
                                exportMs!.Add(swExport.Elapsed.TotalMilliseconds);
                                exportAlloc!.Add(allocExportDelta);
                            }
                        }
                        finally
                        {
                            TryDeleteDirectory(exportOutDir);
                        }
                    }

                    using (var proc = Process.GetCurrentProcess())
                    {
                        proc.Refresh();
                        maxObservedWorkingSet = Math.Max(maxObservedWorkingSet, proc.WorkingSet64);
                    }
                }

                // Capture post-measurement GC & working set deltas
                totalAllocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - totalAllocStart);
                gen0Delta = Math.Max(0, GC.CollectionCount(0) - gen0Start);
                gen1Delta = Math.Max(0, GC.CollectionCount(1) - gen1Start);
                gen2Delta = Math.Max(0, GC.CollectionCount(2) - gen2Start);

                long managedAfterGc;
                ForceFullGc();
                managedAfterGc = GC.GetTotalMemory(forceFullCollection: true);

                long peakWorkingSet;
                using (var proc = Process.GetCurrentProcess())
                {
                    proc.Refresh();
                    workingSetAfter = proc.WorkingSet64;
                    peakWorkingSet = Math.Max(proc.PeakWorkingSet64, maxObservedWorkingSet);
                }

                // --- Integrity Gate BEFORE recording performance results ---
                var integrityCtx = new BenchmarkIntegrityContext(
                    ColdIndexedAssetCount: verifiedColdCount,
                    WarmIndexedAssetCount: verifiedWarmCount,
                    QueryHitCount: verifiedQueryHits,
                    ExportedFileCount: verifiedExportedFiles,
                    DecodedTextureCount: verifiedDecodedTextures,
                    ExportedFilesChecksumSha256: referenceExportChecksum ?? string.Empty);

                if (integrityFailure == null && options.CustomIntegrityVerifier != null)
                {
                    var customError = options.CustomIntegrityVerifier(integrityCtx);
                    if (!string.IsNullOrWhiteSpace(customError))
                    {
                        integrityFailure = customError;
                    }
                }

                bool integrityPassed = string.IsNullOrEmpty(integrityFailure);
                var integritySummary = new BenchmarkIntegrityVerification
                {
                    Passed = integrityPassed,
                    VerifiedBeforeRecording = true,
                    ColdIndexedAssetCount = verifiedColdCount,
                    WarmIndexedAssetCount = verifiedWarmCount,
                    QueryHitCount = verifiedQueryHits,
                    ExportedFileCount = verifiedExportedFiles,
                    DecodedTextureCount = verifiedDecodedTextures,
                    ExportedFilesChecksumSha256 = referenceExportChecksum ?? string.Empty,
                    FailureReason = integrityFailure
                };

                if (!integrityPassed)
                {
                    if (options.ThrowOnIntegrityFailure)
                    {
                        throw new InvalidDataException($"Benchmark integrity verification failed before recording metrics: {integrityFailure}");
                    }

                    return new BenchmarkRunReport
                    {
                        ScenarioName = options.ScenarioName,
                        IsValid = false,
                        PerformanceRecorded = false,
                        Environment = envMeta,
                        DatasetManifest = manifest,
                        Integrity = integritySummary
                    };
                }

                var coldMetrics = BenchmarkStageMetrics.Compute("Cold open and index", coldMs, coldAlloc);
                var warmMetrics = BenchmarkStageMetrics.Compute("Warm reopen from cache", warmMs, warmAlloc);
                var queryMetrics = BenchmarkStageMetrics.Compute("Query search", queryMs, queryAlloc);
                var arenaFilterMetrics = ComputeOptionalStage("Arena filter", arenaFilterMs, arenaFilterAlloc);
                var arenaIncrementalMetrics = ComputeOptionalStage("Arena incremental refinement", arenaIncrementalMs, arenaIncrementalAlloc);
                var arenaSortMetrics = ComputeOptionalStage("Arena sort", arenaSortMs, arenaSortAlloc);
                var unicodeQueryMetrics = ComputeOptionalStage("Unicode query search", unicodeQueryMs, unicodeQueryAlloc);
                var regexQueryMetrics = ComputeOptionalStage("Regex query search", regexQueryMs, regexQueryAlloc);
                var exportMetrics = exportMs != null
                    ? BenchmarkStageMetrics.Compute("Batch decode and export", exportMs, exportAlloc!)
                    : null;

                double speedup = warmMetrics.MedianMs > 0.001
                    ? Math.Round(coldMetrics.MedianMs / warmMetrics.MedianMs, 2)
                    : 0.0;

                var budgetSnap = budgetTracker.GetSnapshot();
                var memoryMetrics = new BenchmarkMemoryMetrics
                {
                    PeakWorkingSetBytes = peakWorkingSet,
                    WorkingSetBeforeBytes = workingSetBefore,
                    WorkingSetAfterBytes = workingSetAfter,
                    TotalAllocatedBytes = totalAllocDelta,
                    ManagedHeapBytesAfterGc = managedAfterGc,
                    Gen0Collections = gen0Delta,
                    Gen1Collections = gen1Delta,
                    Gen2Collections = gen2Delta,
                    DiskCacheBytes = diskCacheBytes,
                    SqliteDatabaseBytes = sqliteDbBytes,
                    MmapSidecarBytes = sidecarBytes,
                    MemoryBudgetPeakReservedBytes = budgetSnap.PeakReservedBytes,
                    MemoryBudgetPooledReuses = budgetSnap.PooledBufferReuses,
                    MemoryBudgetBackpressureWaits = budgetSnap.BackpressureWaits
                };

                return new BenchmarkRunReport
                {
                    ScenarioName = options.ScenarioName,
                    IsValid = true,
                    PerformanceRecorded = true,
                    Environment = envMeta,
                    DatasetManifest = manifest,
                    Integrity = integritySummary,
                    ColdOpenAndIndex = coldMetrics,
                    WarmReopenFromCache = warmMetrics,
                    QuerySearch = queryMetrics,
                    ArenaFilter = arenaFilterMetrics,
                    ArenaIncrementalRefinement = arenaIncrementalMetrics,
                    ArenaSort = arenaSortMetrics,
                    QueryUnicode = unicodeQueryMetrics,
                    QueryRegex = regexQueryMetrics,
                    BatchExport = exportMetrics,
                    ColdToWarmSpeedup = speedup,
                    Memory = memoryMetrics
                };
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(tempRoot);
            }
        }

        public static BenchmarkComparisonResult CompareWithBaseline(
            BenchmarkRunReport baseline,
            BenchmarkRunReport candidate,
            BenchmarkRegressionTolerance tolerance)
        {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(candidate);
            ArgumentNullException.ThrowIfNull(tolerance);

            if (!baseline.IsValid || !baseline.PerformanceRecorded)
            {
                return new BenchmarkComparisonResult
                {
                    Passed = false,
                    ManifestMatched = false,
                    FailureReason = $"Baseline report failed integrity verification: {baseline.Integrity.FailureReason ?? "unverified baseline"}."
                };
            }

            if (!candidate.IsValid || !candidate.PerformanceRecorded)
            {
                return new BenchmarkComparisonResult
                {
                    Passed = false,
                    ManifestMatched = false,
                    FailureReason = $"Candidate report failed integrity verification: {candidate.Integrity.FailureReason ?? "unverified candidate"}."
                };
            }

            bool manifestMatched = string.Equals(
                baseline.DatasetManifest.ManifestSha256,
                candidate.DatasetManifest.ManifestSha256,
                StringComparison.Ordinal);
            if (tolerance.RequireDatasetManifestMatch && !manifestMatched)
            {
                return new BenchmarkComparisonResult
                {
                    Passed = false,
                    ManifestMatched = false,
                    FailureReason = $"Dataset manifest SHA-256 mismatch: baseline={baseline.DatasetManifest.ManifestSha256}, candidate={candidate.DatasetManifest.ManifestSha256}."
                };
            }

            var deltas = new List<BenchmarkMetricDelta>();

            CompareStage(deltas, "ColdOpenAndIndex", baseline.ColdOpenAndIndex, candidate.ColdOpenAndIndex, tolerance);
            CompareStage(deltas, "WarmReopenFromCache", baseline.WarmReopenFromCache, candidate.WarmReopenFromCache, tolerance);
            CompareStage(deltas, "QuerySearch", baseline.QuerySearch, candidate.QuerySearch, tolerance);
            CompareStage(deltas, "ArenaFilter", baseline.ArenaFilter, candidate.ArenaFilter, tolerance);
            CompareStage(deltas, "ArenaIncrementalRefinement", baseline.ArenaIncrementalRefinement, candidate.ArenaIncrementalRefinement, tolerance);
            CompareStage(deltas, "ArenaSort", baseline.ArenaSort, candidate.ArenaSort, tolerance);
            CompareStage(deltas, "QueryUnicode", baseline.QueryUnicode, candidate.QueryUnicode, tolerance);
            CompareStage(deltas, "QueryRegex", baseline.QueryRegex, candidate.QueryRegex, tolerance);
            CompareStage(deltas, "BatchExport", baseline.BatchExport, candidate.BatchExport, tolerance);

            if (baseline.Memory != null && candidate.Memory != null)
            {
                AddRatioDelta(
                    deltas,
                    "Memory.PeakWorkingSetBytes",
                    baseline.Memory.PeakWorkingSetBytes,
                    candidate.Memory.PeakWorkingSetBytes,
                    floor: 1.0,
                    tolerance.MaxPeakWorkingSetRatio);

                AddRatioDelta(
                    deltas,
                    "Memory.TotalAllocatedBytes",
                    baseline.Memory.TotalAllocatedBytes,
                    candidate.Memory.TotalAllocatedBytes,
                    floor: tolerance.MinAllocationFloorBytes,
                    tolerance.MaxAllocationRatio);

                AddRatioDelta(
                    deltas,
                    "Memory.DiskCacheBytes",
                    baseline.Memory.DiskCacheBytes,
                    candidate.Memory.DiskCacheBytes,
                    floor: 4096.0,
                    tolerance.MaxDiskCacheRatio);
            }

            var regressions = deltas.Where(static d => d.Regressed).ToList();
            return new BenchmarkComparisonResult
            {
                Passed = regressions.Count == 0,
                ManifestMatched = manifestMatched,
                FailureReason = regressions.Count > 0
                    ? string.Join("; ", regressions.Select(static r => r.Summary))
                    : null,
                MetricDeltas = deltas,
                Regressions = regressions
            };
        }

        private static void CompareStage(
            List<BenchmarkMetricDelta> deltas,
            string prefix,
            BenchmarkStageMetrics? baselineStage,
            BenchmarkStageMetrics? candidateStage,
            BenchmarkRegressionTolerance tolerance)
        {
            if (baselineStage == null || candidateStage == null)
            {
                return;
            }

            AddRatioDelta(
                deltas,
                $"{prefix}.MedianMs",
                baselineStage.MedianMs,
                candidateStage.MedianMs,
                floor: tolerance.MinLatencyFloorMs,
                tolerance.MaxLatencyRatio);

            if (baselineStage.AllocatedBytesMedian > 0 || candidateStage.AllocatedBytesMedian > 0)
            {
                AddRatioDelta(
                    deltas,
                    $"{prefix}.AllocatedBytesMedian",
                    baselineStage.AllocatedBytesMedian,
                    candidateStage.AllocatedBytesMedian,
                    floor: tolerance.MinAllocationFloorBytes,
                    tolerance.MaxAllocationRatio);
            }
        }

        private static void AddRatioDelta(
            List<BenchmarkMetricDelta> deltas,
            string metricName,
            double baselineVal,
            double candidateVal,
            double floor,
            double allowedRatio)
        {
            double denominator = Math.Max(baselineVal, Math.Max(floor, 0.0001));
            double ratio = candidateVal / denominator;
            bool regressed = candidateVal > denominator * allowedRatio;
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{metricName}: baseline={baselineVal:0.###}, candidate={candidateVal:0.###}, ratio={ratio:0.000}x (limit {allowedRatio:0.000}x)");
            deltas.Add(new BenchmarkMetricDelta(
                MetricName: metricName,
                BaselineValue: baselineVal,
                CandidateValue: candidateVal,
                Ratio: Math.Round(ratio, 4),
                AllowedRatio: allowedRatio,
                Regressed: regressed,
                Summary: summary));
        }

        private readonly record struct BatchExportOutcome(
            int ExportedFileCount,
            int DecodedTextureCount,
            int EmptyFileCount,
            string AggregateSha256);

        private static BatchExportOutcome RunVerifiedBatchExport(
            string datasetDirectory,
            string[]? explicitInputFiles,
            string outputDirectory,
            int maxExportAssets,
            MemoryBudgetTracker budgetTracker,
            CancellationToken cancellationToken)
        {
            int exportedFiles = 0;
            int decodedTextures = 0;
            int emptyFiles = 0;

            using (var manager = new AssetsManager
            {
                LazyLoading = false,
                ProjectRoot = Path.GetFullPath(datasetDirectory),
                MemoryBudget = budgetTracker
            })
            {
                if (explicitInputFiles != null)
                {
                    manager.LoadFiles(explicitInputFiles, cancellationToken);
                }
                else
                {
                    manager.LoadFolder(datasetDirectory, cancellationToken);
                }

                // Deterministic object ordering for stable cross-run SHA-256 verification.
                var orderedObjects = manager.assetsFileList
                    .OrderBy(static f => f.fileName, StringComparer.OrdinalIgnoreCase)
                    .SelectMany(static f => f.Objects.OrderBy(static o => o.m_PathID))
                    .ToList();

                int limit = maxExportAssets > 0 ? maxExportAssets : int.MaxValue;
                for (int i = 0; i < orderedObjects.Count && exportedFiles < limit; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var obj = orderedObjects[i];
                    var baseFileName = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{obj.assetsFile.fileName}_{obj.m_PathID}_{obj.type}");

                    switch (obj)
                    {
                        case TextAsset textAsset when textAsset.m_Script != null && textAsset.m_Script.Length > 0:
                            {
                                var target = Path.Combine(outputDirectory, baseFileName + ".txt");
                                File.WriteAllBytes(target, textAsset.m_Script);
                                exportedFiles++;
                                break;
                            }
                        case Texture2D texture when texture.m_Width > 0 && texture.m_Height > 0:
                            {
                                var converter = new Texture2DConverter(texture);
                                if (converter.CanDecode())
                                {
                                    long rgbaBytesLong = (long)texture.m_Width * texture.m_Height * 4L;
                                    if (rgbaBytesLong > 0 && rgbaBytesLong <= int.MaxValue)
                                    {
                                        int rgbaBytes = (int)rgbaBytesLong;
                                        using var pooledOut = budgetTracker.RentBuffer(rgbaBytes, MemoryBudgetCategory.Export, WorkPriority.Batch, cancellationToken: cancellationToken);
                                        if (converter.DecodeTexture2D(pooledOut.Span))
                                        {
                                            decodedTextures++;
                                            var target = Path.Combine(outputDirectory, baseFileName + ".rgba.sha256");
                                            var pixelHash = Convert.ToHexStringLower(SHA256.HashData(pooledOut.Span));
                                            File.WriteAllText(target, $"{texture.m_Width}x{texture.m_Height}:{pixelHash}", Encoding.UTF8);
                                            exportedFiles++;
                                        }
                                    }
                                }
                                break;
                            }
                        case Shader shader:
                            {
                                var shaderText = shader.Convert();
                                if (!string.IsNullOrEmpty(shaderText))
                                {
                                    var target = Path.Combine(outputDirectory, baseFileName + ".shader");
                                    File.WriteAllText(target, shaderText, Encoding.UTF8);
                                    exportedFiles++;
                                }
                                break;
                            }
                        case AudioClip audioClip:
                            {
                                var audioConverter = new AudioClipConverter(audioClip);
                                var wav = audioConverter.ConvertToWav();
                                if (wav != null && wav.Length > 0)
                                {
                                    var target = Path.Combine(outputDirectory, baseFileName + ".wav");
                                    File.WriteAllBytes(target, wav);
                                    exportedFiles++;
                                }
                                break;
                            }
                        case Material material:
                            {
                                var target = Path.Combine(outputDirectory, baseFileName + ".mat");
                                if (AssetExportHelper.ExportMaterialToFile(material, baseFileName, outputDirectory, target, ImageFormat.Png))
                                {
                                    exportedFiles++;
                                }
                                break;
                            }
                    }
                }
            }

            var producedFiles = Directory.Exists(outputDirectory)
                ? Directory.GetFiles(outputDirectory, "*", SearchOption.AllDirectories)
                    .OrderBy(static p => p, StringComparer.Ordinal)
                    .ToArray()
                : Array.Empty<string>();

            using var aggHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int i = 0; i < producedFiles.Length; i++)
            {
                var info = new FileInfo(producedFiles[i]);
                if (info.Length == 0)
                {
                    emptyFiles++;
                }

                var rel = Path.GetRelativePath(outputDirectory, producedFiles[i]).Replace('\\', '/');
                var fileSha = CacheLifecycleManager.ComputeFileSha256(producedFiles[i]);
                aggHash.AppendData(Encoding.UTF8.GetBytes($"{rel}|{info.Length}|{fileSha}\n"));
            }

            return new BatchExportOutcome(
                ExportedFileCount: producedFiles.Length,
                DecodedTextureCount: decodedTextures,
                EmptyFileCount: emptyFiles,
                AggregateSha256: Convert.ToHexStringLower(aggHash.GetHashAndReset()));
        }

        private sealed record AssetListQueryProbeDelegates(
            Func<AssetIndexArena, int[], int, AssetClassItem?, HashSet<ClassIDType>?, string?, CancellationToken, int[]> FilterArena,
            Action<AssetIndexArena, int[], int, string?, bool> SortArenaInPlace);

        private static readonly Lazy<AssetListQueryProbeDelegates?> CachedAssetListQueryDelegates = new(BindAssetListQueryDelegates);

        private static AssetListQueryProbeDelegates? BindAssetListQueryDelegates()
        {
            var queryType = typeof(AssetItem).Assembly.GetType("AssetStudio.Models.AssetListQuery", throwOnError: false);
            if (queryType == null)
            {
                Logger.Warning("Benchmark suite could not resolve AssetStudio.Models.AssetListQuery; skipping arena filter/sort probes.");
                return null;
            }

            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var filterMethod = queryType.GetMethod(
                "FilterArena",
                flags,
                binder: null,
                types: new[]
                {
                    typeof(AssetIndexArena),
                    typeof(int[]),
                    typeof(int),
                    typeof(AssetClassItem),
                    typeof(HashSet<ClassIDType>),
                    typeof(string),
                    typeof(CancellationToken)
                },
                modifiers: null);
            var sortMethod = queryType.GetMethod(
                "SortArenaInPlace",
                flags,
                binder: null,
                types: new[]
                {
                    typeof(AssetIndexArena),
                    typeof(int[]),
                    typeof(int),
                    typeof(string),
                    typeof(bool)
                },
                modifiers: null);

            if (filterMethod == null || sortMethod == null)
            {
                Logger.Warning("Benchmark suite could not bind AssetListQuery.FilterArena/SortArenaInPlace; skipping arena filter/sort probes.");
                return null;
            }

            return new AssetListQueryProbeDelegates(
                filterMethod.CreateDelegate<Func<AssetIndexArena, int[], int, AssetClassItem?, HashSet<ClassIDType>?, string?, CancellationToken, int[]>>(),
                sortMethod.CreateDelegate<Action<AssetIndexArena, int[], int, string?, bool>>());
        }

        private static string? FindFirstNonEmptyAssetName(AssetIndexArena arena)
        {
            return arena.ExecuteReadLocked(
                0,
                static (view, _) =>
                {
                    var count = view.Count;
                    for (var i = 0; i < count; i++)
                    {
                        if (view.GetNameUtf8(i).IsEmpty)
                        {
                            continue;
                        }

                        var name = view.GetName(i);
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            return name;
                        }
                    }

                    return null;
                });
        }

        private static BenchmarkStageMetrics? ComputeOptionalStage(
            string stageName,
            List<double> samplesMs,
            List<long> allocatedBytesSamples)
        {
            return samplesMs.Count > 0
                ? BenchmarkStageMetrics.Compute(stageName, samplesMs, allocatedBytesSamples)
                : null;
        }

        private static bool ContainsNonAscii(string text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] > 127)
                {
                    return true;
                }
            }

            return false;
        }

        private static List<int> BuildArenaPrefixLengths(string query)
        {
            var lengths = new List<int>(4);
            if (string.IsNullOrEmpty(query))
            {
                return lengths;
            }

            static int AdjustForSurrogateBoundary(string text, int length)
            {
                if (length <= 0 || length >= text.Length)
                {
                    return Math.Clamp(length, 0, text.Length);
                }

                return char.IsHighSurrogate(text[length - 1]) ? length + 1 : length;
            }

            var first = AdjustForSurrogateBoundary(query, 1);
            if (first > 0)
            {
                lengths.Add(first);
            }

            var mid = AdjustForSurrogateBoundary(query, query.Length / 2);
            if (mid > first && mid < query.Length)
            {
                lengths.Add(mid);
            }

            if (query.Length > (lengths.Count > 0 ? lengths[^1] : 0))
            {
                lengths.Add(query.Length);
            }

            return lengths;
        }

        private static string BuildRegexProbePattern(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return ".*(Texture|Mesh|Material).*";
            }

            var prefixLen = Math.Min(4, query.Length);
            if (prefixLen < query.Length && char.IsHighSurrogate(query[prefixLen - 1]))
            {
                prefixLen++;
            }

            return "^" + Regex.Escape(query.Substring(0, prefixLen)) + ".*";
        }

        private static void ForceFullGc()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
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
