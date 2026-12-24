using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public sealed class PreviewCacheStats
    {
        public PreviewCacheStats(
            int entryCount,
            long totalBytes,
            string? oldestLastAccessedUtc,
            string? newestLastAccessedUtc)
        {
            EntryCount = entryCount;
            TotalBytes = totalBytes;
            OldestLastAccessedUtc = oldestLastAccessedUtc;
            NewestLastAccessedUtc = newestLastAccessedUtc;
        }

        public int EntryCount { get; }
        public long TotalBytes { get; }
        public string? OldestLastAccessedUtc { get; }
        public string? NewestLastAccessedUtc { get; }
    }

    public sealed class PreviewCacheEvictionResult
    {
        public PreviewCacheEvictionResult(
            int evictedEntryCount,
            long evictedBytes,
            int deletedFileCount,
            int failedFileDeleteCount,
            int remainingEntryCount,
            long remainingBytes)
        {
            EvictedEntryCount = evictedEntryCount;
            EvictedBytes = evictedBytes;
            DeletedFileCount = deletedFileCount;
            FailedFileDeleteCount = failedFileDeleteCount;
            RemainingEntryCount = remainingEntryCount;
            RemainingBytes = remainingBytes;
        }

        public int EvictedEntryCount { get; }
        public long EvictedBytes { get; }
        public int DeletedFileCount { get; }
        public int FailedFileDeleteCount { get; }
        public int RemainingEntryCount { get; }
        public long RemainingBytes { get; }
    }

    public partial class SQLiteProjectIndexCache
    {
        public const long DefaultPreviewCacheMaxTotalBytes = 512L * 1024 * 1024;
        public const int DefaultPreviewCacheMaxEntryCount = 5000;
        public const int DefaultPreviewCacheInlineBlobMaxBytes = 128 * 1024;
        public const int PreviewPayloadCompressionNone = 0;
        public const int PreviewPayloadCompressionLz4Pickler = 1;
        private const double PreviewCacheEvictionHighWaterRatio = 0.85;
        private static long s_lastPreviewCacheTimestampTicks;

        private sealed class PreviewCacheBudgetState
        {
            public bool Seeded;
            public int EntryCount;
            public long TotalBytes;
        }

        private readonly ConcurrentDictionary<string, PreviewCacheBudgetState> _previewCacheBudgetStates =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        public long PreviewCacheMaxTotalBytes { get; set; } = DefaultPreviewCacheMaxTotalBytes;
        public int PreviewCacheMaxEntryCount { get; set; } = DefaultPreviewCacheMaxEntryCount;
        public int PreviewCacheInlineBlobMaxBytes { get; set; } = DefaultPreviewCacheInlineBlobMaxBytes;

        internal static void EnsurePreviewCacheColumns(SqliteConnection conn, SqliteTransaction? transaction = null)
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var infoCmd = conn.CreateCommand())
            {
                infoCmd.Transaction = transaction;
                infoCmd.CommandText = "PRAGMA table_info(PreviewCacheEntries);";
                using var reader = infoCmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(1))
                    {
                        columns.Add(reader.GetString(1));
                    }
                }
            }

            if (columns.Count == 0)
            {
                return;
            }

            if (!columns.Contains("PayloadBlob"))
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.Transaction = transaction;
                alterCmd.CommandText = "ALTER TABLE PreviewCacheEntries ADD COLUMN PayloadBlob BLOB;";
                alterCmd.ExecuteNonQuery();
            }

            if (!columns.Contains("PayloadCompression"))
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.Transaction = transaction;
                alterCmd.CommandText = "ALTER TABLE PreviewCacheEntries ADD COLUMN PayloadCompression INTEGER NOT NULL DEFAULT 0;";
                alterCmd.ExecuteNonQuery();
            }

            if (!columns.Contains("UncompressedByteSize"))
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.Transaction = transaction;
                alterCmd.CommandText = @"
                    ALTER TABLE PreviewCacheEntries ADD COLUMN UncompressedByteSize INTEGER NOT NULL DEFAULT 0;
                    UPDATE PreviewCacheEntries
                    SET UncompressedByteSize = ByteSize
                    WHERE UncompressedByteSize = 0 AND ByteSize > 0;";
                alterCmd.ExecuteNonQuery();
            }
        }

        private bool HasPreviewCacheBlobColumnsCached(string dbPath, SqliteConnection conn)
        {
            if (IsPreviewCacheBlobColumnsVerified(dbPath))
            {
                return true;
            }

            var hasColumns = HasPreviewCacheBlobColumns(conn);
            if (hasColumns)
            {
                MarkPreviewCacheBlobColumnsVerified(dbPath);
            }

            return hasColumns;
        }

        private static bool HasPreviewCacheBlobColumns(SqliteConnection conn)
        {
            bool hasPayloadBlob = false;
            bool hasPayloadCompression = false;
            bool hasUncompressedByteSize = false;

            using var infoCmd = conn.CreateCommand();
            infoCmd.CommandText = "PRAGMA table_info(PreviewCacheEntries);";
            using var reader = infoCmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                var col = reader.GetString(1);
                if (string.Equals(col, "PayloadBlob", StringComparison.OrdinalIgnoreCase))
                {
                    hasPayloadBlob = true;
                }
                else if (string.Equals(col, "PayloadCompression", StringComparison.OrdinalIgnoreCase))
                {
                    hasPayloadCompression = true;
                }
                else if (string.Equals(col, "UncompressedByteSize", StringComparison.OrdinalIgnoreCase))
                {
                    hasUncompressedByteSize = true;
                }
            }

            return hasPayloadBlob && hasPayloadCompression && hasUncompressedByteSize;
        }

        private void TryEnsurePreviewCacheColumnsByDbPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            {
                return;
            }

            IDisposable? writeLease = null;
            try
            {
                writeLease = TryAcquireDbWriteLock(dbPath, TimeSpan.Zero);
                if (writeLease == null)
                {
                    return;
                }

                using var writeConn = CreateConnectionByDbPath(dbPath);
                EnsurePreviewCacheColumns(writeConn);
                if (HasPreviewCacheBlobColumns(writeConn))
                {
                    MarkPreviewCacheBlobColumnsVerified(dbPath);
                }
            }
            catch
            {
                // Read-only DB files on disk are tolerated gracefully without throwing
            }
            finally
            {
                writeLease?.Dispose();
            }
        }

        internal bool TryLoadPreviewCacheEntry(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            out PreviewCacheEntry? entry)
        {
            entry = LoadPreviewCacheEntry(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters);
            return entry != null;
        }

        private static bool TryVerifyProjectSignatureAndIndexingReady(
            SqliteConnection conn,
            long projectId,
            string expectedSignature,
            out bool signatureMatches,
            out bool isIncompleteIndexing)
        {
            signatureMatches = false;
            isIncompleteIndexing = false;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT p.SignatureHash, COALESCE(s.Status, '')
                FROM Projects p
                LEFT JOIN ProjectIndexingState s ON s.ProjectId = p.Id
                WHERE p.Id = @projectId
                LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return false;
            }

            var storedSignature = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
            var status = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            signatureMatches = string.Equals(storedSignature, expectedSignature, StringComparison.Ordinal);
            isIncompleteIndexing = IsIncompleteIndexCacheStatus(status);
            return true;
        }

        internal PreviewCacheEntry? LoadPreviewCacheEntry(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(assetUniqueId)
                || string.IsNullOrWhiteSpace(previewKind))
            {
                return null;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                long? hitEntryId = null;
                PreviewCacheEntry? entry = null;

                using (var lease = RentReadConnection(dbPath))
                {
                    var conn = lease.Connection;
                    try
                    {
                        var projectId = TryGetOrResolveProjectId(conn, null, dbPath, folderPath, signature, out var fromCache);
                        if (projectId == null)
                        {
                            return null;
                        }

                        if (!TryVerifyProjectSignatureAndIndexingReady(conn, projectId.Value, signature, out var sigMatches, out var isIncomplete)
                            || !sigMatches)
                        {
                            if (!fromCache)
                            {
                                return null;
                            }

                            var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                            if (verifiedProjectId == null
                                || !TryVerifyProjectSignatureAndIndexingReady(conn, verifiedProjectId.Value, signature, out sigMatches, out isIncomplete)
                                || !sigMatches)
                            {
                                return null;
                            }

                            projectId = verifiedProjectId;
                        }

                        if (isIncomplete)
                        {
                            return null;
                        }

                        entry = QueryPreviewCacheEntry(conn, dbPath, projectId.Value, assetUniqueId, previewKind, algorithmVersion, parameters, out hitEntryId);
                        if (entry == null && fromCache)
                        {
                            var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                            if (verifiedProjectId.HasValue
                                && verifiedProjectId.Value != projectId.Value
                                && TryVerifyProjectSignatureAndIndexingReady(conn, verifiedProjectId.Value, signature, out sigMatches, out isIncomplete)
                                && sigMatches
                                && !isIncomplete)
                            {
                                entry = QueryPreviewCacheEntry(conn, dbPath, verifiedProjectId.Value, assetUniqueId, previewKind, algorithmVersion, parameters, out hitEntryId);
                            }
                        }
                    }
                    catch
                    {
                        lease.MarkUnhealthy();
                        throw;
                    }
                }

                if (hitEntryId.HasValue)
                {
                    TryTouchPreviewCacheEntryLastAccessed(folderPath, hitEntryId.Value);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Thumbnail, folderPath);
                }
                else
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Thumbnail, folderPath);
                }

                return entry;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while loading preview cache entry: {ex.Message}", ex);
                EnsureInitializedByDbPath(dbPath);
                return null;
            }
            catch (Exception ex)
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                RecordClassifiedException("PreviewCache", dbPath, ex);
                Logger.Warning($"Failed to load preview cache entry from SQLite: {ex.Message}");
                return null;
            }
        }

        public bool TryLoadPreviewCacheBytes(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            out byte[]? payloadBytes)
        {
            return TryLoadPreviewCacheBytes(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                out payloadBytes,
                out _);
        }

        public bool TryLoadPreviewCacheBytes(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            out byte[]? payloadBytes,
            out PreviewCacheEntry? entry)
        {
            payloadBytes = null;
            entry = LoadPreviewCacheEntry(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters);
            if (entry == null)
            {
                return false;
            }

            try
            {
                if (entry.PayloadBlob != null && entry.PayloadBlob.Length > 0)
                {
                    if (entry.PayloadCompression == PreviewPayloadCompressionLz4Pickler)
                    {
                        payloadBytes = LZ4Pickler.Unpickle(entry.PayloadBlob);
                    }
                    else if (entry.PayloadCompression == PreviewPayloadCompressionNone)
                    {
                        payloadBytes = entry.PayloadBlob;
                    }
                    else
                    {
                        Logger.Warning($"Unsupported preview cache payload compression '{entry.PayloadCompression}'.");
                        return false;
                    }

                    return payloadBytes != null;
                }

                if (!string.IsNullOrWhiteSpace(entry.PayloadPath) && File.Exists(entry.PayloadPath))
                {
                    payloadBytes = File.ReadAllBytes(entry.PayloadPath);
                    return true;
                }
            }
            catch (Exception ex)
            {
                RecordClassifiedException("PreviewCache", entry.PayloadPath, ex);
                Logger.Warning($"Failed to decode preview cache payload bytes: {ex.Message}");
                payloadBytes = null;
            }

            return false;
        }

        public bool TryLoadLatestPreviewCacheBytesByAssetId(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parametersPrefix,
            out byte[]? payloadBytes,
            out PreviewCacheEntry? entry)
        {
            payloadBytes = null;
            entry = null;
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(assetUniqueId)
                || string.IsNullOrWhiteSpace(previewKind))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                long? hitEntryId = null;
                using (var lease = RentReadConnection(dbPath))
                {
                    var conn = lease.Connection;
                    try
                    {
                        var projectId = TryGetOrResolveProjectId(conn, null, dbPath, folderPath, signature, out var fromCache);
                        if (projectId == null)
                        {
                            return false;
                        }

                        if (!TryVerifyProjectSignatureAndIndexingReady(conn, projectId.Value, signature, out var sigMatches, out var isIncomplete)
                            || !sigMatches)
                        {
                            if (!fromCache)
                            {
                                return false;
                            }

                            var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                            if (verifiedProjectId == null
                                || !TryVerifyProjectSignatureAndIndexingReady(conn, verifiedProjectId.Value, signature, out sigMatches, out isIncomplete)
                                || !sigMatches)
                            {
                                return false;
                            }

                            projectId = verifiedProjectId;
                        }

                        if (isIncomplete)
                        {
                            return false;
                        }

                        entry = QueryLatestPreviewCacheEntryByPrefix(
                            conn,
                            dbPath,
                            projectId.Value,
                            assetUniqueId,
                            previewKind,
                            algorithmVersion,
                            parametersPrefix,
                            out hitEntryId);
                        if (entry == null && fromCache)
                        {
                            var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                            if (verifiedProjectId.HasValue
                                && verifiedProjectId.Value != projectId.Value
                                && TryVerifyProjectSignatureAndIndexingReady(conn, verifiedProjectId.Value, signature, out sigMatches, out isIncomplete)
                                && sigMatches
                                && !isIncomplete)
                            {
                                entry = QueryLatestPreviewCacheEntryByPrefix(
                                    conn,
                                    dbPath,
                                    verifiedProjectId.Value,
                                    assetUniqueId,
                                    previewKind,
                                    algorithmVersion,
                                    parametersPrefix,
                                    out hitEntryId);
                            }
                        }
                    }
                    catch
                    {
                        lease.MarkUnhealthy();
                        throw;
                    }
                }

                if (entry == null)
                {
                    return false;
                }

                if (hitEntryId.HasValue)
                {
                    TryTouchPreviewCacheEntryLastAccessed(folderPath, hitEntryId.Value);
                }

                if (entry.PayloadBlob != null && entry.PayloadBlob.Length > 0)
                {
                    if (entry.PayloadCompression == PreviewPayloadCompressionLz4Pickler)
                    {
                        payloadBytes = LZ4Pickler.Unpickle(entry.PayloadBlob);
                    }
                    else if (entry.PayloadCompression == PreviewPayloadCompressionNone)
                    {
                        payloadBytes = entry.PayloadBlob;
                    }
                    else
                    {
                        return false;
                    }

                    return payloadBytes != null;
                }

                if (!string.IsNullOrWhiteSpace(entry.PayloadPath) && File.Exists(entry.PayloadPath))
                {
                    payloadBytes = File.ReadAllBytes(entry.PayloadPath);
                    return true;
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while loading latest preview cache entry: {ex.Message}", ex);
                EnsureInitializedByDbPath(dbPath);
                payloadBytes = null;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("PreviewCache", dbPath, ex);
                Logger.Warning($"Failed to load latest preview cache entry by asset ID from SQLite: {ex.Message}");
                payloadBytes = null;
            }

            return false;
        }

        private PreviewCacheEntry? QueryLatestPreviewCacheEntryByPrefix(
            SqliteConnection conn,
            string dbPath,
            long projectId,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parametersPrefix,
            out long? hitEntryId)
        {
            hitEntryId = null;
            var hasBlobColumns = HasPreviewCacheBlobColumnsCached(dbPath, conn);
            var prefix = parametersPrefix ?? string.Empty;
            var hasUpperBound = TryComputePrefixUpperBound(prefix, out var prefixUpper);

            using var cmd = conn.CreateCommand();
            var rangeFilter = prefix.Length > 0
                ? (hasUpperBound
                    ? " AND Parameters >= @paramStart AND Parameters < @paramEnd"
                    : " AND Parameters >= @paramStart")
                : string.Empty;
            cmd.CommandText = hasBlobColumns
                ? $@"
                SELECT Id, PayloadHash, PayloadPath, ByteSize, PayloadBlob, PayloadCompression, UncompressedByteSize
                FROM PreviewCacheEntries
                WHERE ProjectId = @projectId
                  AND AssetUniqueID = @assetUniqueId
                  AND PreviewKind = @previewKind
                  AND AlgorithmVersion = @algorithmVersion
                  {rangeFilter}
                ORDER BY LastAccessedUtc DESC, Id DESC
                LIMIT 1"
                : $@"
                SELECT Id, PayloadHash, PayloadPath, ByteSize
                FROM PreviewCacheEntries
                WHERE ProjectId = @projectId
                  AND AssetUniqueID = @assetUniqueId
                  AND PreviewKind = @previewKind
                  AND AlgorithmVersion = @algorithmVersion
                  {rangeFilter}
                ORDER BY LastAccessedUtc DESC, Id DESC
                LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@assetUniqueId", assetUniqueId);
            cmd.Parameters.AddWithValue("@previewKind", previewKind);
            cmd.Parameters.AddWithValue("@algorithmVersion", algorithmVersion);
            if (prefix.Length > 0)
            {
                cmd.Parameters.AddWithValue("@paramStart", prefix);
                if (hasUpperBound)
                {
                    cmd.Parameters.AddWithValue("@paramEnd", prefixUpper);
                }
            }

            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            hitEntryId = reader.GetInt64(0);
            var payloadHash = reader.GetString(1);
            var payloadPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var byteSize = reader.GetInt64(3);
            if (!hasBlobColumns)
            {
                return new PreviewCacheEntry(payloadHash, payloadPath, byteSize);
            }

            var payloadBlob = reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4);
            var payloadCompression = reader.IsDBNull(5) ? PreviewPayloadCompressionNone : reader.GetInt32(5);
            var uncompressedByteSize = reader.IsDBNull(6) ? byteSize : reader.GetInt64(6);
            return new PreviewCacheEntry(
                payloadHash,
                payloadPath,
                byteSize,
                payloadBlob,
                payloadCompression,
                uncompressedByteSize);
        }

        public void EnqueuePreviewCachePayload(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            string payloadHash,
            byte[] payloadBytes,
            string? externalFilePathFallback = null)
        {
            EnqueuePreviewCachePayload(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                payloadBytes,
                externalFilePathFallback,
                payloadHash);
        }

        public void EnqueuePreviewCachePayload(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            byte[] payloadBytes,
            string? externalFilePathFallback = null,
            string? payloadHash = null)
        {
            if (Volatile.Read(ref _disposed) != 0
                || string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(assetUniqueId)
                || string.IsNullOrWhiteSpace(previewKind)
                || payloadBytes == null
                || payloadBytes.Length == 0)
            {
                return;
            }

            var key = string.Join("\u001f", folderPath, signature, assetUniqueId, previewKind, algorithmVersion.ToString(CultureInfo.InvariantCulture), parameters ?? string.Empty);
            var payloadLength = payloadBytes.LongLength;
            var budgetBytes = ComputeBackgroundQueueMemoryBudgetBytes();

            while (true)
            {
                PendingPreviewCacheWrite? drainHead = null;
                var spillIncomingNow = false;
                lock (_bgWriteLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
                    {
                        return;
                    }

                    if (_pendingPreviewCacheWritesByKey.Count == 0)
                    {
                        Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                    }

                    var queuedBytes = Interlocked.Read(ref _pendingPreviewQueuedBytes);
                    if (queuedBytes + payloadLength > budgetBytes)
                    {
                        long recomputedBytes = 0;
                        foreach (var existing in _pendingPreviewCacheWritesByKey.Values)
                        {
                            if (existing.PayloadBytes != null)
                            {
                                recomputedBytes += existing.PayloadBytes.LongLength;
                            }
                        }

                        queuedBytes = recomputedBytes;
                        Interlocked.Exchange(ref _pendingPreviewQueuedBytes, recomputedBytes);
                    }

                    if (queuedBytes + payloadLength <= budgetBytes)
                    {
                        var item = new PendingPreviewCacheWrite(
                            key,
                            folderPath,
                            signature,
                            assetUniqueId,
                            previewKind,
                            algorithmVersion,
                            parameters ?? string.Empty,
                            payloadBytes,
                            payloadLength,
                            spilledTempPath: null,
                            externalFilePathFallback,
                            payloadHash);

                        if (_pendingPreviewCacheWritesByKey.TryGetValue(key, out var previous))
                        {
                            if (previous.PayloadBytes != null)
                            {
                                AddPendingPreviewQueuedBytes(-previous.PayloadBytes.LongLength);
                            }

                            TryDeleteSpilledTempFile(previous.SpilledTempPath);
                            _pendingPreviewCacheWritesByKey[key] = item;
                        }
                        else
                        {
                            _pendingPreviewCacheWrites.Enqueue(item);
                            _pendingPreviewCacheWritesByKey[key] = item;
                        }

                        Interlocked.Add(ref _pendingPreviewQueuedBytes, payloadLength);
                        Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                        EnsureBackgroundWriterRunningLocked();
                        return;
                    }

                    if (_pendingPreviewCacheWrites.Count == 0)
                    {
                        spillIncomingNow = true;
                    }
                    else
                    {
                        var head = _pendingPreviewCacheWrites.Dequeue();
                        if (_pendingPreviewCacheWritesByKey.Remove(head.Key, out var latest))
                        {
                            Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                            if (latest.PayloadBytes != null)
                            {
                                AddPendingPreviewQueuedBytes(-latest.PayloadBytes.LongLength);
                            }
                            if (_pendingPreviewCacheWritesByKey.Count == 0)
                            {
                                Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                            }

                            drainHead = latest;
                        }
                    }
                }

                if (spillIncomingNow)
                {
                    var spilledOnly = TrySpillPreviewPayloadToTempFile(payloadBytes);
                    var incomingOnly = new PendingPreviewCacheWrite(
                        key,
                        folderPath,
                        signature,
                        assetUniqueId,
                        previewKind,
                        algorithmVersion,
                        parameters ?? string.Empty,
                        spilledOnly != null ? null : payloadBytes,
                        payloadLength,
                        spilledOnly,
                        externalFilePathFallback,
                        payloadHash);
                    lock (_bgWriteLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
                        {
                            TryDeleteSpilledTempFile(spilledOnly);
                            return;
                        }

                        if (_pendingPreviewCacheWritesByKey.TryGetValue(key, out var previous))
                        {
                            if (previous.PayloadBytes != null)
                            {
                                AddPendingPreviewQueuedBytes(-previous.PayloadBytes.LongLength);
                            }

                            TryDeleteSpilledTempFile(previous.SpilledTempPath);
                            _pendingPreviewCacheWritesByKey[key] = incomingOnly;
                        }
                        else
                        {
                            _pendingPreviewCacheWrites.Enqueue(incomingOnly);
                            _pendingPreviewCacheWritesByKey[key] = incomingOnly;
                        }

                        if (incomingOnly.PayloadBytes != null)
                        {
                            Interlocked.Add(ref _pendingPreviewQueuedBytes, incomingOnly.PayloadBytes.LongLength);
                        }

                        Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                        EnsureBackgroundWriterRunningLocked();
                        return;
                    }
                }

                if (drainHead == null)
                {
                    continue;
                }

                if (!TrySavePreviewCachePayloadNonBlocking(drainHead))
                {
                    var itemToRequeue = drainHead;
                    string? newlySpilledHead = null;
                    if (drainHead.PayloadBytes != null)
                    {
                        newlySpilledHead = TrySpillPreviewPayloadToTempFile(drainHead.PayloadBytes);
                        if (newlySpilledHead != null)
                        {
                            itemToRequeue = new PendingPreviewCacheWrite(
                                drainHead.Key,
                                drainHead.FolderPath,
                                drainHead.Signature,
                                drainHead.AssetUniqueId,
                                drainHead.PreviewKind,
                                drainHead.AlgorithmVersion,
                                drainHead.Parameters,
                                payloadBytes: null,
                                drainHead.PayloadLength,
                                newlySpilledHead,
                                drainHead.ExternalFilePathFallback,
                                drainHead.PayloadHash);
                        }
                    }

                    var spilledIncoming = TrySpillPreviewPayloadToTempFile(payloadBytes);
                    var incoming = new PendingPreviewCacheWrite(
                        key,
                        folderPath,
                        signature,
                        assetUniqueId,
                        previewKind,
                        algorithmVersion,
                        parameters ?? string.Empty,
                        spilledIncoming != null ? null : payloadBytes,
                        payloadLength,
                        spilledIncoming,
                        externalFilePathFallback,
                        payloadHash);

                    lock (_bgWriteLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
                        {
                            TryDeleteSpilledTempFile(itemToRequeue.SpilledTempPath);
                            TryDeleteSpilledTempFile(spilledIncoming);
                            return;
                        }

                        if (!_pendingPreviewCacheWritesByKey.ContainsKey(itemToRequeue.Key))
                        {
                            _pendingPreviewCacheWrites.Enqueue(itemToRequeue);
                            _pendingPreviewCacheWritesByKey[itemToRequeue.Key] = itemToRequeue;
                            Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                            if (itemToRequeue.PayloadBytes != null)
                            {
                                Interlocked.Add(ref _pendingPreviewQueuedBytes, itemToRequeue.PayloadBytes.LongLength);
                            }
                        }
                        else
                        {
                            TryDeleteSpilledTempFile(newlySpilledHead ?? drainHead.SpilledTempPath);
                        }

                        if (_pendingPreviewCacheWritesByKey.TryGetValue(key, out var previous))
                        {
                            if (previous.PayloadBytes != null)
                            {
                                AddPendingPreviewQueuedBytes(-previous.PayloadBytes.LongLength);
                            }

                            TryDeleteSpilledTempFile(previous.SpilledTempPath);
                            _pendingPreviewCacheWritesByKey[key] = incoming;
                        }
                        else
                        {
                            _pendingPreviewCacheWrites.Enqueue(incoming);
                            _pendingPreviewCacheWritesByKey[key] = incoming;
                        }

                        if (incoming.PayloadBytes != null)
                        {
                            Interlocked.Add(ref _pendingPreviewQueuedBytes, incoming.PayloadBytes.LongLength);
                        }

                        Interlocked.Exchange(ref _pendingPreviewWriteCount, _pendingPreviewCacheWritesByKey.Count);
                        EnsureBackgroundWriterRunningLocked();
                        return;
                    }
                }

                TryDeleteSpilledTempFile(drainHead.SpilledTempPath);
            }
        }

        private void SweepOrphanedPreviewSpillFiles()
        {
            try
            {
                var spillDir = Path.Combine(_cacheDir, "PreviewPayloads", "_spill");
                if (!Directory.Exists(spillDir))
                {
                    return;
                }

                var currentPid = Environment.ProcessId;
                foreach (var file in Directory.EnumerateFiles(spillDir, "preview.*.tmp", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file);
                    var firstDot = name.IndexOf('.');
                    var secondDot = firstDot >= 0 ? name.IndexOf('.', firstDot + 1) : -1;
                    if (firstDot < 0 || secondDot <= firstDot + 1)
                    {
                        continue;
                    }

                    if (!int.TryParse(name.AsSpan(firstDot + 1, secondDot - firstDot - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                        || pid <= 0
                        || pid == currentPid)
                    {
                        continue;
                    }

                    var alive = true;
                    try
                    {
                        using var proc = System.Diagnostics.Process.GetProcessById(pid);
                        alive = !proc.HasExited;
                    }
                    catch (ArgumentException)
                    {
                        alive = false;
                    }
                    catch
                    {
                        alive = true;
                    }

                    if (!alive)
                    {
                        TryDeleteSpilledTempFile(file);
                    }
                }
            }
            catch
            {
            }
        }

        private string? TrySpillPreviewPayloadToTempFile(byte[] payloadBytes)
        {
            try
            {
                var spillDir = Path.Combine(_cacheDir, "PreviewPayloads", "_spill");
                Directory.CreateDirectory(spillDir);
                var spillPath = Path.Combine(spillDir, $"preview.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(spillPath, payloadBytes);
                return spillPath;
            }
            catch
            {
                return null;
            }
        }

        private static void TryDeleteSpilledTempFile(string? spillPath)
        {
            if (string.IsNullOrWhiteSpace(spillPath))
            {
                return;
            }

            try
            {
                if (File.Exists(spillPath))
                {
                    File.Delete(spillPath);
                }
            }
            catch
            {
            }
        }

        private static bool TryComputePrefixUpperBound(string prefix, out string upperBound)
        {
            for (var i = prefix.Length - 1; i >= 0; i--)
            {
                if (prefix[i] < char.MaxValue)
                {
                    upperBound = prefix.Substring(0, i) + (char)(prefix[i] + 1);
                    return true;
                }
            }

            upperBound = string.Empty;
            return false;
        }

        private bool TrySavePreviewCachePayloadNonBlocking(
            PendingPreviewCacheWrite item,
            bool waitForLock = false,
            CancellationToken cancellationToken = default,
            bool allowWhenStopping = false)
        {
            if (Volatile.Read(ref _disposed) != 0
                || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                || string.IsNullOrWhiteSpace(item.FolderPath))
            {
                if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
                {
                    return false;
                }

                TryDeleteSpilledTempFile(item.SpilledTempPath);
                return true;
            }

            var dbPath = GetDbPath(item.FolderPath);
            if (!IsDatabaseInitializedTracked(dbPath) || !File.Exists(dbPath))
            {
                TryDeleteSpilledTempFile(item.SpilledTempPath);
                return true;
            }

            byte[]? payloadBytes = item.PayloadBytes;
            if (payloadBytes == null || payloadBytes.Length == 0)
            {
                if (string.IsNullOrWhiteSpace(item.SpilledTempPath) || !File.Exists(item.SpilledTempPath))
                {
                    return true;
                }

                try
                {
                    payloadBytes = File.ReadAllBytes(item.SpilledTempPath);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to read spilled preview cache payload '{item.SpilledTempPath}': {ex.Message}");
                    TryDeleteSpilledTempFile(item.SpilledTempPath);
                    return true;
                }
            }

            var effectiveHash = string.IsNullOrWhiteSpace(item.PayloadHash)
                ? Convert.ToHexStringLower(SHA256.HashData(payloadBytes))
                : item.PayloadHash;
            var inlineLimit = Math.Max(0, PreviewCacheInlineBlobMaxBytes);
            var uncompressedByteSize = payloadBytes.LongLength;

            if (payloadBytes.Length <= inlineLimit)
            {
                var pickled = LZ4Pickler.Pickle(payloadBytes);
                byte[] storedBytes;
                int compression;
                if (pickled != null && pickled.Length > 0 && pickled.Length < payloadBytes.Length)
                {
                    storedBytes = pickled;
                    compression = PreviewPayloadCompressionLz4Pickler;
                }
                else
                {
                    storedBytes = payloadBytes;
                    compression = PreviewPayloadCompressionNone;
                }

                var inlineCompleted = TryUpsertPreviewCacheEntryCore(
                    item.FolderPath,
                    item.Signature,
                    item.AssetUniqueId,
                    item.PreviewKind,
                    item.AlgorithmVersion,
                    item.Parameters,
                    effectiveHash,
                    payloadPath: string.Empty,
                    payloadBlob: storedBytes,
                    payloadCompression: compression,
                    byteSize: storedBytes.LongLength,
                    uncompressedByteSize: uncompressedByteSize,
                    lockTimeout: waitForLock ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
                    ensureInitialized: false,
                    cancellationToken: cancellationToken,
                    allowWhenStopping: allowWhenStopping);
                if (inlineCompleted)
                {
                    TryDeleteSpilledTempFile(item.SpilledTempPath);
                }

                return inlineCompleted;
            }

            string targetFilePath;
            bool isDefaultExternalPath;
            if (string.IsNullOrWhiteSpace(item.ExternalFilePathFallback))
            {
                isDefaultExternalPath = true;
                targetFilePath = GetDefaultExternalPreviewPayloadPath(item.FolderPath, effectiveHash, item.PreviewKind);
            }
            else
            {
                isDefaultExternalPath = false;
                targetFilePath = item.ExternalFilePathFallback;
            }
            var tempPath = targetFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                try
                {
                    var directory = Path.GetDirectoryName(targetFilePath);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    File.WriteAllBytes(tempPath, payloadBytes);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to write external preview cache payload file '{targetFilePath}': {ex.Message}");
                    TryDeleteSpilledTempFile(item.SpilledTempPath);
                    return true;
                }

                if (Volatile.Read(ref _disposed) != 0
                    || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                    || !IsDatabaseInitializedTracked(dbPath)
                    || !File.Exists(dbPath))
                {
                    if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
                    {
                        return false;
                    }

                    TryDeleteSpilledTempFile(item.SpilledTempPath);
                    return true;
                }

                var extCompleted = TryUpsertPreviewCacheEntryCore(
                    item.FolderPath,
                    item.Signature,
                    item.AssetUniqueId,
                    item.PreviewKind,
                    item.AlgorithmVersion,
                    item.Parameters,
                    effectiveHash,
                    payloadPath: targetFilePath,
                    payloadBlob: null,
                    payloadCompression: PreviewPayloadCompressionNone,
                    byteSize: uncompressedByteSize,
                    uncompressedByteSize: uncompressedByteSize,
                    lockTimeout: waitForLock ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
                    ensureInitialized: false,
                    stagedTempPath: tempPath,
                    allowOverwriteExternalPayload: !isDefaultExternalPath,
                    cancellationToken: cancellationToken,
                    allowWhenStopping: allowWhenStopping);
                if (extCompleted)
                {
                    TryDeleteSpilledTempFile(item.SpilledTempPath);
                }

                return extCompleted;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
            }
        }

        private PreviewCacheEntry? QueryPreviewCacheEntry(
            SqliteConnection conn,
            string dbPath,
            long projectId,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            out long? hitEntryId)
        {
            hitEntryId = null;
            var hasBlobColumns = HasPreviewCacheBlobColumnsCached(dbPath, conn);
            if (!hasBlobColumns)
            {
                TryEnsurePreviewCacheColumnsByDbPath(dbPath);
                hasBlobColumns = HasPreviewCacheBlobColumnsCached(dbPath, conn);
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = hasBlobColumns
                ? @"
                SELECT Id, PayloadHash, PayloadPath, ByteSize, PayloadBlob, PayloadCompression, UncompressedByteSize
                FROM PreviewCacheEntries
                WHERE ProjectId = @projectId
                  AND AssetUniqueID = @assetUniqueId
                  AND PreviewKind = @previewKind
                  AND AlgorithmVersion = @algorithmVersion
                  AND Parameters = @parameters
                LIMIT 1"
                : @"
                SELECT Id, PayloadHash, PayloadPath, ByteSize
                FROM PreviewCacheEntries
                WHERE ProjectId = @projectId
                  AND AssetUniqueID = @assetUniqueId
                  AND PreviewKind = @previewKind
                  AND AlgorithmVersion = @algorithmVersion
                  AND Parameters = @parameters
                LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@assetUniqueId", assetUniqueId);
            cmd.Parameters.AddWithValue("@previewKind", previewKind);
            cmd.Parameters.AddWithValue("@algorithmVersion", algorithmVersion);
            cmd.Parameters.AddWithValue("@parameters", parameters ?? string.Empty);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                hitEntryId = reader.GetInt64(0);
                var payloadHash = reader.GetString(1);
                var payloadPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                var byteSize = reader.GetInt64(3);

                if (!hasBlobColumns)
                {
                    return new PreviewCacheEntry(payloadHash, payloadPath, byteSize);
                }

                var payloadBlob = reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4);
                var payloadCompression = reader.IsDBNull(5) ? PreviewPayloadCompressionNone : reader.GetInt32(5);
                var uncompressedByteSize = reader.IsDBNull(6) ? byteSize : reader.GetInt64(6);
                return new PreviewCacheEntry(
                    payloadHash,
                    payloadPath,
                    byteSize,
                    payloadBlob,
                    payloadCompression,
                    uncompressedByteSize);
            }

            return null;
        }

        public void SavePreviewCachePayload(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            byte[] payloadBytes,
            string? externalFilePathFallback = null,
            string? payloadHash = null)
        {
            if (string.IsNullOrWhiteSpace(assetUniqueId)
                || string.IsNullOrWhiteSpace(previewKind)
                || payloadBytes == null
                || payloadBytes.Length == 0)
            {
                return;
            }

            var effectiveHash = string.IsNullOrWhiteSpace(payloadHash)
                ? Convert.ToHexStringLower(SHA256.HashData(payloadBytes))
                : payloadHash;
            var inlineLimit = Math.Max(0, PreviewCacheInlineBlobMaxBytes);
            var uncompressedByteSize = payloadBytes.LongLength;

            if (payloadBytes.Length <= inlineLimit)
            {
                var pickled = LZ4Pickler.Pickle(payloadBytes);
                byte[] storedBytes;
                int compression;
                if (pickled != null && pickled.Length > 0 && pickled.Length < payloadBytes.Length)
                {
                    storedBytes = pickled;
                    compression = PreviewPayloadCompressionLz4Pickler;
                }
                else
                {
                    storedBytes = payloadBytes;
                    compression = PreviewPayloadCompressionNone;
                }

                UpsertPreviewCacheEntryCore(
                    folderPath,
                    signature,
                    assetUniqueId,
                    previewKind,
                    algorithmVersion,
                    parameters,
                    effectiveHash,
                    payloadPath: string.Empty,
                    payloadBlob: storedBytes,
                    payloadCompression: compression,
                    byteSize: storedBytes.LongLength,
                    uncompressedByteSize: uncompressedByteSize);
                return;
            }

            var targetFilePath = string.IsNullOrWhiteSpace(externalFilePathFallback)
                ? GetDefaultExternalPreviewPayloadPath(folderPath, effectiveHash, previewKind)
                : externalFilePathFallback;

            try
            {
                var directory = Path.GetDirectoryName(targetFilePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = targetFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tempPath, payloadBytes);
                    File.Move(tempPath, targetFilePath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to write external preview cache payload file '{targetFilePath}': {ex.Message}");
                return;
            }

            UpsertPreviewCacheEntryCore(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                effectiveHash,
                payloadPath: targetFilePath,
                payloadBlob: null,
                payloadCompression: PreviewPayloadCompressionNone,
                byteSize: uncompressedByteSize,
                uncompressedByteSize: uncompressedByteSize);
        }

        public void SavePreviewCachePayload(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            string payloadHash,
            byte[] payloadBytes,
            string? externalFilePathFallback = null)
        {
            SavePreviewCachePayload(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                payloadBytes,
                externalFilePathFallback,
                payloadHash);
        }

        internal void SavePreviewCacheEntry(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            string payloadHash,
            string payloadPath,
            long byteSize)
        {
            if (string.IsNullOrWhiteSpace(assetUniqueId)
                || string.IsNullOrWhiteSpace(previewKind)
                || string.IsNullOrWhiteSpace(payloadHash)
                || string.IsNullOrWhiteSpace(payloadPath))
            {
                return;
            }

            var effectiveByteSize = ResolvePayloadByteSize(payloadPath, byteSize);
            UpsertPreviewCacheEntryCore(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                payloadHash,
                payloadPath,
                payloadBlob: null,
                payloadCompression: PreviewPayloadCompressionNone,
                byteSize: effectiveByteSize,
                uncompressedByteSize: effectiveByteSize);
        }

        private void UpsertPreviewCacheEntryCore(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            string payloadHash,
            string payloadPath,
            byte[]? payloadBlob,
            int payloadCompression,
            long byteSize,
            long uncompressedByteSize)
        {
            TryUpsertPreviewCacheEntryCore(
                folderPath,
                signature,
                assetUniqueId,
                previewKind,
                algorithmVersion,
                parameters,
                payloadHash,
                payloadPath,
                payloadBlob,
                payloadCompression,
                byteSize,
                uncompressedByteSize,
                lockTimeout: Timeout.InfiniteTimeSpan);
        }

        private bool TryUpsertPreviewCacheEntryCore(
            string folderPath,
            string signature,
            string assetUniqueId,
            string previewKind,
            int algorithmVersion,
            string parameters,
            string payloadHash,
            string payloadPath,
            byte[]? payloadBlob,
            int payloadCompression,
            long byteSize,
            long uncompressedByteSize,
            TimeSpan lockTimeout,
            bool ensureInitialized = true,
            string? stagedTempPath = null,
            bool allowOverwriteExternalPayload = true,
            CancellationToken cancellationToken = default,
            bool allowWhenStopping = false)
        {
            var dbPath = GetDbPath(folderPath);
            if (ensureInitialized)
            {
                EnsureInitialized(folderPath);
            }
            else if (Volatile.Read(ref _disposed) != 0
                || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                || !IsDatabaseInitializedTracked(dbPath)
                || !File.Exists(dbPath))
            {
                if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
                {
                    return false;
                }

                return true;
            }

            var nowUtc = NextMonotonicUtcTimestamp();
            List<string>? filesToDelete = null;
            IDisposable? writeLease = null;

            try
            {
                writeLease = TryAcquireDbWriteLockCore(dbPath, lockTimeout, cancellationToken);
                if (writeLease == null)
                {
                    return false;
                }

                var createdTargetFile = false;
                var transactionCommitted = false;

                try
                {
                    if (!ensureInitialized
                        && (Volatile.Read(ref _disposed) != 0
                            || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                            || !IsDatabaseInitializedTracked(dbPath)
                            || !File.Exists(dbPath)))
                    {
                        if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
                        {
                            return false;
                        }

                        return true;
                    }

                    using var writeLeaseConn = RentWriteConnection(dbPath);
                    var conn = writeLeaseConn.Connection;
                    Dictionary<long, string>? pendingTouches = null;
                    try
                    {
                        using var transaction = conn.BeginTransaction();
                        var ensuredBlobColumns = false;
                        if (!IsPreviewCacheBlobColumnsVerified(dbPath))
                        {
                            EnsurePreviewCacheColumns(conn, transaction);
                            ensuredBlobColumns = true;
                        }

                        var projectId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
                        if (projectId == null)
                        {
                            EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                            return true;
                        }

                        CacheProjectId(dbPath, folderPath, signature, projectId.Value);

                        if (!string.IsNullOrWhiteSpace(stagedTempPath))
                        {
                            if (!ensureInitialized
                                && (Volatile.Read(ref _disposed) != 0
                                    || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0)
                                    || !IsDatabaseInitializedTracked(dbPath)
                                    || !File.Exists(dbPath)))
                            {
                                if (ShouldYieldToCallingThreadDrain(allowWhenStopping))
                                {
                                    return false;
                                }

                                return true;
                            }

                            if (allowOverwriteExternalPayload)
                            {
                                var targetExisted = File.Exists(payloadPath);
                                File.Move(stagedTempPath, payloadPath, overwrite: true);
                                createdTargetFile = !targetExisted;
                            }
                            else if (!File.Exists(payloadPath))
                            {
                                try
                                {
                                    File.Move(stagedTempPath, payloadPath, overwrite: false);
                                    createdTargetFile = true;
                                }
                                catch (IOException) when (File.Exists(payloadPath))
                                {
                                }
                            }
                        }

                        bool existed = false;
                        long? savedEntryId = null;
                        long previousEntryBytes = 0;
                        using (var preCmd = conn.CreateCommand())
                        {
                            preCmd.Transaction = transaction;
                            preCmd.CommandText = @"
                                SELECT Id, CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END
                                FROM PreviewCacheEntries
                                WHERE ProjectId = @projectId
                                  AND AssetUniqueID = @assetUniqueId
                                  AND PreviewKind = @previewKind
                                  AND AlgorithmVersion = @algorithmVersion
                                  AND Parameters = @parameters
                                LIMIT 1";
                            preCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            preCmd.Parameters.AddWithValue("@assetUniqueId", assetUniqueId);
                            preCmd.Parameters.AddWithValue("@previewKind", previewKind);
                            preCmd.Parameters.AddWithValue("@algorithmVersion", algorithmVersion);
                            preCmd.Parameters.AddWithValue("@parameters", parameters ?? string.Empty);
                            using var preReader = preCmd.ExecuteReader();
                            if (preReader.Read())
                            {
                                existed = true;
                                savedEntryId = preReader.GetInt64(0);
                                previousEntryBytes = preReader.IsDBNull(1) ? 0L : Math.Max(0L, preReader.GetInt64(1));
                            }
                        }

                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = transaction;
                            cmd.CommandText = @"
                                INSERT INTO PreviewCacheEntries (
                                    ProjectId, AssetUniqueID, PreviewKind, AlgorithmVersion, Parameters,
                                    PayloadHash, PayloadPath, PayloadBlob, PayloadCompression,
                                    ByteSize, UncompressedByteSize, UpdatedUtc, LastAccessedUtc)
                                VALUES (
                                    @projectId, @assetUniqueId, @previewKind, @algorithmVersion, @parameters,
                                    @payloadHash, @payloadPath, @payloadBlob, @payloadCompression,
                                    @byteSize, @uncompressedByteSize, @nowUtc, @nowUtc)
                                ON CONFLICT(ProjectId, AssetUniqueID, PreviewKind, AlgorithmVersion, Parameters)
                                DO UPDATE SET
                                    PayloadHash = excluded.PayloadHash,
                                    PayloadPath = excluded.PayloadPath,
                                    PayloadBlob = excluded.PayloadBlob,
                                    PayloadCompression = excluded.PayloadCompression,
                                    ByteSize = excluded.ByteSize,
                                    UncompressedByteSize = excluded.UncompressedByteSize,
                                    UpdatedUtc = excluded.UpdatedUtc,
                                    LastAccessedUtc = excluded.LastAccessedUtc,
                                    LastAccessed = CURRENT_TIMESTAMP";
                            cmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            cmd.Parameters.AddWithValue("@assetUniqueId", assetUniqueId);
                            cmd.Parameters.AddWithValue("@previewKind", previewKind);
                            cmd.Parameters.AddWithValue("@algorithmVersion", algorithmVersion);
                            cmd.Parameters.AddWithValue("@parameters", parameters ?? string.Empty);
                            cmd.Parameters.AddWithValue("@payloadHash", payloadHash);
                            cmd.Parameters.AddWithValue("@payloadPath", payloadPath ?? string.Empty);
                            var blobParam = cmd.Parameters.Add("@payloadBlob", SqliteType.Blob);
                            blobParam.Value = payloadBlob != null ? payloadBlob : DBNull.Value;
                            cmd.Parameters.AddWithValue("@payloadCompression", payloadCompression);
                            cmd.Parameters.AddWithValue("@byteSize", byteSize);
                            cmd.Parameters.AddWithValue("@uncompressedByteSize", uncompressedByteSize);
                            cmd.Parameters.AddWithValue("@nowUtc", nowUtc);
                            cmd.ExecuteNonQuery();
                        }

                        pendingTouches = DrainPendingPreviewTouchesForDb(dbPath);
                        if (pendingTouches != null && pendingTouches.Count > 0)
                        {
                            ApplyPendingPreviewTouchesInTransaction(conn, transaction, pendingTouches);
                        }

                        var normalizedDbKey = NormalizeDbPath(dbPath);
                        var budgetState = _previewCacheBudgetStates.GetOrAdd(normalizedDbKey, static _ => new PreviewCacheBudgetState());
                        var effectiveNewBytes = byteSize > 0 ? byteSize : (payloadBlob?.LongLength ?? 0L);
                        var nextEntryCount = budgetState.EntryCount + (existed ? 0 : 1);
                        var nextTotalBytes = Math.Max(0L, budgetState.TotalBytes - previousEntryBytes + effectiveNewBytes);
                        var updatedSeeded = budgetState.Seeded;

                        if (!budgetState.Seeded
                            || nextTotalBytes > PreviewCacheMaxTotalBytes
                            || nextEntryCount > PreviewCacheMaxEntryCount)
                        {
                            if (!savedEntryId.HasValue)
                            {
                                using var idCmd = conn.CreateCommand();
                                idCmd.Transaction = transaction;
                                idCmd.CommandText = @"
                                    SELECT Id
                                    FROM PreviewCacheEntries
                                    WHERE ProjectId = @projectId
                                      AND AssetUniqueID = @assetUniqueId
                                      AND PreviewKind = @previewKind
                                      AND AlgorithmVersion = @algorithmVersion
                                      AND Parameters = @parameters
                                    LIMIT 1";
                                idCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                                idCmd.Parameters.AddWithValue("@assetUniqueId", assetUniqueId);
                                idCmd.Parameters.AddWithValue("@previewKind", previewKind);
                                idCmd.Parameters.AddWithValue("@algorithmVersion", algorithmVersion);
                                idCmd.Parameters.AddWithValue("@parameters", parameters ?? string.Empty);
                                var rawId = idCmd.ExecuteScalar();
                                if (rawId != null && rawId != DBNull.Value)
                                {
                                    savedEntryId = Convert.ToInt64(rawId);
                                }
                            }

                            filesToDelete = EvictPreviewCacheEntriesInTransaction(
                                conn,
                                transaction,
                                PreviewCacheMaxTotalBytes,
                                PreviewCacheMaxEntryCount,
                                protectedEntryId: savedEntryId,
                                out _,
                                out _,
                                out nextEntryCount,
                                out nextTotalBytes);
                            updatedSeeded = true;
                        }

                        transaction.Commit();
                        transactionCommitted = true;
                        budgetState.Seeded = updatedSeeded;
                        budgetState.EntryCount = nextEntryCount;
                        budgetState.TotalBytes = nextTotalBytes;
                        pendingTouches = null;
                        if (ensuredBlobColumns)
                        {
                            MarkPreviewCacheBlobColumnsVerified(dbPath);
                        }
                    }
                    catch
                    {
                        if (pendingTouches != null && pendingTouches.Count > 0)
                        {
                            RequeuePendingPreviewTouches(dbPath, pendingTouches);
                        }

                        writeLeaseConn.MarkUnhealthy();
                        throw;
                    }
                }
                finally
                {
                    if (createdTargetFile && !transactionCommitted && !string.IsNullOrWhiteSpace(payloadPath))
                    {
                        try
                        {
                            if (File.Exists(payloadPath))
                            {
                                File.Delete(payloadPath);
                            }
                        }
                        catch
                        {
                        }
                    }

                    writeLease?.Dispose();
                    writeLease = null;
                }

                if (filesToDelete != null && filesToDelete.Count > 0)
                {
                    DeleteEvictedPreviewFiles(filesToDelete, out _, out _);
                }

                return true;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                if (!ensureInitialized)
                {
                    RecordClassifiedException("PreviewCache", dbPath, ex);
                    Logger.Warning($"Skipped preview cache recovery during non-blocking write: {ex.Message}");
                    return true;
                }

                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while saving preview cache entry: {ex.Message}", ex);
                EnsureInitializedByDbPath(dbPath);
                return true;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("PreviewCache", dbPath, ex);
                Logger.Warning($"Failed to save preview cache entry to SQLite: {ex.Message}");
                return true;
            }
        }

        private string GetDefaultExternalPreviewPayloadPath(string folderPath, string payloadHash, string previewKind)
        {
            var safeHash = string.IsNullOrWhiteSpace(payloadHash) ? "empty" : payloadHash.ToLowerInvariant();
            var prefix = safeHash.Length >= 2 ? safeHash.Substring(0, 2) : "00";
            var ext = string.Equals(previewKind, "texture-thumbnail-png", StringComparison.OrdinalIgnoreCase)
                || string.Equals(previewKind, "texture-normal-thumbnail-png", StringComparison.OrdinalIgnoreCase)
                ? ".texturepreview.png"
                : string.Equals(previewKind, "mesh-geometry", StringComparison.OrdinalIgnoreCase)
                    ? ".meshpreview"
                    : ".bin";
            return Path.Combine(_cacheDir, "PreviewPayloads", GetFolderCacheKey(folderPath), prefix, safeHash + ext);
        }

        public PreviewCacheEvictionResult EvictPreviewCache(
            long maxTotalBytes = DefaultPreviewCacheMaxTotalBytes,
            int maxEntryCount = DefaultPreviewCacheMaxEntryCount)
        {
            if (maxTotalBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), "Max total bytes must be non-negative.");
            }

            if (maxEntryCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntryCount), "Max entry count must be non-negative.");
            }

            var totalEvictedEntries = 0;
            long totalEvictedBytes = 0;
            var totalDeletedFiles = 0;
            var totalFailedDeletes = 0;
            var totalRemainingEntries = 0;
            long totalRemainingBytes = 0;

            foreach (var dbPath in EnumerateCacheDatabasePaths())
            {
                var result = EvictPreviewCacheByDbPath(dbPath, maxTotalBytes, maxEntryCount);
                totalEvictedEntries += result.EvictedEntryCount;
                totalEvictedBytes += result.EvictedBytes;
                totalDeletedFiles += result.DeletedFileCount;
                totalFailedDeletes += result.FailedFileDeleteCount;
                totalRemainingEntries += result.RemainingEntryCount;
                totalRemainingBytes += result.RemainingBytes;
            }

            return new PreviewCacheEvictionResult(
                totalEvictedEntries,
                totalEvictedBytes,
                totalDeletedFiles,
                totalFailedDeletes,
                totalRemainingEntries,
                totalRemainingBytes);
        }

        public PreviewCacheEvictionResult EvictPreviewCache(
            string folderPath,
            long maxTotalBytes = DefaultPreviewCacheMaxTotalBytes,
            int maxEntryCount = DefaultPreviewCacheMaxEntryCount)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            if (maxTotalBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), "Max total bytes must be non-negative.");
            }

            if (maxEntryCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntryCount), "Max entry count must be non-negative.");
            }

            return EvictPreviewCacheByDbPath(GetDbPath(folderPath), maxTotalBytes, maxEntryCount);
        }

        public PreviewCacheStats GetPreviewCacheStats()
        {
            var totalEntries = 0;
            long totalBytes = 0;
            string? oldest = null;
            string? newest = null;

            foreach (var dbPath in EnumerateCacheDatabasePaths())
            {
                var stats = GetPreviewCacheStatsByDbPath(dbPath);
                totalEntries += stats.EntryCount;
                totalBytes += stats.TotalBytes;

                if (!string.IsNullOrEmpty(stats.OldestLastAccessedUtc)
                    && (oldest == null || string.CompareOrdinal(stats.OldestLastAccessedUtc, oldest) < 0))
                {
                    oldest = stats.OldestLastAccessedUtc;
                }

                if (!string.IsNullOrEmpty(stats.NewestLastAccessedUtc)
                    && (newest == null || string.CompareOrdinal(stats.NewestLastAccessedUtc, newest) > 0))
                {
                    newest = stats.NewestLastAccessedUtc;
                }
            }

            return new PreviewCacheStats(totalEntries, totalBytes, oldest, newest);
        }

        public PreviewCacheStats GetPreviewCacheStats(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            return GetPreviewCacheStatsByDbPath(GetDbPath(folderPath));
        }

        internal PreviewCacheEvictionResult EvictPreviewCacheEntries(
            string folderPath,
            long maxTotalBytes = DefaultPreviewCacheMaxTotalBytes,
            int maxEntryCount = DefaultPreviewCacheMaxEntryCount)
        {
            return EvictPreviewCache(folderPath, maxTotalBytes, maxEntryCount);
        }

        private PreviewCacheEvictionResult EvictPreviewCacheByDbPath(
            string dbPath,
            long maxTotalBytes,
            int maxEntryCount)
        {
            if (!File.Exists(dbPath))
            {
                return new PreviewCacheEvictionResult(0, 0, 0, 0, 0, 0);
            }

            EnsureInitializedByDbPath(dbPath);
            List<string> filesToDelete;
            int evictedEntries;
            long evictedBytes;
            int remainingEntries;
            long remainingBytes;

            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var writeLease = RentWriteConnection(dbPath);
                    var conn = writeLease.Connection;
                    Dictionary<long, string>? pendingTouches = null;
                    try
                    {
                        using var transaction = conn.BeginTransaction();
                        var ensuredBlobColumns = false;
                        if (!IsPreviewCacheBlobColumnsVerified(dbPath))
                        {
                            EnsurePreviewCacheColumns(conn, transaction);
                            ensuredBlobColumns = true;
                        }

                        pendingTouches = DrainPendingPreviewTouchesForDb(dbPath);
                        if (pendingTouches != null && pendingTouches.Count > 0)
                        {
                            ApplyPendingPreviewTouchesInTransaction(conn, transaction, pendingTouches);
                        }

                        filesToDelete = EvictPreviewCacheEntriesInTransaction(
                            conn,
                            transaction,
                            maxTotalBytes,
                            maxEntryCount,
                            protectedEntryId: null,
                            out evictedEntries,
                            out evictedBytes,
                            out remainingEntries,
                            out remainingBytes);
                        transaction.Commit();
                        var budgetState = _previewCacheBudgetStates.GetOrAdd(NormalizeDbPath(dbPath), static _ => new PreviewCacheBudgetState());
                        budgetState.Seeded = true;
                        budgetState.EntryCount = remainingEntries;
                        budgetState.TotalBytes = remainingBytes;
                        pendingTouches = null;
                        if (ensuredBlobColumns)
                        {
                            MarkPreviewCacheBlobColumnsVerified(dbPath);
                        }
                    }
                    catch
                    {
                        if (pendingTouches != null && pendingTouches.Count > 0)
                        {
                            RequeuePendingPreviewTouches(dbPath, pendingTouches);
                        }

                        writeLease.MarkUnhealthy();
                        throw;
                    }
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while evicting preview cache entries: {ex.Message}", ex);
                return new PreviewCacheEvictionResult(0, 0, 0, 0, 0, 0);
            }
            catch (Exception ex)
            {
                RecordClassifiedException("PreviewCache", dbPath, ex);
                Logger.Warning($"Failed to evict preview cache entries for '{dbPath}': {ex.Message}");
                return new PreviewCacheEvictionResult(0, 0, 0, 0, 0, 0);
            }

            DeleteEvictedPreviewFiles(filesToDelete, out var deletedFiles, out var failedDeletes);
            SweepOrphanedPreviewSpillFiles();

            if (evictedEntries > 0 || evictedBytes > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(
                    AssetStudio.Caching.CacheCategory.Thumbnail,
                    null,
                    evictedBytes);
                if (evictedBytes > 0)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                        AssetStudio.Caching.CacheCategory.Thumbnail,
                        null,
                        -evictedBytes);
                }
            }

            return new PreviewCacheEvictionResult(
                evictedEntries,
                evictedBytes,
                deletedFiles,
                failedDeletes,
                remainingEntries,
                remainingBytes);
        }

        private PreviewCacheStats GetPreviewCacheStatsByDbPath(string dbPath)
        {
            if (!File.Exists(dbPath))
            {
                return new PreviewCacheStats(0, 0, null, null);
            }

            EnsureInitializedByDbPath(dbPath);
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var hasBlobColumns = HasPreviewCacheBlobColumnsCached(dbPath, conn);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = hasBlobColumns
                        ? @"
                        SELECT
                            COUNT(*),
                            COALESCE(SUM(CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END), 0),
                            MIN(NULLIF(LastAccessedUtc, '')),
                            MAX(NULLIF(LastAccessedUtc, ''))
                        FROM PreviewCacheEntries"
                        : @"
                        SELECT
                            COUNT(*),
                            COALESCE(SUM(ByteSize), 0),
                            MIN(NULLIF(LastAccessedUtc, '')),
                            MAX(NULLIF(LastAccessedUtc, ''))
                        FROM PreviewCacheEntries";
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        var count = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                        var bytes = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                        var oldest = reader.IsDBNull(2) ? null : reader.GetString(2);
                        var newest = reader.IsDBNull(3) ? null : reader.GetString(3);
                        return new PreviewCacheStats(count, bytes, oldest, newest);
                    }
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while reading preview cache stats: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                RecordClassifiedException("PreviewCache", dbPath, ex);
                Logger.Warning($"Failed to read preview cache stats for '{dbPath}': {ex.Message}");
            }

            return new PreviewCacheStats(0, 0, null, null);
        }

        private static List<string> EvictPreviewCacheEntriesInTransaction(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long maxTotalBytes,
            int maxEntryCount,
            long? protectedEntryId,
            out int evictedEntries,
            out long evictedBytes,
            out int remainingEntries,
            out long remainingBytes)
        {
            evictedEntries = 0;
            evictedBytes = 0;
            remainingEntries = 0;
            remainingBytes = 0;
            var filesToDelete = new List<string>();

            using (var statsCmd = conn.CreateCommand())
            {
                statsCmd.Transaction = transaction;
                statsCmd.CommandText = @"
                    SELECT COUNT(*), COALESCE(SUM(CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END), 0)
                    FROM PreviewCacheEntries";
                using var reader = statsCmd.ExecuteReader();
                if (reader.Read())
                {
                    remainingEntries = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    remainingBytes = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                }
            }

            if (remainingBytes <= maxTotalBytes && remainingEntries <= maxEntryCount)
            {
                return filesToDelete;
            }

            var targetBytes = maxTotalBytes <= 0
                ? 0L
                : Math.Max(0L, (long)Math.Floor(maxTotalBytes * PreviewCacheEvictionHighWaterRatio));
            var targetCount = maxEntryCount <= 0
                ? 0
                : Math.Max(1, (int)Math.Floor(maxEntryCount * PreviewCacheEvictionHighWaterRatio));

            var entriesToDelete = new List<(long Id, string? PayloadPath, long ByteSize)>();
            using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = transaction;
                selectCmd.CommandText = @"
                    SELECT Id, PayloadPath, CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END
                    FROM PreviewCacheEntries
                    ORDER BY LastAccessedUtc ASC, UpdatedUtc ASC, Id ASC";
                using var reader = selectCmd.ExecuteReader();
                while (reader.Read() && (remainingBytes > targetBytes || remainingEntries > targetCount))
                {
                    var id = reader.GetInt64(0);
                    if (protectedEntryId.HasValue && id == protectedEntryId.Value && maxTotalBytes > 0 && maxEntryCount > 0)
                    {
                        continue;
                    }

                    var path = reader.IsDBNull(1) ? null : reader.GetString(1);
                    var size = Math.Max(0L, reader.GetInt64(2));
                    entriesToDelete.Add((id, path, size));
                    remainingEntries--;
                    remainingBytes = Math.Max(0L, remainingBytes - size);
                    evictedEntries++;
                    evictedBytes += size;
                }
            }

            if (entriesToDelete.Count == 0)
            {
                return filesToDelete;
            }

            var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var deleteCmd = conn.CreateCommand())
            {
                deleteCmd.Transaction = transaction;
                deleteCmd.CommandText = "DELETE FROM PreviewCacheEntries WHERE Id = @id";
                var idParam = deleteCmd.Parameters.Add("@id", SqliteType.Integer);
                deleteCmd.Prepare();

                for (int i = 0; i < entriesToDelete.Count; i++)
                {
                    idParam.Value = entriesToDelete[i].Id;
                    deleteCmd.ExecuteNonQuery();

                    var payloadPath = entriesToDelete[i].PayloadPath;
                    if (!string.IsNullOrWhiteSpace(payloadPath))
                    {
                        candidatePaths.Add(payloadPath);
                    }
                }
            }

            if (candidatePaths.Count > 0)
            {
                using var refCheckCmd = conn.CreateCommand();
                refCheckCmd.Transaction = transaction;
                refCheckCmd.CommandText = "SELECT 1 FROM PreviewCacheEntries WHERE PayloadPath = @path AND PayloadPath IS NOT NULL AND PayloadPath <> '' LIMIT 1";
                var pathParam = refCheckCmd.Parameters.Add("@path", SqliteType.Text);
                refCheckCmd.Prepare();

                foreach (var candidatePath in candidatePaths)
                {
                    pathParam.Value = candidatePath;
                    var stillReferenced = refCheckCmd.ExecuteScalar();
                    if (stillReferenced == null || stillReferenced == DBNull.Value)
                    {
                        filesToDelete.Add(candidatePath);
                    }
                }
            }

            return filesToDelete;
        }

        private void TryTouchPreviewCacheEntryLastAccessed(string folderPath, long entryId)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0 || string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            var dbPath = NormalizeDbPath(GetDbPath(folderPath));
            var nowUtc = NextMonotonicUtcTimestamp();
            lock (_previewTouchLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
                {
                    return;
                }

                if (!_pendingPreviewTouchesByDb.TryGetValue(dbPath, out var dbTouches))
                {
                    dbTouches = new Dictionary<long, string>();
                    _pendingPreviewTouchesByDb[dbPath] = dbTouches;
                }

                dbTouches[entryId] = nowUtc;
                SchedulePreviewTouchFlushLocked();
            }
        }

        private void SchedulePreviewTouchFlushLocked()
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _previewTouchFlushScheduled, 1, 0) == 0)
            {
                _previewTouchFlushTimer ??= new Timer(OnPreviewTouchTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
                try
                {
                    _previewTouchFlushTimer.Change(PreviewTouchDebounceMs, Timeout.Infinite);
                }
                catch (ObjectDisposedException)
                {
                    Interlocked.Exchange(ref _previewTouchFlushScheduled, 0);
                }
            }
        }

        private void StopPreviewTouchTimer()
        {
            Timer? timer;
            lock (_previewTouchLock)
            {
                timer = _previewTouchFlushTimer;
                _previewTouchFlushTimer = null;
                Interlocked.Exchange(ref _previewTouchFlushScheduled, 0);
            }

            if (timer != null)
            {
                using var waitHandle = new ManualResetEvent(false);
                if (timer.Dispose(waitHandle))
                {
                    waitHandle.WaitOne();
                }
            }
        }

        private void DiscardPendingPreviewTouches(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalizedDbPath = NormalizeDbPath(dbPath);
            lock (_previewTouchLock)
            {
                _pendingPreviewTouchesByDb.Remove(normalizedDbPath);
            }
        }

        private Dictionary<long, string>? DrainPendingPreviewTouchesForDb(string dbPath)
        {
            var normalizedDbPath = NormalizeDbPath(dbPath);
            lock (_previewTouchLock)
            {
                if (!_pendingPreviewTouchesByDb.Remove(normalizedDbPath, out var touches) || touches.Count == 0)
                {
                    return null;
                }

                return touches;
            }
        }

        private void OnPreviewTouchTimerElapsed(object? state)
        {
            Interlocked.Exchange(ref _previewTouchFlushScheduled, 0);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            FlushPendingPreviewTouches(targetDbPath: null, lockTimeout: TimeSpan.Zero, allowWhenDisposed: false, allowRequeueWhileStopping: true);
        }

        private bool RequeuePendingPreviewTouches(string dbPath, Dictionary<long, string> touches, bool allowWhenStopping = false)
        {
            if (touches.Count == 0 || Volatile.Read(ref _disposed) != 0 || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0))
            {
                return false;
            }

            var normalized = NormalizeDbPath(dbPath);
            lock (_previewTouchLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || (!allowWhenStopping && Volatile.Read(ref _bgWriterStopped) != 0))
                {
                    return false;
                }

                if (!_pendingPreviewTouchesByDb.TryGetValue(normalized, out var existing))
                {
                    _pendingPreviewTouchesByDb[normalized] = touches;
                }
                else
                {
                    foreach (var kv in touches)
                    {
                        if (!existing.TryGetValue(kv.Key, out var currentTs) || string.CompareOrdinal(kv.Value, currentTs) > 0)
                        {
                            existing[kv.Key] = kv.Value;
                        }
                    }
                }

                if (Volatile.Read(ref _bgWriterStopped) == 0)
                {
                    SchedulePreviewTouchFlushLocked();
                }

                return true;
            }
        }

        private void FlushPendingPreviewTouches(
            string? targetDbPath,
            TimeSpan lockTimeout,
            bool allowWhenDisposed = false,
            bool allowRequeueWhileStopping = false)
        {
            if (!allowWhenDisposed && !allowRequeueWhileStopping && (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0))
            {
                return;
            }

            if (!allowWhenDisposed && Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            List<(string DbPath, Dictionary<long, string> Touches)>? batch = null;
            lock (_previewTouchLock)
            {
                if (_pendingPreviewTouchesByDb.Count == 0)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(targetDbPath))
                {
                    var normalized = NormalizeDbPath(targetDbPath);
                    if (_pendingPreviewTouchesByDb.Remove(normalized, out var touches) && touches.Count > 0)
                    {
                        batch = new List<(string, Dictionary<long, string>)>(1) { (normalized, touches) };
                    }
                }
                else
                {
                    batch = new List<(string, Dictionary<long, string>)>(_pendingPreviewTouchesByDb.Count);
                    foreach (var pair in _pendingPreviewTouchesByDb)
                    {
                        if (pair.Value.Count > 0)
                        {
                            batch.Add((pair.Key, pair.Value));
                        }
                    }

                    _pendingPreviewTouchesByDb.Clear();
                }
            }

            if (batch == null || batch.Count == 0)
            {
                return;
            }

            foreach (var (dbPath, touches) in batch)
            {
                if (!IsDatabaseInitializedTracked(dbPath) || !File.Exists(dbPath))
                {
                    continue;
                }

                IDisposable? writeLease = null;
                var committed = false;
                try
                {
                    writeLease = TryAcquireDbWriteLock(dbPath, lockTimeout);
                    if (writeLease == null)
                    {
                        if (!allowWhenDisposed)
                        {
                            RequeuePendingPreviewTouches(dbPath, touches, allowWhenStopping: allowRequeueWhileStopping);
                        }

                        continue;
                    }

                    if (!allowWhenDisposed && Volatile.Read(ref _disposed) != 0)
                    {
                        continue;
                    }

                    if (allowWhenDisposed)
                    {
                        using var conn = CreateConnectionByDbPath(dbPath);
                        using var tx = conn.BeginTransaction();
                        ApplyPendingPreviewTouchesInTransaction(conn, tx, touches);
                        tx.Commit();
                        committed = true;
                    }
                    else
                    {
                        using var ownedWrite = RentWriteConnection(dbPath);
                        var ownedConn = ownedWrite.Connection;
                        try
                        {
                            using var tx = ownedConn.BeginTransaction();
                            ApplyPendingPreviewTouchesInTransaction(ownedConn, tx, touches);
                            tx.Commit();
                            committed = true;
                        }
                        catch
                        {
                            ownedWrite.MarkUnhealthy();
                            throw;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!committed && !allowWhenDisposed)
                    {
                        RequeuePendingPreviewTouches(dbPath, touches, allowWhenStopping: allowRequeueWhileStopping);
                    }

                    Logger.Warning($"Failed to update preview cache LastAccessedUtc (tolerated): {ex.Message}");
                }
                finally
                {
                    writeLease?.Dispose();
                }
            }
        }

        private static void ApplyPendingPreviewTouchesInTransaction(
            SqliteConnection conn,
            SqliteTransaction transaction,
            Dictionary<long, string> touches)
        {
            if (touches.Count == 0)
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                UPDATE PreviewCacheEntries
                SET LastAccessedUtc = CASE WHEN LastAccessedUtc < @nowUtc THEN @nowUtc ELSE LastAccessedUtc END,
                    LastAccessed = CURRENT_TIMESTAMP
                WHERE Id = @id";
            var nowParam = cmd.Parameters.Add("@nowUtc", SqliteType.Text);
            var idParam = cmd.Parameters.Add("@id", SqliteType.Integer);
            cmd.Prepare();

            foreach (var (entryId, timestamp) in touches)
            {
                nowParam.Value = timestamp;
                idParam.Value = entryId;
                cmd.ExecuteNonQuery();
            }
        }

        private static void DeleteEvictedPreviewFiles(
            List<string> filePaths,
            out int deletedFileCount,
            out int failedFileDeleteCount)
        {
            deletedFileCount = 0;
            failedFileDeleteCount = 0;

            for (int i = 0; i < filePaths.Count; i++)
            {
                var filePath = filePaths[i];
                try
                {
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        deletedFileCount++;
                    }
                }
                catch (Exception ex)
                {
                    failedFileDeleteCount++;
                    Logger.Warning($"Failed to delete evicted preview cache payload '{filePath}': {ex.Message}");
                }
            }
        }

        private static long ResolvePayloadByteSize(string payloadPath, long fallbackByteSize)
        {
            var effectiveByteSize = Math.Max(0L, fallbackByteSize);
            try
            {
                if (File.Exists(payloadPath))
                {
                    effectiveByteSize = new FileInfo(payloadPath).Length;
                }
            }
            catch
            {
                // Fall back to caller-provided size
            }

            return effectiveByteSize;
        }

        private static string NextMonotonicUtcTimestamp()
        {
            while (true)
            {
                var last = Interlocked.Read(ref s_lastPreviewCacheTimestampTicks);
                var now = DateTime.UtcNow.Ticks;
                var next = now > last ? now : last + 1;
                if (Interlocked.CompareExchange(ref s_lastPreviewCacheTimestampTicks, next, last) == last)
                {
                    return new DateTime(next, DateTimeKind.Utc)
                        .ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
                }
            }
        }
    }
}
