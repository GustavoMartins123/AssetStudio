#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Threading;
using AssetStudio.Caching;
using AssetStudio.Performance;
using AssetStudio.Processes;
using AssetStudio.Scheduling;

namespace AssetStudio.Tests.Endurance;

public sealed class EnduranceMonitorContext
{
    public Func<long>? TrackedCacheBytesProvider { get; set; }
    public Func<(bool Available, long UsedBytes, long ResidentCount)>? VramProvider { get; set; }
    public Func<(int ActiveLeases, int PooledDevices, long Discards, int ShaderTexCount, long ShaderTexBytes)>? GraphicsProvider { get; set; }
    public Func<long>? BufferBytesProvider { get; set; }
    public Func<int>? EventSubscriptionsProvider { get; set; }
    public Func<int>? PendingTasksProvider { get; set; }
    public string? IsolatedTempRoot { get; set; }
    public Func<(long OpenedConnections, int ResidualWalShm, int PendingWrites)>? SqliteProvider { get; set; }
}

public sealed record EnduranceResourceSample(
    DateTimeOffset CapturedUtc,
    int StepIndex,
    string Label,
    long ManagedHeapBytes,
    long GcCommittedBytes,
    long GcFragmentedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    long PrivateMemoryBytes,
    long NativeHeapEstimateBytes,
    long WorkingSetBytes,
    bool VramAvailable,
    long VramUsedBytes,
    long VramResidentCount,
    int PooledFileHandles,
    int OsFileHandles,
    int ProcessThreadCount,
    int ThreadPoolThreadCount,
    long ActiveTimerCount,
    long PendingWorkItemCount,
    int CoordinatorQueuedTasks,
    int ActiveOperationCount,
    int TrackedChildProcessCount,
    int EventSubscriptionCount,
    int GraphicsActiveLeases,
    int GraphicsPooledDevices,
    long GraphicsDeviceDiscards,
    int ShaderCacheTextureCount,
    long ShaderCacheTextureBytes,
    long BufferRetainedBytes,
    int TempFileCount,
    long TempFileBytes,
    long SqliteReadConnectionsOpened,
    int SqliteResidualWalShmFiles,
    int SqlitePendingWrites,
    long TrackedCacheBytes);

public static class EnduranceResourceMonitor
{
    public static EnduranceResourceSample CaptureSample(
        int stepIndex,
        string label,
        EnduranceMonitorContext? context = null,
        bool forceFullGc = false)
    {
        if (forceFullGc)
        {
            ForceCompactingGc();
        }

        long managedHeapBytes = GC.GetTotalMemory(forceFullCollection: false);
        GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
        long gcCommittedBytes = Math.Max(0L, gcInfo.TotalCommittedBytes);
        long gcFragmentedBytes = Math.Max(0L, gcInfo.FragmentedBytes);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);

        long privateMemoryBytes;
        long workingSetBytes;
        int osFileHandles;
        int processThreadCount;
        using (var process = Process.GetCurrentProcess())
        {
            process.Refresh();
            privateMemoryBytes = SafeReadLong(() => process.PrivateMemorySize64);
            workingSetBytes = SafeReadLong(() => process.WorkingSet64);
            osFileHandles = ReadOsFileHandleCount(process);
            processThreadCount = SafeReadInt(() => process.Threads.Count);
        }

        long nativeHeapEstimateBytes = Math.Max(0L, privateMemoryBytes - gcCommittedBytes);

        var metricsBuilder = new PerformanceMetricSnapshotBuilder();
        CorePerformanceMetricsBridge.PopulateCoreRuntimeMetrics(metricsBuilder);
        int pooledFileHandles = Math.Max(0, metricsBuilder.PooledOpenHandles);

        GlobalCacheTelemetrySnapshot cacheSnapshot = CacheCoordinatorRegistry.Default.CaptureGlobalSnapshot();
        long trackedCacheBytes = Math.Max(
            0L,
            context?.TrackedCacheBytesProvider?.Invoke()
                ?? Math.Max(metricsBuilder.BlockStreamCachedBytes, cacheSnapshot.ResidentBytes));

        (bool vramAvailable, long vramUsedBytes, long vramResidentCount) = context?.VramProvider != null
            ? context.VramProvider()
            : (false, 0L, 0L);

        (int graphicsActiveLeases, int graphicsPooledDevices, long graphicsDeviceDiscards, int shaderTexCount, long shaderTexBytes) =
            context?.GraphicsProvider != null
                ? context.GraphicsProvider()
                : (0, 0, 0L, 0, 0L);

        long bufferRetainedBytes = Math.Max(0L, context?.BufferBytesProvider?.Invoke() ?? 0L);
        int eventSubscriptionCount = Math.Max(0, context?.EventSubscriptionsProvider?.Invoke() ?? 0);

        CoordinatorTelemetrySnapshot coordinatorSnapshot = GlobalWorkloadCoordinator.Default.GetTelemetrySnapshot();
        int coordinatorQueuedTasks = Math.Max(
            0,
            context?.PendingTasksProvider != null
                ? context.PendingTasksProvider()
                : coordinatorSnapshot.TotalQueuedOperations);
        int activeOperationCount = Math.Max(0, coordinatorSnapshot.GlobalActiveWorkers);
        int trackedChildProcessCount = Math.Max(0, ManagedChildProcessRegistry.ActiveCount);

        int threadPoolThreadCount = ThreadPool.ThreadCount;
        long activeTimerCount = System.Threading.Timer.ActiveCount;
        long pendingWorkItemCount = ThreadPool.PendingWorkItemCount;

