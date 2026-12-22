using System;
using System.IO;
using System.Runtime.InteropServices;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal static class AssetMemoryPressure
{
    private const int DefaultMemoryLimitPercent = 90;
    private static long lastGCCollectTime = 0;
    private static int GetConfiguredMemoryLimitPercent()
    {
        var value = Environment.GetEnvironmentVariable("ASSETSTUDIO_MEMORY_LIMIT_PERCENT");
        if (int.TryParse(value, out var configuredValue) && configuredValue > 0)
        {
            return Math.Min(configuredValue, 100);
        }

        return DefaultMemoryLimitPercent;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private static bool TryGetLinuxAvailableMemory(out ulong availableBytes)
    {
        availableBytes = 0;
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                ulong memAvailable = 0;
                ulong swapFree = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    {
                        memAvailable = ParseMeminfoValue(line.AsSpan());
                    }
                    else if (line.StartsWith("SwapFree:", StringComparison.Ordinal))
                    {
                        swapFree = ParseMeminfoValue(line.AsSpan());
                    }
                }
                availableBytes = memAvailable + swapFree;
                return true;
            }
        }
        catch
        {
            // Ignore and fallback
        }
        return false;
    }

    private static ulong ParseMeminfoValue(ReadOnlySpan<char> line)
    {
        int i = 0;
        while (i < line.Length && line[i] != ' ' && line[i] != '\t')
        {
            i++;
        }
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            i++;
        }
        int numStart = i;
        while (i < line.Length && line[i] != ' ' && line[i] != '\t')
        {
            i++;
        }
        if (i > numStart
            && ulong.TryParse(
                line.Slice(numStart, i - numStart),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var kb))
        {
            return kb * 1024UL;
        }
        return 0;
    }

    private static bool IsRealOsMemoryPressure()
    {
        const ulong minAvailableCommitBytes = 1536UL * 1024UL * 1024UL; // 1.5 GB

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var memStatus = new MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
            };
            if (GlobalMemoryStatusEx(ref memStatus) && memStatus.ullAvailPageFile >= minAvailableCommitBytes)
            {
                return false;
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (TryGetLinuxAvailableMemory(out var availableBytes) && availableBytes >= minAvailableCommitBytes)
            {
                return false;
            }
        }

        return true;
    }

    internal static void Check(
        string operation,
        bool disableCheck,
        Func<string, int, int, MemoryPressureResult>? callback,
        Action onContinue,
        Action onStopAndKeep)
    {
        if (disableCheck)
        {
            return;
        }

        var limitPercent = GetConfiguredMemoryLimitPercent();
        if (limitPercent >= 100)
        {
            return;
        }

        if (!TryGetMemoryLoadPercent(out var memoryLoadPercent))
        {
            return;
        }

        if (memoryLoadPercent < limitPercent)
        {
            return;
        }

        bool isRealPressure = IsRealOsMemoryPressure();
        var currentTime = Environment.TickCount64;
        var prevTime = System.Threading.Interlocked.Read(ref lastGCCollectTime);
        if (currentTime - prevTime >= 5000 &&
            System.Threading.Interlocked.CompareExchange(ref lastGCCollectTime, currentTime, prevTime) == prevTime)
        {
            EvictLruCachesAcrossAllManagers(150);
            UnityFsBlockStream.TrimGlobalCache(0);
            BigArrayPool<byte>.TrimLargeBuffers();
            BigArrayPool<uint>.TrimLargeBuffers();

            if (isRealPressure)
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
        }

        if (!isRealPressure)
        {
            return;
        }

        if (TryGetMemoryLoadPercent(out memoryLoadPercent) && memoryLoadPercent >= limitPercent && IsRealOsMemoryPressure())
        {
            if (callback != null)
            {
                var result = callback(operation, memoryLoadPercent, limitPercent);
                if (result == MemoryPressureResult.Continue)
                {
                    onContinue();
                    return;
                }
                else if (result == MemoryPressureResult.StopAndKeep)
                {
                    onStopAndKeep();
                    return;
                }
            }
            throw new MemoryPressureException(operation, memoryLoadPercent, limitPercent);
        }
    }

    private static bool TryGetMemoryLoadPercent(out int memoryLoadPercent)
    {
        memoryLoadPercent = 0;
        var memoryInfo = GC.GetGCMemoryInfo();
        if (memoryInfo.HighMemoryLoadThresholdBytes <= 0 || memoryInfo.MemoryLoadBytes <= 0)
        {
            return false;
        }

        memoryLoadPercent = (int)Math.Ceiling(memoryInfo.MemoryLoadBytes * 100d / memoryInfo.HighMemoryLoadThresholdBytes);
        return true;
    }
}
