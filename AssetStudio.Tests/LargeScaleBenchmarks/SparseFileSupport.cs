#nullable enable
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public static class SparseFileSupport
    {
        private const uint FsctlSetSparse = 0x000900C4u;
        private const uint FsctlSetZeroData = 0x000980C8u;
        private const uint InvalidFileSize = 0xFFFFFFFFu;
        private const long ProbeLogicalBytes = 16L * 1024 * 1024;
        private const int ProbeEdgeBytes = 4096;
        private const long ProbeMaxPhysicalBytes = 4L * 1024 * 1024;
        private const long BlockSizeBytes = 512L;

        private static readonly ConcurrentDictionary<string, SparseCapabilityReport> ProbeCache =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        [StructLayout(LayoutKind.Sequential)]
        private struct FileZeroDataInformation
        {
            public long FileOffset;
            public long BeyondFinalZero;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            nint lpInBuffer,
            uint nInBufferSize,
            nint lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            nint lpOverlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            ref FileZeroDataInformation lpInBuffer,
            uint nInBufferSize,
            nint lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            nint lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

        public static bool TrySetSparse(SafeFileHandle handle, out int osErrorCode)
        {
            ArgumentNullException.ThrowIfNull(handle);
            osErrorCode = 0;

            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            if (DeviceIoControl(
                handle,
                FsctlSetSparse,
                nint.Zero,
                0u,
                nint.Zero,
                0u,
                out _,
                nint.Zero))
            {
                return true;
            }

            osErrorCode = Marshal.GetLastPInvokeError();
            return false;
        }

        public static bool MarkZeroRangeSparse(SafeFileHandle handle, long startOffset, long length)
        {
            ArgumentNullException.ThrowIfNull(handle);
            if (startOffset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(startOffset), "Start offset must be non-negative.");
            }

            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Length must be non-negative.");
            }

            if (length == 0)
            {
                return true;
            }

            long endOffset = checked(startOffset + length);

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            var info = new FileZeroDataInformation
            {
                FileOffset = startOffset,
                BeyondFinalZero = endOffset
            };

            return DeviceIoControl(
                handle,
                FsctlSetZeroData,
                ref info,
                (uint)Marshal.SizeOf<FileZeroDataInformation>(),
                nint.Zero,
                0u,
                out _,
                nint.Zero);
        }

        public static void CreateSparseFile(
            string path,
            long logicalLength,
            ReadOnlySpan<byte> headerBytes,
            long tailOffset,
            ReadOnlySpan<byte> tailBytes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (logicalLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(logicalLength), "Logical length must be non-negative.");
            }

            if (headerBytes.Length > logicalLength)
            {
                throw new ArgumentOutOfRangeException(nameof(headerBytes), "Header bytes exceed logical file length.");
            }

            if (!tailBytes.IsEmpty)
            {
                if (tailOffset < 0 || tailOffset > logicalLength - tailBytes.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(tailOffset), "Tail range exceeds logical file length.");
                }
            }

            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (var stream = new FileStream(
                fullPath,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.RandomAccess))
            {
                if (!TrySetSparse(stream.SafeFileHandle, out int osError))
                {
                    throw new IOException($"Filesystem for '{fullPath}' rejected FSCTL_SET_SPARSE: {new Win32Exception(osError).Message} (error {osError}).");
                }

                stream.SetLength(logicalLength);

                if (!headerBytes.IsEmpty)
                {
                    RandomAccess.Write(stream.SafeFileHandle, headerBytes, 0L);
                }

                if (!tailBytes.IsEmpty)
                {
                    RandomAccess.Write(stream.SafeFileHandle, tailBytes, tailOffset);
                }

                stream.Flush(flushToDisk: false);
            }

            long actualLength = new FileInfo(fullPath).Length;
            if (actualLength != logicalLength)
            {
                throw new IOException($"Sparse file '{fullPath}' reported length {actualLength}, expected {logicalLength}.");
            }
        }

        public static bool TryGetPhysicalAllocatedBytes(string path, out long physicalBytes)
        {
            physicalBytes = 0L;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                uint low = GetCompressedFileSizeW(fullPath, out uint high);
                if (low == InvalidFileSize)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err != 0)
                    {
                        return false;
                    }
                }

                ulong combined = ((ulong)high << 32) | low;
                physicalBytes = combined > (ulong)long.MaxValue ? long.MaxValue : (long)combined;
                return true;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return TryQueryStatBlocks(fullPath, out physicalBytes);
            }

            return false;
        }

        public static SparseCapabilityReport ProbeSparseFileSupport(string directoryPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
            string fullDir = Path.GetFullPath(directoryPath);
            string cacheKey = ResolveDriveKey(fullDir);
            if (ProbeCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var report = ExecuteSparseProbe(fullDir, out bool cacheable);
            if (cacheable)
            {
                ProbeCache.TryAdd(cacheKey, report);
            }

            return report;
        }

        public static void ClearProbeCache() => ProbeCache.Clear();

        internal static string GetFileSystemDetails(string directoryPath)
        {
            try
            {
                string fullDir = Path.GetFullPath(directoryPath);
                string? root = Path.GetPathRoot(fullDir);
                if (string.IsNullOrEmpty(root))
                {
                    return "unknown";
                }

                var drive = new DriveInfo(root);
                return $"{drive.Name} ({drive.DriveFormat}, {drive.DriveType})";
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return $"unknown ({ex.GetType().Name})";
            }
        }

        internal static string ResolveDriveKey(string fullPath)
        {
            try
            {
                string? root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrEmpty(root))
                {
                    return new DriveInfo(root).Name;
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
            }

            return fullPath;
        }

        private static SparseCapabilityReport ExecuteSparseProbe(string fullDir, out bool cacheable)
        {
            cacheable = false;
            string fsDetails = GetFileSystemDetails(fullDir);
            string probePath = Path.Combine(fullDir, $".sparse-probe-{Guid.NewGuid():N}.bin");

            try
            {
                Directory.CreateDirectory(fullDir);

                byte[] header = new byte[ProbeEdgeBytes];
                byte[] tail = new byte[ProbeEdgeBytes];
                header.AsSpan().Fill(0x5A);
                tail.AsSpan().Fill(0xA5);

                CreateSparseFile(
                    probePath,
                    ProbeLogicalBytes,
                    header,
                    ProbeLogicalBytes - ProbeEdgeBytes,
                    tail);

                if (!TryGetPhysicalAllocatedBytes(probePath, out long physicalBytes))
                {
                    return new SparseCapabilityReport(
                        Supported: false,
                        LogicalProbeBytes: ProbeLogicalBytes,
                        PhysicalAllocatedBytes: ProbeLogicalBytes,
                        FileSystemDetails: fsDetails,
                        Reason: $"Could not measure physical disk allocation for sparse probe on {fsDetails}.");
                }

                bool supported = physicalBytes < ProbeMaxPhysicalBytes;
                string? reason = supported
                    ? null
                    : $"Sparse probe allocated {physicalBytes:N0} physical bytes for a {ProbeLogicalBytes:N0}-byte logical file on {fsDetails}.";

                cacheable = true;
                return new SparseCapabilityReport(
                    Supported: supported,
                    LogicalProbeBytes: ProbeLogicalBytes,
                    PhysicalAllocatedBytes: physicalBytes,
                    FileSystemDetails: fsDetails,
                    Reason: reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException)
            {
                return new SparseCapabilityReport(
                    Supported: false,
                    LogicalProbeBytes: ProbeLogicalBytes,
                    PhysicalAllocatedBytes: 0L,
                    FileSystemDetails: fsDetails,
                    Reason: $"Sparse file probe failed on {fsDetails}: {ex.Message}");
            }
            finally
            {
                TryDeleteFile(probePath);
            }
        }

        private static bool TryQueryStatBlocks(string fullPath, out long physicalBytes)
        {
            physicalBytes = 0L;
            string statExecutable = File.Exists("/usr/bin/stat") ? "/usr/bin/stat" : "stat";
            string formatFlag = OperatingSystem.IsMacOS() ? "-f" : "-c";

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = statExecutable,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                startInfo.ArgumentList.Add(formatFlag);
                startInfo.ArgumentList.Add("%b");
                startInfo.ArgumentList.Add(fullPath);

                using var process = Process.Start(startInfo);
                if (process == null)
                {
                    return false;
                }

                string output = process.StandardOutput.ReadToEnd().Trim();
                if (!process.WaitForExit(5000))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                    return false;
                }

                if (process.ExitCode != 0)
                {
                    return false;
                }

                if (!long.TryParse(output, NumberStyles.Integer, CultureInfo.InvariantCulture, out long blocks) || blocks < 0)
                {
                    return false;
                }

                physicalBytes = blocks > long.MaxValue / BlockSizeBytes
                    ? long.MaxValue
                    : blocks * BlockSizeBytes;
                return true;
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
            {
                return false;
            }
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static class HostCapacityVerifier
    {
        public static CapacityCheckResult Check(
            string targetDirectory,
            CapacityRequirement requirement,
            double maxDiskFraction = 0.70,
            double maxRamFraction = 0.55)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
            ArgumentNullException.ThrowIfNull(requirement);

            if (!double.IsFinite(maxDiskFraction) || maxDiskFraction <= 0.0 || maxDiskFraction > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDiskFraction), "Disk fraction must be in (0, 1].");
            }

            if (!double.IsFinite(maxRamFraction) || maxRamFraction <= 0.0 || maxRamFraction > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRamFraction), "RAM fraction must be in (0, 1].");
            }

            string fullDir = Path.GetFullPath(targetDirectory);
            var hostMem = PerformanceBaselineTelemetry.CaptureHostMemory();
            bool is64Bit = Environment.Is64BitProcess;

            long availableDiskBytes = 0L;
            string? driveError = null;
            try
            {
                string? root = Path.GetPathRoot(fullDir);
                if (string.IsNullOrEmpty(root))
                {
                    driveError = $"Unable to resolve drive root for '{fullDir}'.";
                }
                else
                {
                    availableDiskBytes = Math.Max(0L, new DriveInfo(root).AvailableFreeSpace);
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                driveError = $"Unable to query free disk space for '{fullDir}': {ex.Message}";
            }

            SparseCapabilityReport sparseReport = requirement.RequiresSparseFiles
                ? SparseFileSupport.ProbeSparseFileSupport(fullDir)
                : new SparseCapabilityReport(
                    Supported: false,
                    LogicalProbeBytes: 0L,
                    PhysicalAllocatedBytes: 0L,
                    FileSystemDetails: SparseFileSupport.GetFileSystemDetails(fullDir),
                    Reason: "Sparse file probe skipped because scenario does not require sparse files.");

            long allowedDiskBytes = ScaleBytesSafely(availableDiskBytes, maxDiskFraction);
            long allowedRamBytes = ScaleBytesSafely(hostMem.AvailablePhysicalBytes, maxRamFraction);

            var reasons = new System.Collections.Generic.List<string>();

            if (requirement.Requires64BitProcess && !is64Bit)
            {
                reasons.Add("Scenario requires a 64-bit process.");
            }

            if (driveError != null)
            {
                reasons.Add(driveError);
            }
            else if (requirement.RequiredPhysicalDiskBytes > allowedDiskBytes)
            {
                reasons.Add(
                    $"Requires {LogicalSizePresets.FormatLogicalSize(requirement.RequiredPhysicalDiskBytes)} physical disk, exceeding {maxDiskFraction:P0} of available {LogicalSizePresets.FormatLogicalSize(availableDiskBytes)} ({LogicalSizePresets.FormatLogicalSize(allowedDiskBytes)} budget).");
            }

            if (requirement.RequiredRamBytes > allowedRamBytes)
            {
                reasons.Add(
                    $"Requires {LogicalSizePresets.FormatLogicalSize(requirement.RequiredRamBytes)} RAM, exceeding {maxRamFraction:P0} of available {LogicalSizePresets.FormatLogicalSize(hostMem.AvailablePhysicalBytes)} ({LogicalSizePresets.FormatLogicalSize(allowedRamBytes)} budget).");
            }

            if (requirement.RequiresSparseFiles && !sparseReport.Supported)
            {
                reasons.Add(sparseReport.Reason ?? $"Sparse files are not supported on {sparseReport.FileSystemDetails}.");
            }

            bool canExecute = reasons.Count == 0;
            string? unavailableReason = canExecute ? null : string.Join(" ", reasons);

            return new CapacityCheckResult(
                CanExecute: canExecute,
                AvailableDiskBytes: availableDiskBytes,
                AvailableRamBytes: hostMem.AvailablePhysicalBytes,
                TotalRamBytes: hostMem.TotalPhysicalBytes,
                Is64BitProcess: is64Bit,
                SparseCapability: sparseReport,
                Requirement: requirement,
                UnavailableReason: unavailableReason);
        }

        private static long ScaleBytesSafely(long availableBytes, double fraction)
        {
            if (availableBytes <= 0L)
            {
                return 0L;
            }

            decimal scaled = decimal.Truncate(availableBytes * (decimal)fraction);
            return scaled <= 0m
                ? 0L
                : scaled >= long.MaxValue
                    ? long.MaxValue
                    : (long)scaled;
        }
    }
}
