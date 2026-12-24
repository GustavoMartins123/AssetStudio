#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Storage;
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
    private static readonly object s_thumbnailStoresLock = new();
    private static readonly List<WeakReference<MultiLevelThumbnailStore>> s_registeredThumbnailStores = new();
    private static readonly List<Task> s_inFlightScheduledTasks = new();
    private static Task<MemoryReclaimResult>? s_pendingScheduledTask;
    private static CancellationTokenSource? s_pendingReclaimCts;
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

    internal static void CancelPendingReclaim()
    {
        CancellationTokenSource? ctsToCancel;
        lock (s_scheduleLock)
        {
            ctsToCancel = s_pendingReclaimCts;
            s_pendingReclaimCts = null;
            s_pendingScheduledTask = null;
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    internal static async Task CancelAndDrainPendingReclaimAsync()
    {
        CancellationTokenSource? ctsToCancel;
        Task[] tasksToAwait;
        lock (s_scheduleLock)
        {
            ctsToCancel = s_pendingReclaimCts;
            s_pendingReclaimCts = null;
            s_pendingScheduledTask = null;
            tasksToAwait = s_inFlightScheduledTasks.Count == 0
                ? Array.Empty<Task>()
                : s_inFlightScheduledTasks.ToArray();
        }

        if (ctsToCancel != null)
        {
            try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (tasksToAwait.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(tasksToAwait).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static MemoryReclaimResult ReclaimAfterProjectCloseCore(
        bool clearSharedCaches,
        bool trimOsWorkingSet,
        bool forceGlobalCaches)
    {
        lock (s_reclaimExecutionLock)
        {
            var before = CaptureMemorySnapshot();

            if (!forceGlobalCaches && ActiveSessionRegistry.HasActiveSessions)
            {
                return new MemoryReclaimResult(
                    ManagedHeapBytesBefore: before.ManagedBytes,
                    ManagedHeapBytesAfter: before.ManagedBytes,
                    WorkingSetBytesBefore: before.WorkingSetBytes,
                    WorkingSetBytesAfter: before.WorkingSetBytes,
                    PrivateBytesBefore: before.PrivateBytes,
                    PrivateBytesAfter: before.PrivateBytes,
                    TrimmedOsWorkingSet: false);
            }

            if (clearSharedCaches && (forceGlobalCaches || !ActiveSessionRegistry.HasActiveSessions))
            {
                ClearSharedSessionCaches();
            }

            if (!forceGlobalCaches && ActiveSessionRegistry.HasActiveSessions)
            {
                var skipped = CaptureMemorySnapshot();
                return new MemoryReclaimResult(
                    ManagedHeapBytesBefore: before.ManagedBytes,
                    ManagedHeapBytesAfter: skipped.ManagedBytes,
                    WorkingSetBytesBefore: before.WorkingSetBytes,
                    WorkingSetBytesAfter: skipped.WorkingSetBytes,
                    PrivateBytesBefore: before.PrivateBytes,
                    PrivateBytesAfter: skipped.PrivateBytes,
                    TrimmedOsWorkingSet: false);
            }

            RunAggressiveCompactingGc();

            bool trimmedWorkingSet = trimOsWorkingSet
                && (forceGlobalCaches || !ActiveSessionRegistry.HasActiveSessions)
                && TryTrimOsWorkingSet();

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
            if (s_pendingScheduledTask != null
                && !s_pendingScheduledTask.IsCompleted
                && s_pendingReclaimCts != null
                && !s_pendingReclaimCts.IsCancellationRequested)
            {
                s_pendingClearSharedCaches |= clearSharedCaches;
                s_pendingTrimOsWorkingSet |= trimOsWorkingSet;
                return s_pendingScheduledTask;
            }

            s_pendingClearSharedCaches = clearSharedCaches;
            s_pendingTrimOsWorkingSet = trimOsWorkingSet;
            var cts = new CancellationTokenSource();
            s_pendingReclaimCts = cts;
            var token = cts.Token;

            Task<MemoryReclaimResult>? createdTask = null;
            createdTask = Task.Run(async () =>
            {
                try
                {
                    if (effectiveDelayMs > 0)
                    {
                        await Task.Delay(effectiveDelayMs, token).ConfigureAwait(false);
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
                        if (ReferenceEquals(s_pendingReclaimCts, cts))
                        {
                            s_pendingReclaimCts = null;
                        }
                    }

                    if (token.IsCancellationRequested || ActiveSessionRegistry.HasActiveSessions)
                    {
                        var snap = CaptureMemorySnapshot();
                        return new MemoryReclaimResult(
                            ManagedHeapBytesBefore: snap.ManagedBytes,
                            ManagedHeapBytesAfter: snap.ManagedBytes,
                            WorkingSetBytesBefore: snap.WorkingSetBytes,
                            WorkingSetBytesAfter: snap.WorkingSetBytes,
                            PrivateBytesBefore: snap.PrivateBytes,
                            PrivateBytesAfter: snap.PrivateBytes,
                            TrimmedOsWorkingSet: false);
                    }

                    return ReclaimAfterProjectClose(
                        clearSharedCaches: runClearSharedCaches,
                        trimOsWorkingSet: runTrimOsWorkingSet);
                }
                catch (OperationCanceledException)
                {
                    var snap = CaptureMemorySnapshot();
                    return new MemoryReclaimResult(
                        ManagedHeapBytesBefore: snap.ManagedBytes,
                        ManagedHeapBytesAfter: snap.ManagedBytes,
                        WorkingSetBytesBefore: snap.WorkingSetBytes,
                        WorkingSetBytesAfter: snap.WorkingSetBytes,
                        PrivateBytesBefore: snap.PrivateBytes,
                        PrivateBytesAfter: snap.PrivateBytes,
                        TrimmedOsWorkingSet: false);
                }
                finally
                {
                    lock (s_scheduleLock)
                    {
                        if (createdTask != null)
                        {
                            s_inFlightScheduledTasks.Remove(createdTask);
                        }
                        if (ReferenceEquals(s_pendingScheduledTask, createdTask))
                        {
                            s_pendingScheduledTask = null;
                        }
                        if (ReferenceEquals(s_pendingReclaimCts, cts))
                        {
                            s_pendingReclaimCts = null;
                        }
                    }
                    try { cts.Dispose(); } catch (ObjectDisposedException) { }
                }
            });

            s_pendingScheduledTask = createdTask;
            s_inFlightScheduledTasks.Add(createdTask);
            return createdTask;
        }
    }

    internal static IDisposable RegisterThumbnailStore(MultiLevelThumbnailStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var entry = new WeakReference<MultiLevelThumbnailStore>(store);
        lock (s_thumbnailStoresLock)
        {
            PruneDeadThumbnailStoresLocked();
            s_registeredThumbnailStores.Add(entry);
        }

        return new ThumbnailStoreRegistration(entry);
    }

    internal static void TrimRegisteredThumbnailCaches(MemoryPressureLevel level, double retentionFactor)
    {
        double clamped = double.IsFinite(retentionFactor) ? Math.Clamp(retentionFactor, 0.0, 1.0) : 1.0;
        var stores = SnapshotRegisteredThumbnailStores();
        for (int i = 0; i < stores.Count; i++)
        {
            var store = stores[i];
            TryExecute(() => store.ResidencyPool.TrimOffViewport(clamped));
            TryExecute(() => store.TrimCompressedToFraction(clamped));
            TryExecute(() => store.TrimMetadataToFraction(clamped));
        }

        if (level is MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical && clamped <= 0.5)
        {
            TryExecute(static () => SpriteHelper.ClearAtlasCache());
        }
    }

    private static List<MultiLevelThumbnailStore> SnapshotRegisteredThumbnailStores()
    {
        lock (s_thumbnailStoresLock)
        {
            var live = new List<MultiLevelThumbnailStore>(s_registeredThumbnailStores.Count);
            for (int i = s_registeredThumbnailStores.Count - 1; i >= 0; i--)
            {
                if (s_registeredThumbnailStores[i].TryGetTarget(out var store))
                {
                    live.Add(store);
                }
                else
                {
                    s_registeredThumbnailStores.RemoveAt(i);
                }
            }

            return live;
        }
    }

    private static void PruneDeadThumbnailStoresLocked()
    {
        for (int i = s_registeredThumbnailStores.Count - 1; i >= 0; i--)
        {
            if (!s_registeredThumbnailStores[i].TryGetTarget(out _))
            {
                s_registeredThumbnailStores.RemoveAt(i);
            }
        }
    }

    private sealed class ThumbnailStoreRegistration : IDisposable
    {
        private WeakReference<MultiLevelThumbnailStore>? _entry;

        public ThumbnailStoreRegistration(WeakReference<MultiLevelThumbnailStore> entry)
        {
            _entry = entry;
        }

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry == null)
            {
                return;
            }

            lock (s_thumbnailStoresLock)
            {
                s_registeredThumbnailStores.Remove(entry);
            }
        }
    }

    private static void ClearSharedSessionCaches()
    {
        TryExecute(static () => AssetsManager.TrimGlobalCaches());
        TryExecute(static () => BigArrayPool<System.Numerics.Vector4>.TrimLargeBuffers());
        TryExecute(static () => BigArrayPool<float>.TrimLargeBuffers());
        TryExecute(static () => BigArrayPool<uint>.TrimLargeBuffers());
        TryExecute(static () => AddressablesCatalogDependencyResolver.ClearCache());
        TryExecute(static () => ShaderPreviewSceneCache.Shared.Clear());
        TryExecute(static () => ShaderArtifactShareHub.ClearDefaultMemoryCaches());
        TryExecute(static () => VideoPreviewService.ClearThumbnailCache());
        TryExecute(static () =>
        {
            var stores = SnapshotRegisteredThumbnailStores();
            for (int i = 0; i < stores.Count; i++)
            {
                stores[i].ClearCaches(clearDisk: false, resetRevisionsAndDependencies: false);
            }
        });
        TryExecute(static () => SpriteHelper.ClearAtlasCache());
        TryExecute(static () => AssetExportHelper.ClearShaderGuidCache());
        TryExecute(static () => Scene3DSceneBuilder.ClearStaticLightingCache());
        TryExecute(static () => DecryptionHelper.ClearSessionCaches());
        TryExecute(static () => AssetHandle.ClearSourceHashCache());
        TryExecute(static () => PngBytesToBitmapConverter.ClearDecodedBitmapCache());
        TryExecute(static () => MaterialEditorPanel.ClearDecodedThumbnailCache());
        TryExecute(static () => ImportHelper.CleanupSessionTempArtifacts());
        TryExecute(static () => SqliteConnection.ClearAllPools());
        TryExecute(static () => ScheduleSafeOrphanTempCleanup());
    }

    private static void ScheduleSafeOrphanTempCleanup()
    {
        StorageBudgetOptions options = TempStorageRouter.Default.GetCurrentOptions();
        if (!options.EnableAutomaticCleanup)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var protectedRoots = TempStorageRouter.Default.GetProtectedRoots();
                var policy = new StorageCleanupPolicy
                {
                    StaleTempMinAge = options.StaleTempMinAge,
                    ExpiredCheckpointMaxAge = options.ExpiredCheckpointMaxAge
                };

                var candidateRoots = new HashSet<string>(
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

                void TryAddCandidate(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        return;
                    }

                    try
                    {
                        string normalized = StoragePathProtection.NormalizeFullPath(raw);
                        if (Directory.Exists(normalized)
                            && StoragePathProtection.HasValidOwnershipMarker(normalized)
                            && !StoragePathProtection.IsProtectedPath(normalized, protectedRoots))
                        {
                            candidateRoots.Add(normalized);
                        }
                    }
                    catch
                    {
                    }
                }

                if (options.ConfiguredTempDirectories != null)
                {
                    foreach (string dir in options.ConfiguredTempDirectories)
                    {
                        TryAddCandidate(dir);
                    }
                }

                string? envDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
                if (!string.IsNullOrWhiteSpace(envDirs))
                {
                    foreach (string dir in envDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        TryAddCandidate(dir);
                    }
                }

                TryAddCandidate(Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR"));

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    TryAddCandidate(Path.Combine(localAppData, "AssetStudio", "Temp"));
                }

                TryAddCandidate(Path.Combine(Path.GetTempPath(), "AssetStudio", "Temp"));

                foreach (string root in candidateRoots)
                {
                    string videoSubDir = Path.Combine(root, "Video");
                    if (!Directory.Exists(videoSubDir)
                        || !StoragePathProtection.HasValidOwnershipMarker(videoSubDir)
                        || StoragePathProtection.IsProtectedPath(videoSubDir, protectedRoots)
                        || StoragePathProtection.HasReparsePointInChain(root, videoSubDir))
                    {
                        continue;
                    }

                    StorageCleanupReport report = SafeStorageCleaner.CleanOwnedDirectory(
                        videoSubDir,
                        policy,
                        additionalProtectedRoots: protectedRoots,
                        isPathActive: VideoPreviewService.IsTempPathActive);
                    if (report.DeletedFiles > 0 || report.DeletedDirectories > 0)
                    {
                        Logger.Debug($"Post-close cleanup removed {report.DeletedFiles} file(s) and {report.DeletedDirectories} dir(s) ({report.ReclaimedBytes} bytes) from '{videoSubDir}'.");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Background orphan temp cleanup failed during memory reclaim: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        });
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
            Logger.Warning($"Working set trim failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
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
            Logger.Warning($"Shared cache cleanup step failed during memory reclaim: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }
}
