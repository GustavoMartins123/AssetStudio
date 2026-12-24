#nullable enable
using K4os.Compression.LZ4;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Performance;

namespace AssetStudio
{
    internal sealed class BundleBlockCacheEngine : IRandomAccessBlockReader, IGlobalBlockCacheOwner, IDisposable
    {
        internal const int MaxPrefetchBlockBytes = 512 * 1024;
        private const int MinCacheSlotsForPrefetch = 3;
        private const int MaxPrefetchDepth = 2;

        private readonly record struct BlockCacheKey(int BlockIndex, long SegmentStart);

        private sealed class ResidentBlockEntry
        {
            public byte[]? Buffer;
            public int Length;
            public int BlockIndex;
            public long SegmentStart;
            public long LastUsedTick;
            public int AccessCount;
            public bool IsProtected;
            public int PinCount;
            public bool Evicted;
            public bool Returned;
            public bool IsPrefetched;
            public bool PrefetchConsumed;
        }

        private struct ResidentBlockLease : IDisposable
        {
            private BundleBlockCacheEngine? _owner;
            private ResidentBlockEntry? _entry;

            public ResidentBlockLease(BundleBlockCacheEngine owner, ResidentBlockEntry entry)
            {
                _owner = owner;
                _entry = entry;
            }

            public int Length => _entry?.Length ?? 0;

            public ReadOnlySpan<byte> Span
            {
                get
                {
                    var entry = _entry;
                    if (entry?.Buffer == null)
                    {
                        return ReadOnlySpan<byte>.Empty;
                    }
                    return entry.Buffer.AsSpan(0, entry.Length);
                }
            }

            public void Dispose()
            {
                var owner = _owner;
                var entry = _entry;
                _owner = null;
                _entry = null;
                if (owner != null && entry != null)
                {
                    owner.ReleaseLease(entry);
                }
            }
        }

        private sealed class InFlightLoad
        {
            public readonly BlockCacheKey Key;
            public readonly bool IsPrefetch;
            public readonly bool HadEvictedState;
            private TaskCompletionSource<bool>? _completion;
            public int WaiterCount;
            public bool IsCompleted;
            public bool RetryRequired;
            public ResidentBlockEntry? ResultEntry;
            public ExceptionDispatchInfo? Error;

            public InFlightLoad(BlockCacheKey key, bool isPrefetch, bool hadEvictedState)
            {
                Key = key;
                IsPrefetch = isPrefetch;
                HadEvictedState = hadEvictedState;
            }

            public TaskCompletionSource<bool>? Completion => Volatile.Read(ref _completion);

            public TaskCompletionSource<bool> GetOrCreateCompletionLocked()
            {
                var existing = _completion;
                if (existing != null)
                {
                    return existing;
                }
                var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _completion, created);
                return created;
            }
        }

        private static long s_globalDecompressedBlockReads;
        private static long s_globalDecompressedBytes;
        private static long s_globalDirectZeroCopyReadBytes;

        internal static long GlobalDecompressedBlockReads => Interlocked.Read(ref s_globalDecompressedBlockReads);
        internal static long GlobalDecompressedBytes => Interlocked.Read(ref s_globalDecompressedBytes);
        internal static long GlobalDirectZeroCopyReadBytes => Interlocked.Read(ref s_globalDirectZeroCopyReadBytes);

        static BundleBlockCacheEngine()
        {
            PerformanceMetricsHub.Default.RegisterResetCallback(ResetGlobalPerformanceCounters);
        }

        private static void ResetGlobalPerformanceCounters()
        {
            Interlocked.Exchange(ref s_globalDecompressedBlockReads, 0L);
            Interlocked.Exchange(ref s_globalDecompressedBytes, 0L);
            Interlocked.Exchange(ref s_globalDirectZeroCopyReadBytes, 0L);
        }

        private readonly object _stateLock = new();
        private readonly object _sourceStreamLock = new();
        private readonly BundleBlockIndex _blockIndex;
        private readonly long _sourceBaseOffset;
        private readonly ResidentBlockEntry?[] _slots;
        private readonly Dictionary<BlockCacheKey, InFlightLoad> _inFlight = new();
        private readonly int _uncompressedSegmentBytes;
        private readonly int _directReadThresholdBytes;
        private readonly IBlockTransform? _blockTransform;
        private readonly IBlockCompressionProvider? _codecProviderOverride;
        private readonly bool _encryptUncompressedBlocks;
        private readonly bool _segmentUncompressedBlocks;
        private readonly bool _allowRegistryCodecs;
        private readonly long _maxLzmaBlockBytes;
        private readonly string _ownerTypeName;
        private readonly MemoryBudgetTracker? _memoryBudget;
        private readonly CancellationTokenSource _disposeCts = new();

        private SharedFileHandle? _sharedHandle;
        private Stream? _ownedSourceStream;
        private IDisposable? _ownedDisposable;
        private LinkedListNode<IGlobalBlockCacheOwner>? _globalLruNode;
        private bool _globalIsProtected;
        private int _globalAccessCount;
        [ThreadStatic]
        private static int t_activeSourceOpDepth;
        private bool _drainSignaled;
        private long _residentBytes;
        private long _lruTick;
        private int _lastSequentialBlockIndex = -1;
        private int _sequentialStreak;
        private long _decompressedBlockReadCount;
        private long _cacheHitCount;
        private long _coalescedRequestCount;
        private long _prefetchScheduledCount;
        private long _prefetchHitCount;
        private long _totalDecompressedBytes;
        private long _directZeroCopyReadBytes;
        private bool _enableAdaptivePrefetch = true;
        private int _activeSourceOps;
        private int _disposed;
        private int _sourceResourcesReleased;

        internal BundleBlockIndex BlockIndex => _blockIndex;
        private bool UseSlru => _slots.Length >= 8;
        internal long DecompressedBlockReadCount => Volatile.Read(ref _decompressedBlockReadCount);
        internal long CacheHitCount => Volatile.Read(ref _cacheHitCount);
        internal long CoalescedRequestCount => Volatile.Read(ref _coalescedRequestCount);
        internal long PrefetchScheduledCount => Volatile.Read(ref _prefetchScheduledCount);
        internal long PrefetchHitCount => Volatile.Read(ref _prefetchHitCount);
        internal long TotalDecompressedBytes => Volatile.Read(ref _totalDecompressedBytes);
        internal long DirectZeroCopyReadBytes => Volatile.Read(ref _directZeroCopyReadBytes);
        internal long TotalUncompressedSize => _blockIndex.TotalUncompressedSize;

        internal bool EnableAdaptivePrefetch
        {
            get => Volatile.Read(ref _enableAdaptivePrefetch);
            set => Volatile.Write(ref _enableAdaptivePrefetch, value);
        }

        internal bool CanDirectRandomAccess
        {
            get
            {
                if (Volatile.Read(ref _sharedHandle) != null)
                {
                    return true;
                }

                var stream = Volatile.Read(ref _ownedSourceStream);
                if (stream is IDirectHandleLeaseSource)
                {
                    return true;
                }

                if (stream is SubStream subStream)
                {
                    return subStream.SharedHandle != null || subStream.BaseStream is IDirectHandleLeaseSource;
                }

                return false;
            }
        }

