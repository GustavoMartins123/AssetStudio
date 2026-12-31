using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio.Indexing;

internal readonly record struct DatabaseFileIdentity(ulong Device, ulong Inode, long CreationTime, uint Nanoseconds)
{
    // Linux statx has the same layout on 32- and 64-bit architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(80)] internal long BirthSeconds;
        [FieldOffset(88)] internal uint BirthNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
    }

    [DllImport("libc", EntryPoint = "statx", ExactSpelling = true)]
    private static extern int ReadStatx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx result);

    internal static DatabaseFileIdentity Read(string path, bool requireData = false)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                var file = new FileInfo(path);
                return file.Exists && (!requireData || file.Length != 0)
                    ? new(0, 0, file.CreationTimeUtc.Ticks, 0)
                    : default;
            }

            // FileInfo.CreationTimeUtc can track mtime on Linux. A WAL checkpoint
            // changes it without replacing the file behind the open connections.
            const int currentDirectory = -100;
            const uint inode = 0x100, size = 0x200, birth = 0x800;
            if (ReadStatx(currentDirectory, path, 0, inode | size | birth, out var stat) != 0 ||
                (stat.Mask & (inode | size)) != (inode | size) || stat.Inode == 0 || (requireData && stat.Size == 0))
                return default;

            ulong device = ((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor;
            return (stat.Mask & birth) != 0
                ? new(device, stat.Inode, stat.BirthSeconds, stat.BirthNanoseconds)
                : new(device, stat.Inode, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            // An unknown identity never authorizes reuse of a pooled connection.
            return default;
        }
    }
}
