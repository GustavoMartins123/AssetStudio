#nullable enable
using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Avalonia.Services;

public sealed record MemoryReclaimResult(
    long ManagedHeapBytesBefore,
    long ManagedHeapBytesAfter,
    long WorkingSetBytesBefore,
    long WorkingSetBytesAfter,
    long PrivateBytesBefore,
    long PrivateBytesAfter,
    bool TrimmedOsWorkingSet);

/// <summary>
/// Releases process-wide session caches, compacts the managed LOH across two aggressive GC passes,
/// and trims the OS working set after a project session closes.
/// </summary>
public static class ProjectSessionMemoryReclaimer
{
    private static readonly object s_scheduleLock = new();
    private static readonly object s_reclaimExecutionLock = new();
    private static Task<MemoryReclaimResult>? s_pendingScheduledTask;
    private static bool s_pendingClearSharedCaches;
    private static bool s_pendingTrimOsWorkingSet;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        nuint dwMinimumWorkingSetSize,
        nuint dwMaximumWorkingSetSize,
        uint flags);

    public static MemoryReclaimResult ReclaimAfterProjectClose(
        bool clearSharedCaches = true,
        bool trimOsWorkingSet = true)
    {
        return ReclaimAfterProjectCloseCore(
            clearSharedCaches: clearSharedCaches,
            trimOsWorkingSet: trimOsWorkingSet,
            forceGlobalCaches: false);
    }

    internal static MemoryReclaimResult ReclaimAfterProjectClose(
        bool clearSharedCaches,
        bool trimOsWorkingSet,
        bool forceGlobalCaches)
    {
        return ReclaimAfterProjectCloseCore(
            clearSharedCaches: clearSharedCaches,
            trimOsWorkingSet: trimOsWorkingSet,
            forceGlobalCaches: forceGlobalCaches);
    }

    private static MemoryReclaimResult ReclaimAfterProjectCloseCore(
        bool clearSharedCaches,
        bool trimOsWorkingSet,
        bool forceGlobalCaches)
    {
        lock (s_reclaimExecutionLock)
        {
            var before = CaptureMemorySnapshot();

            if (clearSharedCaches && (forceGlobalCaches || !ActiveSessionRegistry.HasActiveSessions))
            {
                ClearSharedSessionCaches();
            }

            RunAggressiveCompactingGc();

            bool trimmedWorkingSet = trimOsWorkingSet && TryTrimOsWorkingSet();

            var after = CaptureMemorySnapshot();

            return new MemoryReclaimResult(
                ManagedHeapBytesBefore: before.ManagedBytes,
                ManagedHeapBytesAfter: after.ManagedBytes,
                WorkingSetBytesBefore: before.WorkingSetBytes,
                WorkingSetBytesAfter: after.WorkingSetBytes,
                PrivateBytesBefore: before.PrivateBytes,
                PrivateBytesAfter: after.PrivateBytes,
                TrimmedOsWorkingSet: trimmedWorkingSet);
        }
    }

    public static Task<MemoryReclaimResult> SchedulePostCloseReclaimAsync(
        int delayMs = 150,
        bool clearSharedCaches = true,
        bool trimOsWorkingSet = true)
    {
        int effectiveDelayMs = Math.Max(0, delayMs);

        lock (s_scheduleLock)
        {
            if (s_pendingScheduledTask != null)
            {
                s_pendingClearSharedCaches |= clearSharedCaches;
                s_pendingTrimOsWorkingSet |= trimOsWorkingSet;
                return s_pendingScheduledTask;
            }

            s_pendingClearSharedCaches = clearSharedCaches;
            s_pendingTrimOsWorkingSet = trimOsWorkingSet;

            Task<MemoryReclaimResult>? createdTask = null;
            createdTask = Task.Run(async () =>
            {
                if (effectiveDelayMs > 0)
                {
                    await Task.Delay(effectiveDelayMs).ConfigureAwait(false);
                }

                bool runClearSharedCaches;
                bool runTrimOsWorkingSet;
                lock (s_scheduleLock)
                {
                    runClearSharedCaches = s_pendingClearSharedCaches;
                    runTrimOsWorkingSet = s_pendingTrimOsWorkingSet;
                    if (ReferenceEquals(s_pendingScheduledTask, createdTask))
                    {
                        s_pendingScheduledTask = null;
                    }
                }

                try
                {
                    return ReclaimAfterProjectClose(
                        clearSharedCaches: runClearSharedCaches,
                        trimOsWorkingSet: runTrimOsWorkingSet);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Warning($"Post-close memory reclaim failed: {ex.Message}");
                    throw;
                }
            });

            s_pendingScheduledTask = createdTask;
            return createdTask;
        }
    }

    private static void ClearSharedSessionCaches()
    {
        TryExecute(static () => AssetsManager.TrimGlobalCaches());
        TryExecute(static () => AddressablesCatalogDependencyResolver.ClearCache());
        TryExecute(static () => SerializedShaderPreview.ClearSharedSegmentCache());
        TryExecute(static () => ShaderPreviewSceneCache.Shared.Clear());
        TryExecute(static () => SpriteHelper.ClearAtlasCache());
        TryExecute(static () => AssetExportHelper.ClearShaderGuidCache());
        TryExecute(static () => Scene3DSceneBuilder.ClearStaticLightingCache());
        TryExecute(static () => DecryptionHelper.ClearSessionCaches());
        TryExecute(static () => AssetHandle.ClearSourceHashCache());
        TryExecute(static () => SqliteConnection.ClearAllPools());
    }

    private static void RunAggressiveCompactingGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static bool TryTrimOsWorkingSet()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            return SetProcessWorkingSetSizeEx(process.Handle, nuint.MaxValue, nuint.MaxValue, 0);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Working set trim failed: {ex.Message}");
            return false;
        }
    }

    private static (long ManagedBytes, long WorkingSetBytes, long PrivateBytes) CaptureMemorySnapshot()
    {
        long managedBytes = GC.GetTotalMemory(forceFullCollection: false);
        try
        {
            using var process = Process.GetCurrentProcess();
            return (managedBytes, process.WorkingSet64, process.PrivateMemorySize64);
        }
        catch
        {
            return (managedBytes, 0L, 0L);
        }
    }

    private static void TryExecute(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Shared cache cleanup step failed during memory reclaim: {ex.Message}");
        }
    }
}
