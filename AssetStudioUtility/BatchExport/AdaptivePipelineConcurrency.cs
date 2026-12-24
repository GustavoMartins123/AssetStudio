#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Scheduling;

namespace AssetStudio.BatchExport
{
    /// <summary>
    /// Concurrency and backpressure sizing plan derived from independent input/output storage media
    /// characteristics, CPU parallelism, and available memory headroom.
    /// </summary>
    public readonly record struct PipelineStageConcurrency(
        int DiscoveryAndResolve,
        int ReadAndLoad,
        int DecodeAndConvert,
        int Encode,
        int Write,
        int Validate,
        int BoundedQueueCapacity,
        long MaxPendingWriteBytes,
        StorageMediaKind InputStorageKind,
        StorageMediaKind OutputStorageKind);

    /// <summary>
    /// Physical locality key identifying an asset's source serialized file and byte offset.
    /// </summary>
    public readonly record struct SourceLocalityKey(SerializedFile? SourceFile, long ByteStart);

    /// <summary>
    /// Pairs a locality-sorted item with its original canonical index so deterministic output order can be restored.
    /// </summary>
    public readonly record struct LocalityOrderedItem<T>(T Item, int CanonicalIndex, SourceLocalityKey Key);

    /// <summary>
    /// Computes storage- and memory-aware stage concurrency settings and source-locality ordering helpers.
    /// </summary>
    public static class AdaptivePipelineConcurrency
    {
        private const long DefaultEstimatedBytesPerItem = 4L * 1024 * 1024;
        private const long MinEstimatedItemBytes = 64L * 1024;
        private const long MinPendingWriteFloorBytes = 8L * 1024 * 1024;
        private const long DefaultFallbackAvailableMemoryBytes = 256L * 1024 * 1024;

        public static PipelineStageConcurrency Calculate(
            string? inputPath,
            string? outputPath,
            long estimatedBytesPerItem = DefaultEstimatedBytesPerItem,
            int? maxDegreeOfParallelism = null,
            MemoryBudgetTracker? memoryBudget = null)
        {
            StorageIoProfile inputProfile = StorageVolumeProfiler.GetProfileForPath(inputPath);
            StorageIoProfile outputProfile = StorageVolumeProfiler.GetProfileForPath(outputPath);

            int processorCount = Math.Max(1, GlobalWorkloadCoordinator.Default.EffectiveCpuCores);
            int downstreamHint = maxDegreeOfParallelism.HasValue && maxDegreeOfParallelism.Value > 0
                ? maxDegreeOfParallelism.Value
                : 0;
            string? inputVolumeKey = TryGetVolumeKey(inputPath);
            int coordinatedCpu = GlobalWorkloadCoordinator.Default.GetEffectiveConcurrency(
                WorkloadKind.CpuBound,
                WorkloadPriority.Background,
                downstreamCapacityHint: downstreamHint);
            int coordinatedIo = GlobalWorkloadCoordinator.Default.GetEffectiveConcurrency(
                WorkloadKind.IoBound,
                WorkloadPriority.Background,
                volumeKey: inputVolumeKey,
                downstreamCapacityHint: downstreamHint);
            int? maxCpuConcurrency;
            int? maxIoConcurrency;
            long availableMemoryBytes;

            if (memoryBudget != null)
            {
                MemoryBudgetSnapshot snapshot = memoryBudget.GetSnapshot();
                long exportCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
                long totalRemaining = Math.Max(0L, snapshot.EffectiveMaxTotalMemoryBytes - snapshot.CurrentReservedBytes);
                long effectiveTotal = totalRemaining > 0 ? totalRemaining : snapshot.EffectiveMaxTotalMemoryBytes;
                availableMemoryBytes = exportCap > 0 ? Math.Min(exportCap, effectiveTotal) : effectiveTotal;
                maxCpuConcurrency = Math.Max(1, Math.Min(memoryBudget.EffectiveMaxCpuConcurrency, coordinatedCpu));
                maxIoConcurrency = Math.Max(1, Math.Min(memoryBudget.EffectiveMaxIoConcurrency, coordinatedIo));
            }
            else
            {
                GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
                long totalAvailable = gcInfo.TotalAvailableMemoryBytes > 0
                    ? gcInfo.TotalAvailableMemoryBytes
                    : DefaultFallbackAvailableMemoryBytes;
                availableMemoryBytes = Math.Max(MinEstimatedItemBytes, totalAvailable / 4);
                maxCpuConcurrency = Math.Max(1, coordinatedCpu);
                maxIoConcurrency = Math.Max(1, coordinatedIo);
            }

            return CalculateForMedia(
                inputProfile.MediaKind,
                outputProfile.MediaKind,
                availableMemoryBytes,
                estimatedBytesPerItem,
                processorCount,
                maxDegreeOfParallelism,
                maxCpuConcurrency,
                maxIoConcurrency);
        }

