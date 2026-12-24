#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public sealed class PersistentThumbnailCache : IDisposable
    {
        public const long DefaultMaxDiskBytes = 512L * 1024 * 1024;
        public const int DefaultMaintenanceWriteInterval = 64;
        private const double EvictionHighWaterRatio = 0.85;
        private const int BusyTimeoutMs = 5000;
        private const int DrainBatchSize = 64;
        private const int SqliteBatchDeleteParamLimit = 500;
        private const int SqliteErrorNotADb = 26;
        private const string DatabaseFileName = "thumbnails.db";
        private const string BlobsFolderName = "blobs";

        private static readonly JsonSerializerOptions MetadataJsonOptions = new()
        {
            WriteIndented = false
        };

        private enum QueueItemKind
        {
            Write = 0,
            Flush = 1,
            Fence = 2
        }

        private enum InvalidationFenceKind
        {
            All = 0,
            SourceFile = 1,
            Asset = 2,
            AssetSet = 3,
            DecoderEqual = 4,
            DecoderBelow = 5
        }

        private sealed class InvalidationFence
        {
            public InvalidationFence(
                InvalidationFenceKind kind,
                long cutoffSeq,
                string? target = null,
                HashSet<string>? targetSet = null,
                int decoderVersion = 0)
            {
                Kind = kind;
                CutoffSeq = cutoffSeq;
                Target = target;
                TargetSet = targetSet;
                DecoderVersion = decoderVersion;
            }

            public InvalidationFenceKind Kind { get; }
            public long CutoffSeq { get; }
            public string? Target { get; }
            public HashSet<string>? TargetSet { get; }
            public int DecoderVersion { get; }

            public bool Blocks(PendingWrite write)
            {
                if (write.Seq >= CutoffSeq)
                {
                    return false;
                }

                return Kind switch
                {
                    InvalidationFenceKind.All => true,
                    InvalidationFenceKind.SourceFile => string.Equals(write.Key.SourceFileKey, Target, StringComparison.Ordinal),
                    InvalidationFenceKind.Asset => string.Equals(write.Key.AssetUniqueId, Target, StringComparison.Ordinal),
                    InvalidationFenceKind.AssetSet => TargetSet != null && TargetSet.Contains(write.Key.AssetUniqueId),
                    InvalidationFenceKind.DecoderEqual => write.Key.DecoderVersion == DecoderVersion,
                    InvalidationFenceKind.DecoderBelow => write.Key.DecoderVersion < DecoderVersion,
                    _ => false
                };
            }
        }

        private sealed class PendingWrite
        {
            public PendingWrite(
                long seq,
                ThumbnailCacheKey key,
                string keyHash,
                ThumbnailMetadataEntry metadata,
                byte[] compressedBytes)
            {
                Seq = seq;
                Key = key;
                KeyHash = keyHash;
                Metadata = metadata;
                CompressedBytes = compressedBytes;
            }

            public long Seq { get; }
            public ThumbnailCacheKey Key { get; }
            public string KeyHash { get; }
            public ThumbnailMetadataEntry Metadata { get; }
            public byte[] CompressedBytes { get; }
        }

        private sealed class QueueCommand
        {
            public QueueCommand(PendingWrite write)
            {
                Kind = QueueItemKind.Write;
                Write = write;
            }

            public QueueCommand(TaskCompletionSource flushTcs)
            {
                Kind = QueueItemKind.Flush;
                FlushTcs = flushTcs;
            }

            public QueueCommand(InvalidationFence fence)
            {
                Kind = QueueItemKind.Fence;
                Fence = fence;
            }

            public QueueItemKind Kind { get; }
            public PendingWrite? Write { get; }
            public TaskCompletionSource? FlushTcs { get; }
            public InvalidationFence? Fence { get; }
        }

        private readonly string _blobsDir;
        private readonly string _blobsDirWithSep;
        private readonly StringComparison _pathComparison;
        private readonly int _maintenanceWriteInterval;
        private readonly object _dbWriteLock = new();
        private readonly object _enqueueLock = new();
        private readonly object _fenceLock = new();
        private readonly ReaderWriterLockSlim _lifecycleLock = new();
        private readonly List<InvalidationFence> _activeFences = new();
        private readonly ConcurrentBag<SqliteConnection> _readPool = new();
        private readonly ConcurrentDictionary<string, long> _pendingTouches = new(StringComparer.Ordinal);
        private readonly Channel<QueueCommand> _writeChannel;
        private readonly CancellationTokenSource _disposeCts = new();
        private Task? _writerTask;

        private SqliteConnection? _writeConnection;
        private bool _initialized;
        private long _dbGeneration;
        private long _maxDiskBytes;
        private long _nextSeq;
        private long _lastTimestampTicks;
        private long _trackedEntryCount;
        private long _trackedTotalBytes;
        private long _commitsSinceMaintenance;
        private long _hitCount;
        private long _missCount;
        private long _writeCount;
        private long _evictionCount;
        private int _pendingWriteCount;
        private int _disposed;

        public PersistentThumbnailCache(
            string cacheRoot,
            long maxDiskBytes = DefaultMaxDiskBytes,
            int maintenanceWriteInterval = DefaultMaintenanceWriteInterval)
        {
            if (string.IsNullOrWhiteSpace(cacheRoot))
            {
                throw new ArgumentException("Cache root must not be empty.", nameof(cacheRoot));
            }

            if (maxDiskBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDiskBytes), maxDiskBytes, "Max disk bytes must be non-negative.");
            }

            if (maintenanceWriteInterval <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maintenanceWriteInterval), maintenanceWriteInterval, "Maintenance write interval must be positive.");
            }

            CacheRoot = Path.GetFullPath(cacheRoot);
            DatabasePath = Path.Combine(CacheRoot, DatabaseFileName);
            _blobsDir = Path.Combine(CacheRoot, BlobsFolderName);
            _blobsDirWithSep = _blobsDir.EndsWith(Path.DirectorySeparatorChar) || _blobsDir.EndsWith(Path.AltDirectorySeparatorChar)
                ? _blobsDir
                : _blobsDir + Path.DirectorySeparatorChar;
            _pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            _maxDiskBytes = maxDiskBytes;
            _maintenanceWriteInterval = maintenanceWriteInterval;

            _writeChannel = Channel.CreateUnbounded<QueueCommand>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });
        }

        private void EnsureWriterStartedLocked()
        {
            if (_writerTask == null && Volatile.Read(ref _disposed) == 0)
            {
                _writerTask = Task.Run(RunWriterLoopAsync);
            }
        }

        public string CacheRoot { get; }
        public string DatabasePath { get; }
        public int PendingWriteCount => Math.Max(0, Volatile.Read(ref _pendingWriteCount));

        public long MaxDiskBytes
        {
            get => Volatile.Read(ref _maxDiskBytes);
            set
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), value, "Max disk bytes must be non-negative.");
                }

                Volatile.Write(ref _maxDiskBytes, value);
            }
        }

        public static string GetDefaultCacheRoot(string projectFolderPath)
        {
            if (string.IsNullOrWhiteSpace(projectFolderPath))
            {
                throw new ArgumentException("Project folder path must not be empty.", nameof(projectFolderPath));
            }

            string folderKey = SQLiteProjectIndexCache.GetFolderCacheKey(projectFolderPath);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData)
                && string.IsNullOrWhiteSpace(AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions().PrimaryCacheRoot))
            {
                return Path.Combine(localAppData, "AssetStudio", "ThumbnailCache", folderKey);
            }

            return Path.Combine(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveCacheRoot("ThumbnailCache"),
                folderKey);
        }

        public void EnqueueWrite(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata, byte[] compressedBytes)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            if (Volatile.Read(ref _disposed) != 0 || compressedBytes == null || compressedBytes.Length == 0)
            {
                return;
            }

            var keyHash = key.ComputeKeyHashHex();
            lock (_enqueueLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var nextSeq = _nextSeq + 1;
                var pending = new PendingWrite(nextSeq, key, keyHash, metadata, compressedBytes);
                if (_writeChannel.Writer.TryWrite(new QueueCommand(pending)))
                {
                    Interlocked.Increment(ref _pendingWriteCount);
                    _nextSeq = nextSeq;
                    EnsureWriterStartedLocked();
                }
            }
        }

        public async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            var existingWriter = Volatile.Read(ref _writerTask);
            if (Volatile.Read(ref _disposed) != 0)
            {
                if (existingWriter != null && !existingWriter.IsCompleted)
                {
                    await existingWriter.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                return;
            }

            if (existingWriter == null)
            {
                return;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new QueueCommand(tcs);

            while (true)
            {
                bool disposed = false;
                bool enqueued = false;
                lock (_enqueueLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        disposed = true;
                    }
                    else
                    {
                        enqueued = _writeChannel.Writer.TryWrite(command);
                    }
                }

                if (disposed)
                {
                    break;
                }

                if (enqueued)
                {
                    await (cancellationToken.CanBeCanceled ? tcs.Task.WaitAsync(cancellationToken) : tcs.Task).ConfigureAwait(false);
                    return;
                }

                try
                {
                    using var linkedCts = cancellationToken.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token)
                        : null;
                    var waitToken = linkedCts?.Token ?? _disposeCts.Token;
                    if (!await _writeChannel.Writer.WaitToWriteAsync(waitToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }
            }

            existingWriter = Volatile.Read(ref _writerTask);
            if (existingWriter != null && !existingWriter.IsCompleted)
            {
                await existingWriter.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public bool TryReadMetadata(ThumbnailCacheKey key, out ThumbnailMetadataEntry? metadata)
        {
            metadata = null;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            var keyHash = key.ComputeKeyHashHex();
            if (!TryQueryRow(keyHash, includeBlobColumns: true, out var metadataJson, out var payloadHash, out _, out var updatedUtcTicks))
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            metadata = DeserializeMetadata(metadataJson);
            if (metadata == null)
            {
                DeleteCorruptMetadataRow(keyHash, payloadHash, updatedUtcTicks);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            RecordTouch(keyHash);
            Interlocked.Increment(ref _hitCount);
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Thumbnail);
            return true;
        }

        public bool TryRead(ThumbnailCacheKey key, out PersistentThumbnailRecord? record)
        {
            record = null;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            var keyHash = key.ComputeKeyHashHex();
            if (!TryQueryRow(keyHash, includeBlobColumns: true, out var metadataJson, out var payloadHash, out var blobRelPath, out var updatedUtcTicks))
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            if (!TryResolveBlobPath(payloadHash, blobRelPath, out var blobPath) || !File.Exists(blobPath))
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(blobPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            if (!VerifyPayloadHash(bytes, payloadHash))
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            var metadata = DeserializeMetadata(metadataJson);
            if (metadata == null)
            {
                DeleteCorruptMetadataRow(keyHash, payloadHash, updatedUtcTicks);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return false;
            }

            RecordTouch(keyHash);
            Interlocked.Increment(ref _hitCount);
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Thumbnail);
            record = new PersistentThumbnailRecord(
                metadata,
                bytes,
                payloadHash,
                TicksToDateTimeOffset(updatedUtcTicks));
            return true;
        }

        public async Task<PersistentThumbnailRecord?> TryReadAsync(
            ThumbnailCacheKey key,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            var keyHash = key.ComputeKeyHashHex();
            if (!TryQueryRow(keyHash, includeBlobColumns: true, out var metadataJson, out var payloadHash, out var blobRelPath, out var updatedUtcTicks))
            {
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            if (!TryResolveBlobPath(payloadHash, blobRelPath, out var blobPath) || !File.Exists(blobPath))
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(blobPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!VerifyPayloadHash(bytes, payloadHash))
            {
                DeleteCorruptOrMissingRow(keyHash, payloadHash);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            var metadata = DeserializeMetadata(metadataJson);
            if (metadata == null)
            {
                DeleteCorruptMetadataRow(keyHash, payloadHash, updatedUtcTicks);
                Interlocked.Increment(ref _missCount);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail);
                return null;
            }

            RecordTouch(keyHash);
            Interlocked.Increment(ref _hitCount);
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Thumbnail);
            return new PersistentThumbnailRecord(
                metadata,
                bytes,
                payloadHash,
                TicksToDateTimeOffset(updatedUtcTicks));
        }

        public int InvalidateBySourceFile(string sourceFileKey)
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrEmpty(sourceFileKey))
            {
                return 0;
            }

            RegisterFence(InvalidationFenceKind.SourceFile, target: sourceFileKey);
            return DeleteMatchingRows(
                "SourceFileKey = @target",
                cmd => cmd.Parameters.AddWithValue("@target", sourceFileKey));
        }

        public int InvalidateByAsset(string assetUniqueId)
        {
            if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrEmpty(assetUniqueId))
            {
                return 0;
            }

            RegisterFence(InvalidationFenceKind.Asset, target: assetUniqueId);
            return DeleteMatchingRows(
                "AssetUniqueId = @target",
                cmd => cmd.Parameters.AddWithValue("@target", assetUniqueId));
        }

        public int InvalidateByAssets(IEnumerable<string> assetUniqueIds)
        {
            ArgumentNullException.ThrowIfNull(assetUniqueIds);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            var uniqueIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in assetUniqueIds)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    uniqueIds.Add(id);
                }
            }

            if (uniqueIds.Count == 0)
            {
                return 0;
            }

            RegisterFence(InvalidationFenceKind.AssetSet, targetSet: uniqueIds);
            return DeleteByAssetIdSet(uniqueIds);
        }

        public int InvalidateByDecoderVersion(int staleVersion)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            RegisterFence(InvalidationFenceKind.DecoderEqual, decoderVersion: staleVersion);
            return DeleteMatchingRows(
                "DecoderVersion = @ver",
                cmd => cmd.Parameters.AddWithValue("@ver", staleVersion));
        }

        public int InvalidateStaleDecoderVersions(int minVersionForAll)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return 0;
            }

            RegisterFence(InvalidationFenceKind.DecoderBelow, decoderVersion: minVersionForAll);
            return DeleteMatchingRows(
                "DecoderVersion < @ver",
                cmd => cmd.Parameters.AddWithValue("@ver", minVersionForAll));
        }

        public void InvalidateAll()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            RegisterFence(InvalidationFenceKind.All);
            _pendingTouches.Clear();

            lock (_dbWriteLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                try
                {
                    if (!EnsureInitializedLocked())
                    {
                        DeleteBlobsDirectoryContents();
                        return;
                    }

                    var conn = GetOrCreateWriteConnectionLocked();
                    using (var tx = conn.BeginTransaction())
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE FROM ThumbnailEntries;";
                        cmd.ExecuteNonQuery();
                        tx.Commit();
                    }

                    long prevBytes = Interlocked.Exchange(ref _trackedTotalBytes, 0);
                    Interlocked.Exchange(ref _trackedEntryCount, 0);
                    Interlocked.Exchange(ref _commitsSinceMaintenance, 0);
                    DeleteBlobsDirectoryContents();
                    if (prevBytes > 0)
                    {
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            -prevBytes);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordReclaimedBytes(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            prevBytes);
                    }
                }
                catch (SqliteException ex) when (IsCorruptionException(ex))
                {
                    RecoverCorruptDatabaseLocked();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to invalidate persistent thumbnail cache: {ex.Message}");
                }
            }
        }

        public (long EntryCount, long TotalBytes, long HitCount, long MissCount, long WriteCount, long EvictionCount) GetStats()
        {
            return (
                Interlocked.Read(ref _trackedEntryCount),
                Interlocked.Read(ref _trackedTotalBytes),
                Interlocked.Read(ref _hitCount),
                Interlocked.Read(ref _missCount),
                Interlocked.Read(ref _writeCount),
                Interlocked.Read(ref _evictionCount));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Task? writerTask;
            lock (_enqueueLock)
            {
                _writeChannel.Writer.TryComplete();
                writerTask = _writerTask;
            }

            if (writerTask != null)
            {
                try
                {
                    writerTask.GetAwaiter().GetResult();
                }
                catch
                {
                }
            }

            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            lock (_dbWriteLock)
            {
                _lifecycleLock.EnterWriteLock();
                try
                {
                    ClearReadPool();
                    DisposeWriteConnectionLocked(checkpointWal: true);
                }
                finally
                {
                    _lifecycleLock.ExitWriteLock();
                }
            }

            _lifecycleLock.Dispose();
            _disposeCts.Dispose();
        }

        private async Task RunWriterLoopAsync()
        {
            var batchWrites = new List<PendingWrite>(DrainBatchSize);
            var flushWaiters = new List<TaskCompletionSource>(4);
            var fencesToRelease = new List<InvalidationFence>(4);
            var reader = _writeChannel.Reader;

            try
            {
                while (await reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    batchWrites.Clear();
                    flushWaiters.Clear();
                    fencesToRelease.Clear();

                    while (batchWrites.Count < DrainBatchSize && reader.TryRead(out var command))
                    {
                        switch (command.Kind)
                        {
                            case QueueItemKind.Write:
                                if (command.Write != null)
                                {
                                    Interlocked.Decrement(ref _pendingWriteCount);
                                    batchWrites.Add(command.Write);
                                }
                                break;
                            case QueueItemKind.Flush:
                                if (command.FlushTcs != null)
                                {
                                    flushWaiters.Add(command.FlushTcs);
                                }
                                break;
                            case QueueItemKind.Fence:
                                if (command.Fence != null)
                                {
                                    fencesToRelease.Add(command.Fence);
                                }
                                break;
                        }
                    }

                    if (batchWrites.Count > 0 || !_pendingTouches.IsEmpty)
                    {
                        CommitBatch(batchWrites, forceTouchFlush: flushWaiters.Count > 0);
                    }

                    if (fencesToRelease.Count > 0)
                    {
                        lock (_fenceLock)
                        {
                            for (var i = 0; i < fencesToRelease.Count; i++)
                            {
                                _activeFences.Remove(fencesToRelease[i]);
                            }
                        }
                    }

                    for (var i = 0; i < flushWaiters.Count; i++)
                    {
                        flushWaiters[i].TrySetResult();
                    }
                }
            }
            finally
            {
                for (var i = 0; i < flushWaiters.Count; i++)
                {
                    flushWaiters[i].TrySetResult();
                }

                while (reader.TryRead(out var leftover))
                {
                    if (leftover.Kind == QueueItemKind.Write && leftover.Write != null)
                    {
                        Interlocked.Decrement(ref _pendingWriteCount);
                    }
                    else if (leftover.Kind == QueueItemKind.Flush)
                    {
                        leftover.FlushTcs?.TrySetResult();
                    }
                }

                lock (_fenceLock)
                {
                    _activeFences.Clear();
                }
            }
        }

        private void CommitBatch(List<PendingWrite> writes, bool forceTouchFlush)
        {
            var filteredByKey = new Dictionary<string, PendingWrite>(writes.Count, StringComparer.Ordinal);
            lock (_fenceLock)
            {
                for (var i = 0; i < writes.Count; i++)
                {
                    var write = writes[i];
                    var blocked = false;
                    for (var f = 0; f < _activeFences.Count; f++)
                    {
                        if (_activeFences[f].Blocks(write))
                        {
                            blocked = true;
                            break;
                        }
                    }

                    if (!blocked)
                    {
                        filteredByKey[write.KeyHash] = write;
                    }
                }
            }

            List<KeyValuePair<string, long>>? touches = null;
            if (forceTouchFlush || filteredByKey.Count > 0)
            {
                touches = DrainPendingTouches();
            }

            if (filteredByKey.Count == 0 && (touches == null || touches.Count == 0))
            {
                return;
            }

            var preparedItems = new List<(PendingWrite Write, string PayloadHash, string BlobRelPath, string BlobFullPath, string MetadataJson, long ByteSize)>(filteredByKey.Count);
            foreach (var write in filteredByKey.Values)
            {
                var payloadHash = Convert.ToHexStringLower(SHA256.HashData(write.CompressedBytes));
                var blobRelPath = BuildBlobRelativePath(payloadHash);
                var blobFullPath = Path.Combine(_blobsDir, blobRelPath.Substring(BlobsFolderName.Length + 1).Replace('/', Path.DirectorySeparatorChar));
                var metadataJson = JsonSerializer.Serialize(write.Metadata, MetadataJsonOptions);
                preparedItems.Add((write, payloadHash, blobRelPath, blobFullPath, metadataJson, write.CompressedBytes.LongLength));
            }

            if (preparedItems.Count == 0 && (touches == null || touches.Count == 0))
            {
                return;
            }

            long countDelta = 0;
            long bytesDelta = 0;
            long appliedWrites = 0;
            long evictedNow = 0;

            lock (_dbWriteLock)
            {
                try
                {
                    if (!EnsureInitializedLocked())
                    {
                        return;
                    }

                    var conn = GetOrCreateWriteConnectionLocked();
                    using var tx = conn.BeginTransaction();
                    var candidateBlobs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var protectedKeys = new HashSet<string>(StringComparer.Ordinal);

                    // Re-check active invalidation fences after acquiring the DB write lock so an
                    // invalidation that committed between queue drain and lock acquisition cannot be resurrected.
                    List<(PendingWrite Write, string PayloadHash, string BlobRelPath, string BlobFullPath, string MetadataJson, long ByteSize)> itemsToCommit = preparedItems;
                    if (preparedItems.Count > 0)
                    {
                        lock (_fenceLock)
                        {
                            if (_activeFences.Count > 0)
                            {
                                itemsToCommit = new List<(PendingWrite, string, string, string, string, long)>(preparedItems.Count);
                                for (var i = 0; i < preparedItems.Count; i++)
                                {
                                    var candidate = preparedItems[i];
                                    var blocked = false;
                                    for (var f = 0; f < _activeFences.Count; f++)
                                    {
                                        if (_activeFences[f].Blocks(candidate.Write))
                                        {
                                            blocked = true;
                                            break;
                                        }
                                    }

                                    if (!blocked)
                                    {
                                        itemsToCommit.Add(candidate);
                                    }
                                }
                            }
                        }
                    }

                    if (itemsToCommit.Count > 0)
                    {
                        using var existingCmd = conn.CreateCommand();
                        existingCmd.Transaction = tx;
                        existingCmd.CommandText = "SELECT ByteSize, PayloadHash, BlobRelPath FROM ThumbnailEntries WHERE KeyHash = @keyHash LIMIT 1;";
                        var existKeyParam = existingCmd.Parameters.Add("@keyHash", SqliteType.Text);
                        existingCmd.Prepare();

                        using var upsertCmd = conn.CreateCommand();
                        upsertCmd.Transaction = tx;
                        upsertCmd.CommandText = @"
                            INSERT INTO ThumbnailEntries (
                                KeyHash, AssetUniqueId, SourceFileKey, SourceFingerprint,
                                AssetRevision, DecoderVersion, TargetSideBucket, FitMode,
                                TransformFlags, ColorFlags, PayloadHash, BlobRelPath,
                                ByteSize, MetadataJson, UpdatedUtc, LastAccessedUtc)
                            VALUES (
                                @keyHash, @assetUniqueId, @sourceFileKey, @sourceFingerprint,
                                @assetRevision, @decoderVersion, @targetSideBucket, @fitMode,
                                @transformFlags, @colorFlags, @payloadHash, @blobRelPath,
                                @byteSize, @metadataJson, @updatedUtc, @lastAccessedUtc)
                            ON CONFLICT(KeyHash) DO UPDATE SET
                                AssetUniqueId = excluded.AssetUniqueId,
                                SourceFileKey = excluded.SourceFileKey,
                                SourceFingerprint = excluded.SourceFingerprint,
                                AssetRevision = excluded.AssetRevision,
                                DecoderVersion = excluded.DecoderVersion,
                                TargetSideBucket = excluded.TargetSideBucket,
                                FitMode = excluded.FitMode,
                                TransformFlags = excluded.TransformFlags,
                                ColorFlags = excluded.ColorFlags,
                                PayloadHash = excluded.PayloadHash,
                                BlobRelPath = excluded.BlobRelPath,
                                ByteSize = excluded.ByteSize,
                                MetadataJson = excluded.MetadataJson,
                                UpdatedUtc = excluded.UpdatedUtc,
                                LastAccessedUtc = excluded.LastAccessedUtc;";
                        var pKeyHash = upsertCmd.Parameters.Add("@keyHash", SqliteType.Text);
                        var pAssetId = upsertCmd.Parameters.Add("@assetUniqueId", SqliteType.Text);
                        var pSourceKey = upsertCmd.Parameters.Add("@sourceFileKey", SqliteType.Text);
                        var pFingerprint = upsertCmd.Parameters.Add("@sourceFingerprint", SqliteType.Text);
                        var pRevision = upsertCmd.Parameters.Add("@assetRevision", SqliteType.Integer);
                        var pDecoderVer = upsertCmd.Parameters.Add("@decoderVersion", SqliteType.Integer);
                        var pSideBucket = upsertCmd.Parameters.Add("@targetSideBucket", SqliteType.Integer);
                        var pFitMode = upsertCmd.Parameters.Add("@fitMode", SqliteType.Integer);
                        var pTransform = upsertCmd.Parameters.Add("@transformFlags", SqliteType.Integer);
                        var pColor = upsertCmd.Parameters.Add("@colorFlags", SqliteType.Integer);
                        var pPayloadHash = upsertCmd.Parameters.Add("@payloadHash", SqliteType.Text);
                        var pBlobRel = upsertCmd.Parameters.Add("@blobRelPath", SqliteType.Text);
                        var pByteSize = upsertCmd.Parameters.Add("@byteSize", SqliteType.Integer);
                        var pMetaJson = upsertCmd.Parameters.Add("@metadataJson", SqliteType.Text);
                        var pUpdatedUtc = upsertCmd.Parameters.Add("@updatedUtc", SqliteType.Integer);
                        var pAccessedUtc = upsertCmd.Parameters.Add("@lastAccessedUtc", SqliteType.Integer);
                        upsertCmd.Prepare();

                        for (var i = 0; i < itemsToCommit.Count; i++)
                        {
                            var item = itemsToCommit[i];
                            // Write or restore the content-addressed blob while holding _dbWriteLock so no
                            // concurrent invalidation can unlink it before this transaction commits.
                            if (!TryWriteBlobAtomically(item.BlobFullPath, item.Write.CompressedBytes))
                            {
                                continue;
                            }

                            var keyHash = item.Write.KeyHash;
                            existKeyParam.Value = keyHash;

                            var existed = false;
                            long previousSize = 0;
                            string? previousHash = null;
                            string? previousRelPath = null;
                            using (var reader = existingCmd.ExecuteReader())
                            {
                                if (reader.Read())
                                {
                                    existed = true;
                                    previousSize = reader.GetInt64(0);
                                    previousHash = reader.GetString(1);
                                    previousRelPath = reader.GetString(2);
                                }
                            }

                            var nowTicks = NextMonotonicUtcTicks();
                            pKeyHash.Value = keyHash;
                            pAssetId.Value = item.Write.Key.AssetUniqueId;
                            pSourceKey.Value = item.Write.Key.SourceFileKey;
                            pFingerprint.Value = item.Write.Key.SourceFingerprint;
                            pRevision.Value = item.Write.Key.AssetRevision;
                            pDecoderVer.Value = item.Write.Key.DecoderVersion;
                            pSideBucket.Value = item.Write.Key.TargetSideBucket;
                            pFitMode.Value = (int)item.Write.Key.FitMode;
                            pTransform.Value = (int)item.Write.Key.TransformFlags;
                            pColor.Value = (int)item.Write.Key.ColorFlags;
                            pPayloadHash.Value = item.PayloadHash;
                            pBlobRel.Value = item.BlobRelPath;
                            pByteSize.Value = item.ByteSize;
                            pMetaJson.Value = item.MetadataJson;
                            pUpdatedUtc.Value = nowTicks;
                            pAccessedUtc.Value = nowTicks;
                            upsertCmd.ExecuteNonQuery();

                            appliedWrites++;
                            protectedKeys.Add(keyHash);
                            if (existed)
                            {
                                bytesDelta += item.ByteSize - previousSize;
                                if (!string.IsNullOrEmpty(previousHash)
                                    && !string.Equals(previousHash, item.PayloadHash, StringComparison.OrdinalIgnoreCase)
                                    && !string.IsNullOrEmpty(previousRelPath))
                                {
                                    candidateBlobs[previousHash] = previousRelPath;
                                }
                            }
                            else
                            {
                                countDelta++;
                                bytesDelta += item.ByteSize;
                            }
                        }
                    }

                    if (touches != null && touches.Count > 0)
                    {
                        ApplyTouchesInTransaction(conn, tx, touches);
                    }

                    var nextEntryCount = Math.Max(0L, _trackedEntryCount + countDelta);
                    var nextTotalBytes = Math.Max(0L, _trackedTotalBytes + bytesDelta);
                    var commitsSinceMaintenance = appliedWrites > 0 ? _commitsSinceMaintenance + 1 : _commitsSinceMaintenance;
                    var budget = Volatile.Read(ref _maxDiskBytes);
                    var shouldEvict = (budget == 0 && nextEntryCount > 0)
                        || (nextTotalBytes > budget && commitsSinceMaintenance >= 1)
                        || (commitsSinceMaintenance >= _maintenanceWriteInterval && nextTotalBytes > budget);

                    if (shouldEvict)
                    {
                        evictedNow = EvictOverBudgetInTransaction(
                            conn,
                            tx,
                            budget,
                            protectedKeys,
                            candidateBlobs,
                            out nextEntryCount,
                            out nextTotalBytes);
                        commitsSinceMaintenance = 0;
                    }
                    else if (commitsSinceMaintenance >= _maintenanceWriteInterval)
                    {
                        commitsSinceMaintenance = 0;
                    }

                    List<string>? blobsToDelete = null;
                    if (candidateBlobs.Count > 0)
                    {
                        blobsToDelete = CollectUnreferencedBlobPaths(conn, tx, candidateBlobs);
                    }

                    tx.Commit();

                    if (blobsToDelete != null && blobsToDelete.Count > 0)
                    {
                        DeleteBlobFilesQuietly(blobsToDelete);
                    }

                    Interlocked.Exchange(ref _trackedEntryCount, nextEntryCount);
                    Interlocked.Exchange(ref _trackedTotalBytes, nextTotalBytes);
                    Interlocked.Exchange(ref _commitsSinceMaintenance, commitsSinceMaintenance);
                    if (bytesDelta != 0)
                    {
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            bytesDelta);
                    }
                    if (appliedWrites > 0)
                    {
                        Interlocked.Add(ref _writeCount, appliedWrites);
                    }

                    if (evictedNow > 0)
                    {
                        Interlocked.Add(ref _evictionCount, evictedNow);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            0);
                    }
                }
                catch (SqliteException ex) when (IsCorruptionException(ex))
                {
                    RecoverCorruptDatabaseLocked();
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to commit thumbnail cache batch: {ex.Message}");
                    return;
                }
            }
        }

        private long EvictOverBudgetInTransaction(
            SqliteConnection conn,
            SqliteTransaction tx,
            long maxDiskBytes,
            HashSet<string> protectedKeys,
            Dictionary<string, string> candidateBlobs,
            out long remainingEntries,
            out long remainingBytes)
        {
            remainingEntries = 0;
            remainingBytes = 0;

            using (var statsCmd = conn.CreateCommand())
            {
                statsCmd.Transaction = tx;
                statsCmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(ByteSize), 0) FROM ThumbnailEntries;";
                using var reader = statsCmd.ExecuteReader();
                if (reader.Read())
                {
                    remainingEntries = reader.GetInt64(0);
                    remainingBytes = reader.GetInt64(1);
                }
            }

            if (remainingBytes <= maxDiskBytes)
            {
                return 0;
            }

            var targetBytes = maxDiskBytes <= 0
                ? 0L
                : Math.Max(0L, (long)Math.Floor(maxDiskBytes * EvictionHighWaterRatio));

            var toDelete = new List<(string KeyHash, long ByteSize, string PayloadHash, string BlobRelPath)>();
            using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = @"
                    SELECT KeyHash, ByteSize, PayloadHash, BlobRelPath
                    FROM ThumbnailEntries
                    ORDER BY LastAccessedUtc ASC, UpdatedUtc ASC;";
                using var reader = selCmd.ExecuteReader();
                while (reader.Read() && remainingBytes > targetBytes)
                {
                    var keyHash = reader.GetString(0);
                    if (maxDiskBytes > 0 && protectedKeys.Contains(keyHash))
                    {
                        continue;
                    }

                    var byteSize = Math.Max(0L, reader.GetInt64(1));
                    var payloadHash = reader.GetString(2);
                    var blobRelPath = reader.GetString(3);
                    toDelete.Add((keyHash, byteSize, payloadHash, blobRelPath));
                    remainingEntries = Math.Max(0L, remainingEntries - 1);
                    remainingBytes = Math.Max(0L, remainingBytes - byteSize);
                }
            }

            if (toDelete.Count == 0)
            {
                return 0;
            }

            using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM ThumbnailEntries WHERE KeyHash = @keyHash;";
            var pKey = delCmd.Parameters.Add("@keyHash", SqliteType.Text);
            delCmd.Prepare();

            for (var i = 0; i < toDelete.Count; i++)
            {
                var row = toDelete[i];
                pKey.Value = row.KeyHash;
                delCmd.ExecuteNonQuery();
                if (!string.IsNullOrEmpty(row.PayloadHash) && !string.IsNullOrEmpty(row.BlobRelPath))
                {
                    candidateBlobs[row.PayloadHash] = row.BlobRelPath;
                }
            }

            return toDelete.Count;
        }

        private bool TryQueryRow(
            string keyHash,
            bool includeBlobColumns,
            out string metadataJson,
            out string payloadHash,
            out string blobRelPath,
            out long updatedUtcTicks)
        {
            metadataJson = string.Empty;
            payloadHash = string.Empty;
            blobRelPath = string.Empty;
            updatedUtcTicks = 0;

            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var lockEntered = false;
            var needsRecovery = false;
            try
            {
                try
                {
                    _lifecycleLock.EnterReadLock();
                    lockEntered = true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                SqliteConnection? conn = null;
                long rentedGeneration = 0;
                var healthy = false;
                try
                {
                    conn = RentReadConnection(out rentedGeneration, out var corruptHeader);
                    if (corruptHeader)
                    {
                        needsRecovery = true;
                        return false;
                    }

                    if (conn == null)
                    {
                        return false;
                    }

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = includeBlobColumns
                        ? "SELECT MetadataJson, PayloadHash, BlobRelPath, UpdatedUtc FROM ThumbnailEntries WHERE KeyHash = @keyHash LIMIT 1;"
                        : "SELECT MetadataJson FROM ThumbnailEntries WHERE KeyHash = @keyHash LIMIT 1;";
                    cmd.Parameters.AddWithValue("@keyHash", keyHash);

                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read())
                    {
                        healthy = true;
                        return false;
                    }

                    metadataJson = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    if (includeBlobColumns)
                    {
                        payloadHash = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        blobRelPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                        updatedUtcTicks = reader.IsDBNull(3) ? 0L : reader.GetInt64(3);
                    }

                    healthy = true;
                    return true;
                }
                catch (SqliteException ex) when (IsCorruptionException(ex))
                {
                    needsRecovery = true;
                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    ReturnReadConnection(conn, rentedGeneration, healthy);
                }
            }
            finally
            {
                if (lockEntered)
                {
                    _lifecycleLock.ExitReadLock();
                }

                if (needsRecovery && Volatile.Read(ref _disposed) == 0)
                {
                    lock (_dbWriteLock)
                    {
                        if (Volatile.Read(ref _disposed) == 0)
                        {
                            RecoverCorruptDatabaseLocked();
                        }
                    }
                }
            }
        }

        private int DeleteMatchingRows(string whereClause, Action<SqliteCommand> bindParameters)
        {
            var deletedCount = 0;

            lock (_dbWriteLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                try
                {
                    if (!EnsureInitializedLocked())
                    {
                        return 0;
                    }

                    var conn = GetOrCreateWriteConnectionLocked();
                    using var tx = conn.BeginTransaction();
                    var candidateBlobs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    long deletedBytes = 0;

                    using (var selCmd = conn.CreateCommand())
                    {
                        selCmd.Transaction = tx;
                        selCmd.CommandText = $"SELECT ByteSize, PayloadHash, BlobRelPath FROM ThumbnailEntries WHERE {whereClause};";
                        bindParameters(selCmd);
                        using var reader = selCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            deletedCount++;
                            deletedBytes += Math.Max(0L, reader.GetInt64(0));
                            var hash = reader.GetString(1);
                            var relPath = reader.GetString(2);
                            if (!string.IsNullOrEmpty(hash) && !string.IsNullOrEmpty(relPath))
                            {
                                candidateBlobs[hash] = relPath;
                            }
                        }
                    }

                    if (deletedCount == 0)
                    {
                        return 0;
                    }

                    using (var delCmd = conn.CreateCommand())
                    {
                        delCmd.Transaction = tx;
                        delCmd.CommandText = $"DELETE FROM ThumbnailEntries WHERE {whereClause};";
                        bindParameters(delCmd);
                        deletedCount = delCmd.ExecuteNonQuery();
                    }

                    List<string>? blobsToDelete = null;
                    if (candidateBlobs.Count > 0)
                    {
                        blobsToDelete = CollectUnreferencedBlobPaths(conn, tx, candidateBlobs);
                    }

                    tx.Commit();

                    if (blobsToDelete != null && blobsToDelete.Count > 0)
                    {
                        DeleteBlobFilesQuietly(blobsToDelete);
                    }

                    Interlocked.Exchange(ref _trackedEntryCount, Math.Max(0L, _trackedEntryCount - deletedCount));
                    Interlocked.Exchange(ref _trackedTotalBytes, Math.Max(0L, _trackedTotalBytes - deletedBytes));
                    if (deletedBytes > 0)
                    {
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            -deletedBytes);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordReclaimedBytes(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            deletedBytes);
                    }
                }
                catch (SqliteException ex) when (IsCorruptionException(ex))
                {
                    RecoverCorruptDatabaseLocked();
                    return 0;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to invalidate thumbnail cache entries: {ex.Message}");
                    return 0;
                }
            }

            return deletedCount;
        }

        private int DeleteByAssetIdSet(HashSet<string> assetUniqueIds)
        {
            var idList = new List<string>(assetUniqueIds);
            var totalDeleted = 0;

            lock (_dbWriteLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return 0;
                }

                try
                {
                    if (!EnsureInitializedLocked())
                    {
                        return 0;
                    }

                    var conn = GetOrCreateWriteConnectionLocked();
                    using var tx = conn.BeginTransaction();
                    var candidateBlobs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    long deletedBytes = 0;

                    for (var offset = 0; offset < idList.Count; offset += SqliteBatchDeleteParamLimit)
                    {
                        var count = Math.Min(SqliteBatchDeleteParamLimit, idList.Count - offset);
                        var placeholders = new string[count];
                        for (var i = 0; i < count; i++)
                        {
                            placeholders[i] = "@id" + i;
                        }

                        var inClause = string.Join(",", placeholders);

                        using (var selCmd = conn.CreateCommand())
                        {
                            selCmd.Transaction = tx;
                            selCmd.CommandText = $"SELECT ByteSize, PayloadHash, BlobRelPath FROM ThumbnailEntries WHERE AssetUniqueId IN ({inClause});";
                            for (var i = 0; i < count; i++)
                            {
                                selCmd.Parameters.AddWithValue(placeholders[i], idList[offset + i]);
                            }

                            using var reader = selCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                deletedBytes += Math.Max(0L, reader.GetInt64(0));
                                var hash = reader.GetString(1);
                                var relPath = reader.GetString(2);
                                if (!string.IsNullOrEmpty(hash) && !string.IsNullOrEmpty(relPath))
                                {
                                    candidateBlobs[hash] = relPath;
                                }
                            }
                        }

                        using (var delCmd = conn.CreateCommand())
                        {
                            delCmd.Transaction = tx;
                            delCmd.CommandText = $"DELETE FROM ThumbnailEntries WHERE AssetUniqueId IN ({inClause});";
                            for (var i = 0; i < count; i++)
                            {
                                delCmd.Parameters.AddWithValue(placeholders[i], idList[offset + i]);
                            }

                            totalDeleted += delCmd.ExecuteNonQuery();
                        }
                    }

                    if (totalDeleted == 0)
                    {
                        return 0;
                    }

                    List<string>? blobsToDelete = null;
                    if (candidateBlobs.Count > 0)
                    {
                        blobsToDelete = CollectUnreferencedBlobPaths(conn, tx, candidateBlobs);
                    }

                    tx.Commit();

                    if (blobsToDelete != null && blobsToDelete.Count > 0)
                    {
                        DeleteBlobFilesQuietly(blobsToDelete);
                    }

                    Interlocked.Exchange(ref _trackedEntryCount, Math.Max(0L, _trackedEntryCount - totalDeleted));
                    Interlocked.Exchange(ref _trackedTotalBytes, Math.Max(0L, _trackedTotalBytes - deletedBytes));
                    if (deletedBytes > 0)
                    {
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            -deletedBytes);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordReclaimedBytes(
                            AssetStudio.Caching.CacheCategory.Thumbnail,
                            null,
                            deletedBytes);
                    }
                }
                catch (SqliteException ex) when (IsCorruptionException(ex))
                {
                    RecoverCorruptDatabaseLocked();
                    return 0;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to invalidate thumbnail cache entries by asset set: {ex.Message}");
                    return 0;
                }
            }

            return totalDeleted;
        }

        private void DeleteCorruptOrMissingRow(string keyHash, string payloadHash)
        {
            DeleteMatchingRows(
                "KeyHash = @keyHash AND PayloadHash = @payloadHash",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@keyHash", keyHash);
                    cmd.Parameters.AddWithValue("@payloadHash", payloadHash);
                });
        }

        private void DeleteCorruptMetadataRow(string keyHash, string payloadHash, long updatedUtcTicks)
        {
            DeleteMatchingRows(
                "KeyHash = @keyHash AND PayloadHash = @payloadHash AND UpdatedUtc = @updatedUtc",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@keyHash", keyHash);
                    cmd.Parameters.AddWithValue("@payloadHash", payloadHash);
                    cmd.Parameters.AddWithValue("@updatedUtc", updatedUtcTicks);
                });
        }

        private List<string> CollectUnreferencedBlobPaths(
            SqliteConnection conn,
            SqliteTransaction tx,
            Dictionary<string, string> candidateBlobs)
        {
            var unreferenced = new List<string>();
            using var refCmd = conn.CreateCommand();
            refCmd.Transaction = tx;
            refCmd.CommandText = "SELECT COUNT(*) FROM ThumbnailEntries WHERE PayloadHash = @hash;";
            var pHash = refCmd.Parameters.Add("@hash", SqliteType.Text);
            refCmd.Prepare();

            foreach (var (payloadHash, blobRelPath) in candidateBlobs)
            {
                pHash.Value = payloadHash;
                var count = Convert.ToInt64(refCmd.ExecuteScalar() ?? 0L);
                if (count == 0 && TryResolveBlobPath(payloadHash, blobRelPath, out var fullPath))
                {
                    unreferenced.Add(fullPath);
                }
            }

            return unreferenced;
        }

        private void RegisterFence(
            InvalidationFenceKind kind,
            string? target = null,
            HashSet<string>? targetSet = null,
            int decoderVersion = 0)
        {
            lock (_enqueueLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var cutoffSeq = _nextSeq + 1;
                var fence = new InvalidationFence(kind, cutoffSeq, target, targetSet, decoderVersion);
                lock (_fenceLock)
                {
                    _activeFences.Add(fence);
                }

                if (_writeChannel.Writer.TryWrite(new QueueCommand(fence)))
                {
                    _nextSeq = cutoffSeq;
                    return;
                }

                lock (_fenceLock)
                {
                    _activeFences.Remove(fence);
                }
            }
        }

        private void RecordTouch(string keyHash)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _pendingTouches[keyHash] = NextMonotonicUtcTicks();
        }

        private List<KeyValuePair<string, long>>? DrainPendingTouches()
        {
            if (_pendingTouches.IsEmpty)
            {
                return null;
            }

            var drained = new List<KeyValuePair<string, long>>();
            foreach (var pair in _pendingTouches)
            {
                if (_pendingTouches.TryRemove(pair))
                {
                    drained.Add(pair);
                }
            }

            return drained.Count > 0 ? drained : null;
        }

        private static void ApplyTouchesInTransaction(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<KeyValuePair<string, long>> touches)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                UPDATE ThumbnailEntries
                SET LastAccessedUtc = CASE WHEN LastAccessedUtc < @ts THEN @ts ELSE LastAccessedUtc END
                WHERE KeyHash = @keyHash;";
            var pTs = cmd.Parameters.Add("@ts", SqliteType.Integer);
            var pKey = cmd.Parameters.Add("@keyHash", SqliteType.Text);
            cmd.Prepare();

            for (var i = 0; i < touches.Count; i++)
            {
                pKey.Value = touches[i].Key;
                pTs.Value = touches[i].Value;
                cmd.ExecuteNonQuery();
            }
        }

        private SqliteConnection? RentReadConnection(out long generation, out bool corruptHeader)
        {
            corruptHeader = false;
            generation = Interlocked.Read(ref _dbGeneration);
            if (Volatile.Read(ref _disposed) != 0 || !File.Exists(DatabasePath))
            {
                return null;
            }

            if (_readPool.TryTake(out var pooled))
            {
                return pooled;
            }

            if (!SQLiteProjectIndexCache.HasValidSqliteHeader(DatabasePath))
            {
                corruptHeader = true;
                return null;
            }

            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = BusyTimeoutMs / 1000
            }.ToString();

            var conn = new SqliteConnection(connStr);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = $@"
                    PRAGMA query_only = ON;
                    PRAGMA busy_timeout = {BusyTimeoutMs};
                    PRAGMA temp_store = MEMORY;";
                pragma.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        private void ReturnReadConnection(SqliteConnection? conn, long generation, bool healthy)
        {
            if (conn == null)
            {
                return;
            }

            if (healthy
                && Volatile.Read(ref _disposed) == 0
                && generation == Interlocked.Read(ref _dbGeneration))
            {
                _readPool.Add(conn);
                return;
            }

            try
            {
                conn.Dispose();
            }
            catch
            {
            }
        }

        private void ClearReadPool()
        {
            while (_readPool.TryTake(out var conn))
            {
                try
                {
                    conn.Dispose();
                }
                catch
                {
                }
            }
        }

        private SqliteConnection GetOrCreateWriteConnectionLocked()
        {
            if (_writeConnection != null)
            {
                return _writeConnection;
            }

            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = BusyTimeoutMs / 1000
            }.ToString();

            var conn = new SqliteConnection(connStr);
            try
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = $@"
                    PRAGMA journal_mode = WAL;
                    PRAGMA synchronous = NORMAL;
                    PRAGMA busy_timeout = {BusyTimeoutMs};
                    PRAGMA temp_store = MEMORY;";
                pragma.ExecuteNonQuery();
                _writeConnection = conn;
                return conn;
            }
            catch
            {
                conn.Dispose();
                throw;
            }
        }

        private void DisposeWriteConnectionLocked(bool checkpointWal = false)
        {
            var conn = _writeConnection;
            _writeConnection = null;
            if (conn != null)
            {
                if (checkpointWal && _initialized && File.Exists(DatabasePath))
                {
                    try
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        cmd.ExecuteNonQuery();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Warning($"Failed to checkpoint thumbnail cache WAL during dispose for '{DatabasePath}': {ex.Message}");
                    }
                }

                try
                {
                    conn.Dispose();
                }
                catch
                {
                }
            }
        }

        private bool EnsureInitializedLocked()
        {
            if (_initialized && File.Exists(DatabasePath))
            {
                return true;
            }

            try
            {
                Directory.CreateDirectory(CacheRoot);
                Directory.CreateDirectory(_blobsDir);

                if (File.Exists(DatabasePath) && !SQLiteProjectIndexCache.HasValidSqliteHeader(DatabasePath))
                {
                    DeleteThumbnailStoreFilesLocked();
                }

                var conn = GetOrCreateWriteConnectionLocked();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS ThumbnailEntries (
                            KeyHash TEXT PRIMARY KEY,
                            AssetUniqueId TEXT NOT NULL,
                            SourceFileKey TEXT NOT NULL,
                            SourceFingerprint TEXT NOT NULL,
                            AssetRevision INTEGER NOT NULL,
                            DecoderVersion INTEGER NOT NULL,
                            TargetSideBucket INTEGER NOT NULL,
                            FitMode INTEGER NOT NULL,
                            TransformFlags INTEGER NOT NULL,
                            ColorFlags INTEGER NOT NULL,
                            PayloadHash TEXT NOT NULL,
                            BlobRelPath TEXT NOT NULL,
                            ByteSize INTEGER NOT NULL,
                            MetadataJson TEXT NOT NULL,
                            UpdatedUtc INTEGER NOT NULL,
                            LastAccessedUtc INTEGER NOT NULL
                        ) WITHOUT ROWID;
                        CREATE INDEX IF NOT EXISTS idx_thumb_asset ON ThumbnailEntries(AssetUniqueId);
                        CREATE INDEX IF NOT EXISTS idx_thumb_source ON ThumbnailEntries(SourceFileKey);
                        CREATE INDEX IF NOT EXISTS idx_thumb_lru ON ThumbnailEntries(LastAccessedUtc, UpdatedUtc);
                        CREATE INDEX IF NOT EXISTS idx_thumb_payload ON ThumbnailEntries(PayloadHash);";
                    cmd.ExecuteNonQuery();
                }

                using (var statsCmd = conn.CreateCommand())
                {
                    statsCmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(ByteSize), 0) FROM ThumbnailEntries;";
                    using var reader = statsCmd.ExecuteReader();
                    if (reader.Read())
                    {
                        Interlocked.Exchange(ref _trackedEntryCount, reader.GetInt64(0));
                        Interlocked.Exchange(ref _trackedTotalBytes, reader.GetInt64(1));
                    }
                }

                _initialized = true;
                SweepStaleOrphanTempBlobsSafe();
                return true;
            }
            catch (SqliteException ex) when (IsCorruptionException(ex))
            {
                return RecoverCorruptDatabaseLocked(allowRetry: false);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to initialize persistent thumbnail cache at '{DatabasePath}': {ex.Message}");
                return false;
            }
        }

        private bool RecoverCorruptDatabaseLocked(bool allowRetry = true)
        {
            Logger.Warning($"Recovering corrupt persistent thumbnail cache at '{DatabasePath}'.");
            _lifecycleLock.EnterWriteLock();
            try
            {
                Interlocked.Increment(ref _dbGeneration);
                _initialized = false;
                _pendingTouches.Clear();
                ClearReadPool();
                DisposeWriteConnectionLocked();
                DeleteOrQuarantineThumbnailStoreFilesLocked();

                Interlocked.Exchange(ref _trackedEntryCount, 0);
                Interlocked.Exchange(ref _trackedTotalBytes, 0);
                Interlocked.Exchange(ref _commitsSinceMaintenance, 0);
            }
            finally
            {
                _lifecycleLock.ExitWriteLock();
            }

            if (!allowRetry || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            try
            {
                Directory.CreateDirectory(CacheRoot);
                Directory.CreateDirectory(_blobsDir);
                var conn = GetOrCreateWriteConnectionLocked();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS ThumbnailEntries (
                        KeyHash TEXT PRIMARY KEY,
                        AssetUniqueId TEXT NOT NULL,
                        SourceFileKey TEXT NOT NULL,
                        SourceFingerprint TEXT NOT NULL,
                        AssetRevision INTEGER NOT NULL,
                        DecoderVersion INTEGER NOT NULL,
                        TargetSideBucket INTEGER NOT NULL,
                        FitMode INTEGER NOT NULL,
                        TransformFlags INTEGER NOT NULL,
                        ColorFlags INTEGER NOT NULL,
                        PayloadHash TEXT NOT NULL,
                        BlobRelPath TEXT NOT NULL,
                        ByteSize INTEGER NOT NULL,
                        MetadataJson TEXT NOT NULL,
                        UpdatedUtc INTEGER NOT NULL,
                        LastAccessedUtc INTEGER NOT NULL
                    ) WITHOUT ROWID;
                    CREATE INDEX IF NOT EXISTS idx_thumb_asset ON ThumbnailEntries(AssetUniqueId);
                    CREATE INDEX IF NOT EXISTS idx_thumb_source ON ThumbnailEntries(SourceFileKey);
                    CREATE INDEX IF NOT EXISTS idx_thumb_lru ON ThumbnailEntries(LastAccessedUtc, UpdatedUtc);
                    CREATE INDEX IF NOT EXISTS idx_thumb_payload ON ThumbnailEntries(PayloadHash);";
                cmd.ExecuteNonQuery();
                _initialized = true;
                SweepStaleOrphanTempBlobsSafe();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to recreate persistent thumbnail cache after corruption: {ex.Message}");
                return false;
            }
        }

        private void SweepStaleOrphanTempBlobsSafe()
        {
            try
            {
                if (!Directory.Exists(CacheRoot)
                    || AssetStudio.Storage.StoragePathProtection.IsProtectedPath(CacheRoot)
                    || AssetStudio.Storage.StoragePathProtection.HasReparsePointInChain(CacheRoot, CacheRoot))
                {
                    return;
                }

                AssetStudio.Storage.StoragePathProtection.WriteOwnershipMarker(CacheRoot, "cache");
                var policy = new AssetStudio.Storage.StorageCleanupPolicy
                {
                    StaleTempMinAge = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions().StaleTempMinAge,
                    CleanOrphanTempFiles = true,
                    CleanAbandonedWorkspaces = false,
                    CleanExpiredCheckpoints = false,
                    CleanCorruptSidecars = false
                };
                AssetStudio.Storage.SafeStorageCleaner.CleanOwnedDirectory(
                    CacheRoot,
                    policy,
                    onReclaimedAndInvalid: static (reclaimed, invalid) =>
                    {
                        if (reclaimed > 0)
                        {
                            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordReclaimedBytes(
                                AssetStudio.Caching.CacheCategory.Thumbnail,
                                null,
                                reclaimed);
                        }
                        if (invalid > 0)
                        {
                            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordInvalidEntry(
                                AssetStudio.Caching.CacheCategory.Thumbnail,
                                null,
                                invalid);
                        }
                    });
            }
            catch
            {
                // Best-effort stale temp blob sweep on startup.
            }
        }

        private void DeleteThumbnailStoreFilesLocked()
        {
            DeleteOrQuarantineFileQuietly(DatabasePath);
            DeleteOrQuarantineFileQuietly(DatabasePath + "-wal");
            DeleteOrQuarantineFileQuietly(DatabasePath + "-shm");
            DeleteOrQuarantineFileQuietly(DatabasePath + "-journal");
            DeleteBlobsDirectoryContents();
        }

        private void DeleteOrQuarantineThumbnailStoreFilesLocked()
        {
            var suffix = $".corrupt.{Guid.NewGuid():N}";
            DeleteOrQuarantineFileQuietly(DatabasePath, suffix);
            DeleteOrQuarantineFileQuietly(DatabasePath + "-wal", suffix);
            DeleteOrQuarantineFileQuietly(DatabasePath + "-shm", suffix);
            DeleteOrQuarantineFileQuietly(DatabasePath + "-journal", suffix);
            DeleteBlobsDirectoryContents();
        }

        private static void DeleteOrQuarantineFileQuietly(string path, string? quarantineSuffix = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    var suffix = quarantineSuffix ?? $".corrupt.{Guid.NewGuid():N}";
                    File.Move(path, path + suffix, overwrite: false);
                }
                catch
                {
                }
            }
            catch
            {
            }
        }

        private void DeleteBlobsDirectoryContents()
        {
            try
            {
                if (Directory.Exists(_blobsDir))
                {
                    Directory.Delete(_blobsDir, recursive: true);
                }

                Directory.CreateDirectory(_blobsDir);
            }
            catch
            {
            }
        }

        private bool TryWriteBlobAtomically(string blobFullPath, byte[] bytes)
        {
            if (File.Exists(blobFullPath))
            {
                return true;
            }

            var tempPath = blobFullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(blobFullPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllBytes(tempPath, bytes);
                try
                {
                    File.Move(tempPath, blobFullPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(blobFullPath))
                {
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to write thumbnail cache blob '{blobFullPath}': {ex.Message}");
                return false;
            }
            finally
            {
                TryDeleteFileQuietly(tempPath);
            }
        }

        private bool TryResolveBlobPath(string payloadHash, string blobRelPath, out string fullPath)
        {
            fullPath = string.Empty;
            if (!IsHexString(payloadHash) || string.IsNullOrWhiteSpace(blobRelPath))
            {
                return false;
            }

            try
            {
                var candidate = Path.GetFullPath(Path.Combine(CacheRoot, blobRelPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(_blobsDirWithSep, _pathComparison))
                {
                    return false;
                }

                fullPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string BuildBlobRelativePath(string payloadHash)
        {
            var shard = payloadHash.Length >= 2 ? payloadHash.Substring(0, 2) : "00";
            return $"{BlobsFolderName}/{shard}/{payloadHash}.bin";
        }

        private static bool IsHexString(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool VerifyPayloadHash(byte[] bytes, string expectedHashHex)
        {
            var actualHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return string.Equals(actualHash, expectedHashHex, StringComparison.OrdinalIgnoreCase);
        }

        private static ThumbnailMetadataEntry? DeserializeMetadata(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<ThumbnailMetadataEntry>(json, MetadataJsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsCorruptionException(SqliteException ex)
        {
            return ex.SqliteErrorCode == SqliteErrorNotADb || SQLiteProjectIndexCache.IsSqliteCorruptionException(ex);
        }

        private static DateTimeOffset TicksToDateTimeOffset(long ticks)
        {
            if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
            {
                return DateTimeOffset.UtcNow;
            }

            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        private long NextMonotonicUtcTicks()
        {
            while (true)
            {
                var last = Interlocked.Read(ref _lastTimestampTicks);
                var now = DateTime.UtcNow.Ticks;
                var next = now > last ? now : last + 1;
                if (Interlocked.CompareExchange(ref _lastTimestampTicks, next, last) == last)
                {
                    return next;
                }
            }
        }

        private static void DeleteBlobFilesQuietly(List<string> paths)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                TryDeleteFileQuietly(paths[i]);
            }
        }

        private static void TryDeleteFileQuietly(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