        internal BundleBlockCacheEngine(
            SharedFileHandle sharedHandle,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks,
            IBlockTransform? blockTransform = null,
            IBlockCompressionProvider? codecProviderOverride = null,
            bool encryptUncompressedBlocks = false,
            bool segmentUncompressedBlocks = true,
            bool allowRegistryCodecs = false,
            long maxLzmaBlockBytes = UnityFsBlockStream.MaxLazyLzmaBlockBytes,
            string ownerTypeName = nameof(UnityFsBlockStream),
            MemoryBudgetTracker? memoryBudget = null)
            : this(
                sharedHandle ?? throw new ArgumentNullException(nameof(sharedHandle)),
                ownedSourceStream: null,
                ownedDisposable: null,
                sharedHandle.FilePath,
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                blockTransform,
                codecProviderOverride,
                encryptUncompressedBlocks,
                segmentUncompressedBlocks,
                allowRegistryCodecs,
                maxLzmaBlockBytes,
                ownerTypeName,
                memoryBudget)
        {
        }

        internal BundleBlockCacheEngine(
            Stream ownedSourceStream,
            IDisposable? ownedDisposable,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks,
            IBlockTransform? blockTransform = null,
            IBlockCompressionProvider? codecProviderOverride = null,
            bool encryptUncompressedBlocks = false,
            bool segmentUncompressedBlocks = true,
            bool allowRegistryCodecs = false,
            long maxLzmaBlockBytes = UnityFsBlockStream.MaxLazyLzmaBlockBytes,
            string ownerTypeName = nameof(UnityFsBlockStream),
            MemoryBudgetTracker? memoryBudget = null)
            : this(
                sharedHandle: null,
                ownedSourceStream ?? throw new ArgumentNullException(nameof(ownedSourceStream)),
                ownedDisposable,
                UnityFsBlockStream.TryGetSourceFilePath(ownedSourceStream),
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                blockTransform,
                codecProviderOverride,
                encryptUncompressedBlocks,
                segmentUncompressedBlocks,
                allowRegistryCodecs,
                maxLzmaBlockBytes,
                ownerTypeName,
                memoryBudget)
        {
        }

        private BundleBlockCacheEngine(
            SharedFileHandle? sharedHandle,
            Stream? ownedSourceStream,
            IDisposable? ownedDisposable,
            string? sourceFilePath,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks,
            IBlockTransform? blockTransform,
            IBlockCompressionProvider? codecProviderOverride,
            bool encryptUncompressedBlocks,
            bool segmentUncompressedBlocks,
            bool allowRegistryCodecs,
            long maxLzmaBlockBytes,
            string ownerTypeName,
            MemoryBudgetTracker? memoryBudget)
        {
            _sharedHandle = sharedHandle;
            _ownedSourceStream = ownedSourceStream;
            _ownedDisposable = ownedDisposable;
            _sourceBaseOffset = sourceBaseOffset;
            _blockTransform = blockTransform;
            _codecProviderOverride = codecProviderOverride;
            _encryptUncompressedBlocks = encryptUncompressedBlocks;
            _segmentUncompressedBlocks = segmentUncompressedBlocks;
            _allowRegistryCodecs = allowRegistryCodecs;
            _maxLzmaBlockBytes = maxLzmaBlockBytes;
            _ownerTypeName = ownerTypeName;
            _memoryBudget = memoryBudget;
            _blockIndex = new BundleBlockIndex(
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                encryptUncompressedBlocks,
                hasBlockTransform: blockTransform != null);
            int slotCount = Math.Clamp(maxCachedBlocks, 1, 64);
            _slots = new ResidentBlockEntry?[slotCount];
            (_uncompressedSegmentBytes, _directReadThresholdBytes) = UnityFsBlockStream.ResolveIoThresholds(sourceFilePath, blocksInfo);
        }

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset > _blockIndex.TotalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            if (!TryBeginSourceOp())
            {
                throw new ObjectDisposedException(_ownerTypeName);
            }