        internal static PipelineStageConcurrency CalculateForMedia(
            StorageMediaKind inputStorageKind,
            StorageMediaKind outputStorageKind,
            long availableMemoryBytes,
            long estimatedBytesPerItem,
            int processorCount,
            int? maxDegreeOfParallelism = null,
            int? maxCpuConcurrency = null,
            int? maxIoConcurrency = null)
        {
            int cores = Math.Max(1, processorCount);
            int effectiveDop = maxDegreeOfParallelism.HasValue
                ? Math.Max(1, maxDegreeOfParallelism.Value)
                : cores;
            int cpuCap = maxCpuConcurrency.HasValue
                ? Math.Clamp(maxCpuConcurrency.Value, 1, effectiveDop)
                : effectiveDop;
            int ioCap = maxIoConcurrency.HasValue
                ? Math.Clamp(maxIoConcurrency.Value, 1, effectiveDop)
                : effectiveDop;

            long safeAvailableBytes = Math.Max(MinEstimatedItemBytes, availableMemoryBytes);
            long safeItemBytes = Math.Max(
                MinEstimatedItemBytes,
                estimatedBytesPerItem > 0 ? estimatedBytesPerItem : DefaultEstimatedBytesPerItem);

            int memoryLimitedWorkers = (int)Math.Clamp(safeAvailableBytes / safeItemBytes, 1L, effectiveDop);

            int readConcurrency = Math.Clamp(GetReadConcurrencyForMedia(inputStorageKind, cores), 1, ioCap);
            int writeConcurrency = Math.Clamp(GetWriteConcurrencyForMedia(outputStorageKind, cores), 1, ioCap);
            int decodeConcurrency = Math.Clamp(Math.Min(cpuCap, memoryLimitedWorkers), 1, cpuCap);
            int encodeConcurrency = Math.Clamp(Math.Min(cpuCap, memoryLimitedWorkers), 1, cpuCap);
            int discoveryConcurrency = Math.Clamp(Math.Min(readConcurrency, memoryLimitedWorkers), 1, cpuCap);
            int validateConcurrency = Math.Clamp(Math.Min(writeConcurrency, memoryLimitedWorkers), 1, cpuCap);

            long rawPendingBudget = Math.Max(1L, safeAvailableBytes / 4);
            long scaledWorkerBudget = SaturatingMultiply(safeItemBytes, Math.Max(1L, (long)decodeConcurrency + writeConcurrency) * 2L);
            long pendingCeiling = Math.Max(MinPendingWriteFloorBytes, scaledWorkerBudget);
            long maxPendingWriteBytes = safeAvailableBytes >= MinPendingWriteFloorBytes
                ? Math.Clamp(rawPendingBudget, MinPendingWriteFloorBytes, Math.Max(MinPendingWriteFloorBytes, Math.Min(rawPendingBudget, pendingCeiling)))
                : Math.Max(1L, safeAvailableBytes / 2);

            int maxStageWorkers = Math.Max(readConcurrency, Math.Max(decodeConcurrency, Math.Max(encodeConcurrency, writeConcurrency)));
            int boundedQueueCapacity = Math.Max(2, maxStageWorkers * 2);

            return new PipelineStageConcurrency(
                DiscoveryAndResolve: discoveryConcurrency,
                ReadAndLoad: readConcurrency,
                DecodeAndConvert: decodeConcurrency,
                Encode: encodeConcurrency,
                Write: writeConcurrency,
                Validate: validateConcurrency,
                BoundedQueueCapacity: boundedQueueCapacity,
                MaxPendingWriteBytes: maxPendingWriteBytes,
                InputStorageKind: inputStorageKind,
                OutputStorageKind: outputStorageKind);
        }

