#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using Microsoft.Win32;

namespace AssetStudio.Tests
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MeasurementSource
    {
        HardwareMeasured,
        RuntimeMeasured,
        AppAccounted,
        Estimated,
        Unavailable
    }

    public sealed record NativeMemoryBreakdown(
        long WorkingSetBytes,
        long PeakWorkingSetBytes,
        long PrivateBytes,
        long VirtualMemoryBytes,
        long? PrivateWorkingSetBytes,
        long? SharedWorkingSetBytes,
        long? CommittedBytes,
        long? ReservedBytes,
        long? MemoryMappedBytes,
        long? RssBytes,
        long? RssAnonBytes,
        long? RssFileBytes,
        long? RssShmemBytes,
        long? NativeHeapEstimatedBytes,
        string MemoryBreakdownSource);

    public sealed record HostMemoryInfo(
        long TotalPhysicalBytes,
        long AvailablePhysicalBytes);

    public sealed record RuntimeGcAndCpuSnapshot(
        long TotalAllocatedBytes,
        long ManagedHeapLiveBytes,
        long ManagedHeapSizeBytes,
        long ManagedCommittedBytes,
        long ManagedFragmentedBytes,
        long Gen0SizeBytes,
        long Gen0FragmentationBytes,
        long Gen1SizeBytes,
        long Gen1FragmentationBytes,
        long Gen2SizeBytes,
        long Gen2FragmentationBytes,
        long LohSizeBytes,
        long LohFragmentationBytes,
        long PohSizeBytes,
        long PohFragmentationBytes,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections,
        double TotalGcPauseMs,
        double GcPauseTimePercentage,
        long LockContentionCount,
        double ProcessTotalCpuMs,
        double ProcessUserCpuMs,
        double ProcessKernelCpuMs,
        int ProcessThreadCount,
        int ThreadPoolThreadCount,
        long ThreadPoolPendingWorkItems,
        long ThreadPoolCompletedWorkItems,
        int HandleCount,
        long ContextSwitches,
        long IoReadOps,
        long IoWriteOps,
        long IoReadBytes,
        long IoWriteBytes,
        NativeMemoryBreakdown NativeMemory);

    public sealed record CpuCoreUtilizationSnapshot(
        double TotalHostCpuPercent,
        double MaxCoreCpuPercent,
        double[] PerCoreCpuPercent,
        int LogicalProcessorCount,
        string Source);

    public sealed record RawHostCpuSample(
        long[] IdleTicks,
        long[] KernelTicks,
        long[] UserTicks,
        bool KernelIncludesIdle,
        string Source);

    public static class HostCpuSampler
    {
        public static RawHostCpuSample CaptureRaw()
        {
            if (OperatingSystem.IsWindows())
            {
                if (WindowsHostCpuProbe.TryCapture(out var winSample))
                {
                    return winSample;
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                if (LinuxHostCpuProbe.TryCapture(out var linuxSample))
                {
                    return linuxSample;
                }
            }

            return new RawHostCpuSample(
                Array.Empty<long>(),
                Array.Empty<long>(),
                Array.Empty<long>(),
                KernelIncludesIdle: false,
                Source: nameof(MeasurementSource.Unavailable));
        }

        public static CpuCoreUtilizationSnapshot ComputeDelta(RawHostCpuSample rawBefore, RawHostCpuSample rawAfter)
        {
            ArgumentNullException.ThrowIfNull(rawBefore);
            ArgumentNullException.ThrowIfNull(rawAfter);

            int count = Math.Min(
                Math.Min(rawBefore.IdleTicks.Length, rawAfter.IdleTicks.Length),
                Math.Min(
                    Math.Min(rawBefore.KernelTicks.Length, rawAfter.KernelTicks.Length),
                    Math.Min(rawBefore.UserTicks.Length, rawAfter.UserTicks.Length)));

            if (count <= 0 || rawBefore.KernelIncludesIdle != rawAfter.KernelIncludesIdle)
            {
                return new CpuCoreUtilizationSnapshot(
                    TotalHostCpuPercent: 0.0,
                    MaxCoreCpuPercent: 0.0,
                    PerCoreCpuPercent: Array.Empty<double>(),
                    LogicalProcessorCount: Environment.ProcessorCount,
                    Source: nameof(MeasurementSource.Unavailable));
            }

            var perCore = new double[count];
            double totalBusy = 0.0;
            double totalElapsed = 0.0;
            double maxCore = 0.0;

            for (int i = 0; i < count; i++)
            {
                double dIdle = Math.Max(0L, rawAfter.IdleTicks[i] - rawBefore.IdleTicks[i]);
                double dKernel = Math.Max(0L, rawAfter.KernelTicks[i] - rawBefore.KernelTicks[i]);
                double dUser = Math.Max(0L, rawAfter.UserTicks[i] - rawBefore.UserTicks[i]);

                double busy;
                double total;
                if (rawAfter.KernelIncludesIdle)
                {
                    busy = Math.Max(0.0, dKernel - dIdle) + dUser;
                    total = dKernel + dUser;
                }
                else
                {
                    busy = dKernel + dUser;
                    total = dKernel + dUser + dIdle;
                }

                double pct = total > 0.0 ? Math.Clamp((100.0 * busy) / total, 0.0, 100.0) : 0.0;
                perCore[i] = pct;
                if (pct > maxCore)
                {
                    maxCore = pct;
                }

                totalBusy += busy;
                totalElapsed += total;
            }

            double totalPct = totalElapsed > 0.0 ? Math.Clamp((100.0 * totalBusy) / totalElapsed, 0.0, 100.0) : 0.0;
            var source = string.IsNullOrWhiteSpace(rawAfter.Source)
                ? nameof(MeasurementSource.HardwareMeasured)
                : rawAfter.Source;

            return new CpuCoreUtilizationSnapshot(
                TotalHostCpuPercent: totalPct,
                MaxCoreCpuPercent: maxCore,
                PerCoreCpuPercent: perCore,
                LogicalProcessorCount: count,
                Source: source);
        }

        private static class WindowsHostCpuProbe
        {
            private const int SystemProcessorPerformanceInformationClass = 8;
            private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
            private const int EntrySize = 48;
            private const long MaxQueryBufferBytes = 64L * 1024 * 1024;

            [DllImport("ntdll.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int NtQuerySystemInformation(
                int systemInformationClass,
                nint systemInformation,
                uint systemInformationLength,
                out uint returnLength);

            public static bool TryCapture(out RawHostCpuSample sample)
            {
                sample = default!;
                int estimatedCores = Math.Max(1, Environment.ProcessorCount);
                long bufferSize = checked((long)estimatedCores * EntrySize);

                while (true)
                {
                    if (bufferSize <= 0 || bufferSize > MaxQueryBufferBytes)
                    {
                        return false;
                    }

                    nint buffer = Marshal.AllocHGlobal((nint)bufferSize);
                    try
                    {
                        int status = NtQuerySystemInformation(
                            SystemProcessorPerformanceInformationClass,
                            buffer,
                            (uint)bufferSize,
                            out uint returnLength);

                        if (status == StatusInfoLengthMismatch)
                        {
                            if (bufferSize >= MaxQueryBufferBytes)
                            {
                                return false;
                            }

                            long needed = returnLength > bufferSize
                                ? checked((long)returnLength + EntrySize)
                                : checked(bufferSize * 2);
                            if (needed > MaxQueryBufferBytes && returnLength <= bufferSize)
                            {
                                needed = MaxQueryBufferBytes;
                            }

                            bufferSize = needed;
                            continue;
                        }

                        if (status < 0)
                        {
                            return false;
                        }

                        long bytesWritten = returnLength > 0 && returnLength <= bufferSize
                            ? returnLength
                            : bufferSize;
                        int count = (int)(bytesWritten / EntrySize);
                        if (count <= 0)
                        {
                            return false;
                        }

                        var idle = new long[count];
                        var kernel = new long[count];
                        var user = new long[count];
                        for (int i = 0; i < count; i++)
                        {
                            int offset = i * EntrySize;
                            idle[i] = Marshal.ReadInt64(buffer, offset);
                            kernel[i] = Marshal.ReadInt64(buffer, offset + 8);
                            user[i] = Marshal.ReadInt64(buffer, offset + 16);
                        }

                        sample = new RawHostCpuSample(
                            idle,
                            kernel,
                            user,
                            KernelIncludesIdle: true,
                            Source: nameof(MeasurementSource.HardwareMeasured));
                        return true;
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OverflowException or OutOfMemoryException)
                    {
                        return false;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
        }

        private static class LinuxHostCpuProbe
        {
            public static bool TryCapture(out RawHostCpuSample sample)
            {
                sample = default!;
                try
                {
                    if (!File.Exists("/proc/stat"))
                    {
                        return false;
                    }

                    var idleList = new List<long>();
                    var kernelList = new List<long>();
                    var userList = new List<long>();

                    long aggIdle = 0;
                    long aggKernel = 0;
                    long aggUser = 0;
                    bool hasAggregate = false;

                    using var reader = new StreamReader("/proc/stat", Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (!line.StartsWith("cpu", StringComparison.Ordinal))
                        {
                            if (idleList.Count > 0 || hasAggregate)
                            {
                                break;
                            }
                            continue;
                        }

                        int firstSpace = line.IndexOf(' ');
                        if (firstSpace <= 0)
                        {
                            continue;
                        }

                        var label = line.AsSpan(0, firstSpace);
                        bool isAggregate = label.SequenceEqual("cpu");
                        bool isCore = !isAggregate && label.Length > 3 && char.IsAsciiDigit(label[3]);
                        if (!isAggregate && !isCore)
                        {
                            continue;
                        }

                        var parts = line.Substring(firstSpace + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 4)
                        {
                            continue;
                        }

                        long user = ParseTick(parts, 0);
                        long nice = ParseTick(parts, 1);
                        long system = ParseTick(parts, 2);
                        long idle = ParseTick(parts, 3);
                        long iowait = ParseTick(parts, 4);
                        long irq = ParseTick(parts, 5);
                        long softirq = ParseTick(parts, 6);
                        long steal = ParseTick(parts, 7);

                        long totalIdle = idle + iowait;
                        long totalUser = user + nice;
                        long totalKernel = system + irq + softirq + steal;

                        if (isCore)
                        {
                            idleList.Add(totalIdle);
                            kernelList.Add(totalKernel);
                            userList.Add(totalUser);
                        }
                        else
                        {
                            aggIdle = totalIdle;
                            aggKernel = totalKernel;
                            aggUser = totalUser;
                            hasAggregate = true;
                        }
                    }

                    if (idleList.Count > 0)
                    {
                        sample = new RawHostCpuSample(
                            idleList.ToArray(),
                            kernelList.ToArray(),
                            userList.ToArray(),
                            KernelIncludesIdle: false,
                            Source: nameof(MeasurementSource.HardwareMeasured));
                        return true;
                    }

                    if (hasAggregate)
                    {
                        sample = new RawHostCpuSample(
                            new[] { aggIdle },
                            new[] { aggKernel },
                            new[] { aggUser },
                            KernelIncludesIdle: false,
                            Source: nameof(MeasurementSource.HardwareMeasured));
                        return true;
                    }

                    return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }

            private static long ParseTick(string[] parts, int index)
            {
                if (index >= parts.Length)
                {
                    return 0L;
                }

                return long.TryParse(parts[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
                    ? Math.Max(0L, value)
                    : 0L;
            }
        }
    }

    public sealed record GpuVideoMemorySnapshot(
        string? AdapterName,
        bool IsSoftwareAdapter,
        string Source,
        long? DedicatedVideoMemoryBytes,
        long? SharedSystemMemoryBytes,
        long? LocalVramUsageBytes,
        long? LocalVramBudgetBytes,
        long? LocalVramCurrentReservationBytes,
        long? LocalVramAvailableForReservationBytes,
        long? SharedGpuUsageBytes,
        long? SharedGpuBudgetBytes,
        long? VulkanDeviceLocalUsageBytes,
        long? VulkanDeviceLocalBudgetBytes,
        long? VulkanDeviceLocalHeapSizeBytes,
        long? VulkanHostVisibleUsageBytes,
        long? VulkanHostVisibleBudgetBytes,
        string? VulkanDeviceName);

    public sealed class StatisticalSummary
    {
        public int Iterations { get; init; }
        public double[] Samples { get; init; } = Array.Empty<double>();
        public double Min { get; init; }
        public double Max { get; init; }
        public double Mean { get; init; }
        public double Median { get; init; }
        public double P95 { get; init; }
        public double P99 { get; init; }
        public bool HasSufficientSamplesForP99 { get; init; }
        public double StdDev { get; init; }
        public double Iqr { get; init; }
        public string Unit { get; init; } = string.Empty;
        public MeasurementSource Source { get; init; }

        /// <summary>
        /// Computes summary statistics over finite samples only; non-finite values (NaN and Infinity) are excluded.
        /// </summary>
        public static StatisticalSummary Compute(
            IReadOnlyList<double> samples,
            string unit,
            MeasurementSource source)
        {
            if (samples == null || samples.Count == 0)
            {
                return new StatisticalSummary
                {
                    Unit = unit ?? string.Empty,
                    Source = source
                };
            }

            var finite = new List<double>(samples.Count);
            for (int i = 0; i < samples.Count; i++)
            {
                double val = samples[i];
                if (double.IsFinite(val))
                {
                    finite.Add(val);
                }
            }

            if (finite.Count == 0)
            {
                return new StatisticalSummary
                {
                    Unit = unit ?? string.Empty,
                    Source = source
                };
            }

            var raw = finite.ToArray();
            var sorted = (double[])raw.Clone();
            Array.Sort(sorted);

            int n = sorted.Length;
            double sum = 0.0;
            for (int i = 0; i < n; i++)
            {
                sum += sorted[i];
            }

            double mean = sum / n;
            double stdDev = 0.0;
            if (n > 1)
            {
                double sqDiffSum = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double diff = sorted[i] - mean;
                    sqDiffSum += diff * diff;
                }

                stdDev = Math.Sqrt(sqDiffSum / (n - 1));
            }

            double q1 = Percentile(sorted, 0.25);
            double median = Percentile(sorted, 0.50);
            double q3 = Percentile(sorted, 0.75);
            double p95 = Percentile(sorted, 0.95);
            double p99 = Percentile(sorted, 0.99);

            return new StatisticalSummary
            {
                Iterations = n,
                Samples = raw,
                Min = sorted[0],
                Max = sorted[n - 1],
                Mean = mean,
                Median = median,
                P95 = p95,
                P99 = p99,
                HasSufficientSamplesForP99 = n >= 20,
                StdDev = stdDev,
                Iqr = Math.Max(0.0, q3 - q1),
                Unit = unit ?? string.Empty,
                Source = source
            };
        }

        public static StatisticalSummary FromBenchmarkMetricStats(
            BenchmarkMetricStats stats,
            string unit = "ms",
            MeasurementSource source = MeasurementSource.RuntimeMeasured)
        {
            ArgumentNullException.ThrowIfNull(stats);
            return Compute(stats.SamplesMs, unit, source);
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

            double weight = rank - lower;
            return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
        }
    }

    public sealed class ScenarioBaselineRecord
    {
        public string ScenarioId { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Dataset { get; set; } = string.Empty;
        public string Parameters { get; set; } = string.Empty;
        public string ExecutionMode { get; set; } = string.Empty;
        public string CacheState { get; set; } = string.Empty;
        public string BackendName { get; set; } = string.Empty;
        public int WarmupIterations { get; set; }
        public int MeasuredIterations { get; set; }
        public StatisticalSummary WallTimeMs { get; set; } = new();
        public StatisticalSummary? ProcessCpuTimeMs { get; set; }
        public StatisticalSummary? AllocatedBytesPerOp { get; set; }
        public double? AllocationsPerSecondBytes { get; set; }
        public int Gen0Delta { get; set; }
        public int Gen1Delta { get; set; }
        public int Gen2Delta { get; set; }
        public double GcPauseDeltaMs { get; set; }
        public long LockContentionDelta { get; set; }
        public long ContextSwitchesDelta { get; set; }
        public long IoReadBytesDelta { get; set; }
        public long IoWriteBytesDelta { get; set; }
        public long IoReadOpsDelta { get; set; }
        public long IoWriteOpsDelta { get; set; }
        public CpuCoreUtilizationSnapshot? HostCpuDuringRun { get; set; }
        public RuntimeGcAndCpuSnapshot MemoryBefore { get; set; } = PerformanceBaselineTelemetry.EmptySnapshot;
        public RuntimeGcAndCpuSnapshot MemoryAfter { get; set; } = PerformanceBaselineTelemetry.EmptySnapshot;
        public GpuVideoMemorySnapshot? GpuMemoryAfter { get; set; }
        public Dictionary<string, object?> ExtraMetrics { get; set; } = new(StringComparer.Ordinal);
        public bool IntegrityPassed { get; set; }
        public string IntegrityDetails { get; set; } = string.Empty;
        public string? Notes { get; set; }
    }

    public sealed class ThroughputBaselineRecord
    {
        public string BenchmarkId { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Operation { get; set; } = string.Empty;
        public string CodecOrFormat { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public long PayloadBytes { get; set; }
        public int Iterations { get; set; }
        public StatisticalSummary WallTimeMs { get; set; } = new();
        public StatisticalSummary ProcessCpuTimeMs { get; set; } = new();
        public StatisticalSummary AllocatedBytesPerOp { get; set; } = new();
        public double ThroughputMegabytesPerSecond { get; set; }
        public double? ThroughputMegapixelsPerSecond { get; set; }
        public long LockContentionDelta { get; set; }
        public long LohDeltaBytes { get; set; }
        public long PohDeltaBytes { get; set; }
        public MeasurementSource PrimarySource { get; set; }
        public bool IntegrityPassed { get; set; }
        public string Notes { get; set; } = string.Empty;
    }

    public sealed class GpuBackendBaselineRecord
    {
        public string BackendName { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public bool IsHardwareGpu { get; set; }
        public string Resolution { get; set; } = string.Empty;
        public int SceneGameObjects { get; set; }
        public int SceneRenderers { get; set; }
        public long SubmittedTrianglesPerFrame { get; set; }
        public StatisticalSummary? PipelineCompileColdMs { get; set; }
        public StatisticalSummary? PipelineCompileWarmMs { get; set; }
        public StatisticalSummary? FirstFrameColdMs { get; set; }
        public StatisticalSummary? FirstFrameWarmMs { get; set; }
        public StatisticalSummary? SteadyFrameWallMs { get; set; }
        public StatisticalSummary? SteadyFrameCpuMs { get; set; }
        public StatisticalSummary? SteadyFrameGpuMs { get; set; }
        public StatisticalSummary? GpuDrawMs { get; set; }
        public StatisticalSummary? GpuPostProcessingMs { get; set; }
        public StatisticalSummary? GpuOutputMs { get; set; }
        public StatisticalSummary? GpuTransferMs { get; set; }
        public StatisticalSummary? GpuWaitMs { get; set; }
        public StatisticalSummary? GpuCpuCopyMs { get; set; }
        public StatisticalSummary? GpuSyncReadMs { get; set; }
        public StatisticalSummary? FramePacingJitterMs { get; set; }
        public int DroppedFramesOver16Ms { get; set; }
        public int DroppedFramesOver33Ms { get; set; }
        public long? AllocatedBytesPerFrame { get; set; }
        public long? DrawCallsPerFrame { get; set; }
        public long? InstancedDrawCallsPerFrame { get; set; }
        public long? MdiCallsPerFrame { get; set; }
        public long? ComputeDispatchesPerFrame { get; set; }
        public long? UploadBytesPerFrame { get; set; }
        public long? ReadbackBytesPerFrame { get; set; }
        public long? BufferCount { get; set; }
        public long? TextureCount { get; set; }
        public long? PipelineCount { get; set; }
        public long? DescriptorSetCount { get; set; }
        public long? DescriptorSetReuseCount { get; set; }
        public long? FramebufferCount { get; set; }
        [JsonInclude]
        internal PreviewMemoryMetrics? AppAccountedGpuMemory { get; set; }
        public GpuVideoMemorySnapshot? HardwareGpuMemoryBefore { get; set; }
        public GpuVideoMemorySnapshot? HardwareGpuMemoryAfter { get; set; }
        public double? ZeroCopyPresentWallMs { get; set; }
        public double? ReadbackPresentWallMs { get; set; }
        public Dictionary<string, string> MetricSources { get; set; } = new(StringComparer.Ordinal);
        public bool IntegrityPassed { get; set; }
        public string? Notes { get; set; }

        internal void ApplyGpuFrameMetrics(
            IReadOnlyList<GpuFrameMetrics> frames,
            MeasurementSource source = MeasurementSource.HardwareMeasured)
        {
            if (frames == null || frames.Count == 0)
            {
                return;
            }

            var draw = new List<double>(frames.Count);
            var postFx = new List<double>(frames.Count);
            var output = new List<double>(frames.Count);
            var transfer = new List<double>(frames.Count);
            var wait = new List<double>(frames.Count);
            var cpuCopy = new List<double>();
            var syncRead = new List<double>();
            long uploadSum = 0;
            long readbackSum = 0;

            for (int i = 0; i < frames.Count; i++)
            {
                var frame = frames[i];
                draw.Add(frame.DrawMilliseconds);
                postFx.Add(frame.PostProcessingMilliseconds);
                output.Add(frame.OutputMilliseconds);
                transfer.Add(frame.TransferMilliseconds);
                wait.Add(frame.WaitMilliseconds);
                if (frame.CpuCopyMilliseconds.HasValue)
                {
                    cpuCopy.Add(frame.CpuCopyMilliseconds.Value);
                }
                if (frame.SynchronousReadMilliseconds.HasValue)
                {
                    syncRead.Add(frame.SynchronousReadMilliseconds.Value);
                }

                uploadSum += Math.Max(0L, frame.UploadBytes);
                readbackSum += Math.Max(0, frame.ReadbackBytes);
            }

            GpuDrawMs = StatisticalSummary.Compute(draw, "ms", source);
            GpuPostProcessingMs = StatisticalSummary.Compute(postFx, "ms", source);
            GpuOutputMs = StatisticalSummary.Compute(output, "ms", source);
            GpuTransferMs = StatisticalSummary.Compute(transfer, "ms", source);
            GpuWaitMs = StatisticalSummary.Compute(wait, "ms", MeasurementSource.RuntimeMeasured);
            GpuCpuCopyMs = cpuCopy.Count > 0
                ? StatisticalSummary.Compute(cpuCopy, "ms", MeasurementSource.RuntimeMeasured)
                : null;
            GpuSyncReadMs = syncRead.Count > 0
                ? StatisticalSummary.Compute(syncRead, "ms", MeasurementSource.RuntimeMeasured)
                : null;
            UploadBytesPerFrame = uploadSum / frames.Count;
            ReadbackBytesPerFrame = readbackSum / frames.Count;
            MetricSources["gpuTimers"] = source.ToString();
            MetricSources["gpuWaitAndCopy"] = nameof(MeasurementSource.RuntimeMeasured);
            MetricSources["gpuTransfers"] = nameof(MeasurementSource.AppAccounted);
        }
    }

    public sealed class SessionTeardownRetentionRecord
    {
        public double TeardownMedianMs { get; set; }
        public double TeardownP95Ms { get; set; }
        public long AllocatedBytes { get; set; }
        public int WeakReferencesTracked { get; set; }
        public int WeakReferencesAliveAfterGc { get; set; }
        public string[] SurvivingTargetNames { get; set; } = Array.Empty<string>();
        public long WorkingSetBeforeBytes { get; set; }
        public long WorkingSetAfterBytes { get; set; }
        public long PrivateBytesBefore { get; set; }
        public long PrivateBytesAfter { get; set; }
        public long ManagedHeapBeforeBytes { get; set; }
        public long ManagedHeapAfterBytes { get; set; }
        public int HandlesBefore { get; set; }
        public int HandlesAfter { get; set; }
        public long? LocalVramBeforeBytes { get; set; }
        public long? LocalVramAfterBytes { get; set; }
        public bool IntegrityPassed { get; set; }
        public string Notes { get; set; } = string.Empty;
    }

    public sealed class ComprehensivePerformanceBaselineReport
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; init; } = 1;
        public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public string CommitHash { get; set; } = string.Empty;
        public string BuildConfiguration { get; set; } = string.Empty;
        public string DotNetRuntime { get; set; } = string.Empty;
        public string OperatingSystem { get; set; } = string.Empty;
        public string Architecture { get; set; } = string.Empty;
        public string CpuModel { get; set; } = string.Empty;
        public int LogicalProcessors { get; set; }
        public HostMemoryInfo HostMemory { get; set; } = new(0, 0);
        public GpuVideoMemorySnapshot? PrimaryHardwareGpu { get; set; }
        public string? ContentionEnvironmentNote { get; set; }
        public bool AllIntegrityChecksPassed { get; set; }
        public List<ScenarioBaselineRecord> Scenarios { get; set; } = new();
        public List<ThroughputBaselineRecord> Throughputs { get; set; } = new();
        public List<GpuBackendBaselineRecord> GpuBackends { get; set; } = new();
        public SessionTeardownRetentionRecord? SessionTeardown { get; set; }

        public static ComprehensivePerformanceBaselineReport CreateForCurrentHost(
            string? contentionEnvironmentNote = null)
        {
            var env = PerformanceBaselineTelemetry.CaptureBenchmarkEnvironmentInfo();
            var hostMem = PerformanceBaselineTelemetry.CaptureHostMemory();
            var gpu = PerformanceBaselineTelemetry.CaptureGpuMemory();

            return new ComprehensivePerformanceBaselineReport
            {
                TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                CommitHash = string.IsNullOrWhiteSpace(env.CommitHash)
                    ? PerformanceBaselineTelemetry.GetGitCommitHash()
                    : env.CommitHash,
                BuildConfiguration = PerformanceBaselineTelemetry.GetBuildConfiguration(),
                DotNetRuntime = env.DotNetRuntime,
                OperatingSystem = env.OperatingSystem,
                Architecture = env.Architecture,
                CpuModel = PerformanceBaselineTelemetry.GetCpuModelName(),
                LogicalProcessors = env.ProcessorCount,
                HostMemory = hostMem,
                PrimaryHardwareGpu = gpu,
                ContentionEnvironmentNote = contentionEnvironmentNote
            };
        }

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteJson(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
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
            sb.AppendLine("# AssetStudio Performance Baseline Report");
            sb.AppendLine();

            sb.AppendLine("## Environment");
            sb.AppendLine();
            sb.AppendLine("| Field | Value |");
            sb.AppendLine("| --- | --- |");
            AppendKeyValueRow(sb, "Timestamp (UTC)", TimestampUtc);
            AppendKeyValueRow(sb, "Commit", string.IsNullOrWhiteSpace(CommitHash) ? "unknown" : CommitHash);
            AppendKeyValueRow(sb, "Build configuration", BuildConfiguration);
            AppendKeyValueRow(sb, ".NET runtime", DotNetRuntime);
            AppendKeyValueRow(sb, "Operating system", OperatingSystem);
            AppendKeyValueRow(sb, "Architecture", Architecture);
            AppendKeyValueRow(sb, "CPU model", CpuModel);
            AppendKeyValueRow(sb, "Logical processors", LogicalProcessors.ToString(CultureInfo.InvariantCulture));
            AppendKeyValueRow(
                sb,
                "Host memory (available / total)",
                $"{PerformanceBaselineTelemetry.FormatBytes(HostMemory.AvailablePhysicalBytes)} / {PerformanceBaselineTelemetry.FormatBytes(HostMemory.TotalPhysicalBytes)}");
            if (PrimaryHardwareGpu != null)
            {
                var gpuLabel = string.IsNullOrWhiteSpace(PrimaryHardwareGpu.AdapterName)
                    ? PrimaryHardwareGpu.VulkanDeviceName ?? "Unavailable"
                    : PrimaryHardwareGpu.AdapterName;
                var dedicated = PrimaryHardwareGpu.DedicatedVideoMemoryBytes.HasValue
                    ? PerformanceBaselineTelemetry.FormatBytes(PrimaryHardwareGpu.DedicatedVideoMemoryBytes.Value)
                    : "N/A";
                AppendKeyValueRow(sb, "Primary GPU", $"{gpuLabel} (software={PrimaryHardwareGpu.IsSoftwareAdapter}, dedicated={dedicated}, source={PrimaryHardwareGpu.Source})");
            }
            if (!string.IsNullOrWhiteSpace(ContentionEnvironmentNote))
            {
                AppendKeyValueRow(sb, "Contention note", ContentionEnvironmentNote);
            }
            AppendKeyValueRow(sb, "All integrity checks", AllIntegrityChecksPassed ? "PASS" : "FAIL");
            sb.AppendLine();

            sb.AppendLine("## Scenarios: Timings, CPU, Allocations & Contention");
            sb.AppendLine();
            if (Scenarios.Count == 0)
            {
                sb.AppendLine("_No scenario records captured._");
            }
            else
            {
                sb.AppendLine("| Scenario | Category | Mode | Cache | Backend | Warmup/Meas | Median (ms) | P95 (ms) | P99 (ms) | StdDev (ms) | CPU Med (ms) | Alloc/op | Alloc/s | GC (0/1/2) | GC Pause (ms) | Lock Cont. | Ctx Switch | Host CPU % (Tot/Max) | I/O Read/Write | Integrity |");
                sb.AppendLine("| --- | --- | --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: | --- | --- | --- |");
                foreach (var s in Scenarios)
                {
                    var p99Text = FormatDouble(s.WallTimeMs.P99) + (s.WallTimeMs.HasSufficientSamplesForP99 ? string.Empty : "*");
                    var cpuText = s.ProcessCpuTimeMs != null ? FormatDouble(s.ProcessCpuTimeMs.Median) : "N/A";
                    var allocOpText = s.AllocatedBytesPerOp != null
                        ? PerformanceBaselineTelemetry.FormatBytes(ClampLong(s.AllocatedBytesPerOp.Median))
                        : "N/A";
                    var allocRateText = s.AllocationsPerSecondBytes.HasValue
                        ? PerformanceBaselineTelemetry.FormatBytes(ClampLong(s.AllocationsPerSecondBytes.Value)) + "/s"
                        : "N/A";
                    var hostCpuText = s.HostCpuDuringRun != null && s.HostCpuDuringRun.Source != nameof(MeasurementSource.Unavailable)
                        ? string.Create(CultureInfo.InvariantCulture, $"{s.HostCpuDuringRun.TotalHostCpuPercent:0.0}% / {s.HostCpuDuringRun.MaxCoreCpuPercent:0.0}%")
                        : "N/A";
                    var ioText = $"{PerformanceBaselineTelemetry.FormatBytes(s.IoReadBytesDelta)} ({s.IoReadOpsDelta}) / {PerformanceBaselineTelemetry.FormatBytes(s.IoWriteBytesDelta)} ({s.IoWriteOpsDelta})";
                    sb.Append("| ").Append(EscapeCell(s.ScenarioId))
                        .Append(" | ").Append(EscapeCell(s.Category))
                        .Append(" | ").Append(EscapeCell(s.ExecutionMode))
                        .Append(" | ").Append(EscapeCell(s.CacheState))
                        .Append(" | ").Append(EscapeCell(s.BackendName))
                        .Append(" | ").Append(s.WarmupIterations.ToString(CultureInfo.InvariantCulture)).Append('/').Append(s.MeasuredIterations.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(FormatDouble(s.WallTimeMs.Median))
                        .Append(" | ").Append(FormatDouble(s.WallTimeMs.P95))
                        .Append(" | ").Append(p99Text)
                        .Append(" | ").Append(FormatDouble(s.WallTimeMs.StdDev))
                        .Append(" | ").Append(cpuText)
                        .Append(" | ").Append(allocOpText)
                        .Append(" | ").Append(allocRateText)
                        .Append(" | ").Append(string.Create(CultureInfo.InvariantCulture, $"{s.Gen0Delta}/{s.Gen1Delta}/{s.Gen2Delta}"))
                        .Append(" | ").Append(FormatDouble(s.GcPauseDeltaMs))
                        .Append(" | ").Append(s.LockContentionDelta.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(s.ContextSwitchesDelta.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(hostCpuText)
                        .Append(" | ").Append(EscapeCell(ioText))
                        .Append(" | ").Append(s.IntegrityPassed ? "PASS" : "FAIL")
                        .AppendLine(" |");
                }
                sb.AppendLine();
                sb.AppendLine("_`*` indicates fewer than 20 measured samples (`HasSufficientSamplesForP99 = false`)._");
            }
            sb.AppendLine();

            sb.AppendLine("## Scenarios: Memory Breakdown (After Run)");
            sb.AppendLine();
            if (Scenarios.Count == 0)
            {
                sb.AppendLine("_No memory breakdown records captured._");
            }
            else
            {
                sb.AppendLine("| Scenario | Working Set | Peak WS | Private | Priv WS | Shared WS | Virtual | Committed | Reserved | Mapped | Managed Live | Managed Commit | LOH | POH | Est. Native Heap | Handles | Threads (Proc/TP) | Source |");
                sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");
                foreach (var s in Scenarios)
                {
                    var mem = s.MemoryAfter;
                    var nat = mem.NativeMemory;
                    sb.Append("| ").Append(EscapeCell(s.ScenarioId))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(nat.WorkingSetBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(nat.PeakWorkingSetBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(nat.PrivateBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.PrivateWorkingSetBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.SharedWorkingSetBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(nat.VirtualMemoryBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.CommittedBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.ReservedBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.MemoryMappedBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(mem.ManagedHeapLiveBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(mem.ManagedCommittedBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(mem.LohSizeBytes))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(mem.PohSizeBytes))
                        .Append(" | ").Append(FormatOptionalBytes(nat.NativeHeapEstimatedBytes))
                        .Append(" | ").Append(mem.HandleCount.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(string.Create(CultureInfo.InvariantCulture, $"{mem.ProcessThreadCount}/{mem.ThreadPoolThreadCount}"))
                        .Append(" | ").Append(EscapeCell(nat.MemoryBreakdownSource))
                        .AppendLine(" |");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## Throughputs");
            sb.AppendLine();
            if (Throughputs.Count == 0)
            {
                sb.AppendLine("_No throughput records captured._");
            }
            else
            {
                sb.AppendLine("| Benchmark | Category | Operation | Codec/Format | Mode | Payload | Iters | Med (ms) | P95 (ms) | CPU Med (ms) | MB/s | MPix/s | Alloc/op | LOH Delta | POH Delta | Lock Cont. | Source | Integrity |");
                sb.AppendLine("| --- | --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |");
                foreach (var t in Throughputs)
                {
                    sb.Append("| ").Append(EscapeCell(t.BenchmarkId))
                        .Append(" | ").Append(EscapeCell(t.Category))
                        .Append(" | ").Append(EscapeCell(t.Operation))
                        .Append(" | ").Append(EscapeCell(t.CodecOrFormat))
                        .Append(" | ").Append(EscapeCell(t.Mode))
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(t.PayloadBytes))
                        .Append(" | ").Append(t.Iterations.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(FormatDouble(t.WallTimeMs.Median))
                        .Append(" | ").Append(FormatDouble(t.WallTimeMs.P95))
                        .Append(" | ").Append(FormatDouble(t.ProcessCpuTimeMs.Median))
                        .Append(" | ").Append(string.Create(CultureInfo.InvariantCulture, $"{t.ThroughputMegabytesPerSecond:0.###}"))
                        .Append(" | ").Append(t.ThroughputMegapixelsPerSecond.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{t.ThroughputMegapixelsPerSecond.Value:0.###}") : "N/A")
                        .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(ClampLong(t.AllocatedBytesPerOp.Median)))
                        .Append(" | ").Append(FormatSignedBytes(t.LohDeltaBytes))
                        .Append(" | ").Append(FormatSignedBytes(t.PohDeltaBytes))
                        .Append(" | ").Append(t.LockContentionDelta.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(t.PrimarySource.ToString())
                        .Append(" | ").Append(t.IntegrityPassed ? "PASS" : "FAIL")
                        .AppendLine(" |");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## GPU Backends");
            sb.AppendLine();
            if (GpuBackends.Count == 0)
            {
                sb.AppendLine("_No GPU backend records captured._");
            }
            else
            {
                sb.AppendLine("| Backend | Device | HW | Res | Objects/Renderers | Tris/Frame | Pipe Cold/Warm (ms) | 1st Frame Cold/Warm (ms) | Steady Wall/CPU/GPU (ms) | Draw/Post/Out/Xfer (ms) | Wait/Copy/Sync (ms) | Jitter (ms) | Drop >16/>33 | Alloc/Frame | Local VRAM Before/After | App GPU Mem | Present ZC/RB (ms) | Integrity |");
                sb.AppendLine("| --- | --- | --- | --- | --- | ---: | --- | --- | --- | --- | --- | ---: | --- | ---: | --- | --- | --- | --- |");
                foreach (var g in GpuBackends)
                {
                    var pipeText = $"{FormatSummaryMedian(g.PipelineCompileColdMs)} / {FormatSummaryMedian(g.PipelineCompileWarmMs)}";
                    var firstText = $"{FormatSummaryMedian(g.FirstFrameColdMs)} / {FormatSummaryMedian(g.FirstFrameWarmMs)}";
                    var steadyText = $"{FormatSummaryMedian(g.SteadyFrameWallMs)} / {FormatSummaryMedian(g.SteadyFrameCpuMs)} / {FormatSummaryMedian(g.SteadyFrameGpuMs)}";
                    var stagesText = $"{FormatSummaryMedian(g.GpuDrawMs)} / {FormatSummaryMedian(g.GpuPostProcessingMs)} / {FormatSummaryMedian(g.GpuOutputMs)} / {FormatSummaryMedian(g.GpuTransferMs)}";
                    var waitText = $"{FormatSummaryMedian(g.GpuWaitMs)} / {FormatSummaryMedian(g.GpuCpuCopyMs)} / {FormatSummaryMedian(g.GpuSyncReadMs)}";
                    var vramText = $"{FormatOptionalBytes(g.HardwareGpuMemoryBefore?.LocalVramUsageBytes)} / {FormatOptionalBytes(g.HardwareGpuMemoryAfter?.LocalVramUsageBytes)}";
                    var appMemText = g.AppAccountedGpuMemory.HasValue
                        ? $"buf={PerformanceBaselineTelemetry.FormatBytes(g.AppAccountedGpuMemory.Value.BufferBytes)}, tex={PerformanceBaselineTelemetry.FormatBytes(g.AppAccountedGpuMemory.Value.TextureBytes)}, stg={PerformanceBaselineTelemetry.FormatBytes(g.AppAccountedGpuMemory.Value.StagingBytes)}, dev={PerformanceBaselineTelemetry.FormatBytes(g.AppAccountedGpuMemory.Value.DeviceResourceBytes)}"
                        : "N/A";
                    var presentText = $"{FormatOptionalDouble(g.ZeroCopyPresentWallMs)} / {FormatOptionalDouble(g.ReadbackPresentWallMs)}";
                    var allocFrameText = g.AllocatedBytesPerFrame.HasValue
                        ? PerformanceBaselineTelemetry.FormatBytes(g.AllocatedBytesPerFrame.Value)
                        : "N/A";

                    sb.Append("| ").Append(EscapeCell(g.BackendName))
                        .Append(" | ").Append(EscapeCell(g.DeviceName))
                        .Append(" | ").Append(g.IsHardwareGpu ? "Yes" : "No")
                        .Append(" | ").Append(EscapeCell(g.Resolution))
                        .Append(" | ").Append(string.Create(CultureInfo.InvariantCulture, $"{g.SceneGameObjects}/{g.SceneRenderers}"))
                        .Append(" | ").Append(g.SubmittedTrianglesPerFrame.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(pipeText)
                        .Append(" | ").Append(firstText)
                        .Append(" | ").Append(steadyText)
                        .Append(" | ").Append(stagesText)
                        .Append(" | ").Append(waitText)
                        .Append(" | ").Append(FormatSummaryMedian(g.FramePacingJitterMs))
                        .Append(" | ").Append(string.Create(CultureInfo.InvariantCulture, $"{g.DroppedFramesOver16Ms}/{g.DroppedFramesOver33Ms}"))
                        .Append(" | ").Append(allocFrameText)
                        .Append(" | ").Append(vramText)
                        .Append(" | ").Append(EscapeCell(appMemText))
                        .Append(" | ").Append(presentText)
                        .Append(" | ").Append(g.IntegrityPassed ? "PASS" : "FAIL")
                        .AppendLine(" |");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## Session Teardown Retention");
            sb.AppendLine();
            if (SessionTeardown == null)
            {
                sb.AppendLine("_No session teardown retention record captured._");
            }
            else
            {
                var r = SessionTeardown;
                sb.AppendLine("| Metric | Before | After | Delta |");
                sb.AppendLine("| --- | ---: | ---: | ---: |");
                AppendDeltaRow(sb, "Working set", r.WorkingSetBeforeBytes, r.WorkingSetAfterBytes);
                AppendDeltaRow(sb, "Private bytes", r.PrivateBytesBefore, r.PrivateBytesAfter);
                AppendDeltaRow(sb, "Managed heap", r.ManagedHeapBeforeBytes, r.ManagedHeapAfterBytes);
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Handles | {r.HandlesBefore} | {r.HandlesAfter} | {r.HandlesAfter - r.HandlesBefore:+#;-#;0} |"));
                if (r.LocalVramBeforeBytes.HasValue || r.LocalVramAfterBytes.HasValue)
                {
                    var vramBefore = FormatOptionalBytes(r.LocalVramBeforeBytes);
                    var vramAfter = FormatOptionalBytes(r.LocalVramAfterBytes);
                    var vramDelta = r.LocalVramBeforeBytes.HasValue && r.LocalVramAfterBytes.HasValue
                        ? FormatSignedBytes(r.LocalVramAfterBytes.Value - r.LocalVramBeforeBytes.Value)
                        : "N/A";
                    sb.AppendLine($"| Local VRAM | {vramBefore} | {vramAfter} | {vramDelta} |");
                }

                sb.AppendLine();
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"- **Teardown median / P95:** {r.TeardownMedianMs:0.###} ms / {r.TeardownP95Ms:0.###} ms"));
                sb.AppendLine($"- **Allocated bytes during teardown:** {PerformanceBaselineTelemetry.FormatBytes(r.AllocatedBytes)}");
                sb.AppendLine($"- **WeakReferences alive after GC:** {r.WeakReferencesAliveAfterGc} / {r.WeakReferencesTracked}");
                if (r.SurvivingTargetNames.Length > 0)
                {
                    sb.AppendLine($"- **Surviving targets:** {string.Join(", ", r.SurvivingTargetNames)}");
                }
                sb.AppendLine($"- **Integrity:** {(r.IntegrityPassed ? "PASS" : "FAIL")}");
                if (!string.IsNullOrWhiteSpace(r.Notes))
                {
                    sb.AppendLine($"- **Notes:** {r.Notes}");
                }
            }
            sb.AppendLine();

            sb.AppendLine("## Measurement Source Legend");
            sb.AppendLine();
            sb.AppendLine("| Source | Meaning |");
            sb.AppendLine("| --- | --- |");
            sb.AppendLine($"| `{nameof(MeasurementSource.HardwareMeasured)}` | Directly reported by OS kernel counters, GPU hardware timestamp queries, DXGI adapter memory queries, or Vulkan `VK_EXT_memory_budget`. |");
            sb.AppendLine($"| `{nameof(MeasurementSource.RuntimeMeasured)}` | Directly reported by the .NET runtime or high-resolution host timers (`Stopwatch`, `GC`, `Monitor`, `ThreadPool`, `Process`). |");
            sb.AppendLine($"| `{nameof(MeasurementSource.AppAccounted)}` | Explicitly tracked logical capacity or transfer counters inside AssetStudio (e.g., `PreviewMemoryMetrics`, upload/readback payload sums). |");
            sb.AppendLine($"| `{nameof(MeasurementSource.Estimated)}` | Derived approximation (e.g., estimated native heap = `max(0, PrivateBytes - ManagedCommittedBytes)` or fallback memory snapshot). |");
            sb.AppendLine($"| `{nameof(MeasurementSource.Unavailable)}` | Underlying platform API, driver extension, or hardware counter was not available on this host. |");

            return sb.ToString();
        }

        public void WriteMarkdown(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, ToMarkdown(), Utf8NoBom);
        }

        private static void AppendKeyValueRow(StringBuilder sb, string key, string value)
        {
            sb.Append("| ").Append(EscapeCell(key)).Append(" | ").Append(EscapeCell(value)).AppendLine(" |");
        }

        private static void AppendDeltaRow(StringBuilder sb, string label, long before, long after)
        {
            sb.Append("| ").Append(EscapeCell(label))
                .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(before))
                .Append(" | ").Append(PerformanceBaselineTelemetry.FormatBytes(after))
                .Append(" | ").Append(FormatSignedBytes(after - before))
                .AppendLine(" |");
        }

        private static string FormatSummaryMedian(StatisticalSummary? summary) =>
            summary != null && summary.Iterations > 0 ? FormatDouble(summary.Median) : "N/A";

        private static string FormatDouble(double value) =>
            double.IsFinite(value) ? string.Create(CultureInfo.InvariantCulture, $"{value:0.###}") : "N/A";

        private static string FormatOptionalDouble(double? value) =>
            value.HasValue ? FormatDouble(value.Value) : "N/A";

        private static string FormatOptionalBytes(long? value) =>
            value.HasValue ? PerformanceBaselineTelemetry.FormatBytes(value.Value) : "N/A";

        private static string FormatSignedBytes(long delta) =>
            delta < 0
                ? "-" + PerformanceBaselineTelemetry.FormatBytes(delta == long.MinValue ? long.MaxValue : -delta)
                : delta > 0
                    ? "+" + PerformanceBaselineTelemetry.FormatBytes(delta)
                    : PerformanceBaselineTelemetry.FormatBytes(0);

        private static long ClampLong(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
            {
                return 0L;
            }

            return value >= long.MaxValue ? long.MaxValue : (long)Math.Round(value);
        }

        private static string EscapeCell(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value
                .Replace("|", "\\|", StringComparison.Ordinal)
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\n', ' ')
                .Replace('\r', ' ');
        }
    }

    public static class PerformanceBaselineTelemetry
    {
        internal static readonly RuntimeGcAndCpuSnapshot EmptySnapshot = new(
            TotalAllocatedBytes: 0,
            ManagedHeapLiveBytes: 0,
            ManagedHeapSizeBytes: 0,
            ManagedCommittedBytes: 0,
            ManagedFragmentedBytes: 0,
            Gen0SizeBytes: 0,
            Gen0FragmentationBytes: 0,
            Gen1SizeBytes: 0,
            Gen1FragmentationBytes: 0,
            Gen2SizeBytes: 0,
            Gen2FragmentationBytes: 0,
            LohSizeBytes: 0,
            LohFragmentationBytes: 0,
            PohSizeBytes: 0,
            PohFragmentationBytes: 0,
            Gen0Collections: 0,
            Gen1Collections: 0,
            Gen2Collections: 0,
            TotalGcPauseMs: 0.0,
            GcPauseTimePercentage: 0.0,
            LockContentionCount: 0,
            ProcessTotalCpuMs: 0.0,
            ProcessUserCpuMs: 0.0,
            ProcessKernelCpuMs: 0.0,
            ProcessThreadCount: 0,
            ThreadPoolThreadCount: 0,
            ThreadPoolPendingWorkItems: 0,
            ThreadPoolCompletedWorkItems: 0,
            HandleCount: 0,
            ContextSwitches: 0,
            IoReadOps: 0,
            IoWriteOps: 0,
            IoReadBytes: 0,
            IoWriteBytes: 0,
            NativeMemory: new NativeMemoryBreakdown(
                WorkingSetBytes: 0,
                PeakWorkingSetBytes: 0,
                PrivateBytes: 0,
                VirtualMemoryBytes: 0,
                PrivateWorkingSetBytes: null,
                SharedWorkingSetBytes: null,
                CommittedBytes: null,
                ReservedBytes: null,
                MemoryMappedBytes: null,
                RssBytes: null,
                RssAnonBytes: null,
                RssFileBytes: null,
                RssShmemBytes: null,
                NativeHeapEstimatedBytes: null,
                MemoryBreakdownSource: nameof(MeasurementSource.Unavailable)));

        public static RuntimeGcAndCpuSnapshot CaptureSnapshot()
        {
            long totalAllocated = GC.GetTotalAllocatedBytes(precise: true);
            long liveBytes = GC.GetTotalMemory(forceFullCollection: false);
            var gcInfo = GC.GetGCMemoryInfo();

            ReadGeneration(gcInfo, 0, out long gen0Size, out long gen0Frag);
            ReadGeneration(gcInfo, 1, out long gen1Size, out long gen1Frag);
            ReadGeneration(gcInfo, 2, out long gen2Size, out long gen2Frag);
            ReadGeneration(gcInfo, 3, out long lohSize, out long lohFrag);
            ReadGeneration(gcInfo, 4, out long pohSize, out long pohFrag);

            int gen0Collections = GC.CollectionCount(0);
            int gen1Collections = GC.CollectionCount(1);
            int gen2Collections = GC.CollectionCount(2);
            double pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;
            double pausePct = gcInfo.PauseTimePercentage;
            long lockContentions = Monitor.LockContentionCount;

            double totalCpuMs;
            double userCpuMs;
            double kernelCpuMs;
            int processThreads;
            int handleCount;
            long procWorkingSet;
            long procPeakWorkingSet;
            long procPrivateBytes;
            long procVirtualBytes;

            using (var proc = Process.GetCurrentProcess())
            {
                proc.Refresh();
                totalCpuMs = proc.TotalProcessorTime.TotalMilliseconds;
                userCpuMs = proc.UserProcessorTime.TotalMilliseconds;
                kernelCpuMs = proc.PrivilegedProcessorTime.TotalMilliseconds;
                processThreads = proc.Threads.Count;
                handleCount = Math.Max(0, proc.HandleCount);
                procWorkingSet = Math.Max(0L, proc.WorkingSet64);
                procPeakWorkingSet = Math.Max(0L, proc.PeakWorkingSet64);
                procPrivateBytes = Math.Max(0L, proc.PrivateMemorySize64);
                procVirtualBytes = Math.Max(0L, proc.VirtualMemorySize64);
            }

            int tpThreads = ThreadPool.ThreadCount;
            long tpPending = ThreadPool.PendingWorkItemCount;
            long tpCompleted = ThreadPool.CompletedWorkItemCount;

            long contextSwitches = 0;
            long ioReadOps = 0;
            long ioWriteOps = 0;
            long ioReadBytes = 0;
            long ioWriteBytes = 0;

            NativeMemoryBreakdown nativeMemory;
            if (OperatingSystem.IsWindows())
            {
                contextSwitches = WindowsProcessProbe.QueryContextSwitches();
                WindowsProcessProbe.TryQueryIoCounters(out ioReadOps, out ioWriteOps, out ioReadBytes, out ioWriteBytes);
                nativeMemory = WindowsProcessProbe.CaptureNativeMemory(
                    procWorkingSet,
                    procPeakWorkingSet,
                    procPrivateBytes,
                    procVirtualBytes,
                    gcInfo.TotalCommittedBytes);
            }
            else if (OperatingSystem.IsLinux())
            {
                var procStatus = LinuxProcessProbe.ParseProcSelfStatus();
                contextSwitches = LinuxProcessProbe.QueryContextSwitches(
                    procStatus.VoluntaryContextSwitches,
                    procStatus.NonVoluntaryContextSwitches);
                if (procStatus.Threads.HasValue && procStatus.Threads.Value > 0)
                {
                    processThreads = procStatus.Threads.Value;
                }

                LinuxProcessProbe.TryParseProcSelfIo(out ioReadOps, out ioWriteOps, out ioReadBytes, out ioWriteBytes);

                long workingSet = procStatus.VmRssBytes ?? procWorkingSet;
                long peakWorkingSet = Math.Max(procPeakWorkingSet, procStatus.VmHwmBytes ?? 0L);
                long virtualBytes = procStatus.VmSizeBytes ?? procStatus.VmPeakBytes ?? procVirtualBytes;
                long? privateWs = procStatus.RssAnonBytes;
                long? sharedWs = procStatus.RssFileBytes.HasValue && procStatus.RssShmemBytes.HasValue
                    ? procStatus.RssFileBytes.Value + procStatus.RssShmemBytes.Value
                    : procStatus.RssFileBytes ?? procStatus.RssShmemBytes;
                long? nativeHeapEst = procPrivateBytes >= 0 && gcInfo.TotalCommittedBytes >= 0
                    ? Math.Max(0L, procPrivateBytes - gcInfo.TotalCommittedBytes)
                    : null;
                string source = procStatus.VmRssBytes.HasValue && procStatus.RssAnonBytes.HasValue
                    ? nameof(MeasurementSource.HardwareMeasured)
                    : nameof(MeasurementSource.Estimated);

                nativeMemory = new NativeMemoryBreakdown(
                    WorkingSetBytes: workingSet,
                    PeakWorkingSetBytes: peakWorkingSet,
                    PrivateBytes: procPrivateBytes,
                    VirtualMemoryBytes: virtualBytes,
                    PrivateWorkingSetBytes: privateWs,
                    SharedWorkingSetBytes: sharedWs,
                    CommittedBytes: null,
                    ReservedBytes: null,
                    MemoryMappedBytes: procStatus.RssFileBytes,
                    RssBytes: procStatus.VmRssBytes,
                    RssAnonBytes: procStatus.RssAnonBytes,
                    RssFileBytes: procStatus.RssFileBytes,
                    RssShmemBytes: procStatus.RssShmemBytes,
                    NativeHeapEstimatedBytes: nativeHeapEst,
                    MemoryBreakdownSource: source);
            }
            else
            {
                long? nativeHeapEst = procPrivateBytes >= 0 && gcInfo.TotalCommittedBytes >= 0
                    ? Math.Max(0L, procPrivateBytes - gcInfo.TotalCommittedBytes)
                    : null;
                nativeMemory = new NativeMemoryBreakdown(
                    WorkingSetBytes: procWorkingSet,
                    PeakWorkingSetBytes: procPeakWorkingSet,
                    PrivateBytes: procPrivateBytes,
                    VirtualMemoryBytes: procVirtualBytes,
                    PrivateWorkingSetBytes: null,
                    SharedWorkingSetBytes: null,
                    CommittedBytes: null,
                    ReservedBytes: null,
                    MemoryMappedBytes: null,
                    RssBytes: null,
                    RssAnonBytes: null,
                    RssFileBytes: null,
                    RssShmemBytes: null,
                    NativeHeapEstimatedBytes: nativeHeapEst,
                    MemoryBreakdownSource: nameof(MeasurementSource.Estimated));
            }

            return new RuntimeGcAndCpuSnapshot(
                TotalAllocatedBytes: Math.Max(0L, totalAllocated),
                ManagedHeapLiveBytes: Math.Max(0L, liveBytes),
                ManagedHeapSizeBytes: Math.Max(0L, gcInfo.HeapSizeBytes),
                ManagedCommittedBytes: Math.Max(0L, gcInfo.TotalCommittedBytes),
                ManagedFragmentedBytes: Math.Max(0L, gcInfo.FragmentedBytes),
                Gen0SizeBytes: gen0Size,
                Gen0FragmentationBytes: gen0Frag,
                Gen1SizeBytes: gen1Size,
                Gen1FragmentationBytes: gen1Frag,
                Gen2SizeBytes: gen2Size,
                Gen2FragmentationBytes: gen2Frag,
                LohSizeBytes: lohSize,
                LohFragmentationBytes: lohFrag,
                PohSizeBytes: pohSize,
                PohFragmentationBytes: pohFrag,
                Gen0Collections: gen0Collections,
                Gen1Collections: gen1Collections,
                Gen2Collections: gen2Collections,
                TotalGcPauseMs: pauseMs,
                GcPauseTimePercentage: pausePct,
                LockContentionCount: lockContentions,
                ProcessTotalCpuMs: totalCpuMs,
                ProcessUserCpuMs: userCpuMs,
                ProcessKernelCpuMs: kernelCpuMs,
                ProcessThreadCount: processThreads,
                ThreadPoolThreadCount: tpThreads,
                ThreadPoolPendingWorkItems: tpPending,
                ThreadPoolCompletedWorkItems: tpCompleted,
                HandleCount: handleCount,
                ContextSwitches: contextSwitches,
                IoReadOps: ioReadOps,
                IoWriteOps: ioWriteOps,
                IoReadBytes: ioReadBytes,
                IoWriteBytes: ioWriteBytes,
                NativeMemory: nativeMemory);
        }

        public static HostMemoryInfo CaptureHostMemory()
        {
            if (OperatingSystem.IsWindows())
            {
                if (WindowsProcessProbe.TryQueryHostMemory(out var total, out var available))
                {
                    return new HostMemoryInfo(total, available);
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                if (LinuxProcessProbe.TryParseProcMemInfo(out var total, out var available))
                {
                    return new HostMemoryInfo(total, available);
                }
            }

            var gcInfo = GC.GetGCMemoryInfo();
            long fallbackTotal = Math.Max(0L, gcInfo.TotalAvailableMemoryBytes);
            long fallbackAvailable = Math.Max(0L, fallbackTotal - Math.Max(0L, gcInfo.MemoryLoadBytes));
            return new HostMemoryInfo(fallbackTotal, fallbackAvailable);
        }

        public static GpuVideoMemorySnapshot CaptureGpuMemory()
        {
            DxgiDetailedResult? dxgi = null;
            if (OperatingSystem.IsWindows())
            {
                dxgi = DxgiDetailedMemoryProbe.TryQuery();
            }

            VulkanMemoryBudgetResult? vulkan = VulkanMemoryBudgetProbe.TryQuery();

            if (dxgi != null)
            {
                return new GpuVideoMemorySnapshot(
                    AdapterName: dxgi.AdapterName,
                    IsSoftwareAdapter: dxgi.IsSoftwareAdapter,
                    Source: nameof(MeasurementSource.HardwareMeasured),
                    DedicatedVideoMemoryBytes: dxgi.DedicatedVideoMemoryBytes,
                    SharedSystemMemoryBytes: dxgi.SharedSystemMemoryBytes,
                    LocalVramUsageBytes: dxgi.LocalUsageBytes,
                    LocalVramBudgetBytes: dxgi.LocalBudgetBytes,
                    LocalVramCurrentReservationBytes: dxgi.LocalCurrentReservationBytes,
                    LocalVramAvailableForReservationBytes: dxgi.LocalAvailableForReservationBytes,
                    SharedGpuUsageBytes: dxgi.SharedUsageBytes,
                    SharedGpuBudgetBytes: dxgi.SharedBudgetBytes,
                    VulkanDeviceLocalUsageBytes: vulkan?.DeviceLocalUsageBytes,
                    VulkanDeviceLocalBudgetBytes: vulkan?.DeviceLocalBudgetBytes,
                    VulkanDeviceLocalHeapSizeBytes: vulkan?.DeviceLocalHeapSizeBytes,
                    VulkanHostVisibleUsageBytes: vulkan?.HostVisibleUsageBytes,
                    VulkanHostVisibleBudgetBytes: vulkan?.HostVisibleBudgetBytes,
                    VulkanDeviceName: vulkan?.DeviceName);
            }

            if (vulkan != null)
            {
                string source = vulkan.HasMemoryBudgetExtension
                    ? nameof(MeasurementSource.HardwareMeasured)
                    : nameof(MeasurementSource.Unavailable);

                return new GpuVideoMemorySnapshot(
                    AdapterName: vulkan.DeviceName,
                    IsSoftwareAdapter: vulkan.IsSoftwareAdapter,
                    Source: source,
                    DedicatedVideoMemoryBytes: vulkan.DeviceLocalHeapSizeBytes,
                    SharedSystemMemoryBytes: null,
                    LocalVramUsageBytes: vulkan.DeviceLocalUsageBytes,
                    LocalVramBudgetBytes: vulkan.DeviceLocalBudgetBytes,
                    LocalVramCurrentReservationBytes: null,
                    LocalVramAvailableForReservationBytes: null,
                    SharedGpuUsageBytes: vulkan.HostVisibleUsageBytes,
                    SharedGpuBudgetBytes: vulkan.HostVisibleBudgetBytes,
                    VulkanDeviceLocalUsageBytes: vulkan.DeviceLocalUsageBytes,
                    VulkanDeviceLocalBudgetBytes: vulkan.DeviceLocalBudgetBytes,
                    VulkanDeviceLocalHeapSizeBytes: vulkan.DeviceLocalHeapSizeBytes,
                    VulkanHostVisibleUsageBytes: vulkan.HostVisibleUsageBytes,
                    VulkanHostVisibleBudgetBytes: vulkan.HostVisibleBudgetBytes,
                    VulkanDeviceName: vulkan.DeviceName);
            }

            return new GpuVideoMemorySnapshot(
                AdapterName: null,
                IsSoftwareAdapter: false,
                Source: nameof(MeasurementSource.Unavailable),
                DedicatedVideoMemoryBytes: null,
                SharedSystemMemoryBytes: null,
                LocalVramUsageBytes: null,
                LocalVramBudgetBytes: null,
                LocalVramCurrentReservationBytes: null,
                LocalVramAvailableForReservationBytes: null,
                SharedGpuUsageBytes: null,
                SharedGpuBudgetBytes: null,
                VulkanDeviceLocalUsageBytes: null,
                VulkanDeviceLocalBudgetBytes: null,
                VulkanDeviceLocalHeapSizeBytes: null,
                VulkanHostVisibleUsageBytes: null,
                VulkanHostVisibleBudgetBytes: null,
                VulkanDeviceName: null);
        }

        public static string GetCpuModelName()
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                    var value = key?.GetValue("ProcessorNameString") as string;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
                catch
                {
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                try
                {
                    if (File.Exists("/proc/cpuinfo"))
                    {
                        using var reader = new StreamReader("/proc/cpuinfo", Encoding.UTF8);
                        string? fallbackModel = null;
                        string? line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                            {
                                int colon = line.IndexOf(':');
                                if (colon >= 0)
                                {
                                    string model = line.Substring(colon + 1).Trim();
                                    if (!string.IsNullOrEmpty(model))
                                    {
                                        return model;
                                    }
                                }
                            }
                            else if (fallbackModel == null
                                && line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase))
                            {
                                int colon = line.IndexOf(':');
                                if (colon >= 0)
                                {
                                    string model = line.Substring(colon + 1).Trim();
                                    if (!string.IsNullOrEmpty(model))
                                    {
                                        fallbackModel = model;
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(fallbackModel))
                        {
                            return fallbackModel;
                        }
                    }
                }
                catch
                {
                }
            }

            return $"{RuntimeInformation.ProcessArchitecture} CPU ({Environment.ProcessorCount} logical processors)";
        }

        public static string GetBuildConfiguration()
        {
#if DEBUG
            return "Debug";
#else
            return "Release";
#endif
        }

        public static string GetGitCommitHash()
        {
            try
            {
                var identity = ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);
                if (!string.IsNullOrWhiteSpace(identity.CommitHash))
                {
                    return identity.CommitHash.Trim();
                }
            }
            catch
            {
            }

            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "git",
                        Arguments = "rev-parse --short=12 HEAD",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };

                if (proc.Start())
                {
                    string output = proc.StandardOutput.ReadToEnd().Trim();
                    if (proc.WaitForExit(3000) && proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    {
                        return output;
                    }
                }
            }
            catch
            {
            }

            return "unknown";
        }

        public static string FormatBytes(long bytes) => CacheObservabilityService.FormatBytes(bytes);

        public static BenchmarkEnvironmentInfo CaptureBenchmarkEnvironmentInfo()
        {
            var identity = ExportBuildIdentity.Resolve(typeof(AppVersionInfo).Assembly);
            return new BenchmarkEnvironmentInfo
            {
                OperatingSystem = RuntimeInformation.OSDescription,
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                ProcessorCount = Environment.ProcessorCount,
                DotNetRuntime = RuntimeInformation.FrameworkDescription,
                AppVersion = identity.Version,
                DisplayVersion = identity.DisplayVersion,
                BuildChannel = identity.BuildChannel,
                CommitHash = identity.CommitHash
            };
        }

        private static void ReadGeneration(GCMemoryInfo gcInfo, int index, out long sizeBytes, out long fragBytes)
        {
            if (gcInfo.GenerationInfo.Length > index)
            {
                var info = gcInfo.GenerationInfo[index];
                sizeBytes = Math.Max(0L, info.SizeAfterBytes);
                fragBytes = Math.Max(0L, info.FragmentationAfterBytes);
            }
            else
            {
                sizeBytes = 0L;
                fragBytes = 0L;
            }
        }

        private static long ToNonNegativeInt64(ulong value) =>
            value > (ulong)long.MaxValue ? long.MaxValue : (long)value;

        private static long ToNonNegativeInt64(nuint value) =>
            (ulong)value > (ulong)long.MaxValue ? long.MaxValue : (long)(ulong)value;

        private static long SaturatingAdd(long current, ulong addition)
        {
            ulong safeCurrent = current <= 0 ? 0UL : (ulong)current;
            ulong remaining = (ulong)long.MaxValue - safeCurrent;
            return addition >= remaining ? long.MaxValue : (long)(safeCurrent + addition);
        }

        private sealed record LinuxProcStatus(
            long? VmPeakBytes,
            long? VmHwmBytes,
            long? VmSizeBytes,
            long? VmRssBytes,
            long? RssAnonBytes,
            long? RssFileBytes,
            long? RssShmemBytes,
            int? Threads,
            long VoluntaryContextSwitches,
            long NonVoluntaryContextSwitches);

        private sealed record DxgiDetailedResult(
            string? AdapterName,
            bool IsSoftwareAdapter,
            long DedicatedVideoMemoryBytes,
            long SharedSystemMemoryBytes,
            long LocalUsageBytes,
            long LocalBudgetBytes,
            long LocalCurrentReservationBytes,
            long LocalAvailableForReservationBytes,
            long? SharedUsageBytes,
            long? SharedBudgetBytes);

        private sealed record VulkanMemoryBudgetResult(
            string? DeviceName,
            bool IsSoftwareAdapter,
            bool HasMemoryBudgetExtension,
            long? DeviceLocalHeapSizeBytes,
            long? DeviceLocalUsageBytes,
            long? DeviceLocalBudgetBytes,
            long? HostVisibleUsageBytes,
            long? HostVisibleBudgetBytes);

        private static class WindowsProcessProbe
        {
            private const uint MemCommit = 0x1000u;
            private const uint MemReserve = 0x2000u;
            private const uint MemMapped = 0x40000u;
            private const int SystemProcessInformationClass = 5;
            private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
            private const long MaxQueryBufferBytes = 64L * 1024 * 1024;

            [StructLayout(LayoutKind.Sequential)]
            private struct ProcessMemoryCountersEx
            {
                public uint Cb;
                public uint PageFaultCount;
                public nuint PeakWorkingSetSize;
                public nuint WorkingSetSize;
                public nuint QuotaPeakPagedPoolUsage;
                public nuint QuotaPagedPoolUsage;
                public nuint QuotaPeakNonPagedPoolUsage;
                public nuint QuotaNonPagedPoolUsage;
                public nuint PagefileUsage;
                public nuint PeakPagefileUsage;
                public nuint PrivateUsage;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct ProcessMemoryCountersEx2
            {
                public uint Cb;
                public uint PageFaultCount;
                public nuint PeakWorkingSetSize;
                public nuint WorkingSetSize;
                public nuint QuotaPeakPagedPoolUsage;
                public nuint QuotaPagedPoolUsage;
                public nuint QuotaPeakNonPagedPoolUsage;
                public nuint QuotaNonPagedPoolUsage;
                public nuint PagefileUsage;
                public nuint PeakPagefileUsage;
                public nuint PrivateUsage;
                public nuint PrivateWorkingSetSize;
                public ulong SharedCommitUsage;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryBasicInformation64
            {
                public nint BaseAddress;
                public nint AllocationBase;
                public uint AllocationProtect;
                public ushort PartitionId;
                public nuint RegionSize;
                public uint State;
                public uint Protect;
                public uint Type;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryBasicInformation32
            {
                public nint BaseAddress;
                public nint AllocationBase;
                public uint AllocationProtect;
                public nuint RegionSize;
                public uint State;
                public uint Protect;
                public uint Type;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct MemoryStatusEx
            {
                public uint Length;
                public uint MemoryLoad;
                public ulong TotalPhys;
                public ulong AvailPhys;
                public ulong TotalPageFile;
                public ulong AvailPageFile;
                public ulong TotalVirtual;
                public ulong AvailVirtual;
                public ulong AvailExtendedVirtual;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IoCounters
            {
                public ulong ReadOperationCount;
                public ulong WriteOperationCount;
                public ulong OtherOperationCount;
                public ulong ReadTransferCount;
                public ulong WriteTransferCount;
                public ulong OtherTransferCount;
            }

            [DllImport("kernel32.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern nint GetCurrentProcess();

            [DllImport("psapi.dll", ExactSpelling = true, SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetProcessMemoryInfo(
                nint process,
                out ProcessMemoryCountersEx2 ppsmemCounters,
                uint cb);

            [DllImport("psapi.dll", ExactSpelling = true, SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetProcessMemoryInfo(
                nint process,
                out ProcessMemoryCountersEx ppsmemCounters,
                uint cb);

            [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "VirtualQuery")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern nuint VirtualQuery64(
                nint lpAddress,
                out MemoryBasicInformation64 lpBuffer,
                nuint dwLength);

            [DllImport("kernel32.dll", ExactSpelling = true, EntryPoint = "VirtualQuery")]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern nuint VirtualQuery32(
                nint lpAddress,
                out MemoryBasicInformation32 lpBuffer,
                nuint dwLength);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

            [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetProcessIoCounters(nint hProcess, out IoCounters lpIoCounters);

            [DllImport("ntdll.dll", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            private static extern int NtQuerySystemInformation(
                int systemInformationClass,
                nint systemInformation,
                uint systemInformationLength,
                out uint returnLength);

            public static NativeMemoryBreakdown CaptureNativeMemory(
                long fallbackWorkingSet,
                long fallbackPeakWorkingSet,
                long fallbackPrivateBytes,
                long virtualMemoryBytes,
                long managedCommittedBytes)
            {
                long workingSet = fallbackWorkingSet;
                long peakWorkingSet = fallbackPeakWorkingSet;
                long privateBytes = fallbackPrivateBytes;
                long? privateWorkingSet = null;
                long? sharedWorkingSet = null;
                bool hasEx2 = false;

                nint processHandle = GetCurrentProcess();
                try
                {
                    var ex2 = new ProcessMemoryCountersEx2
                    {
                        Cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>()
                    };
                    if (GetProcessMemoryInfo(processHandle, out ex2, ex2.Cb))
                    {
                        workingSet = ToNonNegativeInt64(ex2.WorkingSetSize);
                        peakWorkingSet = ToNonNegativeInt64(ex2.PeakWorkingSetSize);
                        privateBytes = ToNonNegativeInt64(ex2.PrivateUsage);
                        privateWorkingSet = ToNonNegativeInt64(ex2.PrivateWorkingSetSize);
                        sharedWorkingSet = Math.Max(0L, workingSet - privateWorkingSet.Value);
                        hasEx2 = true;
                    }
                    else
                    {
                        var ex = new ProcessMemoryCountersEx
                        {
                            Cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>()
                        };
                        if (GetProcessMemoryInfo(processHandle, out ex, ex.Cb))
                        {
                            workingSet = ToNonNegativeInt64(ex.WorkingSetSize);
                            peakWorkingSet = ToNonNegativeInt64(ex.PeakWorkingSetSize);
                            privateBytes = ToNonNegativeInt64(ex.PrivateUsage);
                        }
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                }

                long? committed = null;
                long? reserved = null;
                long? memoryMapped = null;
                if (TryWalkVirtualAddressSpace(out long walkedCommitted, out long walkedReserved, out long walkedMapped))
                {
                    committed = walkedCommitted;
                    reserved = walkedReserved;
                    memoryMapped = walkedMapped;
                }

                long? nativeHeapEstimated = privateBytes >= 0 && managedCommittedBytes >= 0
                    ? Math.Max(0L, privateBytes - managedCommittedBytes)
                    : null;

                string source;
                if (hasEx2 && committed.HasValue)
                {
                    source = nameof(MeasurementSource.HardwareMeasured);
                }
                else if (hasEx2)
                {
                    source = "HardwareMeasured (ProcessMemoryCountersEx2; VirtualQuery unavailable)";
                }
                else if (committed.HasValue)
                {
                    source = "Estimated (VirtualQuery measured; ProcessMemoryCountersEx2 unavailable)";
                }
                else
                {
                    source = nameof(MeasurementSource.Estimated);
                }

                return new NativeMemoryBreakdown(
                    WorkingSetBytes: workingSet,
                    PeakWorkingSetBytes: peakWorkingSet,
                    PrivateBytes: privateBytes,
                    VirtualMemoryBytes: virtualMemoryBytes,
                    PrivateWorkingSetBytes: privateWorkingSet,
                    SharedWorkingSetBytes: sharedWorkingSet,
                    CommittedBytes: committed,
                    ReservedBytes: reserved,
                    MemoryMappedBytes: memoryMapped,
                    RssBytes: null,
                    RssAnonBytes: null,
                    RssFileBytes: null,
                    RssShmemBytes: null,
                    NativeHeapEstimatedBytes: nativeHeapEstimated,
                    MemoryBreakdownSource: source);
            }

            private static bool TryWalkVirtualAddressSpace(
                out long committedBytes,
                out long reservedBytes,
                out long memoryMappedBytes)
            {
                committedBytes = 0;
                reservedBytes = 0;
                memoryMappedBytes = 0;
                bool sawAnyRegion = false;

                try
                {
                    if (nint.Size == 8)
                    {
                        ulong address = 0;
                        nuint structSize = (nuint)Marshal.SizeOf<MemoryBasicInformation64>();
                        while (true)
                        {
                            nuint queried = VirtualQuery64((nint)unchecked((long)address), out var mbi, structSize);
                            if (queried == 0)
                            {
                                break;
                            }

                            ulong regionSize = mbi.RegionSize;
                            if (regionSize == 0)
                            {
                                break;
                            }

                            sawAnyRegion = true;
                            if (mbi.State == MemCommit)
                            {
                                committedBytes = SaturatingAdd(committedBytes, regionSize);
                                if (mbi.Type == MemMapped)
                                {
                                    memoryMappedBytes = SaturatingAdd(memoryMappedBytes, regionSize);
                                }
                            }
                            else if (mbi.State == MemReserve)
                            {
                                reservedBytes = SaturatingAdd(reservedBytes, regionSize);
                            }

                            ulong regionBase = unchecked((ulong)(long)mbi.BaseAddress);
                            ulong nextAddress = unchecked(regionBase + regionSize);
                            if (nextAddress <= address)
                            {
                                break;
                            }

                            address = nextAddress;
                        }
                    }
                    else
                    {
                        uint address = 0;
                        nuint structSize = (nuint)Marshal.SizeOf<MemoryBasicInformation32>();
                        while (true)
                        {
                            nuint queried = VirtualQuery32((nint)unchecked((int)address), out var mbi, structSize);
                            if (queried == 0)
                            {
                                break;
                            }

                            uint regionSize = (uint)mbi.RegionSize;
                            if (regionSize == 0)
                            {
                                break;
                            }

                            sawAnyRegion = true;
                            if (mbi.State == MemCommit)
                            {
                                committedBytes = SaturatingAdd(committedBytes, regionSize);
                                if (mbi.Type == MemMapped)
                                {
                                    memoryMappedBytes = SaturatingAdd(memoryMappedBytes, regionSize);
                                }
                            }
                            else if (mbi.State == MemReserve)
                            {
                                reservedBytes = SaturatingAdd(reservedBytes, regionSize);
                            }

                            uint regionBase = unchecked((uint)(int)mbi.BaseAddress);
                            uint nextAddress = unchecked(regionBase + regionSize);
                            if (nextAddress <= address)
                            {
                                break;
                            }

                            address = nextAddress;
                        }
                    }

                    return sawAnyRegion;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    return false;
                }
            }

            public static bool TryQueryHostMemory(out long totalBytes, out long availableBytes)
            {
                totalBytes = 0;
                availableBytes = 0;
                try
                {
                    var status = new MemoryStatusEx
                    {
                        Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
                    };
                    if (!GlobalMemoryStatusEx(ref status))
                    {
                        return false;
                    }

                    totalBytes = ToNonNegativeInt64(status.TotalPhys);
                    availableBytes = ToNonNegativeInt64(status.AvailPhys);
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    return false;
                }
            }

            public static bool TryQueryIoCounters(
                out long readOps,
                out long writeOps,
                out long readBytes,
                out long writeBytes)
            {
                readOps = 0;
                writeOps = 0;
                readBytes = 0;
                writeBytes = 0;

                try
                {
                    if (!GetProcessIoCounters(GetCurrentProcess(), out var counters))
                    {
                        return false;
                    }

                    readOps = ToNonNegativeInt64(counters.ReadOperationCount);
                    writeOps = ToNonNegativeInt64(counters.WriteOperationCount);
                    readBytes = ToNonNegativeInt64(counters.ReadTransferCount);
                    writeBytes = ToNonNegativeInt64(counters.WriteTransferCount);
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    return false;
                }
            }

            public static long QueryContextSwitches()
            {
                bool is64Bit = nint.Size == 8;
                int processHeaderSize = is64Bit ? 256 : 184;
                int uniqueProcessIdOffset = is64Bit ? 80 : 68;
                int threadStructSize = is64Bit ? 80 : 64;
                int threadClientIdProcessOffset = is64Bit ? 40 : 32;
                int threadContextSwitchesOffset = is64Bit ? 64 : 48;

                nint targetPid = (nint)Environment.ProcessId;
                long bufferSize = 256 * 1024;

                while (true)
                {
                    if (bufferSize <= 0 || bufferSize > MaxQueryBufferBytes)
                    {
                        return 0L;
                    }

                    nint buffer = Marshal.AllocHGlobal((nint)bufferSize);
                    try
                    {
                        int status = NtQuerySystemInformation(
                            SystemProcessInformationClass,
                            buffer,
                            (uint)bufferSize,
                            out uint returnLength);

                        if (status == StatusInfoLengthMismatch)
                        {
                            if (bufferSize >= MaxQueryBufferBytes)
                            {
                                return 0L;
                            }

                            long needed = returnLength > bufferSize
                                ? checked((long)returnLength + (64 * 1024))
                                : checked(bufferSize * 2);
                            if (needed > MaxQueryBufferBytes && returnLength <= bufferSize)
                            {
                                needed = MaxQueryBufferBytes;
                            }

                            bufferSize = needed;
                            continue;
                        }

                        if (status < 0)
                        {
                            return 0L;
                        }

                        long bytesAvailable = returnLength > 0 && returnLength <= bufferSize
                            ? returnLength
                            : bufferSize;

                        long entryOffset = 0;
                        while (entryOffset + processHeaderSize <= bytesAvailable)
                        {
                            uint nextEntryOffset = unchecked((uint)Marshal.ReadInt32(buffer, (int)entryOffset));
                            uint threadCount = unchecked((uint)Marshal.ReadInt32(buffer, (int)entryOffset + 4));
                            nint pid = Marshal.ReadIntPtr(buffer, (int)entryOffset + uniqueProcessIdOffset);

                            if (pid == targetPid)
                            {
                                long totalSwitches = 0;
                                long threadOffset = entryOffset + processHeaderSize;
                                for (uint i = 0; i < threadCount; i++)
                                {
                                    if (threadOffset + threadStructSize > bytesAvailable)
                                    {
                                        break;
                                    }

                                    nint threadPid = Marshal.ReadIntPtr(buffer, (int)threadOffset + threadClientIdProcessOffset);
                                    if (threadPid == targetPid)
                                    {
                                        uint switches = unchecked((uint)Marshal.ReadInt32(buffer, (int)threadOffset + threadContextSwitchesOffset));
                                        totalSwitches = SaturatingAdd(totalSwitches, switches);
                                    }

                                    threadOffset += threadStructSize;
                                }

                                return totalSwitches;
                            }

                            if (nextEntryOffset == 0)
                            {
                                break;
                            }

                            long next = entryOffset + nextEntryOffset;
                            if (next <= entryOffset || next > bytesAvailable)
                            {
                                break;
                            }

                            entryOffset = next;
                        }

                        return 0L;
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OverflowException or OutOfMemoryException)
                    {
                        return 0L;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
        }

        private static class LinuxProcessProbe
        {
            public static LinuxProcStatus ParseProcSelfStatus()
            {
                long? vmPeak = null;
                long? vmHwm = null;
                long? vmSize = null;
                long? vmRss = null;
                long? rssAnon = null;
                long? rssFile = null;
                long? rssShmem = null;
                int? threads = null;
                long voluntary = 0;
                long nonVoluntary = 0;

                try
                {
                    if (File.Exists("/proc/self/status"))
                    {
                        using var reader = new StreamReader("/proc/self/status", Encoding.UTF8);
                        string? line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (TryReadKeyValueKilobytes(line, "VmPeak:", out long kbPeak)) vmPeak = kbPeak * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "VmHWM:", out long kbHwm)) vmHwm = kbHwm * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "VmSize:", out long kbSize)) vmSize = kbSize * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "VmRSS:", out long kbRss)) vmRss = kbRss * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "RssAnon:", out long kbAnon)) rssAnon = kbAnon * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "RssFile:", out long kbFile)) rssFile = kbFile * 1024L;
                            else if (TryReadKeyValueKilobytes(line, "RssShmem:", out long kbShmem)) rssShmem = kbShmem * 1024L;
                            else if (TryReadKeyValueInt64(line, "Threads:", out long threadVal)) threads = (int)Math.Clamp(threadVal, 0L, int.MaxValue);
                            else if (TryReadKeyValueInt64(line, "voluntary_ctxt_switches:", out long volVal)) voluntary = Math.Max(0L, volVal);
                            else if (TryReadKeyValueInt64(line, "nonvoluntary_ctxt_switches:", out long nonVolVal)) nonVoluntary = Math.Max(0L, nonVolVal);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                return new LinuxProcStatus(
                    vmPeak,
                    vmHwm,
                    vmSize,
                    vmRss,
                    rssAnon,
                    rssFile,
                    rssShmem,
                    threads,
                    voluntary,
                    nonVoluntary);
            }

            public static long QueryContextSwitches(long fallbackVoluntary, long fallbackNonVoluntary)
            {
                const string taskDir = "/proc/self/task";
                long voluntaryTotal = 0;
                long nonVoluntaryTotal = 0;
                bool sawAnyTask = false;

                try
                {
                    if (Directory.Exists(taskDir))
                    {
                        foreach (string entry in Directory.EnumerateDirectories(taskDir))
                        {
                            string statusPath = Path.Combine(entry, "status");
                            try
                            {
                                if (!File.Exists(statusPath))
                                {
                                    continue;
                                }

                                long threadVol = 0;
                                long threadNonVol = 0;
                                bool foundVol = false;
                                bool foundNonVol = false;
                                using var reader = new StreamReader(statusPath, Encoding.UTF8);
                                string? line;
                                while ((line = reader.ReadLine()) != null)
                                {
                                    if (TryReadKeyValueInt64(line, "voluntary_ctxt_switches:", out long volVal))
                                    {
                                        threadVol = Math.Max(0L, volVal);
                                        foundVol = true;
                                    }
                                    else if (TryReadKeyValueInt64(line, "nonvoluntary_ctxt_switches:", out long nonVolVal))
                                    {
                                        threadNonVol = Math.Max(0L, nonVolVal);
                                        foundNonVol = true;
                                    }

                                    if (foundVol && foundNonVol)
                                    {
                                        break;
                                    }
                                }

                                if (foundVol || foundNonVol)
                                {
                                    sawAnyTask = true;
                                    voluntaryTotal = SaturatingAdd(voluntaryTotal, (ulong)threadVol);
                                    nonVoluntaryTotal = SaturatingAdd(nonVoluntaryTotal, (ulong)threadNonVol);
                                }
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return SaturatingAdd(Math.Max(0L, fallbackVoluntary), (ulong)Math.Max(0L, fallbackNonVoluntary));
                }

                if (!sawAnyTask)
                {
                    return SaturatingAdd(Math.Max(0L, fallbackVoluntary), (ulong)Math.Max(0L, fallbackNonVoluntary));
                }

                return SaturatingAdd(voluntaryTotal, (ulong)nonVoluntaryTotal);
            }

            public static bool TryParseProcSelfIo(
                out long readOps,
                out long writeOps,
                out long readBytes,
                out long writeBytes)
            {
                readOps = 0;
                writeOps = 0;
                readBytes = 0;
                writeBytes = 0;

                try
                {
                    if (!File.Exists("/proc/self/io"))
                    {
                        return false;
                    }

                    using var reader = new StreamReader("/proc/self/io", Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (TryReadKeyValueInt64(line, "syscr:", out long syscr)) readOps = Math.Max(0L, syscr);
                        else if (TryReadKeyValueInt64(line, "syscw:", out long syscw)) writeOps = Math.Max(0L, syscw);
                        else if (TryReadKeyValueInt64(line, "read_bytes:", out long rb)) readBytes = Math.Max(0L, rb);
                        else if (TryReadKeyValueInt64(line, "write_bytes:", out long wb)) writeBytes = Math.Max(0L, wb);
                    }

                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }

            public static bool TryParseProcMemInfo(out long totalBytes, out long availableBytes)
            {
                totalBytes = 0;
                availableBytes = 0;

                try
                {
                    if (!File.Exists("/proc/meminfo"))
                    {
                        return false;
                    }

                    bool hasTotal = false;
                    bool hasAvailable = false;
                    using var reader = new StreamReader("/proc/meminfo", Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (TryReadKeyValueKilobytes(line, "MemTotal:", out long totalKb))
                        {
                            totalBytes = totalKb * 1024L;
                            hasTotal = true;
                        }
                        else if (TryReadKeyValueKilobytes(line, "MemAvailable:", out long availKb))
                        {
                            availableBytes = availKb * 1024L;
                            hasAvailable = true;
                        }

                        if (hasTotal && hasAvailable)
                        {
                            break;
                        }
                    }

                    return hasTotal;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }

            private static bool TryReadKeyValueKilobytes(string line, string prefix, out long kilobytes) =>
                TryReadKeyValueInt64(line, prefix, out kilobytes);

            private static bool TryReadKeyValueInt64(string line, string prefix, out long value)
            {
                value = 0;
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return false;
                }

                var span = line.AsSpan(prefix.Length).Trim();
                int end = 0;
                while (end < span.Length && char.IsAsciiDigit(span[end]))
                {
                    end++;
                }

                if (end == 0)
                {
                    return false;
                }

                return long.TryParse(span.Slice(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }
        }

        private static class DxgiDetailedMemoryProbe
        {
            private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
            private const uint DxgiAdapterFlagSoftware = 0x2u;
            private const uint DxgiMemorySegmentGroupLocal = 0u;
            private const uint DxgiMemorySegmentGroupNonLocal = 1u;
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

            public static DxgiDetailedResult? TryQuery()
            {
                nint factory = 0;
                nint descBuffer = 0;
                try
                {
                    var factoryIid = IidDxgiFactory1;
                    if (CreateDXGIFactory1(ref factoryIid, out factory) < 0 || factory == 0)
                    {
                        return null;
                    }

                    descBuffer = Marshal.AllocHGlobal(AdapterDescBufferSize);
                    var enumAdapters = GetVtableDelegate<EnumAdapters1Delegate>(factory, FactoryEnumAdapters1Slot);
                    int dedicatedOffset = 256 + 16;
                    int sharedOffset = 256 + 16 + (2 * nint.Size);
                    int flagsOffset = 256 + 16 + (3 * nint.Size) + 8;

                    DxgiDetailedResult? softwareFallback = null;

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

                            var description = ReadFixedUtf16(descBuffer, 128);
                            long dedicatedBytes = ReadSizeT(descBuffer, dedicatedOffset);
                            long sharedBytes = ReadSizeT(descBuffer, sharedOffset);
                            uint flags = unchecked((uint)Marshal.ReadInt32(descBuffer, flagsOffset));
                            bool isSoftware = (flags & DxgiAdapterFlagSoftware) != 0;

                            var adapter3Iid = IidDxgiAdapter3;
                            var queryInterface = GetVtableDelegate<QueryInterfaceDelegate>(adapter, QueryInterfaceSlot);
                            if (queryInterface(adapter, ref adapter3Iid, out adapter3) < 0 || adapter3 == 0)
                            {
                                continue;
                            }

                            var queryMem = GetVtableDelegate<QueryVideoMemoryInfoDelegate>(adapter3, Adapter3QueryVideoMemoryInfoSlot);
                            if (queryMem(adapter3, 0u, DxgiMemorySegmentGroupLocal, out var localInfo) < 0)
                            {
                                continue;
                            }

                            long? sharedUsage = null;
                            long? sharedBudget = null;
                            if (queryMem(adapter3, 0u, DxgiMemorySegmentGroupNonLocal, out var nonLocalInfo) >= 0)
                            {
                                sharedUsage = ToNonNegativeInt64(nonLocalInfo.CurrentUsage);
                                sharedBudget = ToNonNegativeInt64(nonLocalInfo.Budget);
                            }

                            var result = new DxgiDetailedResult(
                                AdapterName: description,
                                IsSoftwareAdapter: isSoftware,
                                DedicatedVideoMemoryBytes: dedicatedBytes,
                                SharedSystemMemoryBytes: sharedBytes,
                                LocalUsageBytes: ToNonNegativeInt64(localInfo.CurrentUsage),
                                LocalBudgetBytes: ToNonNegativeInt64(localInfo.Budget),
                                LocalCurrentReservationBytes: ToNonNegativeInt64(localInfo.CurrentReservation),
                                LocalAvailableForReservationBytes: ToNonNegativeInt64(localInfo.AvailableForReservation),
                                SharedUsageBytes: sharedUsage,
                                SharedBudgetBytes: sharedBudget);

                            if (!isSoftware)
                            {
                                return result;
                            }

                            softwareFallback ??= result;
                        }
                        finally
                        {
                            ReleaseCom(adapter3);
                            ReleaseCom(adapter);
                        }
                    }

                    return softwareFallback;
                }
                catch (Exception ex) when (ex is DllNotFoundException
                    or EntryPointNotFoundException
                    or BadImageFormatException
                    or InvalidOperationException
                    or ExternalException)
                {
                    return null;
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

            private static string ReadFixedUtf16(nint ptr, int maxChars)
            {
                int len = 0;
                while (len < maxChars && Marshal.ReadInt16(ptr, len * sizeof(char)) != 0)
                {
                    len++;
                }

                return len == 0 ? string.Empty : Marshal.PtrToStringUni(ptr, len);
            }

            private static long ReadSizeT(nint buffer, int offset)
            {
                nint raw = Marshal.ReadIntPtr(buffer, offset);
                return nint.Size == 8
                    ? ToNonNegativeInt64(unchecked((ulong)(long)raw))
                    : unchecked((uint)(int)raw);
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

        private static class VulkanMemoryBudgetProbe
        {
            private const uint VkStructureTypeApplicationInfo = 0u;
            private const uint VkStructureTypeInstanceCreateInfo = 1u;
            private const uint VkStructureTypePhysicalDeviceMemoryProperties2 = 1000059006u;
            private const uint VkStructureTypePhysicalDeviceMemoryBudgetPropertiesExt = 1000237000u;
            private const uint VkApiVersion11 = (1u << 22) | (1u << 12);
            private const uint VkMemoryHeapDeviceLocalBit = 0x1u;
            private const uint VkMemoryPropertyHostVisibleBit = 0x2u;
            private const uint VkPhysicalDeviceTypeOther = 0u;
            private const uint VkPhysicalDeviceTypeIntegratedGpu = 1u;
            private const uint VkPhysicalDeviceTypeDiscreteGpu = 2u;
            private const uint VkPhysicalDeviceTypeVirtualGpu = 3u;
            private const uint VkPhysicalDeviceTypeCpu = 4u;
            private const string MemoryBudgetExtensionName = "VK_EXT_memory_budget";
            private const int ExtensionPropertyStructSize = 260;
            private const int PhysicalDevicePropsBufferSize = 1024;
            private const int MaxMemoryTypes = 32;
            private const int MaxMemoryHeaps = 16;

            private static readonly Lazy<nint> LoaderGetInstanceProcAddr = new(LoadVulkanEntryPoint);

            [StructLayout(LayoutKind.Sequential)]
            private struct VkApplicationInfo
            {
                public uint SType;
                public nint PNext;
                public nint PApplicationName;
                public uint ApplicationVersion;
                public nint PEngineName;
                public uint EngineVersion;
                public uint ApiVersion;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct VkInstanceCreateInfo
            {
                public uint SType;
                public nint PNext;
                public uint Flags;
                public nint PApplicationInfo;
                public uint EnabledLayerCount;
                public nint PpEnabledLayerNames;
                public uint EnabledExtensionCount;
                public nint PpEnabledExtensionNames;
            }

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate nint GetInstanceProcAddrDelegate(nint instance, nint pName);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int CreateInstanceDelegate(nint pCreateInfo, nint pAllocator, out nint pInstance);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate void DestroyInstanceDelegate(nint instance, nint pAllocator);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int EnumeratePhysicalDevicesDelegate(nint instance, ref uint pPhysicalDeviceCount, nint pPhysicalDevices);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate void GetPhysicalDevicePropertiesDelegate(nint physicalDevice, nint pProperties);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate int EnumerateDeviceExtensionPropertiesDelegate(
                nint physicalDevice,
                nint pLayerName,
                ref uint pPropertyCount,
                nint pProperties);

            [UnmanagedFunctionPointer(CallingConvention.Winapi)]
            private delegate void GetPhysicalDeviceMemoryProperties2Delegate(nint physicalDevice, nint pMemoryProperties);

            public static VulkanMemoryBudgetResult? TryQuery()
            {
                nint gipaPtr = LoaderGetInstanceProcAddr.Value;
                if (gipaPtr == 0)
                {
                    return null;
                }

                nint appNamePtr = 0;
                nint engineNamePtr = 0;
                nint appInfoPtr = 0;
                nint createInfoPtr = 0;
                nint instance = 0;
                DestroyInstanceDelegate? destroyInstance = null;

                try
                {
                    var getInstanceProcAddr = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrDelegate>(gipaPtr);
                    var createInstancePtr = ResolveInstanceProc(getInstanceProcAddr, 0, "vkCreateInstance");
                    if (createInstancePtr == 0)
                    {
                        return null;
                    }

                    appNamePtr = Marshal.StringToCoTaskMemUTF8("AssetStudioTelemetryProbe");
                    engineNamePtr = Marshal.StringToCoTaskMemUTF8("AssetStudio");

                    var appInfo = new VkApplicationInfo
                    {
                        SType = VkStructureTypeApplicationInfo,
                        PNext = 0,
                        PApplicationName = appNamePtr,
                        ApplicationVersion = 1u,
                        PEngineName = engineNamePtr,
                        EngineVersion = 1u,
                        ApiVersion = VkApiVersion11
                    };

                    appInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<VkApplicationInfo>());
                    Marshal.StructureToPtr(appInfo, appInfoPtr, fDeleteOld: false);

                    var createInfo = new VkInstanceCreateInfo
                    {
                        SType = VkStructureTypeInstanceCreateInfo,
                        PNext = 0,
                        Flags = 0u,
                        PApplicationInfo = appInfoPtr,
                        EnabledLayerCount = 0u,
                        PpEnabledLayerNames = 0,
                        EnabledExtensionCount = 0u,
                        PpEnabledExtensionNames = 0
                    };

                    createInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<VkInstanceCreateInfo>());
                    Marshal.StructureToPtr(createInfo, createInfoPtr, fDeleteOld: false);

                    var createInstance = Marshal.GetDelegateForFunctionPointer<CreateInstanceDelegate>(createInstancePtr);
                    if (createInstance(createInfoPtr, 0, out instance) < 0 || instance == 0)
                    {
                        return null;
                    }

                    nint destroyPtr = ResolveInstanceProc(getInstanceProcAddr, instance, "vkDestroyInstance");
                    nint enumDevsPtr = ResolveInstanceProc(getInstanceProcAddr, instance, "vkEnumeratePhysicalDevices");
                    nint getPropsPtr = ResolveInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceProperties");
                    nint enumExtsPtr = ResolveInstanceProc(getInstanceProcAddr, instance, "vkEnumerateDeviceExtensionProperties");
                    nint getMemProps2Ptr = ResolveInstanceProc(getInstanceProcAddr, instance, "vkGetPhysicalDeviceMemoryProperties2");

                    if (destroyPtr != 0)
                    {
                        destroyInstance = Marshal.GetDelegateForFunctionPointer<DestroyInstanceDelegate>(destroyPtr);
                    }

                    if (enumDevsPtr == 0 || getPropsPtr == 0 || getMemProps2Ptr == 0)
                    {
                        return null;
                    }

                    var enumDevices = Marshal.GetDelegateForFunctionPointer<EnumeratePhysicalDevicesDelegate>(enumDevsPtr);
                    var getProps = Marshal.GetDelegateForFunctionPointer<GetPhysicalDevicePropertiesDelegate>(getPropsPtr);
                    var enumExts = enumExtsPtr != 0
                        ? Marshal.GetDelegateForFunctionPointer<EnumerateDeviceExtensionPropertiesDelegate>(enumExtsPtr)
                        : null;
                    var getMemProps2 = Marshal.GetDelegateForFunctionPointer<GetPhysicalDeviceMemoryProperties2Delegate>(getMemProps2Ptr);

                    uint deviceCount = 0;
                    if (enumDevices(instance, ref deviceCount, 0) < 0 || deviceCount == 0)
                    {
                        return null;
                    }

                    nint selectedDevice = 0;
                    string? selectedName = null;
                    bool selectedIsSoftware = false;
                    uint selectedApiVersion = 0;
                    int bestRank = int.MinValue;

                    uint allocatedDeviceCount = deviceCount;
                    int devArrayBytes = checked((int)checked((long)allocatedDeviceCount * nint.Size));
                    nint devArrayPtr = Marshal.AllocHGlobal(devArrayBytes);
                    nint propsBuffer = Marshal.AllocHGlobal(PhysicalDevicePropsBufferSize);
                    try
                    {
                        if (enumDevices(instance, ref deviceCount, devArrayPtr) < 0 || deviceCount == 0)
                        {
                            return null;
                        }

                        uint returnedDeviceCount = Math.Min(deviceCount, allocatedDeviceCount);
                        for (uint i = 0; i < returnedDeviceCount; i++)
                        {
                            nint physDev = Marshal.ReadIntPtr(devArrayPtr, checked((int)((long)i * nint.Size)));
                            if (physDev == 0)
                            {
                                continue;
                            }

                            ZeroMemory(propsBuffer, PhysicalDevicePropsBufferSize);
                            getProps(physDev, propsBuffer);
                            uint apiVersion = unchecked((uint)Marshal.ReadInt32(propsBuffer, 0));
                            uint deviceType = unchecked((uint)Marshal.ReadInt32(propsBuffer, 16));
                            string name = ReadFixedUtf8(propsBuffer + 20, 256);
                            bool isSoftware = IsSoftwareDevice(deviceType, name);
                            int rank = deviceType switch
                            {
                                VkPhysicalDeviceTypeDiscreteGpu => 500,
                                VkPhysicalDeviceTypeIntegratedGpu => 400,
                                VkPhysicalDeviceTypeVirtualGpu => 300,
                                VkPhysicalDeviceTypeOther => isSoftware ? 100 : 200,
                                VkPhysicalDeviceTypeCpu => 100,
                                _ => 0
                            };

                            if (rank > bestRank)
                            {
                                bestRank = rank;
                                selectedDevice = physDev;
                                selectedName = name;
                                selectedIsSoftware = isSoftware;
                                selectedApiVersion = apiVersion;
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(propsBuffer);
                        Marshal.FreeHGlobal(devArrayPtr);
                    }

                    if (selectedDevice == 0 || selectedApiVersion < VkApiVersion11)
                    {
                        return null;
                    }

                    bool hasBudgetExt = enumExts != null && DeviceSupportsExtension(enumExts, selectedDevice, MemoryBudgetExtensionName);

                    int memPropsOffset = 2 * nint.Size;
                    int memProps2Size = memPropsOffset + 520;
                    int budgetArrayOffset = 2 * nint.Size;
                    int usageArrayOffset = budgetArrayOffset + (MaxMemoryHeaps * 8);
                    int budgetStructSize = usageArrayOffset + (MaxMemoryHeaps * 8);

                    nint memProps2Ptr = Marshal.AllocHGlobal(memProps2Size);
                    nint budgetPtr = hasBudgetExt ? Marshal.AllocHGlobal(budgetStructSize) : 0;
                    try
                    {
                        ZeroMemory(memProps2Ptr, memProps2Size);
                        Marshal.WriteInt32(memProps2Ptr, 0, unchecked((int)VkStructureTypePhysicalDeviceMemoryProperties2));
                        if (hasBudgetExt && budgetPtr != 0)
                        {
                            ZeroMemory(budgetPtr, budgetStructSize);
                            Marshal.WriteInt32(budgetPtr, 0, unchecked((int)VkStructureTypePhysicalDeviceMemoryBudgetPropertiesExt));
                            Marshal.WriteIntPtr(memProps2Ptr, nint.Size, budgetPtr);
                        }

                        getMemProps2(selectedDevice, memProps2Ptr);

                        uint memoryTypeCount = Math.Min(
                            unchecked((uint)Marshal.ReadInt32(memProps2Ptr, memPropsOffset)),
                            MaxMemoryTypes);
                        uint heapCount = Math.Min(
                            unchecked((uint)Marshal.ReadInt32(memProps2Ptr, memPropsOffset + 260)),
                            MaxMemoryHeaps);

                        Span<bool> heapIsHostVisible = stackalloc bool[MaxMemoryHeaps];
                        heapIsHostVisible.Clear();
                        for (int t = 0; t < memoryTypeCount; t++)
                        {
                            int typeOffset = memPropsOffset + 4 + (t * 8);
                            uint propertyFlags = unchecked((uint)Marshal.ReadInt32(memProps2Ptr, typeOffset));
                            uint heapIndex = unchecked((uint)Marshal.ReadInt32(memProps2Ptr, typeOffset + 4));
                            if ((propertyFlags & VkMemoryPropertyHostVisibleBit) != 0 && heapIndex < heapCount)
                            {
                                heapIsHostVisible[(int)heapIndex] = true;
                            }
                        }

                        ulong deviceLocalHeapSize = 0;
                        ulong deviceLocalUsage = 0;
                        ulong deviceLocalBudget = 0;
                        ulong hostVisibleUsage = 0;
                        ulong hostVisibleBudget = 0;
                        bool sawDeviceLocal = false;
                        bool sawHostVisible = false;

                        for (int h = 0; h < heapCount; h++)
                        {
                            int heapOffset = memPropsOffset + 264 + (h * 16);
                            ulong heapSize = unchecked((ulong)Marshal.ReadInt64(memProps2Ptr, heapOffset));
                            uint heapFlags = unchecked((uint)Marshal.ReadInt32(memProps2Ptr, heapOffset + 8));

                            ulong budget = hasBudgetExt && budgetPtr != 0
                                ? unchecked((ulong)Marshal.ReadInt64(budgetPtr, budgetArrayOffset + (h * 8)))
                                : 0UL;
                            ulong usage = hasBudgetExt && budgetPtr != 0
                                ? unchecked((ulong)Marshal.ReadInt64(budgetPtr, usageArrayOffset + (h * 8)))
                                : 0UL;

                            if ((heapFlags & VkMemoryHeapDeviceLocalBit) != 0)
                            {
                                sawDeviceLocal = true;
                                deviceLocalHeapSize = SaturatingAddUnsigned(deviceLocalHeapSize, heapSize);
                                deviceLocalBudget = SaturatingAddUnsigned(deviceLocalBudget, budget);
                                deviceLocalUsage = SaturatingAddUnsigned(deviceLocalUsage, usage);
                            }

                            if (heapIsHostVisible[h])
                            {
                                sawHostVisible = true;
                                hostVisibleBudget = SaturatingAddUnsigned(hostVisibleBudget, budget);
                                hostVisibleUsage = SaturatingAddUnsigned(hostVisibleUsage, usage);
                            }
                        }

                        return new VulkanMemoryBudgetResult(
                            DeviceName: selectedName,
                            IsSoftwareAdapter: selectedIsSoftware,
                            HasMemoryBudgetExtension: hasBudgetExt,
                            DeviceLocalHeapSizeBytes: sawDeviceLocal ? ToNonNegativeInt64(deviceLocalHeapSize) : null,
                            DeviceLocalUsageBytes: hasBudgetExt && sawDeviceLocal ? ToNonNegativeInt64(deviceLocalUsage) : null,
                            DeviceLocalBudgetBytes: hasBudgetExt && sawDeviceLocal ? ToNonNegativeInt64(deviceLocalBudget) : null,
                            HostVisibleUsageBytes: hasBudgetExt && sawHostVisible ? ToNonNegativeInt64(hostVisibleUsage) : null,
                            HostVisibleBudgetBytes: hasBudgetExt && sawHostVisible ? ToNonNegativeInt64(hostVisibleBudget) : null);
                    }
                    finally
                    {
                        if (budgetPtr != 0)
                        {
                            Marshal.FreeHGlobal(budgetPtr);
                        }

                        Marshal.FreeHGlobal(memProps2Ptr);
                    }
                }
                catch
                {
                    return null;
                }
                finally
                {
                    if (instance != 0 && destroyInstance != null)
                    {
                        try
                        {
                            destroyInstance(instance, 0);
                        }
                        catch
                        {
                        }
                    }

                    if (createInfoPtr != 0) Marshal.FreeHGlobal(createInfoPtr);
                    if (appInfoPtr != 0) Marshal.FreeHGlobal(appInfoPtr);
                    if (engineNamePtr != 0) Marshal.FreeCoTaskMem(engineNamePtr);
                    if (appNamePtr != 0) Marshal.FreeCoTaskMem(appNamePtr);
                }
            }

            private static bool DeviceSupportsExtension(
                EnumerateDeviceExtensionPropertiesDelegate enumExts,
                nint physicalDevice,
                string extensionName)
            {
                uint count = 0;
                if (enumExts(physicalDevice, 0, ref count, 0) < 0 || count == 0)
                {
                    return false;
                }

                uint allocatedCount = count;
                int bufferBytes = checked((int)checked((long)allocatedCount * ExtensionPropertyStructSize));
                nint buffer = Marshal.AllocHGlobal(bufferBytes);
                try
                {
                    if (enumExts(physicalDevice, 0, ref count, buffer) < 0)
                    {
                        return false;
                    }

                    uint returnedCount = Math.Min(count, allocatedCount);
                    for (uint i = 0; i < returnedCount; i++)
                    {
                        string name = ReadFixedUtf8(buffer + checked((int)((long)i * ExtensionPropertyStructSize)), 256);
                        if (string.Equals(name, extensionName, StringComparison.Ordinal))
                        {
                            return true;
                        }
                    }

                    return false;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            private static nint ResolveInstanceProc(GetInstanceProcAddrDelegate gipa, nint instance, string name)
            {
                nint namePtr = Marshal.StringToCoTaskMemUTF8(name);
                try
                {
                    return gipa(instance, namePtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(namePtr);
                }
            }

            private static nint LoadVulkanEntryPoint()
            {
                string[] candidates = OperatingSystem.IsWindows()
                    ? new[] { "vulkan-1.dll" }
                    : OperatingSystem.IsMacOS()
                        ? new[] { "libMoltenVK.dylib", "libvulkan.1.dylib", "libvulkan.dylib" }
                        : new[] { "libvulkan.so.1", "libvulkan.so" };

                foreach (string candidate in candidates)
                {
                    if (NativeLibrary.TryLoad(candidate, out nint handle))
                    {
                        if (NativeLibrary.TryGetExport(handle, "vkGetInstanceProcAddr", out nint proc) && proc != 0)
                        {
                            return proc;
                        }

                        NativeLibrary.Free(handle);
                    }
                }

                return 0;
            }

            private static string ReadFixedUtf8(nint ptr, int maxBytes)
            {
                int len = 0;
                while (len < maxBytes && Marshal.ReadByte(ptr, len) != 0)
                {
                    len++;
                }

                if (len == 0)
                {
                    return string.Empty;
                }

                var bytes = new byte[len];
                Marshal.Copy(ptr, bytes, 0, len);
                return Encoding.UTF8.GetString(bytes);
            }

            private static void ZeroMemory(nint ptr, int byteCount)
            {
                for (int i = 0; i < byteCount; i++)
                {
                    Marshal.WriteByte(ptr, i, 0);
                }
            }

            private static bool IsSoftwareDevice(uint deviceType, string name)
            {
                if (deviceType == VkPhysicalDeviceTypeCpu)
                {
                    return true;
                }

                return name.Contains("swiftshader", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("lavapipe", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("softpipe", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("warp", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("microsoft basic render", StringComparison.OrdinalIgnoreCase);
            }

            private static ulong SaturatingAddUnsigned(ulong a, ulong b)
            {
                return ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
            }
        }
    }
}