            try
            {
                if (destination.IsEmpty || offset >= _blockIndex.TotalUncompressedSize)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(destination.Length, _blockIndex.TotalUncompressedSize - offset);
                long pos = offset;
                int copied = 0;
                bool touchedCache = false;

                while (copied < toRead)
                {
                    int blockIdx = _blockIndex.FindBlockIndex(pos);
                    if (blockIdx < 0)
                    {
                        break;
                    }

                    ref readonly var entry = ref _blockIndex[blockIdx];
                    if (entry.UncompressedSize == 0)
                    {
                        break;
                    }

                    long offsetInBlock = pos - entry.UncompressedOffset;
                    if (offsetInBlock < 0 || offsetInBlock >= entry.UncompressedSize)
                    {
                        break;
                    }

                    int remainingInBlock = (int)Math.Min(toRead - copied, entry.UncompressedSize - offsetInBlock);
                    bool isPlaintextUncompressed = entry.IsUncompressed && !entry.IsEncrypted;
                    if (isPlaintextUncompressed && (remainingInBlock >= _directReadThresholdBytes || entry.UncompressedSize > int.MaxValue))
                    {
                        RecordDirectReadAccess(blockIdx);
                        long sourceOffset = checked(_sourceBaseOffset + entry.CompressedOffset + offsetInBlock);
                        ReadExactFromSource(destination.Slice(copied, remainingInBlock), sourceOffset);
                        Interlocked.Add(ref _directZeroCopyReadBytes, remainingInBlock);
                        if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                        {
                            Interlocked.Add(ref s_globalDirectZeroCopyReadBytes, remainingInBlock);
                        }
                        copied += remainingInBlock;
                        pos += remainingInBlock;
                        continue;
                    }

                    long segmentStart = isPlaintextUncompressed && _segmentUncompressedBlocks
                        ? offsetInBlock - (offsetInBlock % _uncompressedSegmentBytes)
                        : 0;

                    using ResidentBlockLease lease = AcquireBlockSegment(blockIdx, segmentStart, CancellationToken.None);
                    touchedCache = true;
                    int offsetInSegment = checked((int)(offsetInBlock - segmentStart));
                    if (offsetInSegment >= lease.Length)
                    {
                        break;
                    }

                    int take = Math.Min(toRead - copied, lease.Length - offsetInSegment);
                    lease.Span.Slice(offsetInSegment, take).CopyTo(destination.Slice(copied, take));
                    copied += take;
                    pos += take;
                }

                if (touchedCache && UnityFsBlockStream.IsGlobalCacheOverLimit)
                {
                    UnityFsBlockStream.TrimGlobalCacheIfNeeded(exclude: this);
                }

                return copied;
            }
            finally
            {
                EndSourceOp();
            }
        }

        public async ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (offset < 0 || offset > _blockIndex.TotalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!TryBeginSourceOp())
            {
                throw new ObjectDisposedException(_ownerTypeName);
            }

            try
            {
                if (destination.IsEmpty || offset >= _blockIndex.TotalUncompressedSize)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(destination.Length, _blockIndex.TotalUncompressedSize - offset);
                long pos = offset;
                int copied = 0;
                bool touchedCache = false;

                while (copied < toRead)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int blockIdx = _blockIndex.FindBlockIndex(pos);
                    if (blockIdx < 0)
                    {
                        break;
                    }

                    ref readonly var entry = ref _blockIndex[blockIdx];
                    if (entry.UncompressedSize == 0)
                    {
                        break;
                    }

                    long offsetInBlock = pos - entry.UncompressedOffset;
                    if (offsetInBlock < 0 || offsetInBlock >= entry.UncompressedSize)
                    {
                        break;
                    }

                    int remainingInBlock = (int)Math.Min(toRead - copied, entry.UncompressedSize - offsetInBlock);
                    bool isPlaintextUncompressed = entry.IsUncompressed && !entry.IsEncrypted;
                    if (isPlaintextUncompressed && (remainingInBlock >= _directReadThresholdBytes || entry.UncompressedSize > int.MaxValue))
                    {
                        RecordDirectReadAccess(blockIdx);
                        long sourceOffset = checked(_sourceBaseOffset + entry.CompressedOffset + offsetInBlock);
                        ReadExactFromSource(destination.Span.Slice(copied, remainingInBlock), sourceOffset);
                        Interlocked.Add(ref _directZeroCopyReadBytes, remainingInBlock);
                        if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                        {
                            Interlocked.Add(ref s_globalDirectZeroCopyReadBytes, remainingInBlock);
                        }
                        copied += remainingInBlock;
                        pos += remainingInBlock;
                        continue;
                    }

                    long segmentStart = isPlaintextUncompressed && _segmentUncompressedBlocks
                        ? offsetInBlock - (offsetInBlock % _uncompressedSegmentBytes)
                        : 0;

                    using ResidentBlockLease lease = await AcquireBlockSegmentAsync(blockIdx, segmentStart, cancellationToken).ConfigureAwait(false);
                    touchedCache = true;
                    int offsetInSegment = checked((int)(offsetInBlock - segmentStart));
                    if (offsetInSegment >= lease.Length)
                    {
                        break;
                    }

                    int take = Math.Min(toRead - copied, lease.Length - offsetInSegment);
                    lease.Span.Slice(offsetInSegment, take).CopyTo(destination.Span.Slice(copied, take));
                    copied += take;
                    pos += take;
                }

                if (touchedCache && UnityFsBlockStream.IsGlobalCacheOverLimit)
                {
                    UnityFsBlockStream.TrimGlobalCacheIfNeeded(exclude: this);
                }

                return copied;
            }
            finally
            {
                EndSourceOp();
            }
        }

        private void RecordDirectReadAccess(int blockIndex)
        {
            lock (_stateLock)
            {
                _lastSequentialBlockIndex = blockIndex;
                _sequentialStreak = 0;
            }
        }

        private ResidentBlockLease AcquireBlockSegment(int blockIndex, long segmentStart, CancellationToken cancellationToken)
        {
            var key = new BlockCacheKey(blockIndex, segmentStart);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                InFlightLoad? existingLoad = null;
                Task<bool>? existingWaitTask = null;
                InFlightLoad? newLoad = null;
                int streak = 0;
                ResidentBlockEntry? hitEntry = null;
                bool recordCacheHit = false;

                lock (_stateLock)
                {
                    streak = UpdateSequentialStreakLocked(blockIndex);

                    hitEntry = FindAndPinSlotLocked(key, isForegroundAccess: true, out recordCacheHit);
                    if (hitEntry == null)
                    {
                        if (_inFlight.TryGetValue(key, out existingLoad))
                        {
                            existingLoad.WaiterCount++;
                            existingWaitTask = existingLoad.GetOrCreateCompletionLocked().Task;
                            Interlocked.Increment(ref _coalescedRequestCount);
                        }
                        else
                        {
                            if (Volatile.Read(ref _disposed) != 0)
                            {
                                throw new ObjectDisposedException(_ownerTypeName);
                            }

                            bool hadEvicted = _blockIndex.GetResidencyState(blockIndex) == BundleBlockResidencyState.Evicted;
                            newLoad = new InFlightLoad(key, isPrefetch: false, hadEvictedState: hadEvicted);
                            _inFlight[key] = newLoad;
                            _blockIndex.SetResidencyState(blockIndex, BundleBlockResidencyState.Loading);
                        }
                    }
                }

                if (recordCacheHit)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.DecompressedBundle);
                }

                if (hitEntry != null)
                {
                    return WrapLeaseAndSchedulePrefetch(hitEntry, blockIndex, streak, cancellationToken);
                }

                if (existingLoad != null)
                {
                    if (WaitForInFlight(existingLoad, existingWaitTask!, cancellationToken, out ResidentBlockEntry? waitedEntry))
                    {
                        return WrapLeaseAndSchedulePrefetch(waitedEntry!, blockIndex, streak, cancellationToken);
                    }
                    continue;
                }

                ResidentBlockEntry? loadedEntry = ExecuteLeaderLoad(newLoad!, cancellationToken);
                return WrapLeaseAndSchedulePrefetch(loadedEntry!, blockIndex, streak, cancellationToken);
            }
        }

        private async ValueTask<ResidentBlockLease> AcquireBlockSegmentAsync(int blockIndex, long segmentStart, CancellationToken cancellationToken)
        {
            var key = new BlockCacheKey(blockIndex, segmentStart);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                InFlightLoad? existingLoad = null;
                Task<bool>? existingWaitTask = null;
                InFlightLoad? newLoad = null;
                int streak = 0;
                ResidentBlockEntry? hitEntry = null;
                bool recordCacheHit = false;

                lock (_stateLock)
                {
                    streak = UpdateSequentialStreakLocked(blockIndex);

                    hitEntry = FindAndPinSlotLocked(key, isForegroundAccess: true, out recordCacheHit);
                    if (hitEntry == null)
                    {
                        if (_inFlight.TryGetValue(key, out existingLoad))
                        {
                            existingLoad.WaiterCount++;
                            existingWaitTask = existingLoad.GetOrCreateCompletionLocked().Task;
                            Interlocked.Increment(ref _coalescedRequestCount);
                        }
                        else
                        {
                            if (Volatile.Read(ref _disposed) != 0)
                            {
                                throw new ObjectDisposedException(_ownerTypeName);
                            }

                            bool hadEvicted = _blockIndex.GetResidencyState(blockIndex) == BundleBlockResidencyState.Evicted;
                            newLoad = new InFlightLoad(key, isPrefetch: false, hadEvictedState: hadEvicted);
                            _inFlight[key] = newLoad;
                            _blockIndex.SetResidencyState(blockIndex, BundleBlockResidencyState.Loading);
                        }
                    }
                }

                if (recordCacheHit)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.DecompressedBundle);
                }

                if (hitEntry != null)
                {
                    return WrapLeaseAndSchedulePrefetch(hitEntry, blockIndex, streak, cancellationToken);
                }

                if (existingLoad != null)
                {
                    var waitResult = await WaitForInFlightAsync(existingLoad, existingWaitTask!, cancellationToken).ConfigureAwait(false);
                    if (waitResult.Completed)
                    {
                        return WrapLeaseAndSchedulePrefetch(waitResult.Entry!, blockIndex, streak, cancellationToken);
                    }
                    continue;
                }

                ResidentBlockEntry? loadedEntry = ExecuteLeaderLoad(newLoad!, cancellationToken);
                return WrapLeaseAndSchedulePrefetch(loadedEntry!, blockIndex, streak, cancellationToken);
            }
        }

        private ResidentBlockLease WrapLeaseAndSchedulePrefetch(
            ResidentBlockEntry entry,
            int blockIndex,
            int streak,
            CancellationToken cancellationToken)
        {
            var lease = new ResidentBlockLease(this, entry);
            try
            {
                TrySchedulePrefetchBestEffort(blockIndex, streak, cancellationToken);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        private void TrySchedulePrefetchBestEffort(int blockIndex, int streak, CancellationToken cancellationToken)
        {
            try
            {
                SchedulePrefetchIfAppropriate(blockIndex, streak, cancellationToken);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Prefetch is strictly speculative and must never fail an already-satisfied foreground read.
            }
        }

        private int UpdateSequentialStreakLocked(int blockIndex)
        {
            if (blockIndex == _lastSequentialBlockIndex)
            {
                return _sequentialStreak;
            }

            if (_lastSequentialBlockIndex >= 0 && blockIndex == _lastSequentialBlockIndex + 1)
            {
                _lastSequentialBlockIndex = blockIndex;
                _sequentialStreak++;
            }
            else
            {
                _lastSequentialBlockIndex = blockIndex;
                _sequentialStreak = 0;
            }

            return _sequentialStreak;
        }

        private ResidentBlockEntry? FindAndPinSlotLocked(BlockCacheKey key, bool isForegroundAccess, out bool recordCacheHit)
        {
            recordCacheHit = false;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot != null && slot.BlockIndex == key.BlockIndex && slot.SegmentStart == key.SegmentStart && !slot.Evicted && slot.Buffer != null)
                {
                    slot.PinCount++;
                    slot.AccessCount++;
                    slot.LastUsedTick = ++_lruTick;
                    if (UseSlru && slot.AccessCount >= 2 && !slot.IsProtected)
                    {
                        slot.IsProtected = true;
                        DemoteExcessProtectedSlotsLocked(slot);
                    }
                    UnityFsBlockStream.TouchGlobalLru(this, ref _globalLruNode, _residentBytes);
                    if (isForegroundAccess)
                    {
                        Interlocked.Increment(ref _cacheHitCount);
                        recordCacheHit = true;
                        if (slot.IsPrefetched && !slot.PrefetchConsumed)
                        {
                            slot.PrefetchConsumed = true;
                            Interlocked.Increment(ref _prefetchHitCount);
                        }
                    }
                    return slot;
                }
            }

            return null;
        }

        private bool WaitForInFlight(InFlightLoad inFlight, Task<bool> waitTask, CancellationToken cancellationToken, out ResidentBlockEntry? entry)
        {
            try
            {
                waitTask.Wait(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CleanupCancelledWaiter(inFlight);
                throw;
            }

            return TryClaimCompletedInFlightEntry(inFlight, out entry);
        }

        private async ValueTask<(bool Completed, ResidentBlockEntry? Entry)> WaitForInFlightAsync(
            InFlightLoad inFlight,
            Task<bool> waitTask,
            CancellationToken cancellationToken)
        {
            try
            {
                await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                CleanupCancelledWaiter(inFlight);
                throw;
            }

            bool completed = TryClaimCompletedInFlightEntry(inFlight, out ResidentBlockEntry? entry);
            return (completed, entry);
        }

        private void CleanupCancelledWaiter(InFlightLoad inFlight)
        {
            byte[]? bufferToReturn = null;
            lock (_stateLock)
            {
                if (!inFlight.IsCompleted)
                {
                    inFlight.WaiterCount--;
                }
                else if (inFlight.ResultEntry != null)
                {
                    ReleaseLeaseLocked(inFlight.ResultEntry, out bufferToReturn);
                }
            }

            if (bufferToReturn != null)
            {
                BigArrayPool<byte>.Shared.Return(bufferToReturn);
            }
        }

        private bool TryClaimCompletedInFlightEntry(InFlightLoad inFlight, out ResidentBlockEntry? entry)
        {
            ExceptionDispatchInfo? error;
            bool retryRequired;
            lock (_stateLock)
            {
                retryRequired = inFlight.RetryRequired;
                error = inFlight.Error;
                entry = inFlight.ResultEntry;
                if (!retryRequired && error == null && entry != null)
                {
                    entry.LastUsedTick = ++_lruTick;
                    if (!entry.Evicted)
                    {
                        UnityFsBlockStream.TouchGlobalLru(this, ref _globalLruNode, _residentBytes);
                    }
                    if (entry.IsPrefetched && !entry.PrefetchConsumed)
                    {
                        entry.PrefetchConsumed = true;
                        Interlocked.Increment(ref _prefetchHitCount);
                    }
                }
            }

            if (retryRequired)
            {
                entry = null;
                return false;
            }

            if (error != null)
            {
                error.Throw();
            }

            if (entry == null)
            {
                throw new ObjectDisposedException(_ownerTypeName);
            }

            return true;
        }

        private ResidentBlockEntry? ExecuteLeaderLoad(InFlightLoad inFlight, CancellationToken cancellationToken)
        {
            byte[]? rentedBuffer = null;
            bool bufferTransferred = false;
            bool completedUnderLock = false;
            byte[]? singleEvictedBuffer = null;
            List<byte[]>? buffersToReturn = null;
            ResidentBlockEntry? installedEntry = null;
            Exception? capturedException = null;
            long residentDelta = 0;
            int evictedCount = 0;
            long evictedBytes = 0;

            try
            {
                if (inFlight.IsPrefetch)
                {
                    bool abortPrefetch = false;
                    lock (_stateLock)
                    {
                        if (_disposeCts.IsCancellationRequested && inFlight.WaiterCount == 0)
                        {
                            inFlight.IsCompleted = true;
                            inFlight.RetryRequired = true;
                            completedUnderLock = true;
                            _inFlight.Remove(inFlight.Key);
                            RestoreResidencyAfterAbortLocked(inFlight.Key.BlockIndex, inFlight.HadEvictedState);
                            abortPrefetch = true;
                        }
                    }

                    if (abortPrefetch)
                    {
                        throw new OperationCanceledException(_disposeCts.Token);
                    }
                }
                else if (cancellationToken.IsCancellationRequested)
                {
                    lock (_stateLock)
                    {
                        inFlight.IsCompleted = true;
                        inFlight.RetryRequired = true;
                        completedUnderLock = true;
                        _inFlight.Remove(inFlight.Key);
                        RestoreResidencyAfterAbortLocked(inFlight.Key.BlockIndex, inFlight.HadEvictedState);
                    }
                    throw new OperationCanceledException(cancellationToken);
                }

                int blockIndex = inFlight.Key.BlockIndex;
                long segmentStart = inFlight.Key.SegmentStart;
                ref readonly var block = ref _blockIndex[blockIndex];
                int uncompressedSize = ComputeSegmentLength(in block, segmentStart);

                rentedBuffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, uncompressedSize));
                ReadAndDecompressBlock(blockIndex, in block, segmentStart, rentedBuffer, uncompressedSize);

                Interlocked.Increment(ref _decompressedBlockReadCount);
                Interlocked.Add(ref _totalDecompressedBytes, uncompressedSize);
                if (PerformanceMetricsHub.Default.IsDetailedCollectionEnabled)
                {
                    Interlocked.Increment(ref s_globalDecompressedBlockReads);
                    Interlocked.Add(ref s_globalDecompressedBytes, uncompressedSize);
                }
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.DecompressedBundle);

                lock (_stateLock)
                {
                    int leaderPin = inFlight.IsPrefetch ? 0 : 1;
                    int totalPins = leaderPin + inFlight.WaiterCount;
                    bool isDisposed = Volatile.Read(ref _disposed) != 0;

                    if (isDisposed)
                    {
                        if (totalPins == 0)
                        {
                            _inFlight.Remove(inFlight.Key);
                            RestoreResidencyAfterAbortLocked(blockIndex, inFlight.HadEvictedState);
                            inFlight.ResultEntry = null;
                            inFlight.IsCompleted = true;
                            completedUnderLock = true;
                        }
                        else
                        {
                            var detachedEntry = new ResidentBlockEntry
                            {
                                Buffer = rentedBuffer,
                                Length = uncompressedSize,
                                BlockIndex = blockIndex,
                                SegmentStart = segmentStart,
                                LastUsedTick = ++_lruTick,
                                AccessCount = 1,
                                PinCount = totalPins,
                                Evicted = true,
                                IsPrefetched = inFlight.IsPrefetch,
                                PrefetchConsumed = false
                            };
                            UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, rentedBuffer.Length, emitTelemetry: false);
                            residentDelta += rentedBuffer.Length;
                            bufferTransferred = true;
                            installedEntry = detachedEntry;
                            inFlight.ResultEntry = detachedEntry;
                            _inFlight.Remove(inFlight.Key);
                            inFlight.IsCompleted = true;
                            completedUnderLock = true;
                        }
                    }
                    else
                    {
                        int slotIndex = inFlight.IsPrefetch && inFlight.WaiterCount == 0
                            ? FindSlotForPrefetchLocked(rentedBuffer.Length)
                            : FindSlotForForegroundLocked();

                        if (slotIndex < 0)
                        {
                            if (totalPins == 0)
                            {
                                _inFlight.Remove(inFlight.Key);
                                RestoreResidencyAfterAbortLocked(blockIndex, inFlight.HadEvictedState);
                                inFlight.ResultEntry = null;
                                inFlight.IsCompleted = true;
                                completedUnderLock = true;
                            }
                            else
                            {
                                var detachedEntry = new ResidentBlockEntry
                                {
                                    Buffer = rentedBuffer,
                                    Length = uncompressedSize,
                                    BlockIndex = blockIndex,
                                    SegmentStart = segmentStart,
                                    LastUsedTick = ++_lruTick,
                                    PinCount = totalPins,
                                    Evicted = true,
                                    IsPrefetched = inFlight.IsPrefetch,
                                    PrefetchConsumed = false
                                };
                                UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, rentedBuffer.Length, emitTelemetry: false);
                                residentDelta += rentedBuffer.Length;
                                bufferTransferred = true;
                                installedEntry = detachedEntry;
                                inFlight.ResultEntry = detachedEntry;
                                _inFlight.Remove(inFlight.Key);
                                inFlight.IsCompleted = true;
                                completedUnderLock = true;
                            }
                        }
                        else
                        {
                            var evictedSlot = _slots[slotIndex];
                            if (evictedSlot != null)
                            {
                                _slots[slotIndex] = null;
                                singleEvictedBuffer = EvictSingleEntryLocked(evictedSlot, adjustGlobal: false);
                                if (singleEvictedBuffer != null)
                                {
                                    evictedCount++;
                                    evictedBytes += singleEvictedBuffer.Length;
                                }
                            }

                            var newEntry = new ResidentBlockEntry
                            {
                                Buffer = rentedBuffer,
                                Length = uncompressedSize,
                                BlockIndex = blockIndex,
                                SegmentStart = segmentStart,
                                LastUsedTick = ++_lruTick,
                                AccessCount = 1,
                                PinCount = totalPins,
                                Evicted = false,
                                IsPrefetched = inFlight.IsPrefetch,
                                PrefetchConsumed = false
                            };
                            long slotDelta = rentedBuffer.Length - evictedBytes;
                            UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, slotDelta, emitTelemetry: false);
                            residentDelta += slotDelta;
                            bufferTransferred = true;
                            _slots[slotIndex] = newEntry;
                            _inFlight.Remove(inFlight.Key);
                            _blockIndex.SetResidencyState(blockIndex, BundleBlockResidencyState.Resident);
                            installedEntry = newEntry;
                            inFlight.ResultEntry = newEntry;
                            inFlight.IsCompleted = true;
                            completedUnderLock = true;

                            long globalLimit = UnityFsBlockStream.GlobalMaxCachedBytes;
                            if (_residentBytes > globalLimit)
                            {
                                long trimmedBytes = TrimSelfExcessLocked(slotIndex, globalLimit, ref buffersToReturn, out int trimmedCount);
                                if (trimmedCount > 0)
                                {
                                    evictedCount += trimmedCount;
                                    evictedBytes += trimmedBytes;
                                    residentDelta -= trimmedBytes;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                capturedException = ex;
                if (!completedUnderLock)
                {
                    lock (_stateLock)
                    {
                        inFlight.IsCompleted = true;
                        if (ex is OperationCanceledException)
                        {
                            inFlight.RetryRequired = true;
                        }
                        else
                        {
                            inFlight.Error = ExceptionDispatchInfo.Capture(ex);
                        }
                        _inFlight.Remove(inFlight.Key);
                        RestoreResidencyAfterAbortLocked(inFlight.Key.BlockIndex, inFlight.HadEvictedState);
                    }
                }
            }
            finally
            {
                if (!bufferTransferred && rentedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(rentedBuffer);
                }

                if (singleEvictedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(singleEvictedBuffer);
                }

                ReturnBuffersOutsideLock(buffersToReturn);
                EmitEvictionsAndResidentDelta(evictedCount, evictedBytes, residentDelta);
                inFlight.Completion?.TrySetResult(true);
            }

            if (capturedException != null)
            {
                ExceptionDispatchInfo.Capture(capturedException).Throw();
            }

            return installedEntry;
        }

        private int ComputeSegmentLength(in BundleBlockEntry block, long segmentStart)
        {
            if (block.IsUncompressed && !block.IsEncrypted && _segmentUncompressedBlocks)
            {
                return (int)Math.Min(_uncompressedSegmentBytes, block.UncompressedSize - segmentStart);
            }

            if ((CompressionType)block.CodecId == CompressionType.Lzma && block.UncompressedSize > _maxLzmaBlockBytes)
            {
                throw new InvalidDataException($"Invalid lazy LZMA block sizes (compressed {block.CompressedSize}, uncompressed {block.UncompressedSize}).");
            }

            return checked((int)block.UncompressedSize);
        }

        private void ReadAndDecompressBlock(
            int blockIndex,
            in BundleBlockEntry block,
            long segmentStart,
            byte[] dstBuffer,
            int uncompressedSize)
        {
            t_activeSourceOpDepth++;
            try
            {
                long readOffset = checked(_sourceBaseOffset + block.CompressedOffset);
                int codecId = block.CodecId;
                var compressionType = (CompressionType)codecId;

                if (compressionType == CompressionType.None)
                {
                    var dstSpan = dstBuffer.AsSpan(0, uncompressedSize);
                    ReadExactFromSource(dstSpan, checked(readOffset + segmentStart));
                    if (_encryptUncompressedBlocks)
                    {
                        _blockTransform?.TransformInPlace(dstSpan, blockIndex);
                    }
                    return;
                }

                if (compressionType == CompressionType.Lzma
                    && (block.CompressedSize < 5 || block.CompressedSize > int.MaxValue || block.UncompressedSize > _maxLzmaBlockBytes))
                {
                    throw new InvalidDataException($"Invalid lazy LZMA block sizes (compressed {block.CompressedSize}, uncompressed {block.UncompressedSize}).");
                }

                int compressedSize = checked((int)block.CompressedSize);
                byte[] compScratch = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressedSize));
                try
                {
                    var compSpan = compScratch.AsSpan(0, compressedSize);
                    ReadExactFromSource(compSpan, readOffset);
                    _blockTransform?.TransformInPlace(compSpan, blockIndex);
                    var dstSpan = dstBuffer.AsSpan(0, uncompressedSize);

                    if (_codecProviderOverride != null && _codecProviderOverride.CanHandle(codecId, compSpan))
                    {
                        int written = _codecProviderOverride.Decompress(compSpan, dstSpan, codecId);
                        if (written != uncompressedSize)
                        {
                            throw new IOException($"Block codec '{_codecProviderOverride.Name}' decompression error at block {blockIndex}: wrote {written} bytes, expected {uncompressedSize} bytes.");
                        }
                        return;
                    }

                    switch (compressionType)
                    {
                        case CompressionType.Lz4:
                        case CompressionType.Lz4HC:
                            BundleFile.ValidateLz4BlockBounds(block.CompressedSize, block.UncompressedSize);
                            int lz4Written = LZ4Codec.Decode(compSpan, dstSpan);
                            if (lz4Written != uncompressedSize)
                            {
                                throw new IOException($"LZ4 block decompression error at block {blockIndex}: wrote {lz4Written} bytes, expected {uncompressedSize} bytes.");
                            }
                            break;

                        case CompressionType.Lzma:
                            SevenZipHelper.DecompressBlock(compScratch, 0, compressedSize, dstBuffer, 0, uncompressedSize);
                            break;

                        default:
                            if (_allowRegistryCodecs)
                            {
                                BlockCompressionRegistry.DecompressBlock(codecId, compSpan, dstSpan);
                                break;
                            }
                            throw new NotSupportedException($"Unsupported UnityFS lazy block compression type {compressionType}.");
                    }
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(compScratch);
                }
            }
            finally
            {
                t_activeSourceOpDepth--;
            }
        }

        private void SchedulePrefetchIfAppropriate(int currentBlockIndex, int streak, CancellationToken cancellationToken)
        {
            if (streak < 2
                || !Volatile.Read(ref _enableAdaptivePrefetch)
                || Volatile.Read(ref _disposed) != 0
                || _slots.Length < MinCacheSlotsForPrefetch
                || cancellationToken.IsCancellationRequested
                || !CanDirectRandomAccess
                || UnityFsBlockStream.IsGlobalCacheOverLimit)
            {
                return;
            }

            long globalMax = UnityFsBlockStream.GlobalMaxCachedBytes;
            if (UnityFsBlockStream.GlobalCachedBytes >= globalMax - (globalMax / 4))
            {
                return;
            }

            if (!IsMemoryPressureNormal())
            {
                return;
            }

            int maxPrefetchedSlots = Math.Max(1, _slots.Length / 2);
            int depth = streak >= 4
                ? Math.Min(MaxPrefetchDepth, maxPrefetchedSlots)
                : 1;

            int candidate = currentBlockIndex + 1;
            int scheduled = 0;

            while (scheduled < depth && candidate < _blockIndex.Count)
            {
                ref readonly var entry = ref _blockIndex[candidate];
                if (entry.UncompressedSize == 0)
                {
                    candidate++;
                    continue;
                }

                bool eligible = entry.IsIndependentRandomAccess
                    && !entry.IsSequentialCodec
                    && entry.UncompressedSize <= MaxPrefetchBlockBytes
                    && !(entry.IsUncompressed && !entry.IsEncrypted && entry.UncompressedSize >= _directReadThresholdBytes);

                if (!eligible)
                {
                    break;
                }

                var key = new BlockCacheKey(candidate, 0);
                InFlightLoad? prefetchLoad = null;

                lock (_stateLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }

                    int activePrefetched = CountActivePrefetchedSlotsAndInFlightLocked();
                    if (activePrefetched >= maxPrefetchedSlots)
                    {
                        break;
                    }

                    if (!IsSlotPresentLocked(key)
                        && !_inFlight.ContainsKey(key)
                        && !IsAnyInFlightForBlockLocked(candidate))
                    {
                        bool hadEvicted = _blockIndex.GetResidencyState(candidate) == BundleBlockResidencyState.Evicted;
                        prefetchLoad = new InFlightLoad(key, isPrefetch: true, hadEvictedState: hadEvicted);
                        _inFlight[key] = prefetchLoad;
                        _blockIndex.SetResidencyState(candidate, BundleBlockResidencyState.Loading);
                    }
                }

                if (prefetchLoad != null)
                {
                    if (!TryBeginSourceOp())
                    {
                        lock (_stateLock)
                        {
                            prefetchLoad.IsCompleted = true;
                            prefetchLoad.RetryRequired = true;
                            _inFlight.Remove(key);
                            RestoreResidencyAfterAbortLocked(candidate, prefetchLoad.HadEvictedState);
                        }
                        prefetchLoad.Completion?.TrySetResult(true);
                        break;
                    }

                    try
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(
                            static state => state.Engine.RunPrefetchWorkItem(state.Load),
                            (Engine: this, Load: prefetchLoad),
                            preferLocal: false);
                        Interlocked.Increment(ref _prefetchScheduledCount);
                        scheduled++;
                    }
                    catch (Exception ex)
                    {
                        lock (_stateLock)
                        {
                            prefetchLoad.IsCompleted = true;
                            prefetchLoad.Error = ExceptionDispatchInfo.Capture(ex);
                            _inFlight.Remove(key);
                            RestoreResidencyAfterAbortLocked(candidate, prefetchLoad.HadEvictedState);
                        }
                        prefetchLoad.Completion?.TrySetResult(true);
                        EndSourceOp();
                        break;
                    }
                }

                candidate++;
            }
        }

        private void RunPrefetchWorkItem(InFlightLoad prefetchLoad)
        {
            try
            {
                ExecuteLeaderLoad(prefetchLoad, _disposeCts.Token);
            }
            catch
            {
                // Any foreground waiter that joined this prefetch observes RetryRequired or Error via InFlightLoad.
            }
            finally
            {
                try
                {
                    EndSourceOp();
                }
                catch
                {
                    // Prevent underlying teardown exceptions from escaping on background ThreadPool workers.
                }
            }
        }

        private bool IsMemoryPressureNormal()
        {
            var tracker = _memoryBudget;
            if (tracker == null)
            {
                return true;
            }

            if (tracker.PreferDiskSpill || tracker.ParallelismScale < 1.0)
            {
                return false;
            }

            var snapshot = tracker.GetSnapshot();
            if (snapshot.EffectiveMaxTotalMemoryBytes <= 0)
            {
                return false;
            }

            double moderateRatio = MemoryPressurePolicy.Default.ModerateEnterRatio;
            if ((double)snapshot.CurrentReservedBytes / snapshot.EffectiveMaxTotalMemoryBytes >= moderateRatio)
            {
                return false;
            }

            if (snapshot.CategoryUsage.TryGetValue(MemoryBudgetCategory.Decompression, out var decompUsage)
                && decompUsage.BudgetBytes > 0
                && (double)decompUsage.CurrentReservedBytes / decompUsage.BudgetBytes >= moderateRatio)
            {
                return false;
            }

            return true;
        }

        private int CountActivePrefetchedSlotsAndInFlightLocked()
        {
            int count = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot != null && slot.IsPrefetched && !slot.PrefetchConsumed)
                {
                    count++;
                }
            }

            foreach (var kvp in _inFlight)
            {
                if (kvp.Value.IsPrefetch)
                {
                    count++;
                }
            }

            return count;
        }

        private bool IsSlotPresentLocked(BlockCacheKey key)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot != null && slot.BlockIndex == key.BlockIndex && slot.SegmentStart == key.SegmentStart && !slot.Evicted)
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsAnyInFlightForBlockLocked(int blockIndex)
        {
            foreach (var kvp in _inFlight)
            {
                if (kvp.Key.BlockIndex == blockIndex)
                {
                    return true;
                }
            }
            return false;
        }

        private void RestoreResidencyAfterAbortLocked(int blockIndex, bool hadEvictedState)
        {
            if (IsAnyInFlightForBlockLocked(blockIndex))
            {
                _blockIndex.SetResidencyState(blockIndex, BundleBlockResidencyState.Loading);
            }
            else if (IsAnySlotResidentForBlockLocked(blockIndex))
            {
                _blockIndex.SetResidencyState(blockIndex, BundleBlockResidencyState.Resident);
            }
            else
            {
                _blockIndex.SetResidencyState(
                    blockIndex,
                    hadEvictedState ? BundleBlockResidencyState.Evicted : BundleBlockResidencyState.NotLoaded);
            }
        }

        private void DemoteExcessProtectedSlotsLocked(ResidentBlockEntry promoted)
        {
            int maxProtected = Math.Max(1, _slots.Length - Math.Max(1, _slots.Length / 4));
            int protectedCount = 0;
            ResidentBlockEntry? oldestProtected = null;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot != null && !slot.Evicted && slot.IsProtected)
                {
                    protectedCount++;
                    if (!ReferenceEquals(slot, promoted)
                        && (oldestProtected == null || slot.LastUsedTick < oldestProtected.LastUsedTick))
                    {
                        oldestProtected = slot;
                    }
                }
            }

            if (protectedCount > maxProtected && oldestProtected != null)
            {
                oldestProtected.IsProtected = false;
            }
        }

        private int FindSlotForForegroundLocked()
        {
            int oldestProbationUnpinnedIndex = -1;
            long oldestProbationUnpinnedTick = long.MaxValue;
            int oldestProtectedUnpinnedIndex = -1;
            long oldestProtectedUnpinnedTick = long.MaxValue;
            int oldestUnconsumedPrefetchUnpinnedIndex = -1;
            long oldestUnconsumedPrefetchUnpinnedTick = long.MaxValue;
            int oldestActiveSequentialUnpinnedIndex = -1;
            long oldestActiveSequentialUnpinnedTick = long.MaxValue;
            int oldestAnyIndex = 0;
            long oldestAnyTick = long.MaxValue;
            int activeSequentialBlock = _sequentialStreak >= 1 ? _lastSequentialBlockIndex : -1;

            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot == null)
                {
                    return i;
                }

                if (slot.PinCount == 0)
                {
                    bool isUnconsumedPrefetch = slot.IsPrefetched && !slot.PrefetchConsumed;
                    bool isActiveSequentialMru = activeSequentialBlock >= 0 && slot.BlockIndex == activeSequentialBlock;

                    if (isActiveSequentialMru)
                    {
                        if (slot.LastUsedTick < oldestActiveSequentialUnpinnedTick)
                        {
                            oldestActiveSequentialUnpinnedTick = slot.LastUsedTick;
                            oldestActiveSequentialUnpinnedIndex = i;
                        }
                    }
                    else if (isUnconsumedPrefetch)
                    {
                        if (slot.LastUsedTick < oldestUnconsumedPrefetchUnpinnedTick)
                        {
                            oldestUnconsumedPrefetchUnpinnedTick = slot.LastUsedTick;
                            oldestUnconsumedPrefetchUnpinnedIndex = i;
                        }
                    }
                    else if (!slot.IsProtected)
                    {
                        if (slot.LastUsedTick < oldestProbationUnpinnedTick)
                        {
                            oldestProbationUnpinnedTick = slot.LastUsedTick;
                            oldestProbationUnpinnedIndex = i;
                        }
                    }
                    else if (slot.LastUsedTick < oldestProtectedUnpinnedTick)
                    {
                        oldestProtectedUnpinnedTick = slot.LastUsedTick;
                        oldestProtectedUnpinnedIndex = i;
                    }
                }

                if (slot.LastUsedTick < oldestAnyTick)
                {
                    oldestAnyTick = slot.LastUsedTick;
                    oldestAnyIndex = i;
                }
            }

            if (oldestProbationUnpinnedIndex >= 0)
            {
                return oldestProbationUnpinnedIndex;
            }

            if (oldestProtectedUnpinnedIndex >= 0)
            {
                return oldestProtectedUnpinnedIndex;
            }

            if (oldestUnconsumedPrefetchUnpinnedIndex >= 0)
            {
                return oldestUnconsumedPrefetchUnpinnedIndex;
            }

            return oldestActiveSequentialUnpinnedIndex >= 0 ? oldestActiveSequentialUnpinnedIndex : oldestAnyIndex;
        }

        private int FindSlotForPrefetchLocked(int incomingBufferLength)
        {
            long globalMax = UnityFsBlockStream.GlobalMaxCachedBytes;
            long currentGlobal = UnityFsBlockStream.GlobalCachedBytes;
            if (currentGlobal >= globalMax || incomingBufferLength > globalMax - currentGlobal)
            {
                return -1;
            }

            int maxPrefetchedSlots = Math.Max(1, _slots.Length / 2);
            int prefetchedCount = 0;
            int emptyIndex = -1;

            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot == null)
                {
                    if (emptyIndex < 0)
                    {
                        emptyIndex = i;
                    }
                    continue;
                }

                if (slot.IsPrefetched && !slot.PrefetchConsumed)
                {
                    prefetchedCount++;
                }
            }

            if (prefetchedCount >= maxPrefetchedSlots)
            {
                return -1;
            }

            if (emptyIndex >= 0)
            {
                return emptyIndex;
            }

            int protectedForegroundCount = Math.Max(1, _slots.Length - maxPrefetchedSlots);
            int victimIndex = -1;
            long victimTick = long.MaxValue;

            for (int i = 0; i < _slots.Length; i++)
            {
                var candidate = _slots[i];
                if (candidate == null
                    || candidate.PinCount != 0
                    || (candidate.IsPrefetched && !candidate.PrefetchConsumed))
                {
                    continue;
                }

                int newerCount = 0;
                for (int j = 0; j < _slots.Length; j++)
                {
                    var other = _slots[j];
                    if (other != null
                        && !(other.IsPrefetched && !other.PrefetchConsumed)
                        && other.LastUsedTick > candidate.LastUsedTick)
                    {
                        newerCount++;
                    }
                }

                if (newerCount >= protectedForegroundCount && candidate.LastUsedTick < victimTick)
                {
                    victimTick = candidate.LastUsedTick;
                    victimIndex = i;
                }
            }

            return victimIndex;
        }

        private void ReleaseLease(ResidentBlockEntry entry)
        {
            byte[]? bufferToReturn;
            lock (_stateLock)
            {
                ReleaseLeaseLocked(entry, out bufferToReturn);
            }

            if (bufferToReturn != null)
            {
                BigArrayPool<byte>.Shared.Return(bufferToReturn);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    -bufferToReturn.Length);
            }
        }

        private void ReleaseLeaseLocked(ResidentBlockEntry entry, out byte[]? bufferToReturn)
        {
            bufferToReturn = null;
            if (entry.PinCount > 0)
            {
                entry.PinCount--;
            }

            if (entry.Evicted && entry.PinCount == 0 && !entry.Returned)
            {
                entry.Returned = true;
                bufferToReturn = entry.Buffer;
                entry.Buffer = null;
                if (bufferToReturn != null)
                {
                    UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, -bufferToReturn.Length, emitTelemetry: false);
                }
            }
        }

        private byte[]? EvictSingleEntryLocked(ResidentBlockEntry entry, bool adjustGlobal = true)
        {
            entry.Evicted = true;
            if (_blockIndex.GetResidencyState(entry.BlockIndex) == BundleBlockResidencyState.Resident
                && !IsAnySlotResidentForBlockLocked(entry.BlockIndex)
                && !IsAnyInFlightForBlockLocked(entry.BlockIndex))
            {
                _blockIndex.SetResidencyState(entry.BlockIndex, BundleBlockResidencyState.Evicted);
            }

            if (entry.PinCount == 0 && !entry.Returned)
            {
                entry.Returned = true;
                var buf = entry.Buffer;
                entry.Buffer = null;
                if (buf != null)
                {
                    if (adjustGlobal)
                    {
                        UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, -buf.Length, emitTelemetry: false);
                    }

                    return buf;
                }
            }

            return null;
        }

        private long EvictEntryLocked(ResidentBlockEntry entry, ref List<byte[]>? buffersToReturn, bool adjustGlobal = true)
        {
            var buf = EvictSingleEntryLocked(entry, adjustGlobal);
            if (buf != null)
            {
                buffersToReturn ??= new List<byte[]>(_slots.Length);
                buffersToReturn.Add(buf);
                return buf.Length;
            }

            return 0;
        }

        private bool IsAnySlotResidentForBlockLocked(int blockIndex)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot != null && slot.BlockIndex == blockIndex)
                {
                    return true;
                }
            }
            return false;
        }

        private long TrimSelfExcessLocked(int protectedSlotIndex, long targetMaxBytes, ref List<byte[]>? buffersToReturn, out int evictedCount)
        {
            long freed = 0;
            evictedCount = 0;
            long remainingBytes = _residentBytes;
            while (remainingBytes > targetMaxBytes)
            {
                int evictIndex = -1;
                long oldestTick = long.MaxValue;
                for (int i = 0; i < _slots.Length; i++)
                {
                    var slot = _slots[i];
                    if (i == protectedSlotIndex || slot == null || slot.PinCount != 0)
                    {
                        continue;
                    }
                    if (slot.LastUsedTick < oldestTick)
                    {
                        oldestTick = slot.LastUsedTick;
                        evictIndex = i;
                    }
                }

                if (evictIndex < 0)
                {
                    break;
                }

                var evicted = _slots[evictIndex]!;
                _slots[evictIndex] = null;
                long bytes = EvictEntryLocked(evicted, ref buffersToReturn, adjustGlobal: false);
                if (bytes > 0)
                {
                    freed += bytes;
                    remainingBytes = Math.Max(0, remainingBytes - bytes);
                    evictedCount++;
                }
            }

            if (freed > 0)
            {
                UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, -freed, emitTelemetry: false);
            }

            return freed;
        }

        private long EvictAllSlotsLocked(out List<byte[]>? buffersToReturn, out int evictedCount)
        {
            buffersToReturn = null;
            long freed = 0;
            evictedCount = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot == null)
                {
                    continue;
                }
                _slots[i] = null;
                long bytes = EvictEntryLocked(slot, ref buffersToReturn, adjustGlobal: false);
                if (bytes > 0)
                {
                    freed += bytes;
                    evictedCount++;
                }
            }

            if (freed > 0)
            {
                UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, -freed, emitTelemetry: false);
            }

            return freed;
        }

        private static void EmitEvictionsAndResidentDelta(int evictedCount, long evictedBytes, long residentDelta)
        {
            if (evictedCount > 0)
            {
                var registry = AssetStudio.Caching.CacheCoordinatorRegistry.Default;
                for (int i = 0; i < evictedCount; i++)
                {
                    registry.RecordEviction(AssetStudio.Caching.CacheCategory.DecompressedBundle, null, i == 0 ? evictedBytes : 0);
                }
            }

            if (residentDelta != 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                    AssetStudio.Caching.CacheCategory.DecompressedBundle,
                    null,
                    residentDelta);
            }
        }

        private static void ReturnBuffersOutsideLock(List<byte[]>? buffers)
        {
            if (buffers == null)
            {
                return;
            }

            for (int i = 0; i < buffers.Count; i++)
            {
                BigArrayPool<byte>.Shared.Return(buffers[i]);
            }
        }

        public bool GlobalIsProtected
        {
            get => _globalIsProtected;
            set => _globalIsProtected = value;
        }

        public int GlobalAccessCount
        {
            get => _globalAccessCount;
            set => _globalAccessCount = value;
        }

        long IGlobalBlockCacheOwner.TryEvictCachedBlocks() => TryEvictCachedBlocks();

        internal long TryEvictCachedBlocks()
        {
            if (!Monitor.TryEnter(_stateLock))
            {
                return 0;
            }

            List<byte[]>? buffersToReturn;
            long freed;
            int evictedCount;
            try
            {
                freed = EvictAllSlotsLocked(out buffersToReturn, out evictedCount);
            }
            finally
            {
                Monitor.Exit(_stateLock);
            }

            ReturnBuffersOutsideLock(buffersToReturn);
            EmitEvictionsAndResidentDelta(evictedCount, freed, -freed);
            return freed;
        }

        internal long EvictCachedBlocks()
        {
            List<byte[]>? buffersToReturn;
            long freed;
            int evictedCount;
            lock (_stateLock)
            {
                freed = EvictAllSlotsLocked(out buffersToReturn, out evictedCount);
            }

            ReturnBuffersOutsideLock(buffersToReturn);
            EmitEvictionsAndResidentDelta(evictedCount, freed, -freed);
            return freed;
        }

        private void ReadExactFromSource(Span<byte> destination, long sourceOffset)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            if (UnityFsBlockStream.TryAcquireDirectHandle(
                    Volatile.Read(ref _sharedHandle),
                    Volatile.Read(ref _ownedSourceStream),
                    sourceOffset,
                    out var lease,
                    out var pinnedRef,
                    out long physicalOffset))
            {
                try
                {
                    var handle = pinnedRef != null ? pinnedRef.SafeFileHandle : lease.Handle;
                    UnityFsBlockStream.ReadExactFromHandle(handle, destination, physicalOffset);
                }
                finally
                {
                    lease.Dispose();
                    pinnedRef?.Release();
                }
                return;
            }

            lock (_sourceStreamLock)
            {
                var stream = Volatile.Read(ref _ownedSourceStream);
                if (stream == null)
                {
                    throw new ObjectDisposedException(_ownerTypeName);
                }

                t_activeSourceOpDepth++;
                try
                {
                    if (stream.Position != sourceOffset)
                    {
                        stream.Position = sourceOffset;
                    }

                    int total = 0;
                    while (total < destination.Length)
                    {
                        int read = stream.Read(destination.Slice(total));
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {sourceOffset + total}: expected {destination.Length} bytes, read {total}.");
                        }
                        total += read;
                    }
                }
                finally
                {
                    t_activeSourceOpDepth--;
                }
            }
        }

        private bool TryBeginSourceOp()
        {
            Interlocked.Increment(ref _activeSourceOps);
            if (Volatile.Read(ref _disposed) != 0)
            {
                EndSourceOp();
                return false;
            }
            return true;
        }

        private void EndSourceOp()
        {
            if (Interlocked.Decrement(ref _activeSourceOps) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                ReleaseSourceResourcesIfLast();
            }
        }

        private void ReleaseSourceResourcesIfLast()
        {
            if (Interlocked.Exchange(ref _sourceResourcesReleased, 1) != 0)
            {
                return;
            }

            try
            {
                Interlocked.Exchange(ref _sharedHandle, null)?.Release();
            }
            finally
            {
                try
                {
                    var disposable = Interlocked.Exchange(ref _ownedDisposable, null);
                    var stream = Interlocked.Exchange(ref _ownedSourceStream, null);
                    if (disposable != null)
                    {
                        disposable.Dispose();
                    }
                    else
                    {
                        stream?.Dispose();
                    }
                }
                finally
                {
                    try
                    {
                        _disposeCts.Dispose();
                    }
                    finally
                    {
                        lock (_stateLock)
                        {
                            _drainSignaled = true;
                            Monitor.PulseAll(_stateLock);
                        }
                    }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _activeSourceOps);
            try
            {
                _disposeCts.Cancel();
                EvictCachedBlocks();
            }
            finally
            {
                EndSourceOp();
            }

            if (t_activeSourceOpDepth == 0)
            {
                lock (_stateLock)
                {
                    while (!_drainSignaled)
                    {
                        Monitor.Wait(_stateLock);
                    }
                }
            }
        }
    }
}
