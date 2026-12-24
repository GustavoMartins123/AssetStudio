#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio
{
    public enum StorageMediaKind
    {
        Unknown,
        Hdd,
        SataSsd,
        NvmeSsd,
        ExternalRemovable,
        Network
    }

    public enum FileAccessPattern
    {
        Sequential,
        Random
    }

    public readonly record struct StorageIoProfile(
        StorageMediaKind MediaKind,
        int SequentialBufferBytes,
        int RandomReadAheadBytes,
        int CoalesceGapBytes,
        int MaxCoalescedRegionBytes,
        int DirectReadThresholdBytes,
        int MaxConcurrentReads,
        FileOptions PreferredSequentialOptions,
        FileOptions PreferredRandomOptions);

    /// <summary>
    /// Probes backing storage volume characteristics using zero-dependency OS APIs and caches
    /// adaptive I/O tuning profiles per normalized volume root.
    /// </summary>
    public static class StorageVolumeProfiler
    {
        private const uint DriveRemovable = 2;
        private const uint DriveRemote = 4;
        private const uint DriveCdRom = 5;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint IoctlStorageQueryProperty = 0x002D1400;
        private const int StorageDeviceProperty = 0;
        private const int StorageDeviceSeekPenaltyProperty = 7;
        private const int PropertyStandardQuery = 0;
        private const uint BusTypeUsb = 7;
        private const uint BusTypeSata = 11;
        private const uint BusTypeSd = 12;
        private const uint BusTypeMmc = 13;
        private const uint BusTypeNvme = 17;
        private const int Win32NoError = 0;
        private const int Win32ErrorMoreData = 234;
        private const uint MntLocal = 0x00001000;
        private const int LinuxRlimitNoFile = 7;
        private const int MacOsRlimitNoFile = 8;

        private const int WindowsDefaultMaxOpenHandles = 512;
        private const int UnixFallbackMaxOpenHandles = 128;
        private const int MinAdaptiveOpenHandles = 16;
        private const int MaxAdaptiveOpenHandles = 1024;

        private static readonly ConcurrentDictionary<string, StorageIoProfile> s_volumeCache =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static readonly HashSet<string> s_linuxNetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
        {
            "nfs",
            "nfs4",
            "cifs",
            "smb3",
            "sshfs",
            "fuse.sshfs",
            "fuse.rclone",
            "davfs",
            "glusterfs",
            "ceph",
            "virtiofs",
            "9p"
        };

        private static readonly HashSet<string> s_macOsNetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
        {
            "smbfs",
            "nfs",
            "afpfs",
            "webdav"
        };

        public static StorageIoProfile GetProfileForPath(string? path, bool isCompressed = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return GetProfileForMedia(StorageMediaKind.Unknown, isCompressed);
            }

            string cacheKey = GetVolumeCacheKey(path);
            if (string.IsNullOrEmpty(cacheKey))
            {
                return GetProfileForMedia(StorageMediaKind.Unknown, isCompressed);
            }

            if (!s_volumeCache.TryGetValue(cacheKey, out StorageIoProfile baseProfile))
            {
                StorageMediaKind mediaKind = ProbeVolumeMediaKind(cacheKey);
                StorageIoProfile probed = GetProfileForMedia(mediaKind, isCompressed: false);
                if (s_volumeCache.TryAdd(cacheKey, probed))
                {
                    baseProfile = probed;
                    AssetStudio.Scheduling.GlobalWorkloadCoordinator.Default.RegisterVolumeProfile(cacheKey, probed.MaxConcurrentReads);
                }
                else
                {
                    baseProfile = s_volumeCache.GetOrAdd(cacheKey, static (_, value) => value, probed);
                }
            }

            return isCompressed
                ? GetProfileForMedia(baseProfile.MediaKind, isCompressed: true)
                : baseProfile;
        }

        public static StorageIoProfile GetProfileForMedia(StorageMediaKind mediaKind, bool isCompressed = false)
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            return mediaKind switch
            {
                StorageMediaKind.NvmeSsd => new StorageIoProfile(
                    MediaKind: StorageMediaKind.NvmeSsd,
                    SequentialBufferBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    RandomReadAheadBytes: isCompressed ? 16 * 1024 : 32 * 1024,
                    CoalesceGapBytes: isCompressed ? 32 * 1024 : 16 * 1024,
                    MaxCoalescedRegionBytes: isCompressed ? 4 * 1024 * 1024 : 2 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 32 * 1024 : 64 * 1024,
                    MaxConcurrentReads: Math.Clamp(cores, 4, 16),
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.RandomAccess),

                StorageMediaKind.SataSsd => new StorageIoProfile(
                    MediaKind: StorageMediaKind.SataSsd,
                    SequentialBufferBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    RandomReadAheadBytes: isCompressed ? 32 * 1024 : 64 * 1024,
                    CoalesceGapBytes: isCompressed ? 128 * 1024 : 64 * 1024,
                    MaxCoalescedRegionBytes: 4 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 32 * 1024 : 64 * 1024,
                    MaxConcurrentReads: Math.Clamp(Math.Min(cores, 8), 2, 8),
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.RandomAccess),

                StorageMediaKind.Hdd => new StorageIoProfile(
                    MediaKind: StorageMediaKind.Hdd,
                    SequentialBufferBytes: isCompressed ? 512 * 1024 : 1024 * 1024,
                    RandomReadAheadBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    CoalesceGapBytes: isCompressed ? 1024 * 1024 : 512 * 1024,
                    MaxCoalescedRegionBytes: 8 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    MaxConcurrentReads: 1,
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.None),

                StorageMediaKind.ExternalRemovable => new StorageIoProfile(
                    MediaKind: StorageMediaKind.ExternalRemovable,
                    SequentialBufferBytes: isCompressed ? 256 * 1024 : 512 * 1024,
                    RandomReadAheadBytes: isCompressed ? 64 * 1024 : 128 * 1024,
                    CoalesceGapBytes: isCompressed ? 512 * 1024 : 256 * 1024,
                    MaxCoalescedRegionBytes: 4 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 64 * 1024 : 128 * 1024,
                    MaxConcurrentReads: 2,
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.None),

                StorageMediaKind.Network => new StorageIoProfile(
                    MediaKind: StorageMediaKind.Network,
                    SequentialBufferBytes: isCompressed ? 512 * 1024 : 1024 * 1024,
                    RandomReadAheadBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    CoalesceGapBytes: isCompressed ? 1024 * 1024 : 512 * 1024,
                    MaxCoalescedRegionBytes: 8 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 128 * 1024 : 256 * 1024,
                    MaxConcurrentReads: Math.Clamp(Math.Min(cores, 4), 2, 4),
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.None),

                _ => new StorageIoProfile(
                    MediaKind: StorageMediaKind.Unknown,
                    SequentialBufferBytes: 128 * 1024,
                    RandomReadAheadBytes: isCompressed ? 32 * 1024 : 64 * 1024,
                    CoalesceGapBytes: isCompressed ? 128 * 1024 : 64 * 1024,
                    MaxCoalescedRegionBytes: 4 * 1024 * 1024,
                    DirectReadThresholdBytes: isCompressed ? 32 * 1024 : 64 * 1024,
                    MaxConcurrentReads: Math.Clamp(Math.Min(cores, 4), 2, 4),
                    PreferredSequentialOptions: FileOptions.SequentialScan,
                    PreferredRandomOptions: FileOptions.RandomAccess)
            };
        }

        public static FileStreamOptions CreateReadFileStreamOptions(
            string? path,
            FileAccessPattern pattern,
            bool isCompressed = false)
        {
            StorageIoProfile profile = GetProfileForPath(path, isCompressed);
            return new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = pattern == FileAccessPattern.Sequential
                    ? profile.SequentialBufferBytes
                    : profile.RandomReadAheadBytes,
                Options = pattern == FileAccessPattern.Sequential
                    ? profile.PreferredSequentialOptions
                    : profile.PreferredRandomOptions
            };
        }

        public static int GetAdaptiveMaxOpenFileHandles()
        {
            if (OperatingSystem.IsWindows())
            {
                return ComputeAdaptiveHandleLimit(osSoftLimit: null, isWindows: true);
            }

            ulong? softLimit = TryQueryUnixNoFileSoftLimit();
            return ComputeAdaptiveHandleLimit(softLimit, isWindows: false);
        }

        internal static int ComputeAdaptiveHandleLimit(ulong? osSoftLimit, bool isWindows)
        {
            if (isWindows)
            {
                return WindowsDefaultMaxOpenHandles;
            }

            if (osSoftLimit is null or 0UL)
            {
                return UnixFallbackMaxOpenHandles;
            }

            ulong half = osSoftLimit.Value / 2UL;
            if (half >= (ulong)MaxAdaptiveOpenHandles)
            {
                return MaxAdaptiveOpenHandles;
            }

            return (int)Math.Clamp(half, (ulong)MinAdaptiveOpenHandles, (ulong)MaxAdaptiveOpenHandles);
        }

        internal static string GetVolumeCacheKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            if (OperatingSystem.IsWindows())
            {
                string trimmed = path.Trim();
                if (IsUncPath(trimmed, out string uncRoot))
                {
                    return uncRoot;
                }

                string normalized = StripExtendedDevicePrefix(trimmed);
                try
                {
                    string full = Path.GetFullPath(normalized);
                    string? root = Path.GetPathRoot(full);
                    if (!string.IsNullOrEmpty(root))
                    {
                        return root;
                    }
                }
                catch
                {
                }

                if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
                {
                    return string.Concat(normalized.AsSpan(0, 2), "\\");
                }

                return string.Empty;
            }

            string unixFull;
            try
            {
                unixFull = Path.GetFullPath(path);
            }
            catch
            {
                unixFull = path;
            }

            if (OperatingSystem.IsLinux())
            {
                return ResolveLinuxMountPoint(unixFull) ?? "/";
            }

            if (OperatingSystem.IsMacOS())
            {
                return ResolveMacOsMountPoint(unixFull) ?? "/";
            }

            try
            {
                return Path.GetPathRoot(unixFull) ?? "/";
            }
            catch
            {
                return "/";
            }
        }

        internal static string UnescapeProcMountField(string escaped)
        {
            if (escaped.IndexOf('\\') < 0)
            {
                return escaped;
            }

            var sb = new StringBuilder(escaped.Length);
            for (int i = 0; i < escaped.Length; i++)
            {
                char ch = escaped[i];
                if (ch == '\\' && i + 3 < escaped.Length)
                {
                    char a = escaped[i + 1];
                    char b = escaped[i + 2];
                    char c = escaped[i + 3];
                    if (a == '0' && b == '4' && c == '0')
                    {
                        sb.Append(' ');
                        i += 3;
                        continue;
                    }
                    if (a == '0' && b == '1' && c == '1')
                    {
                        sb.Append('\t');
                        i += 3;
                        continue;
                    }
                    if (a == '0' && b == '1' && c == '2')
                    {
                        sb.Append('\n');
                        i += 3;
                        continue;
                    }
                    if (a == '1' && b == '3' && c == '4')
                    {
                        sb.Append('\\');
                        i += 3;
                        continue;
                    }
                }

                sb.Append(ch);
            }

            return sb.ToString();
        }

        internal static string StripLinuxPartitionSuffix(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName))
            {
                return string.Empty;
            }

            if (deviceName.StartsWith("nvme", StringComparison.Ordinal)
                || deviceName.StartsWith("mmcblk", StringComparison.Ordinal)
                || deviceName.StartsWith("loop", StringComparison.Ordinal)
                || deviceName.StartsWith("md", StringComparison.Ordinal))
            {
                int pIndex = deviceName.LastIndexOf('p');
                if (pIndex > 0 && pIndex + 1 < deviceName.Length && AreAllAsciiDigits(deviceName.AsSpan(pIndex + 1)))
                {
                    return deviceName.Substring(0, pIndex);
                }

                return deviceName;
            }

            if (deviceName.StartsWith("dm-", StringComparison.Ordinal)
                || deviceName.StartsWith("ram", StringComparison.Ordinal)
                || deviceName.StartsWith("zram", StringComparison.Ordinal))
            {
                return deviceName;
            }

            if (deviceName.StartsWith("sd", StringComparison.Ordinal)
                || deviceName.StartsWith("hd", StringComparison.Ordinal)
                || deviceName.StartsWith("vd", StringComparison.Ordinal)
                || deviceName.StartsWith("xvd", StringComparison.Ordinal))
            {
                int end = deviceName.Length;
                while (end > 0 && char.IsAsciiDigit(deviceName[end - 1]))
                {
                    end--;
                }

                return end > 0 && end < deviceName.Length
                    ? deviceName.Substring(0, end)
                    : deviceName;
            }

            return deviceName;
        }

        private static bool AreAllAsciiDigits(ReadOnlySpan<char> span)
        {
            if (span.IsEmpty)
            {
                return false;
            }

            for (int i = 0; i < span.Length; i++)
            {
                if (!char.IsAsciiDigit(span[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsUncPath(string path, out string uncRoot)
        {
            uncRoot = string.Empty;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(@"//?/UNC/", StringComparison.OrdinalIgnoreCase))
            {
                uncRoot = ExtractUncRoot(path.AsSpan(8));
                return uncRoot.Length > 0;
            }

            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
                || path.StartsWith(@"\\\.\", StringComparison.Ordinal)
                || path.StartsWith(@"//?/", StringComparison.Ordinal)
                || path.StartsWith(@"//./", StringComparison.Ordinal))
            {
                return false;
            }

            if (path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith(@"//", StringComparison.Ordinal))
            {
                uncRoot = ExtractUncRoot(path.AsSpan(2));
                return uncRoot.Length > 0;
            }

            return false;
        }

        private static string ExtractUncRoot(ReadOnlySpan<char> afterPrefix)
        {
            int firstSep = afterPrefix.IndexOfAny('\\', '/');
            if (firstSep <= 0)
            {
                return string.Empty;
            }

            ReadOnlySpan<char> server = afterPrefix.Slice(0, firstSep);
            ReadOnlySpan<char> rest = afterPrefix.Slice(firstSep + 1);
            int secondSep = rest.IndexOfAny('\\', '/');
            ReadOnlySpan<char> share = secondSep >= 0 ? rest.Slice(0, secondSep) : rest;
            if (share.IsEmpty)
            {
                return string.Empty;
            }

            return $@"\\{server}\{share}\";
        }

        private static string StripExtendedDevicePrefix(string path)
        {
            if ((path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"//?/", StringComparison.Ordinal))
                && path.Length >= 6
                && char.IsAsciiLetter(path[4])
                && path[5] == ':')
            {
                return path.Substring(4);
            }

            return path;
        }

        private static StorageMediaKind ProbeVolumeMediaKind(string volumeKey)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    return ProbeWindowsVolume(volumeKey);
                }

                if (OperatingSystem.IsLinux())
                {
                    return ProbeLinuxVolume(volumeKey);
                }

                if (OperatingSystem.IsMacOS())
                {
                    return ProbeMacOsVolume(volumeKey);
                }
            }
            catch
            {
            }

            return StorageMediaKind.Unknown;
        }

        private static StorageMediaKind ProbeWindowsVolume(string volumeRoot)
        {
            if (IsUncPath(volumeRoot, out _))
            {
                return StorageMediaKind.Network;
            }

            uint driveType = GetDriveTypeW(volumeRoot);
            if (driveType == DriveRemote)
            {
                return StorageMediaKind.Network;
            }

            if (volumeRoot.Length >= 2 && char.IsAsciiLetter(volumeRoot[0]) && volumeRoot[1] == ':')
            {
                string localName = volumeRoot.Substring(0, 2);
                if (IsWindowsMappedNetworkDrive(localName))
                {
                    return StorageMediaKind.Network;
                }

                if (driveType == DriveRemovable || driveType == DriveCdRom)
                {
                    return StorageMediaKind.ExternalRemovable;
                }

                StorageMediaKind ioctlResult = ProbeWindowsVolumeViaDeviceIoctl($@"\\.\{localName}");
                if (ioctlResult != StorageMediaKind.Unknown)
                {
                    return ioctlResult;
                }
            }
            else if (driveType == DriveRemovable || driveType == DriveCdRom)
            {
                return StorageMediaKind.ExternalRemovable;
            }

            return FallbackDriveInfoMediaKind(volumeRoot);
        }

        private static bool IsWindowsMappedNetworkDrive(string localName)
        {
            try
            {
                char[] remoteName = new char[260];
                int length = remoteName.Length;
                int result = WNetGetConnectionW(localName, remoteName, ref length);
                return result == Win32NoError || result == Win32ErrorMoreData;
            }
            catch
            {
                return false;
            }
        }

        private static StorageMediaKind ProbeWindowsVolumeViaDeviceIoctl(string devicePath)
        {
            using SafeFileHandle deviceHandle = CreateFileW(
                devicePath,
                dwDesiredAccess: 0,
                dwShareMode: FileShareRead | FileShareWrite,
                lpSecurityAttributes: IntPtr.Zero,
                dwCreationDisposition: OpenExisting,
                dwFlagsAndAttributes: 0,
                hTemplateFile: IntPtr.Zero);

            if (deviceHandle.IsInvalid)
            {
                return StorageMediaKind.Unknown;
            }

            uint? busType = null;
            bool isRemovable = false;
            byte[] deviceBuffer = new byte[512];
            var deviceQuery = new StoragePropertyQuery
            {
                PropertyId = StorageDeviceProperty,
                QueryType = PropertyStandardQuery,
                AdditionalParameters = 0
            };

            if (DeviceIoControl(
                    deviceHandle,
                    IoctlStorageQueryProperty,
                    ref deviceQuery,
                    Marshal.SizeOf<StoragePropertyQuery>(),
                    deviceBuffer,
                    deviceBuffer.Length,
                    out uint deviceBytesReturned,
                    IntPtr.Zero)
                && deviceBytesReturned >= 32)
            {
                isRemovable = deviceBuffer[10] != 0;
                busType = BinaryPrimitives.ReadUInt32LittleEndian(deviceBuffer.AsSpan(28, 4));
                if (busType == BusTypeNvme)
                {
                    return StorageMediaKind.NvmeSsd;
                }

                if (isRemovable || busType is BusTypeUsb or BusTypeSd or BusTypeMmc)
                {
                    return StorageMediaKind.ExternalRemovable;
                }
            }

            byte[] seekBuffer = new byte[64];
            var seekQuery = new StoragePropertyQuery
            {
                PropertyId = StorageDeviceSeekPenaltyProperty,
                QueryType = PropertyStandardQuery,
                AdditionalParameters = 0
            };

            if (DeviceIoControl(
                    deviceHandle,
                    IoctlStorageQueryProperty,
                    ref seekQuery,
                    Marshal.SizeOf<StoragePropertyQuery>(),
                    seekBuffer,
                    seekBuffer.Length,
                    out uint seekBytesReturned,
                    IntPtr.Zero)
                && seekBytesReturned >= 9)
            {
                bool incursSeekPenalty = seekBuffer[8] != 0;
                if (incursSeekPenalty)
                {
                    return StorageMediaKind.Hdd;
                }

                return StorageMediaKind.SataSsd;
            }

            return busType == BusTypeSata ? StorageMediaKind.SataSsd : StorageMediaKind.Unknown;
        }

        private static StorageMediaKind ProbeLinuxVolume(string mountPointOrPath)
        {
            if (!TryFindLinuxMount(mountPointOrPath, out string source, out _, out string fsType))
            {
                return FallbackDriveInfoMediaKind(mountPointOrPath);
            }

            if (s_linuxNetworkFileSystems.Contains(fsType))
            {
                return StorageMediaKind.Network;
            }

            if (!source.StartsWith("/dev/", StringComparison.Ordinal))
            {
                return FallbackDriveInfoMediaKind(mountPointOrPath);
            }

            string resolvedSource = source;
            try
            {
                FileSystemInfo? target = File.ResolveLinkTarget(source, returnFinalTarget: true);
                if (target != null && !string.IsNullOrEmpty(target.FullName))
                {
                    resolvedSource = target.FullName;
                }
            }
            catch
            {
            }

            string deviceLeaf = resolvedSource.StartsWith("/dev/", StringComparison.Ordinal)
                ? resolvedSource.Substring(5)
                : Path.GetFileName(resolvedSource);

            int slashIdx = deviceLeaf.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx + 1 < deviceLeaf.Length)
            {
                deviceLeaf = deviceLeaf.Substring(slashIdx + 1);
            }

            string baseDev = StripLinuxPartitionSuffix(deviceLeaf);
            if (string.IsNullOrEmpty(baseDev))
            {
                return StorageMediaKind.Unknown;
            }

            string sysBlockDir = $"/sys/block/{baseDev}";
            try
            {
                FileSystemInfo? devLink = File.ResolveLinkTarget($"{sysBlockDir}/device", returnFinalTarget: true);
                if (devLink != null && devLink.FullName.Contains("/usb", StringComparison.OrdinalIgnoreCase))
                {
                    return StorageMediaKind.ExternalRemovable;
                }
            }
            catch
            {
            }

            if (TryReadSysfsFlag($"{sysBlockDir}/removable", out bool removable) && removable)
            {
                return StorageMediaKind.ExternalRemovable;
            }

            if (TryReadSysfsFlag($"{sysBlockDir}/queue/rotational", out bool rotational))
            {
                if (rotational)
                {
                    return StorageMediaKind.Hdd;
                }

                return baseDev.StartsWith("nvme", StringComparison.Ordinal)
                    ? StorageMediaKind.NvmeSsd
                    : StorageMediaKind.SataSsd;
            }

            if (baseDev.StartsWith("nvme", StringComparison.Ordinal))
            {
                return StorageMediaKind.NvmeSsd;
            }

            return FallbackDriveInfoMediaKind(mountPointOrPath);
        }

        private static string? ResolveLinuxMountPoint(string fullPath)
        {
            return TryFindLinuxMount(fullPath, out _, out string mountPoint, out _)
                ? mountPoint
                : null;
        }

        private static bool TryFindLinuxMount(
            string fullPath,
            out string bestSource,
            out string bestMountPoint,
            out string bestFsType)
        {
            bestSource = string.Empty;
            bestMountPoint = string.Empty;
            bestFsType = string.Empty;

            string[] lines;
            try
            {
                lines = File.ReadAllLines("/proc/mounts");
            }
            catch
            {
                return false;
            }

            int bestLen = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                {
                    continue;
                }

                string mountPoint = UnescapeProcMountField(parts[1]);
                if (!IsPathUnderMount(fullPath, mountPoint))
                {
                    continue;
                }

                if (mountPoint.Length >= bestLen)
                {
                    bestLen = mountPoint.Length;
                    bestSource = UnescapeProcMountField(parts[0]);
                    bestMountPoint = mountPoint;
                    bestFsType = parts[2];
                }
            }

            return bestLen >= 0;
        }

        private static bool IsPathUnderMount(string fullPath, string mountPoint)
        {
            if (string.Equals(mountPoint, "/", StringComparison.Ordinal))
            {
                return fullPath.StartsWith('/');
            }

            if (!fullPath.StartsWith(mountPoint, StringComparison.Ordinal))
            {
                return false;
            }

            return fullPath.Length == mountPoint.Length || fullPath[mountPoint.Length] == '/';
        }

        private static bool TryReadSysfsFlag(string path, out bool value)
        {
            value = false;
            try
            {
                string text = File.ReadAllText(path).Trim();
                if (string.Equals(text, "1", StringComparison.Ordinal))
                {
                    value = true;
                    return true;
                }

                if (string.Equals(text, "0", StringComparison.Ordinal))
                {
                    value = false;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static StorageMediaKind ProbeMacOsVolume(string path)
        {
            if (!TryStatFsMacOs(path, out uint flags, out string fsTypeName, out string mountOnName))
            {
                return FallbackDriveInfoMediaKind(path);
            }

            if ((flags & MntLocal) == 0 || s_macOsNetworkFileSystems.Contains(fsTypeName))
            {
                return StorageMediaKind.Network;
            }

            string probeRoot = string.IsNullOrEmpty(mountOnName) ? path : mountOnName;
            if (FallbackDriveInfoMediaKind(probeRoot) == StorageMediaKind.ExternalRemovable)
            {
                return StorageMediaKind.ExternalRemovable;
            }

            if (string.Equals(fsTypeName, "apfs", StringComparison.OrdinalIgnoreCase))
            {
                return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? StorageMediaKind.NvmeSsd
                    : StorageMediaKind.SataSsd;
            }

            return StorageMediaKind.Unknown;
        }

        private static string? ResolveMacOsMountPoint(string path)
        {
            return TryStatFsMacOs(path, out _, out _, out string mountOnName) && !string.IsNullOrEmpty(mountOnName)
                ? mountOnName
                : null;
        }

        private static bool TryStatFsMacOs(string path, out uint flags, out string fsTypeName, out string mountOnName)
        {
            flags = 0;
            fsTypeName = string.Empty;
            mountOnName = string.Empty;

            if (!OperatingSystem.IsMacOS())
            {
                return false;
            }

            byte[] buffer = new byte[4096];
            int result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? StatFsMacOsX64(path, buffer)
                : StatFsMacOsArm64(path, buffer);

            if (result != 0)
            {
                return false;
            }

            flags = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(64, 4));
            fsTypeName = ReadNullTerminatedUtf8(buffer.AsSpan(72, 16));
            mountOnName = ReadNullTerminatedUtf8(buffer.AsSpan(88, 1024));
            return true;
        }

        private static string ReadNullTerminatedUtf8(ReadOnlySpan<byte> span)
        {
            int nullIndex = span.IndexOf((byte)0);
            if (nullIndex >= 0)
            {
                span = span.Slice(0, nullIndex);
            }

            return span.IsEmpty ? string.Empty : Encoding.UTF8.GetString(span);
        }

        private static StorageMediaKind FallbackDriveInfoMediaKind(string path)
        {
            try
            {
                var info = new DriveInfo(path);
                return info.DriveType switch
                {
                    DriveType.Network => StorageMediaKind.Network,
                    DriveType.Removable or DriveType.CDRom => StorageMediaKind.ExternalRemovable,
                    _ => StorageMediaKind.Unknown
                };
            }
            catch
            {
                return StorageMediaKind.Unknown;
            }
        }

        private static ulong? TryQueryUnixNoFileSoftLimit()
        {
            if (OperatingSystem.IsWindows() || IntPtr.Size != 8)
            {
                return null;
            }

            try
            {
                int resource = OperatingSystem.IsMacOS() ? MacOsRlimitNoFile : LinuxRlimitNoFile;
                if (GetRLimit(resource, out NativeRLimit limit) == 0)
                {
                    return limit.RlimCur;
                }
            }
            catch
            {
            }

            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StoragePropertyQuery
        {
            public int PropertyId;
            public int QueryType;
            public uint AdditionalParameters;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRLimit
        {
            public ulong RlimCur;
            public ulong RlimMax;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetDriveTypeW(string lpRootPathName);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetGetConnectionW(string lpLocalName, char[]? lpRemoteName, ref int lpnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            ref StoragePropertyQuery lpInBuffer,
            int nInBufferSize,
            [Out] byte[] lpOutBuffer,
            int nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("libc", EntryPoint = "statfs$INODE64", SetLastError = true)]
        private static extern int StatFsMacOsX64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buf);

        [DllImport("libc", EntryPoint = "statfs", SetLastError = true)]
        private static extern int StatFsMacOsArm64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buf);

        [DllImport("libc", EntryPoint = "getrlimit", SetLastError = true)]
        private static extern int GetRLimit(int resource, out NativeRLimit rlp);
    }
}
