#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    public interface ISystemMemorySensor
    {
        SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null);
    }

    public sealed class SystemMemorySensor : ISystemMemorySensor
    {
        private const int JobObjectExtendedLimitInfoClass = 9;
        private const uint JobObjectLimitProcessMemory = 0x00000100u;
        private const uint JobObjectLimitJobMemory = 0x00000200u;
        private const long CgroupV1UnlimitedThreshold = 1L << 50;

        private readonly Func<(long UsageBytes, long BudgetBytes)?>? _gpuBudgetProvider;
        private readonly Func<GpuAggregatedMemoryReport?>? _gpuTelemetryProvider;
        private readonly string? _defaultTempDirectory;
        private readonly TimeProvider _timeProvider;

        public SystemMemorySensor(
            Func<(long UsageBytes, long BudgetBytes)?>? gpuBudgetProvider = null,
            string? defaultTempDirectory = null,
            TimeProvider? timeProvider = null,
            Func<GpuAggregatedMemoryReport?>? gpuTelemetryProvider = null)
        {
            _gpuBudgetProvider = gpuBudgetProvider;
            _gpuTelemetryProvider = gpuTelemetryProvider;
            _defaultTempDirectory = defaultTempDirectory;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            int safeProjects = Math.Max(0, activeProjectCount);
            int safeOperations = Math.Max(0, concurrentOperationCount);
            long workingSet = ReadProcessWorkingSetBytes();
            long totalPhys = 0;
            long availPhys = 0;
            double loadPercent = 0.0;
            long? jobLimit = null;
            long? containerLimit = null;
            long? containerUsage = null;
            bool isContainerLimitActive = false;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (TryReadWindowsMemoryStatus(out long winTotal, out long winAvail, out double winLoad))
                {
                    totalPhys = winTotal;
                    availPhys = winAvail;
                    loadPercent = winLoad;
                }

                jobLimit = TryReadWindowsJobMemoryLimit();
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (TryReadLinuxMemInfo(out long linuxTotal, out long linuxAvail))
                {
                    totalPhys = linuxTotal;
                    availPhys = linuxAvail;
                    if (totalPhys > 0)
                    {
                        loadPercent = Math.Clamp((totalPhys - availPhys) * 100.0 / totalPhys, 0.0, 100.0);
                    }
                }

                if (TryReadLinuxCgroupLimits(totalPhys, out containerLimit, out containerUsage))
                {
                    isContainerLimitActive = containerLimit.HasValue;
                    if (containerLimit.HasValue && containerLimit.Value > 0 && containerUsage.HasValue)
                    {
                        double cgroupLoad = Math.Clamp(containerUsage.Value * 100.0 / containerLimit.Value, 0.0, 100.0);
                        loadPercent = Math.Max(loadPercent, cgroupLoad);
                    }
                }

                if (TryReadLinuxPsiSomeAvg10(out double psiSomeAvg10) && psiSomeAvg10 > 0.0)
                {
                    loadPercent = Math.Max(loadPercent, Math.Clamp(psiSomeAvg10, 0.0, 100.0));
                }
            }

            long gcTotalAvailable = 0;
            try
            {
                var gcInfo = GC.GetGCMemoryInfo();
                gcTotalAvailable = Math.Max(0L, gcInfo.TotalAvailableMemoryBytes);
                if (totalPhys <= 0 && gcTotalAvailable > 0)
                {
                    totalPhys = gcTotalAvailable;
                }

                if (availPhys <= 0 && totalPhys > 0 && gcInfo.MemoryLoadBytes > 0)
                {
                    availPhys = Math.Max(0L, totalPhys - gcInfo.MemoryLoadBytes);
                }

                if (loadPercent <= 0.0 && gcInfo.HighMemoryLoadThresholdBytes > 0 && gcInfo.MemoryLoadBytes > 0)
                {
                    loadPercent = Math.Clamp(gcInfo.MemoryLoadBytes * 100.0 / gcInfo.HighMemoryLoadThresholdBytes, 0.0, 100.0);
                }
            }
            catch
            {
                // Ignore platform GC telemetry failures and retain OS readings.
            }

            long effectiveLimit = ComputeEffectiveProcessLimit(totalPhys, gcTotalAvailable, jobLimit, containerLimit);
            if (effectiveLimit <= 0)
            {
                effectiveLimit = workingSet;
            }

            if (containerLimit.HasValue && containerLimit.Value > 0)
            {
                isContainerLimitActive = true;
            }

            long otherAppsBytes = Math.Max(0L, totalPhys - availPhys - workingSet);
            long? availableTempDiskBytes = TryResolveAvailableTempDiskBytes(tempSpillDirectory ?? _defaultTempDirectory);

            long? gpuUsageBytes = null;
            long? gpuBudgetBytes = null;
            bool gpuUsesUnifiedMemory = false;
            long gpuDedicatedBudgetBytes = 0L;
            long gpuDedicatedUsageBytes = 0L;
            long gpuSharedHostUsageBytes = 0L;
            long gpuUmaOverlapBytes = 0L;
            System.Collections.Generic.IReadOnlyList<GpuDeviceMemorySnapshot>? gpuDevices = null;

            if (_gpuTelemetryProvider != null)
            {
                try
                {
                    var report = _gpuTelemetryProvider();
                    if (report != null)
                    {
                        gpuUsesUnifiedMemory = report.AnyUnifiedMemory;
                        gpuDedicatedBudgetBytes = Math.Max(0L, report.DedicatedBudgetBytes);
                        gpuDedicatedUsageBytes = Math.Max(0L, report.DedicatedUsageBytes);
                        gpuSharedHostUsageBytes = Math.Max(0L, report.SharedHostUsageBytes);
                        gpuUmaOverlapBytes = Math.Max(0L, report.UmaOverlapAvoidedBytes);
                        gpuDevices = report.Devices;
                        if (report.EffectiveUsageBytes.HasValue)
                        {
                            gpuUsageBytes = Math.Max(0L, report.EffectiveUsageBytes.Value);
                        }

                        if (report.EffectiveBudgetBytes.HasValue && report.EffectiveBudgetBytes.Value > 0L)
                        {
                            gpuBudgetBytes = report.EffectiveBudgetBytes.Value;
                        }
                    }
                }
                catch
                {
                    // Ignore GPU telemetry failures so host memory monitoring remains reliable.
                }
            }

            if (!gpuBudgetBytes.HasValue && !gpuUsageBytes.HasValue && _gpuBudgetProvider != null)
            {
                try
                {
                    var gpuSample = _gpuBudgetProvider();
                    if (gpuSample.HasValue)
                    {
                        gpuUsageBytes = Math.Max(0L, gpuSample.Value.UsageBytes);
                        gpuBudgetBytes = gpuSample.Value.BudgetBytes > 0 ? gpuSample.Value.BudgetBytes : null;
                    }
                }
                catch
                {
                    // Ignore GPU telemetry failures so host memory monitoring remains reliable.
                }
            }

            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: Math.Max(0L, totalPhys),
                AvailablePhysicalMemoryBytes: Math.Max(0L, availPhys),
                EffectiveProcessMemoryLimitBytes: Math.Max(0L, effectiveLimit),
                ContainerMemoryLimitBytes: containerLimit,
                ContainerMemoryUsageBytes: containerUsage,
                IsContainerLimitActive: isContainerLimitActive,
                SystemMemoryLoadPercent: Math.Clamp(loadPercent, 0.0, 100.0),
                ProcessWorkingSetBytes: Math.Max(0L, workingSet),
                OtherApplicationsMemoryBytes: otherAppsBytes,
                AvailableTempDiskBytes: availableTempDiskBytes,
                GpuBudgetBytes: gpuBudgetBytes,
                GpuUsageBytes: gpuUsageBytes,
                ActiveProjectCount: safeProjects,
                ConcurrentOperationCount: safeOperations,
                CapturedUtc: _timeProvider.GetUtcNow(),
                GpuUsesUnifiedMemory: gpuUsesUnifiedMemory,
                GpuDedicatedBudgetBytes: gpuDedicatedBudgetBytes,
                GpuDedicatedUsageBytes: gpuDedicatedUsageBytes,
                GpuSharedHostUsageBytes: gpuSharedHostUsageBytes,
                GpuDevices: gpuDevices,
                GpuUmaOverlapBytes: gpuUmaOverlapBytes);
        }

        internal static bool TryParseCgroupV2Limits(
            string? maxText,
            string? highText,
            string? currentText,
            out long? limitBytes,
            out long? usageBytes)
        {
            limitBytes = null;
            usageBytes = null;

            long? maxLimit = ParseCgroupPositiveLimit(maxText);
            long? highLimit = ParseCgroupPositiveLimit(highText);

            if (maxLimit.HasValue && highLimit.HasValue)
            {
                limitBytes = Math.Min(maxLimit.Value, highLimit.Value);
            }
            else
            {
                limitBytes = maxLimit ?? highLimit;
            }

            usageBytes = ParseCgroupNonNegativeBytes(currentText);
            return limitBytes.HasValue || usageBytes.HasValue;
        }

        internal static bool TryParseCgroupV1Limits(
            string? limitText,
            string? usageText,
            long totalPhysicalBytes,
            out long? limitBytes,
            out long? usageBytes)
        {
            limitBytes = null;
            usageBytes = null;

            long? rawLimit = ParseCgroupPositiveLimit(limitText);
            if (rawLimit.HasValue
                && rawLimit.Value < CgroupV1UnlimitedThreshold
                && (totalPhysicalBytes <= 0 || rawLimit.Value < totalPhysicalBytes))
            {
                limitBytes = rawLimit.Value;
            }

            usageBytes = ParseCgroupNonNegativeBytes(usageText);
            return limitBytes.HasValue || usageBytes.HasValue;
        }

        private static long? ParseCgroupPositiveLimit(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var trimmed = text.Trim();
            if (string.Equals(trimmed, "max", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
                && value > 0
                && value < long.MaxValue / 2)
            {
                return value;
            }

            return null;
        }

        private static long? ParseCgroupNonNegativeBytes(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var trimmed = text.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) && value >= 0)
            {
                return value;
            }

            return null;
        }

        private static long ComputeEffectiveProcessLimit(
            long totalPhys,
            long gcTotalAvailable,
            long? jobLimit,
            long? containerLimit)
        {
            long effective = 0;

            static void FoldLimit(ref long current, long candidate)
            {
                if (candidate <= 0)
                {
                    return;
                }

                current = current <= 0 ? candidate : Math.Min(current, candidate);
            }

            FoldLimit(ref effective, totalPhys);
            FoldLimit(ref effective, gcTotalAvailable);
            if (jobLimit.HasValue)
            {
                FoldLimit(ref effective, jobLimit.Value);
            }

            if (containerLimit.HasValue)
            {
                FoldLimit(ref effective, containerLimit.Value);
            }

            return effective;
        }

        private static long ReadProcessWorkingSetBytes()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                return Math.Max(0L, process.WorkingSet64);
            }
            catch
            {
                return Math.Max(0L, Environment.WorkingSet);
            }
        }

        private static long? TryResolveAvailableTempDiskBytes(string? explicitDirectory)
        {
            if (!string.IsNullOrWhiteSpace(explicitDirectory))
            {
                return TryReadAvailableDiskBytes(explicitDirectory);
            }

            try
            {
                var options = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions();
                if (options.ConfiguredTempDirectories != null)
                {
                    for (int i = 0; i < options.ConfiguredTempDirectories.Count; i++)
                    {
                        string candidate = options.ConfiguredTempDirectories[i];
                        if (!string.IsNullOrWhiteSpace(candidate))
                        {
                            if (AssetStudio.Storage.TempStorageRouter.Default.TryGetAvailableFreeSpace(candidate, out long probed))
                            {
                                return probed;
                            }
                        }
                    }
                }

                string? envDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
                if (!string.IsNullOrWhiteSpace(envDirs))
                {
                    string[] split = envDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (int i = 0; i < split.Length; i++)
                    {
                        if (AssetStudio.Storage.TempStorageRouter.Default.TryGetAvailableFreeSpace(split[i], out long probed))
                        {
                            return probed;
                        }
                    }
                }

                string? envDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR");
                if (!string.IsNullOrWhiteSpace(envDir)
                    && AssetStudio.Storage.TempStorageRouter.Default.TryGetAvailableFreeSpace(envDir, out long envProbed))
                {
                    return envProbed;
                }
            }
            catch
            {
                // Fall back to OS temp volume probe below.
            }

            return TryReadAvailableDiskBytes(Path.GetTempPath());
        }

        private static long? TryReadAvailableDiskBytes(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            try
            {
                string fullPath = Path.GetFullPath(directory);
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    string? root = Path.GetPathRoot(fullPath);
                    if (string.IsNullOrEmpty(root))
                    {
                        return null;
                    }

                    return Math.Max(0L, new DriveInfo(root).AvailableFreeSpace);
                }

                string probePath = fullPath;
                while (!Directory.Exists(probePath))
                {
                    string? parent = Path.GetDirectoryName(probePath);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, probePath, StringComparison.Ordinal))
                    {
                        break;
                    }

                    probePath = parent;
                }

                return Math.Max(0L, new DriveInfo(probePath).AvailableFreeSpace);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryReadLinuxMemInfo(out long totalBytes, out long availableBytes)
        {
            totalBytes = 0;
            availableBytes = 0;

            try
            {
                if (!File.Exists("/proc/meminfo"))
                {
                    return false;
                }

                long memTotal = 0;
                long memAvailable = 0;
                long memFree = 0;
                bool hasAvailable = false;

                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    {
                        memTotal = ParseMemInfoBytes(line);
                    }
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    {
                        memAvailable = ParseMemInfoBytes(line);
                        hasAvailable = true;
                    }
                    else if (line.StartsWith("MemFree:", StringComparison.Ordinal))
                    {
                        memFree = ParseMemInfoBytes(line);
                    }
                }

                if (memTotal <= 0)
                {
                    return false;
                }

                totalBytes = memTotal;
                availableBytes = Math.Clamp(hasAvailable ? memAvailable : memFree, 0L, memTotal);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static long ParseMemInfoBytes(string line)
        {
            long kb = ParseMemInfoKilobytes(line);
            return kb > long.MaxValue / 1024L ? long.MaxValue : kb * 1024L;
        }

        private static long ParseMemInfoKilobytes(string line)
        {
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb) && kb >= 0)
            {
                return kb;
            }

            return 0;
        }

        private static bool TryReadLinuxCgroupLimits(long totalPhysicalBytes, out long? limitBytes, out long? usageBytes)
        {
            limitBytes = null;
            usageBytes = null;

            string? selfCgroupText = TryReadSmallTextFile("/proc/self/cgroup");
            string? v2Relative = TryExtractCgroupV2RelativePath(selfCgroupText);
            if (TryReadLinuxCgroupV2Hierarchy("/sys/fs/cgroup", v2Relative, out limitBytes, out usageBytes))
            {
                return true;
            }

            string? v1Relative = TryExtractCgroupV1MemoryRelativePath(selfCgroupText);
            if (TryReadLinuxCgroupV1Hierarchy("/sys/fs/cgroup/memory", v1Relative, totalPhysicalBytes, out limitBytes, out usageBytes))
            {
                return true;
            }

            return false;
        }

        private static bool TryReadLinuxCgroupV2Hierarchy(
            string mountRoot,
            string? relativeSubpath,
            out long? limitBytes,
            out long? usageBytes)
        {
            limitBytes = null;
            usageBytes = null;
            bool foundAny = false;

            foreach (var dir in EnumerateCgroupDirectories(mountRoot, relativeSubpath))
            {
                string? v2Max = TryReadSmallTextFile(Path.Combine(dir, "memory.max"));
                string? v2High = TryReadSmallTextFile(Path.Combine(dir, "memory.high"));
                string? v2Current = TryReadSmallTextFile(Path.Combine(dir, "memory.current"));
                if (v2Max == null && v2High == null && v2Current == null)
                {
                    continue;
                }

                foundAny = true;
                if (TryParseCgroupV2Limits(v2Max, v2High, v2Current, out var dirLimit, out var dirUsage))
                {
                    if (dirLimit.HasValue)
                    {
                        limitBytes = limitBytes.HasValue
                            ? Math.Min(limitBytes.Value, dirLimit.Value)
                            : dirLimit.Value;
                    }

                    if (!usageBytes.HasValue && dirUsage.HasValue)
                    {
                        usageBytes = dirUsage.Value;
                    }
                }
            }

            return foundAny && (limitBytes.HasValue || usageBytes.HasValue);
        }

        private static bool TryReadLinuxCgroupV1Hierarchy(
            string mountRoot,
            string? relativeSubpath,
            long totalPhysicalBytes,
            out long? limitBytes,
            out long? usageBytes)
        {
            limitBytes = null;
            usageBytes = null;
            bool foundAny = false;

            foreach (var dir in EnumerateCgroupDirectories(mountRoot, relativeSubpath))
            {
                string? v1Limit = TryReadSmallTextFile(Path.Combine(dir, "memory.limit_in_bytes"));
                string? v1Usage = TryReadSmallTextFile(Path.Combine(dir, "memory.usage_in_bytes"));
                if (v1Limit == null && v1Usage == null)
                {
                    continue;
                }

                foundAny = true;
                if (TryParseCgroupV1Limits(v1Limit, v1Usage, totalPhysicalBytes, out var dirLimit, out var dirUsage))
                {
                    if (dirLimit.HasValue)
                    {
                        limitBytes = limitBytes.HasValue
                            ? Math.Min(limitBytes.Value, dirLimit.Value)
                            : dirLimit.Value;
                    }

                    if (!usageBytes.HasValue && dirUsage.HasValue)
                    {
                        usageBytes = dirUsage.Value;
                    }
                }
            }

            return foundAny && (limitBytes.HasValue || usageBytes.HasValue);
        }

        private static System.Collections.Generic.IEnumerable<string> EnumerateCgroupDirectories(string mountRoot, string? relativeSubpath)
        {
            if (!string.IsNullOrEmpty(relativeSubpath))
            {
                string current = relativeSubpath;
                while (!string.IsNullOrEmpty(current))
                {
                    yield return Path.Combine(mountRoot, current);
                    int slash = current.LastIndexOf('/');
                    current = slash > 0 ? current.Substring(0, slash) : string.Empty;
                }
            }

            yield return mountRoot;
        }

        private static string? TryExtractCgroupV2RelativePath(string? procSelfCgroupText)
        {
            if (string.IsNullOrWhiteSpace(procSelfCgroupText))
            {
                return null;
            }

            foreach (var rawLine in procSelfCgroupText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("0::", StringComparison.Ordinal))
                {
                    return SanitizeRelativeCgroupPath(line.Substring(3));
                }
            }

            return null;
        }

        private static string? TryExtractCgroupV1MemoryRelativePath(string? procSelfCgroupText)
        {
            if (string.IsNullOrWhiteSpace(procSelfCgroupText))
            {
                return null;
            }

            foreach (var rawLine in procSelfCgroupText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                var parts = line.Split(':', 3);
                if (parts.Length != 3 || string.IsNullOrEmpty(parts[1]))
                {
                    continue;
                }

                var controllers = parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries);
                foreach (var controller in controllers)
                {
                    if (string.Equals(controller, "memory", StringComparison.Ordinal))
                    {
                        return SanitizeRelativeCgroupPath(parts[2]);
                    }
                }
            }

            return null;
        }

        private static string? SanitizeRelativeCgroupPath(string rawPath)
        {
            string trimmed = rawPath.Trim().TrimStart('/');
            if (string.IsNullOrEmpty(trimmed))
            {
                return null;
            }

            var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                return null;
            }

            foreach (var segment in segments)
            {
                if (segment == "." || segment == ".." || segment.IndexOf('\0') >= 0)
                {
                    return null;
                }
            }

            return string.Join('/', segments);
        }

        private static bool TryReadLinuxPsiSomeAvg10(out double avg10)
        {
            avg10 = 0.0;
            try
            {
                if (!File.Exists("/proc/pressure/memory"))
                {
                    return false;
                }

                foreach (var line in File.ReadLines("/proc/pressure/memory"))
                {
                    if (!line.StartsWith("some ", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var token in tokens)
                    {
                        if (token.StartsWith("avg10=", StringComparison.Ordinal)
                            && double.TryParse(token.AsSpan(6), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                            && double.IsFinite(parsed))
                        {
                            avg10 = Math.Max(0.0, parsed);
                            return true;
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        private static string? TryReadSmallTextFile(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool TryReadWindowsMemoryStatus(out long totalBytes, out long availableBytes, out double loadPercent)
        {
            totalBytes = 0;
            availableBytes = 0;
            loadPercent = 0.0;

            try
            {
                var status = new MemoryStatusEx
                {
                    dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>()
                };

                if (!GlobalMemoryStatusEx(ref status))
                {
                    return false;
                }

                totalBytes = (long)Math.Min(status.ullTotalPhys, (ulong)long.MaxValue);
                availableBytes = (long)Math.Min(status.ullAvailPhys, (ulong)long.MaxValue);
                loadPercent = Math.Clamp(status.dwMemoryLoad, 0u, 100u);
                return totalBytes > 0;
            }
            catch
            {
                return false;
            }
        }

        private static long? TryReadWindowsJobMemoryLimit()
        {
            try
            {
                var info = new JobObjectExtendedLimitInformation();
                uint length = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>();
                if (!QueryInformationJobObject(IntPtr.Zero, JobObjectExtendedLimitInfoClass, out info, length, out _))
                {
                    return null;
                }

                uint flags = info.BasicLimitInformation.LimitFlags;
                long limit = 0;
                if ((flags & JobObjectLimitProcessMemory) != 0 && info.ProcessMemoryLimit > 0)
                {
                    ulong candidate = info.ProcessMemoryLimit;
                    limit = (long)Math.Min(candidate, (ulong)long.MaxValue);
                }

                if ((flags & JobObjectLimitJobMemory) != 0 && info.JobMemoryLimit > 0)
                {
                    long jobCandidate = (long)Math.Min((ulong)info.JobMemoryLimit, (ulong)long.MaxValue);
                    limit = limit <= 0 ? jobCandidate : Math.Min(limit, jobCandidate);
                }

                return limit > 0 ? limit : null;
            }
            catch
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryInformationJobObject(
            IntPtr hJob,
            int jobObjectInfoClass,
            out JobObjectExtendedLimitInformation lpJobObjectInfo,
            uint cbJobObjectInfoLength,
            out uint lpReturnLength);
    }
}