        (int tempFileCount, long tempFileBytes) = MeasureDirectoryFiles(context?.IsolatedTempRoot);

        (long sqliteOpened, int sqliteResidualWalShm, int sqlitePendingWrites) = context?.SqliteProvider != null
            ? context.SqliteProvider()
            : (0L, CountSqliteWalShmFiles(context?.IsolatedTempRoot), 0);

        return new EnduranceResourceSample(
            CapturedUtc: DateTimeOffset.UtcNow,
            StepIndex: stepIndex,
            Label: label ?? string.Empty,
            ManagedHeapBytes: Math.Max(0L, managedHeapBytes),
            GcCommittedBytes: gcCommittedBytes,
            GcFragmentedBytes: gcFragmentedBytes,
            Gen0Collections: gen0,
            Gen1Collections: gen1,
            Gen2Collections: gen2,
            PrivateMemoryBytes: Math.Max(0L, privateMemoryBytes),
            NativeHeapEstimateBytes: nativeHeapEstimateBytes,
            WorkingSetBytes: Math.Max(0L, workingSetBytes),
            VramAvailable: vramAvailable,
            VramUsedBytes: Math.Max(0L, vramUsedBytes),
            VramResidentCount: Math.Max(0L, vramResidentCount),
            PooledFileHandles: pooledFileHandles,
            OsFileHandles: Math.Max(0, osFileHandles),
            ProcessThreadCount: Math.Max(0, processThreadCount),
            ThreadPoolThreadCount: Math.Max(0, threadPoolThreadCount),
            ActiveTimerCount: Math.Max(0L, activeTimerCount),
            PendingWorkItemCount: Math.Max(0L, pendingWorkItemCount),
            CoordinatorQueuedTasks: coordinatorQueuedTasks,
            ActiveOperationCount: activeOperationCount,
            TrackedChildProcessCount: trackedChildProcessCount,
            EventSubscriptionCount: eventSubscriptionCount,
            GraphicsActiveLeases: Math.Max(0, graphicsActiveLeases),
            GraphicsPooledDevices: Math.Max(0, graphicsPooledDevices),
            GraphicsDeviceDiscards: Math.Max(0L, graphicsDeviceDiscards),
            ShaderCacheTextureCount: Math.Max(0, shaderTexCount),
            ShaderCacheTextureBytes: Math.Max(0L, shaderTexBytes),
            BufferRetainedBytes: bufferRetainedBytes,
            TempFileCount: Math.Max(0, tempFileCount),
            TempFileBytes: Math.Max(0L, tempFileBytes),
            SqliteReadConnectionsOpened: Math.Max(0L, sqliteOpened),
            SqliteResidualWalShmFiles: Math.Max(0, sqliteResidualWalShm),
            SqlitePendingWrites: Math.Max(0, sqlitePendingWrites),
            TrackedCacheBytes: trackedCacheBytes);
    }

    public static void ForceCompactingGc()
    {
        for (int pass = 0; pass < 2; pass++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    public static int CountEventSubscribers(object target, params string[] eventFieldNames)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (eventFieldNames == null || eventFieldNames.Length == 0)
        {
            return 0;
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        int total = 0;

        for (int i = 0; i < eventFieldNames.Length; i++)
        {
            string fieldName = eventFieldNames[i];
            if (string.IsNullOrWhiteSpace(fieldName))
            {
                continue;
            }

            Type? currentType = target.GetType();
            while (currentType != null && currentType != typeof(object))
            {
                FieldInfo? field = currentType.GetField(fieldName, flags);
                if (field != null && typeof(Delegate).IsAssignableFrom(field.FieldType))
                {
                    if (field.GetValue(target) is Delegate handler)
                    {
                        total += handler.GetInvocationList().Length;
                    }
                }

                currentType = currentType.BaseType;
            }
        }

        return total;
    }

    public static (int FileCount, long TotalBytes) MeasureDirectoryFiles(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return (0, 0L);
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        int fileCount = 0;
        long totalBytes = 0L;
        var root = new DirectoryInfo(directoryPath);
        foreach (FileInfo file in root.EnumerateFiles("*", options))
        {
            try
            {
                long length = file.Length;
                fileCount++;
                totalBytes += length;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
            {
            }
        }

        return (fileCount, totalBytes);
    }

    public static int CountSqliteWalShmFiles(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return 0;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        int count = 0;
        foreach (string path in Directory.EnumerateFiles(directoryPath, "*", options))
        {
            if (path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    private static int ReadOsFileHandleCount(Process process)
    {
        if (OperatingSystem.IsLinux())
        {
            int fdCount = CountDirectoryEntriesSafe("/proc/self/fd");
            if (fdCount > 0)
            {
                return Math.Max(0, fdCount - 1);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            int fdCount = CountDirectoryEntriesSafe("/dev/fd");
            if (fdCount > 0)
            {
                return Math.Max(0, fdCount - 1);
            }
        }

        return SafeReadInt(() => process.HandleCount);
    }

    private static int CountDirectoryEntriesSafe(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return -1;
            }

            int count = 0;
            foreach (string _ in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                count++;
            }

            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return -1;
        }
    }

    private static long SafeReadLong(Func<long> reader)
    {
        try
        {
            return reader();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException or NotSupportedException)
        {
            return 0L;
        }
    }

    private static int SafeReadInt(Func<int> reader)
    {
        try
        {
            return reader();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or PlatformNotSupportedException or NotSupportedException)
        {
            return 0;
        }
    }
}