        /// <summary>
        /// Groups items by source <see cref="SerializedFile"/> reference (preserving first-seen file order)
        /// and sorts within each file by <c>ByteStart</c> ascending while preserving each item's canonical index.
        /// </summary>
        public static IReadOnlyList<LocalityOrderedItem<T>> OrderBySourceLocality<T>(
            IReadOnlyList<T> items,
            Func<T, SerializedFile?> sourceFileSelector,
            Func<T, long> byteStartSelector)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(sourceFileSelector);
            ArgumentNullException.ThrowIfNull(byteStartSelector);

            if (items.Count == 0)
            {
                return Array.Empty<LocalityOrderedItem<T>>();
            }

            var fileOrder = new Dictionary<SerializedFile, int>(ReferenceEqualityComparer.Instance);
            var keyed = new (LocalityOrderedItem<T> Entry, int FileOrderIndex)[items.Count];
            int nextFileOrder = 0;

            for (int i = 0; i < items.Count; i++)
            {
                T item = items[i];
                SerializedFile? sourceFile = sourceFileSelector(item);
                long byteStart = byteStartSelector(item);
                int groupIndex;

                if (sourceFile == null)
                {
                    groupIndex = int.MaxValue;
                }
                else if (!fileOrder.TryGetValue(sourceFile, out groupIndex))
                {
                    groupIndex = nextFileOrder++;
                    fileOrder.Add(sourceFile, groupIndex);
                }

                keyed[i] = (new LocalityOrderedItem<T>(item, i, new SourceLocalityKey(sourceFile, byteStart)), groupIndex);
            }

            Array.Sort(keyed, static (a, b) =>
            {
                int fileCmp = a.FileOrderIndex.CompareTo(b.FileOrderIndex);
                if (fileCmp != 0)
                {
                    return fileCmp;
                }

                int offsetCmp = a.Entry.Key.ByteStart.CompareTo(b.Entry.Key.ByteStart);
                if (offsetCmp != 0)
                {
                    return offsetCmp;
                }

                return a.Entry.CanonicalIndex.CompareTo(b.Entry.CanonicalIndex);
            });

            var result = new LocalityOrderedItem<T>[keyed.Length];
            for (int i = 0; i < keyed.Length; i++)
            {
                result[i] = keyed[i].Entry;
            }

            return result;
        }

        private static int GetReadConcurrencyForMedia(StorageMediaKind mediaKind, int cores) => mediaKind switch
        {
            StorageMediaKind.Hdd => 1,
            StorageMediaKind.ExternalRemovable => Math.Min(2, cores),
            StorageMediaKind.Network => Math.Clamp(cores / 2, 1, 4),
            StorageMediaKind.SataSsd => Math.Clamp(cores, 2, 8),
            StorageMediaKind.NvmeSsd => Math.Clamp(cores, 4, 16),
            _ => Math.Clamp(cores, 1, 4)
        };

        private static int GetWriteConcurrencyForMedia(StorageMediaKind mediaKind, int cores) => mediaKind switch
        {
            StorageMediaKind.Hdd => 1,
            StorageMediaKind.ExternalRemovable => 1,
            StorageMediaKind.Network => Math.Clamp(cores / 4, 1, 2),
            StorageMediaKind.SataSsd => Math.Clamp(cores / 2, 1, 4),
            StorageMediaKind.NvmeSsd => Math.Clamp(cores / 2, 2, 8),
            _ => Math.Clamp(cores / 2, 1, 2)
        };

        private static string? TryGetVolumeKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return Path.GetPathRoot(Path.GetFullPath(path));
            }
            catch
            {
                return null;
            }
        }

        private static long SaturatingMultiply(long a, long b)
        {
            if (a <= 0 || b <= 0)
            {
                return 0;
            }

            return a > long.MaxValue / b ? long.MaxValue : a * b;
        }
    }
}
