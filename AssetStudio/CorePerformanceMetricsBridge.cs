#nullable enable
using System;
using AssetStudio.Performance;

namespace AssetStudio;

public static class CorePerformanceMetricsBridge
{
    public static void PopulateCoreRuntimeMetrics(PerformanceMetricSnapshotBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var handlePool = CentralFileHandlePool.Default;
        builder.PooledOpenHandles = Math.Max(0, handlePool.ActiveOpenHandleCount);
        builder.PooledRegisteredEntries = Math.Max(0, handlePool.RegisteredEntryCount);
        builder.PoolEvictionCount = Math.Max(0L, handlePool.EvictionCount);
        builder.PoolReopenCount = Math.Max(0L, handlePool.ReopenCount);

        builder.BlockStreamCachedBytes = Math.Max(0L, UnityFsBlockStream.GlobalCachedBytes);

        builder.DecompressedBlockReads = Math.Max(
            builder.DecompressedBlockReads,
            Math.Max(0L, BundleBlockCacheEngine.GlobalDecompressedBlockReads));
        builder.DecompressedBytes = Math.Max(
            builder.DecompressedBytes,
            Math.Max(0L, BundleBlockCacheEngine.GlobalDecompressedBytes));
        builder.DirectZeroCopyReadBytes = Math.Max(
            builder.DirectZeroCopyReadBytes,
            Math.Max(0L, BundleBlockCacheEngine.GlobalDirectZeroCopyReadBytes));
    }
}
