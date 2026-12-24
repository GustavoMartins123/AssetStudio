#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio.Performance;

public static class PerformanceReportExporter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static PerformanceRegressionReport CreateReport(PerformanceMetricSnapshot snapshot, string appVersion)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new PerformanceRegressionReport(
            SchemaVersion: PerformanceRegressionReport.CurrentSchemaVersion,
            GeneratedUtc: DateTimeOffset.UtcNow,
            IsSanitized: true,
            DetailedCollectionEnabled: snapshot.DetailedCollectionEnabled,
            AppVersion: SanitizeVersionToken(appVersion),
            RuntimeFramework: RuntimeInformation.FrameworkDescription,
            OsFamily: ResolveOsFamily(),
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
            ProcessorCount: Environment.ProcessorCount,
            Metrics: snapshot);
    }

    public static string ToJson(PerformanceRegressionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(report, JsonOptions);
    }

    public static string ToJson(PerformanceRegressionComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        return JsonSerializer.Serialize(comparison, JsonOptions);
    }

    public static string FormatPlainTextSummary(PerformanceRegressionReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var m = report.Metrics;
        var sb = new StringBuilder(1024);

        sb.AppendLine("AssetStudio Performance Report");
        sb.Append("Schema Version: ").AppendLine(report.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        sb.Append("Generated (UTC): ").AppendLine(report.GeneratedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        sb.Append("Detailed Collection: ").AppendLine(report.DetailedCollectionEnabled ? "Enabled" : "Disabled");
        sb.Append("Sanitized: ").AppendLine(report.IsSanitized ? "Yes" : "No");
        sb.Append("App Version: ").AppendLine(report.AppVersion);
        sb.Append("Platform: ").Append(report.OsFamily).Append(" (").Append(report.ProcessArchitecture).Append(", ")
            .Append(report.ProcessorCount.ToString(CultureInfo.InvariantCulture)).AppendLine(" logical CPUs)");
        sb.Append("Runtime: ").AppendLine(report.RuntimeFramework);

        sb.AppendLine();
        sb.Append("RAM: ");
        if (m.Ram.IsAvailable)
        {
            sb.Append("WorkingSet=").Append(FormatMiB(m.Ram.WorkingSetBytes))
                .Append(" Private=").Append(FormatMiB(m.Ram.PrivateMemoryBytes))
                .Append(" Managed=").Append(FormatMiB(m.Ram.ManagedHeapBytes))
                .Append(" PhysicalAvail=").Append(FormatMiB(m.Ram.AvailablePhysicalBytes))
                .Append(" / ").Append(FormatMiB(m.Ram.TotalPhysicalBytes))
                .Append(" GC=").Append(m.Ram.Gen0Collections.ToString(CultureInfo.InvariantCulture))
                .Append('/').Append(m.Ram.Gen1Collections.ToString(CultureInfo.InvariantCulture))
                .Append('/').Append(m.Ram.Gen2Collections.ToString(CultureInfo.InvariantCulture))
                .Append(" Pause=").Append(m.Ram.GcPauseTimePercentage.ToString("F2", CultureInfo.InvariantCulture))
                .AppendLine("%");
        }
        else
        {
            sb.AppendLine("Unavailable");
        }

        sb.Append("VRAM: ");
        if (m.Vram.IsAvailable)
        {
            sb.Append(m.Vram.BackendName)
                .Append(" Used=").Append(FormatMiB(m.Vram.DedicatedUsedBytes))
                .Append(" Budget=").Append(FormatMiB(m.Vram.DedicatedBudgetBytes))
                .Append(" Shared=").Append(FormatMiB(m.Vram.SharedHostBytes))
                .Append(" UmaAvoided=").Append(FormatMiB(m.Vram.UmaAvoidedDoubleCountBytes))
                .Append(" Resources=").Append(m.Vram.ResidentResourceCount.ToString(CultureInfo.InvariantCulture))
                .Append(" Frag=").AppendLine(m.Vram.FragmentationRatio.ToString("F3", CultureInfo.InvariantCulture));
        }
        else
        {
            sb.AppendLine("Unavailable");
        }

        sb.Append("Memory Pressure: ");
        if (m.MemoryPressure.IsAvailable)
        {
            sb.Append(m.MemoryPressure.Level)
                .Append(" Load=").Append(m.MemoryPressure.MemoryLoadPercent.ToString("F1", CultureInfo.InvariantCulture)).Append('%')
                .Append(" Ratio=").Append(m.MemoryPressure.PressureRatio.ToString("F3", CultureInfo.InvariantCulture))
                .Append(" Reclaimed=").Append(FormatMiB(m.MemoryPressure.LastRecoveryReclaimedBytes));
            if (!string.IsNullOrEmpty(m.MemoryPressure.ActiveDirectives))
            {
                sb.Append(" Directives=").Append(m.MemoryPressure.ActiveDirectives);
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("Unavailable");
        }

        if (m.BudgetsByCategory.Count > 0)
        {
            sb.AppendLine("Budgets By Category:");
            for (int i = 0; i < m.BudgetsByCategory.Count; i++)
            {
                var b = m.BudgetsByCategory[i];
                sb.Append("  ").Append(b.Category)
                    .Append(": Leases=").Append(b.ActiveLeases.ToString(CultureInfo.InvariantCulture))
                    .Append(" Reserved=").Append(FormatMiB(b.ReservedBytes))
                    .Append(" Retained=").Append(FormatMiB(b.RetainedPoolBytes))
                    .Append(" Peak=").Append(FormatMiB(b.PeakBytes))
                    .Append(" Backpressure=").Append(b.BackpressureCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" Denied=").AppendLine(b.DeniedCount.ToString(CultureInfo.InvariantCulture));
            }
        }

        sb.Append("Objects: Materialized=")
            .Append(m.Objects.MaterializedAvailable ? m.Objects.ActiveMaterializedObjects.ToString(CultureInfo.InvariantCulture) : "N/A")
            .Append(" LruCached=").Append(m.Objects.MaterializedAvailable ? m.Objects.LruCachedObjects.ToString(CultureInfo.InvariantCulture) : "N/A")
            .Append(" Decodes=").Append(m.Objects.MaterializationDecodeCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Coalesced=").Append(m.Objects.CoalescedMaterializationCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Indexed=").Append(m.Objects.IndexedAvailable ? m.Objects.IndexedObjects.ToString(CultureInfo.InvariantCulture) : "N/A")
            .Append(" Origins=").Append(m.Objects.OriginCount.ToString(CultureInfo.InvariantCulture))
            .Append(" InternedStrings=").Append(m.Objects.InternedStringCount.ToString(CultureInfo.InvariantCulture))
            .Append(" SemanticEdges=").AppendLine(m.Objects.SemanticEdgeCount.ToString(CultureInfo.InvariantCulture));

        sb.Append("Resident Resources: Resident=").Append(FormatMiB(m.ResidentResources.TotalResidentBytes))
            .Append(" Persisted=").Append(FormatMiB(m.ResidentResources.TotalPersistedBytes))
            .Append(" Tracked=").Append(m.ResidentResources.TrackedResourceCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Pinned=").Append(m.ResidentResources.PinnedResourceCount.ToString(CultureInfo.InvariantCulture))
            .Append(" BlockStream=").Append(FormatMiB(m.ResidentResources.BlockStreamCachedBytes))
            .Append(" GpuCount=").Append(m.ResidentResources.GpuResidentCount.ToString(CultureInfo.InvariantCulture))
            .Append(" GpuBytes=").AppendLine(FormatMiB(m.ResidentResources.GpuResidentBytes));

        sb.Append("File Handles: PooledOpen=").Append(m.FileHandles.PooledOpenHandles.ToString(CultureInfo.InvariantCulture))
            .Append('/').Append(m.FileHandles.PooledRegisteredEntries.ToString(CultureInfo.InvariantCulture))
            .Append(" Evictions=").Append(m.FileHandles.PoolEvictionCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Reopens=").Append(m.FileHandles.PoolReopenCount.ToString(CultureInfo.InvariantCulture))
            .Append(" SqliteOpened=").Append(m.FileHandles.SqliteReadConnectionsOpened.ToString(CultureInfo.InvariantCulture))
            .Append(" SqlitePoolHits=").Append(m.FileHandles.SqliteReadPoolHits.ToString(CultureInfo.InvariantCulture))
            .Append(" OsHandles=").AppendLine(m.FileHandles.IsProcessOsHandleCountAvailable
                ? m.FileHandles.ProcessOsHandleCount.ToString(CultureInfo.InvariantCulture)
                : "N/A");

        sb.Append("IO Activity (").Append(m.IoActivity.IsDetailedActive ? "Active" : "Inactive").Append("): ")
            .Append("Reads=").Append(m.IoActivity.ReadOps.ToString(CultureInfo.InvariantCulture))
            .Append(" (").Append(FormatMiB(m.IoActivity.ReadBytes)).Append(')')
            .Append(" Writes=").Append(m.IoActivity.WriteOps.ToString(CultureInfo.InvariantCulture))
            .Append(" (").Append(FormatMiB(m.IoActivity.WriteBytes)).Append(')')
            .Append(" Seeks=").Append(m.IoActivity.SeekOps.ToString(CultureInfo.InvariantCulture))
            .Append(" DecompBlocks=").Append(m.IoActivity.DecompressedBlockReads.ToString(CultureInfo.InvariantCulture))
            .Append(" (").Append(FormatMiB(m.IoActivity.DecompressedBytes)).Append(')')
            .Append(" DirectZeroCopy=").AppendLine(FormatMiB(m.IoActivity.DirectZeroCopyReadBytes));

        sb.Append("Queues: GlobalActiveWorkers=").Append(m.Queues.GlobalActiveWorkers.ToString(CultureInfo.InvariantCulture))
            .Append(" SqliteSemantic=").Append(m.Queues.SqlitePendingSemanticWrites.ToString(CultureInfo.InvariantCulture))
            .Append(" SqlitePreview=").Append(m.Queues.SqlitePendingPreviewWrites.ToString(CultureInfo.InvariantCulture))
            .Append(" (").Append(FormatMiB(m.Queues.SqlitePendingPreviewBytes)).Append(')')
            .Append(" ThumbPending=").Append(m.Queues.ThumbnailPendingWrites.ToString(CultureInfo.InvariantCulture))
            .Append(" ExportInFlight=").Append(FormatMiB(m.Queues.ExportPipelineInFlightBytes))
            .Append(" ExportPeak=").Append(FormatMiB(m.Queues.ExportPipelinePeakInFlightBytes))
            .Append(" BackpressureWaits=").AppendLine(m.Queues.ExportPipelineBackpressureWaits.ToString(CultureInfo.InvariantCulture));

        sb.Append("Active Operations: Total=").Append(m.ActiveOperations.TotalActive.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < m.ActiveOperations.ByKind.Count; i++)
        {
            var op = m.ActiveOperations.ByKind[i];
            sb.Append(' ').Append(op.Kind).Append('=').Append(op.ActiveCount.ToString(CultureInfo.InvariantCulture));
        }
        sb.AppendLine();

        sb.Append("Caches: Hits=").Append(m.Caches.TotalHits.ToString(CultureInfo.InvariantCulture))
            .Append(" Misses=").Append(m.Caches.TotalMisses.ToString(CultureInfo.InvariantCulture))
            .Append(" HitRatio=").Append((m.Caches.OverallHitRatio * 100.0).ToString("F1", CultureInfo.InvariantCulture)).Append('%')
            .Append(" Evictions=").Append(m.Caches.TotalEvictions.ToString(CultureInfo.InvariantCulture))
            .Append(" ShaderMemHits=").Append(m.Caches.ShaderMemoryHits.ToString(CultureInfo.InvariantCulture))
            .Append(" ShaderDisk=").Append(m.Caches.ShaderDiskHits.ToString(CultureInfo.InvariantCulture))
            .Append('/').Append(m.Caches.ShaderDiskMisses.ToString(CultureInfo.InvariantCulture))
            .Append(" ShaderInvalid=").AppendLine(m.Caches.ShaderInvalidations.ToString(CultureInfo.InvariantCulture));

        AppendStages(sb, "Loading Times", m.LoadingTimes.IsDetailedActive, m.LoadingTimes.Stages);
        AppendStages(sb, $"Export Times (Items={m.ExportTimes.ExportedItemCount.ToString(CultureInfo.InvariantCulture)})", m.ExportTimes.IsDetailedActive, m.ExportTimes.Stages);

        sb.Append("Frame Times: ");
        if (m.FrameTimes.IsAvailable)
        {
            sb.Append(m.FrameTimes.BackendName)
                .Append(" Total=").Append(FormatDuration(m.FrameTimes.TotalFrameMs))
                .Append(" Prep=").Append(FormatDuration(m.FrameTimes.PreparationMs))
                .Append(" Draw=").Append(FormatDuration(m.FrameTimes.DrawMs))
                .Append(" Post=").Append(FormatDuration(m.FrameTimes.PostProcessingMs))
                .Append(" Copy=").Append(FormatDuration(m.FrameTimes.FinalCopyMs));
            if (m.FrameTimes.GpuFrameMs != null)
            {
                sb.Append(" GPU=").Append(FormatDuration(m.FrameTimes.GpuFrameMs));
            }
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("Unavailable");
        }

        return sb.ToString();
    }

    public static void ExportToFile(PerformanceRegressionReport report, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string fullPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            string json = ToJson(report);
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 16 * 1024, leaveOpen: true))
                {
                    writer.Write(json);
                    writer.Flush();
                }

                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static bool TryLoadFromFile(string inputPath, out PerformanceRegressionReport? report, out string? error)
    {
        report = null;
        error = null;
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            error = "Input path must not be empty.";
            return false;
        }

        try
        {
            if (!File.Exists(inputPath))
            {
                error = "Performance report file does not exist.";
                return false;
            }

            using var fs = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var parsed = JsonSerializer.Deserialize<PerformanceRegressionReport>(fs, JsonOptions);
            if (parsed == null || parsed.Metrics == null)
            {
                error = "Performance report JSON payload is empty or missing metrics.";
                return false;
            }

            if (parsed.SchemaVersion <= 0)
            {
                error = "Performance report schema version is invalid.";
                return false;
            }

            report = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static PerformanceRegressionComparison Compare(
        PerformanceRegressionReport baseline,
        PerformanceRegressionReport current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        var b = baseline.Metrics;
        var c = current.Metrics;
        var deltas = new List<PerformanceRegressionDelta>(64);

        AddDelta(deltas, "ram.workingSetBytes", b.Ram.WorkingSetBytes, c.Ram.WorkingSetBytes);
        AddDelta(deltas, "ram.privateMemoryBytes", b.Ram.PrivateMemoryBytes, c.Ram.PrivateMemoryBytes);
        AddDelta(deltas, "ram.managedHeapBytes", b.Ram.ManagedHeapBytes, c.Ram.ManagedHeapBytes);
        AddDelta(deltas, "ram.gcPauseTimePercentage", b.Ram.GcPauseTimePercentage, c.Ram.GcPauseTimePercentage);
        AddDelta(deltas, "ram.gen0Collections", b.Ram.Gen0Collections, c.Ram.Gen0Collections);
        AddDelta(deltas, "ram.gen1Collections", b.Ram.Gen1Collections, c.Ram.Gen1Collections);
        AddDelta(deltas, "ram.gen2Collections", b.Ram.Gen2Collections, c.Ram.Gen2Collections);

        AddDelta(deltas, "vram.dedicatedUsedBytes", b.Vram.DedicatedUsedBytes, c.Vram.DedicatedUsedBytes);
        AddDelta(deltas, "vram.sharedHostBytes", b.Vram.SharedHostBytes, c.Vram.SharedHostBytes);
        AddDelta(deltas, "vram.fragmentationRatio", b.Vram.FragmentationRatio, c.Vram.FragmentationRatio);
        AddDelta(deltas, "vram.residentResourceCount", b.Vram.ResidentResourceCount, c.Vram.ResidentResourceCount);

        AddDelta(deltas, "memoryPressure.memoryLoadPercent", b.MemoryPressure.MemoryLoadPercent, c.MemoryPressure.MemoryLoadPercent);
        AddDelta(deltas, "memoryPressure.pressureRatio", b.MemoryPressure.PressureRatio, c.MemoryPressure.PressureRatio);

        AddDelta(deltas, "objects.activeMaterializedObjects", b.Objects.ActiveMaterializedObjects, c.Objects.ActiveMaterializedObjects);
        AddDelta(deltas, "objects.lruCachedObjects", b.Objects.LruCachedObjects, c.Objects.LruCachedObjects);
        AddDelta(deltas, "objects.materializationDecodeCount", b.Objects.MaterializationDecodeCount, c.Objects.MaterializationDecodeCount);
        AddDelta(deltas, "objects.indexedObjects", b.Objects.IndexedObjects, c.Objects.IndexedObjects);
        AddDelta(deltas, "objects.semanticEdgeCount", b.Objects.SemanticEdgeCount, c.Objects.SemanticEdgeCount);

        AddDelta(deltas, "resident.totalResidentBytes", b.ResidentResources.TotalResidentBytes, c.ResidentResources.TotalResidentBytes);
        AddDelta(deltas, "resident.totalPersistedBytes", b.ResidentResources.TotalPersistedBytes, c.ResidentResources.TotalPersistedBytes);
        AddDelta(deltas, "resident.blockStreamCachedBytes", b.ResidentResources.BlockStreamCachedBytes, c.ResidentResources.BlockStreamCachedBytes);
        AddDelta(deltas, "resident.gpuResidentBytes", b.ResidentResources.GpuResidentBytes, c.ResidentResources.GpuResidentBytes);

        AddDelta(deltas, "fileHandles.pooledOpenHandles", b.FileHandles.PooledOpenHandles, c.FileHandles.PooledOpenHandles);
        AddDelta(deltas, "fileHandles.poolEvictionCount", b.FileHandles.PoolEvictionCount, c.FileHandles.PoolEvictionCount);
        AddDelta(deltas, "fileHandles.poolReopenCount", b.FileHandles.PoolReopenCount, c.FileHandles.PoolReopenCount);
        AddDelta(deltas, "fileHandles.sqliteReadConnectionsOpened", b.FileHandles.SqliteReadConnectionsOpened, c.FileHandles.SqliteReadConnectionsOpened);
        AddDelta(deltas, "fileHandles.processOsHandleCount", b.FileHandles.ProcessOsHandleCount, c.FileHandles.ProcessOsHandleCount);

        AddDelta(deltas, "io.readOps", b.IoActivity.ReadOps, c.IoActivity.ReadOps);
        AddDelta(deltas, "io.readBytes", b.IoActivity.ReadBytes, c.IoActivity.ReadBytes);
        AddDelta(deltas, "io.writeOps", b.IoActivity.WriteOps, c.IoActivity.WriteOps);
        AddDelta(deltas, "io.writeBytes", b.IoActivity.WriteBytes, c.IoActivity.WriteBytes);
        AddDelta(deltas, "io.seekOps", b.IoActivity.SeekOps, c.IoActivity.SeekOps);
        AddDelta(deltas, "io.decompressedBlockReads", b.IoActivity.DecompressedBlockReads, c.IoActivity.DecompressedBlockReads);
        AddDelta(deltas, "io.decompressedBytes", b.IoActivity.DecompressedBytes, c.IoActivity.DecompressedBytes);
        AddDelta(deltas, "io.directZeroCopyReadBytes", b.IoActivity.DirectZeroCopyReadBytes, c.IoActivity.DirectZeroCopyReadBytes);

        AddDelta(deltas, "queues.globalActiveWorkers", b.Queues.GlobalActiveWorkers, c.Queues.GlobalActiveWorkers);
        AddDelta(deltas, "queues.sqlitePendingSemanticWrites", b.Queues.SqlitePendingSemanticWrites, c.Queues.SqlitePendingSemanticWrites);
        AddDelta(deltas, "queues.sqlitePendingPreviewWrites", b.Queues.SqlitePendingPreviewWrites, c.Queues.SqlitePendingPreviewWrites);
        AddDelta(deltas, "queues.thumbnailPendingWrites", b.Queues.ThumbnailPendingWrites, c.Queues.ThumbnailPendingWrites);
        AddDelta(deltas, "queues.exportPipelinePeakInFlightBytes", b.Queues.ExportPipelinePeakInFlightBytes, c.Queues.ExportPipelinePeakInFlightBytes);
        AddDelta(deltas, "queues.exportPipelineBackpressureWaits", b.Queues.ExportPipelineBackpressureWaits, c.Queues.ExportPipelineBackpressureWaits);

        AddDelta(deltas, "activeOperations.totalActive", b.ActiveOperations.TotalActive, c.ActiveOperations.TotalActive);

        AddDelta(deltas, "caches.totalHits", b.Caches.TotalHits, c.Caches.TotalHits);
        AddDelta(deltas, "caches.totalMisses", b.Caches.TotalMisses, c.Caches.TotalMisses);
        AddDelta(deltas, "caches.overallHitRatio", b.Caches.OverallHitRatio, c.Caches.OverallHitRatio);
        AddDelta(deltas, "caches.totalEvictions", b.Caches.TotalEvictions, c.Caches.TotalEvictions);

        CompareStages(deltas, "loading", b.LoadingTimes.Stages, c.LoadingTimes.Stages);
        CompareStages(deltas, "export", b.ExportTimes.Stages, c.ExportTimes.Stages);
        AddDelta(deltas, "export.exportedItemCount", b.ExportTimes.ExportedItemCount, c.ExportTimes.ExportedItemCount);

        AddDelta(deltas, "frame.totalFrameMs.mean", b.FrameTimes.TotalFrameMs.MeanMs, c.FrameTimes.TotalFrameMs.MeanMs);
        AddDelta(deltas, "frame.totalFrameMs.p95", b.FrameTimes.TotalFrameMs.P95Ms, c.FrameTimes.TotalFrameMs.P95Ms);
        AddDelta(deltas, "frame.drawMs.mean", b.FrameTimes.DrawMs.MeanMs, c.FrameTimes.DrawMs.MeanMs);
        AddDelta(deltas, "frame.gpuFrameMs.mean", b.FrameTimes.GpuFrameMs?.MeanMs ?? 0, c.FrameTimes.GpuFrameMs?.MeanMs ?? 0);

        return new PerformanceRegressionComparison(
            SchemaVersion: PerformanceRegressionReport.CurrentSchemaVersion,
            ComparedUtc: DateTimeOffset.UtcNow,
            BaselineGeneratedUtc: baseline.GeneratedUtc,
            CurrentGeneratedUtc: current.GeneratedUtc,
            Deltas: deltas);
    }

    private static void CompareStages(
        List<PerformanceRegressionDelta> deltas,
        string prefix,
        IReadOnlyList<PerformanceStageTimingEntry> baselineStages,
        IReadOnlyList<PerformanceStageTimingEntry> currentStages)
    {
        var baseMap = new Dictionary<string, PerformanceDurationSummary>(StringComparer.Ordinal);
        var currMap = new Dictionary<string, PerformanceDurationSummary>(StringComparer.Ordinal);
        var keys = new SortedSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < baselineStages.Count; i++)
        {
            baseMap[baselineStages[i].Stage] = baselineStages[i].Stats;
            keys.Add(baselineStages[i].Stage);
        }

        for (int i = 0; i < currentStages.Count; i++)
        {
            currMap[currentStages[i].Stage] = currentStages[i].Stats;
            keys.Add(currentStages[i].Stage);
        }

        foreach (string stage in keys)
        {
            var bs = baseMap.TryGetValue(stage, out var bVal) ? bVal : PerformanceDurationSummary.Empty;
            var cs = currMap.TryGetValue(stage, out var cVal) ? cVal : PerformanceDurationSummary.Empty;
            AddDelta(deltas, $"{prefix}.{stage}.meanMs", bs.MeanMs, cs.MeanMs);
            AddDelta(deltas, $"{prefix}.{stage}.p95Ms", bs.P95Ms, cs.P95Ms);
        }
    }

    private static void AddDelta(List<PerformanceRegressionDelta> deltas, string metric, double baseline, double current)
    {
        double delta = current - baseline;
        double? deltaPercent = Math.Abs(baseline) > double.Epsilon
            ? (delta / baseline) * 100.0
            : null;
        deltas.Add(new PerformanceRegressionDelta(metric, baseline, current, delta, deltaPercent));
    }

    private static void AppendStages(
        StringBuilder sb,
        string title,
        bool active,
        IReadOnlyList<PerformanceStageTimingEntry> stages)
    {
        sb.Append(title).Append(" (").Append(active ? "Active" : "Inactive").AppendLine("):");
        for (int i = 0; i < stages.Count; i++)
        {
            var s = stages[i];
            if (s.Stats.Count == 0)
            {
                continue;
            }
            sb.Append("  ").Append(s.Stage).Append(": ").AppendLine(FormatDuration(s.Stats));
        }
    }

    private static string FormatDuration(PerformanceDurationSummary s)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"n={s.Count} mean={s.MeanMs:F2}ms p50={s.P50Ms:F2}ms p95={s.P95Ms:F2}ms p99={s.P99Ms:F2}ms max={s.MaxMs:F2}ms");
    }

    private static string FormatMiB(long bytes)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MiB");
    }

    private static string ResolveOsFamily()
    {
        if (OperatingSystem.IsWindows())
        {
            return "Windows";
        }
        if (OperatingSystem.IsLinux())
        {
            return "Linux";
        }
        if (OperatingSystem.IsMacOS())
        {
            return "macOS";
        }
        return "Other";
    }

    private static string SanitizeVersionToken(string appVersion)
    {
        if (string.IsNullOrWhiteSpace(appVersion))
        {
            return "unknown";
        }

        string trimmed = appVersion.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
        {
            return "unknown";
        }

        return trimmed;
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
}
