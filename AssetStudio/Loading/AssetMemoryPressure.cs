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
    private class MEMORYSTATUSEX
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
        public MEMORYSTATUSEX()
        {
            dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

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
                    if (line.StartsWith("MemAvailable:"))
                    {
                        memAvailable = ParseMeminfoValue(line);
                    }
                    else if (line.StartsWith("SwapFree:"))
                    {
                        swapFree = ParseMeminfoValue(line);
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

    private static ulong ParseMeminfoValue(string line)
    {
        var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && ulong.TryParse(parts[1], out var kb))
        {
            return kb * 1024;
        }
        return 0;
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

        var currentTime = Environment.TickCount64;
        var prevTime = System.Threading.Interlocked.Read(ref lastGCCollectTime);
        if (currentTime - prevTime >= 5000 &&
            System.Threading.Interlocked.CompareExchange(ref lastGCCollectTime, currentTime, prevTime) == prevTime)
        {
            EvictLruCachesAcrossAllManagers(150);
            UnityFsBlockStream.TrimGlobalCache(0);
            BigArrayPool<byte>.TrimLargeBuffers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        if (TryGetMemoryLoadPercent(out memoryLoadPercent) && memoryLoadPercent >= limitPercent)
        {
            bool isRealPressure = true;
            const ulong minAvailableCommitBytes = 1536UL * 1024UL * 1024UL; // 1.5 GB

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var memStatus = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(memStatus))
                {
                    if (memStatus.ullAvailPageFile >= minAvailableCommitBytes)
                    {
                        isRealPressure = false;
                    }
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (TryGetLinuxAvailableMemory(out var availableBytes))
                {
                    if (availableBytes >= minAvailableCommitBytes)
                    {
                        isRealPressure = false;
                    }
                }
            }

            if (isRealPressure)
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
