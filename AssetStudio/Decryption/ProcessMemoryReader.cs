#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio
{
    internal sealed class ProcessMemoryHandle : IDisposable
    {
        private SafeProcessHandle? _nativeHandle;
        private FileStream? _memoryStream;
        private int _disposed;

        private ProcessMemoryHandle(int processId, SafeProcessHandle? nativeHandle, FileStream? memoryStream)
        {
            ProcessId = processId;
            _nativeHandle = nativeHandle;
            _memoryStream = memoryStream;
        }

        public static ProcessMemoryHandle FromNative(int processId, IntPtr nativeHandle)
        {
            SafeProcessHandle? safeHandle = nativeHandle != IntPtr.Zero && nativeHandle != new IntPtr(-1)
                ? new SafeProcessHandle(nativeHandle, ownsHandle: true)
                : null;
            return new ProcessMemoryHandle(processId, safeHandle, null);
        }

        public static ProcessMemoryHandle FromSafeHandle(int processId, SafeProcessHandle nativeHandle)
        {
            ArgumentNullException.ThrowIfNull(nativeHandle);
            if (nativeHandle.IsInvalid)
            {
                nativeHandle.Dispose();
                return new ProcessMemoryHandle(processId, null, null);
            }

            return new ProcessMemoryHandle(processId, nativeHandle, null);
        }

        public static ProcessMemoryHandle FromStream(int processId, FileStream memoryStream) => new(processId, null, memoryStream);

        public int ProcessId { get; }

        public SafeProcessHandle? SafeNativeHandle
        {
            get
            {
                ThrowIfDisposed();
                return _nativeHandle;
            }
        }

        public IntPtr NativeHandle
        {
            get
            {
                ThrowIfDisposed();
                SafeProcessHandle? handle = _nativeHandle;
                return handle != null && !handle.IsInvalid && !handle.IsClosed
                    ? handle.DangerousGetHandle()
                    : IntPtr.Zero;
            }
        }

        public FileStream? MemoryStream
        {
            get
            {
                ThrowIfDisposed();
                return _memoryStream;
            }
        }

        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            SafeProcessHandle? nativeHandle = Interlocked.Exchange(ref _nativeHandle, null);
            nativeHandle?.Dispose();

            FileStream? memoryStream = Interlocked.Exchange(ref _memoryStream, null);
            memoryStream?.Dispose();
        }
    }

    internal static class ProcessMemoryReader
    {
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessQueryLimitedInformation = 0x1000;
        private const uint ProcessVmRead = 0x0010;
        private const uint StillActive = 259;

        internal const int WindowsErrorAccessDenied = 5;
        internal const int WindowsErrorInvalidHandle = 6;
        internal const int WindowsErrorInvalidParameter = 87;
        internal const int LinuxErrorPerm = 1;
        internal const int LinuxErrorNoEnt = 2;
        internal const int LinuxErrorSrch = 3;
        internal const int LinuxErrorAcces = 13;

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public uint PartitionId;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public uint Padding;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualQueryEx(SafeProcessHandle process, IntPtr address, out MemoryBasicInformation info, IntPtr length);

        public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

        public static bool IsProcessExitedError(int nativeErrorCode, bool? isWindows = null)
        {
            bool windows = isWindows ?? OperatingSystem.IsWindows();
            return windows
                ? nativeErrorCode is WindowsErrorInvalidParameter or WindowsErrorInvalidHandle
                : nativeErrorCode is LinuxErrorSrch or LinuxErrorNoEnt;
        }

        public static bool IsAccessDeniedError(int nativeErrorCode, bool? isWindows = null)
        {
            bool windows = isWindows ?? OperatingSystem.IsWindows();
            return windows
                ? nativeErrorCode == WindowsErrorAccessDenied
                : nativeErrorCode is LinuxErrorAcces or LinuxErrorPerm;
        }

        public static bool IsProcessAlive(int processId)
        {
            if (processId <= 0)
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
                if (!handle.IsInvalid)
                {
                    return GetExitCodeProcess(handle, out uint exitCode) && exitCode == StillActive;
                }

                int error = Marshal.GetLastWin32Error();
                if (error == WindowsErrorInvalidParameter)
                {
                    return false;
                }

                if (error == WindowsErrorAccessDenied)
                {
                    return true;
                }

                try
                {
                    using Process process = Process.GetProcessById(processId);
                    return !process.HasExited;
                }
                catch (ArgumentException)
                {
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
                catch (Win32Exception ex)
                {
                    return ex.NativeErrorCode == WindowsErrorAccessDenied;
                }
            }

            if (OperatingSystem.IsLinux())
            {
                string procDir = $"/proc/{processId}";
                if (!Directory.Exists(procDir))
                {
                    return false;
                }

                try
                {
                    string stat = File.ReadAllText($"{procDir}/stat");
                    int closeParen = stat.LastIndexOf(')');
                    if (closeParen >= 0 && closeParen + 2 < stat.Length)
                    {
                        char state = stat[closeParen + 2];
                        if (state is 'Z' or 'X' or 'x')
                        {
                            return false;
                        }
                    }

                    return true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Directory.Exists(procDir);
                }
            }

            return false;
        }

        public static ProcessMemoryHandle? Open(int processId, out int errorCode)
        {
            errorCode = 0;
            if (OperatingSystem.IsWindows())
            {
                SafeProcessHandle process = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, processId);
                if (process.IsInvalid)
                {
                    errorCode = Marshal.GetLastWin32Error();
                    process.Dispose();
                    return null;
                }

                errorCode = 0;
                return ProcessMemoryHandle.FromSafeHandle(processId, process);
            }

            if (!OperatingSystem.IsLinux())
            {
                errorCode = LinuxErrorPerm;
                return null;
            }

            string procDir = $"/proc/{processId}";
            if (!Directory.Exists(procDir))
            {
                errorCode = LinuxErrorSrch;
                return null;
            }

            try
            {
                var stream = new FileStream($"{procDir}/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
                if (!CanReadMemory(stream, processId, out int readError))
                {
                    stream.Dispose();
                    errorCode = readError;
                    return null;
                }

                errorCode = 0;
                return ProcessMemoryHandle.FromStream(processId, stream);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                errorCode = LinuxErrorSrch;
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                errorCode = LinuxErrorAcces;
                return null;
            }
            catch (IOException)
            {
                errorCode = Directory.Exists(procDir) ? LinuxErrorAcces : LinuxErrorSrch;
                return null;
            }
        }

        private static bool CanReadMemory(FileStream stream, int processId, out int errorCode)
        {
            errorCode = 0;
            string procDir = $"/proc/{processId}";
            try
            {
                using var reader = new StreamReader($"{procDir}/maps");
                string? first = reader.ReadLine();
                if (first == null || !TryParseRange(first, out long start, out _))
                {
                    errorCode = Directory.Exists(procDir) ? LinuxErrorAcces : LinuxErrorSrch;
                    return false;
                }

                Span<byte> probe = stackalloc byte[1];
                stream.Seek(start, SeekOrigin.Begin);
                if (stream.Read(probe) == 1)
                {
                    return true;
                }

                errorCode = Directory.Exists(procDir) ? LinuxErrorAcces : LinuxErrorSrch;
                return false;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                errorCode = LinuxErrorSrch;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                errorCode = LinuxErrorAcces;
                return false;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException)
            {
                errorCode = Directory.Exists(procDir) ? LinuxErrorAcces : LinuxErrorSrch;
                return false;
            }
        }

        public static List<(long Address, long Size, long RegionEnd)> EnumerateReadableChunks(ProcessMemoryHandle handle, int chunkSize)
        {
            ArgumentNullException.ThrowIfNull(handle);
            SafeProcessHandle? safeHandle = handle.SafeNativeHandle;
            var chunks = new List<(long Address, long Size, long RegionEnd)>();
            if (safeHandle != null && !safeHandle.IsInvalid && !safeHandle.IsClosed)
            {
                long address = 0;
                while (address < 0x7FFFFFFFFFFFL)
                {
                    int result = VirtualQueryEx(safeHandle, (IntPtr)address, out MemoryBasicInformation info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation>());
                    if (result == 0)
                    {
                        break;
                    }

                    long baseAddress = info.BaseAddress.ToInt64();
                    long size = info.RegionSize.ToInt64();
                    if (size <= 0)
                    {
                        break;
                    }

                    uint protect = info.Protect & 0xFF;
                    bool readable = info.State == 0x1000 && (info.Type == 0x20000 || info.Type == 0x40000)
                        && (info.Protect & 0x100) == 0 && protect != 0x01;
                    if (readable)
                    {
                        AddChunks(chunks, baseAddress, baseAddress + size, chunkSize);
                    }

                    address = baseAddress + size;
                }

                return chunks;
            }

            AddLinuxChunks(handle, chunks, chunkSize);
            return chunks;
        }

        public static bool TryRead(ProcessMemoryHandle handle, long address, byte[] buffer, int length)
        {
            ArgumentNullException.ThrowIfNull(handle);
            SafeProcessHandle? safeHandle = handle.SafeNativeHandle;
            if (length <= 0 || length > buffer.Length)
            {
                return false;
            }

            if (safeHandle != null && !safeHandle.IsInvalid && !safeHandle.IsClosed)
            {
                return ReadProcessMemory(safeHandle, (IntPtr)address, buffer, (IntPtr)length, out IntPtr read) && read.ToInt64() == length;
            }

            FileStream? stream = handle.MemoryStream;
            if (stream == null)
            {
                return false;
            }

            try
            {
                stream.Seek(address, SeekOrigin.Begin);
                int total = 0;
                while (total < length)
                {
                    int read = stream.Read(buffer, total, length - total);
                    if (read <= 0)
                    {
                        return false;
                    }

                    total += read;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }

        private static void AddChunks(List<(long Address, long Size, long RegionEnd)> chunks, long start, long end, int chunkSize)
        {
            for (long offset = 0; offset < end - start; offset += chunkSize)
            {
                chunks.Add((start + offset, Math.Min(chunkSize, end - start - offset), end));
            }
        }

        private static void AddLinuxChunks(ProcessMemoryHandle handle, List<(long Address, long Size, long RegionEnd)> chunks, int chunkSize)
        {
            try
            {
                using var reader = new StreamReader($"/proc/{handle.ProcessId}/maps");
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (IsWritableAnonymousRegion(line)
                        && TryParseRange(line, out long start, out long end))
                    {
                        AddChunks(chunks, start, end, chunkSize);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static bool IsWritableAnonymousRegion(string line)
        {
            int permissions = line.IndexOf(' ');
            if (permissions < 0 || permissions + 4 >= line.Length)
            {
                return false;
            }

            if (line[permissions + 1] != 'r' || line[permissions + 2] != 'w')
            {
                return false;
            }

            int path = permissions + 5;
            for (int field = 0; field < 3 && path >= 0; field++)
            {
                path = line.IndexOf(' ', path);
            }

            if (path < 0)
            {
                return true;
            }

            string name = line.AsSpan(path + 1).TrimStart().ToString();
            return name.Length == 0
                || (!name.StartsWith('[') && !name.StartsWith("/dev/", StringComparison.Ordinal)
                    && !name.StartsWith("/proc/", StringComparison.Ordinal) && !name.StartsWith("/sys/", StringComparison.Ordinal));
        }

        private static bool TryParseRange(string line, out long start, out long end)
        {
            start = 0;
            end = 0;
            int separator = line.IndexOf('-');
            int space = line.IndexOf(' ');
            return separator > 0
                && space > separator
                && long.TryParse(line.AsSpan(0, separator), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out start)
                && long.TryParse(line.AsSpan(separator + 1, space - separator - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out end)
                && end > start;
        }
    }
}
