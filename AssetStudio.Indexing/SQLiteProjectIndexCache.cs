using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public partial class SQLiteProjectIndexCache : IDisposable, IScopedSceneDependencyIndex
    {
        internal static string GetDecompressedBundleScopeKey(string folderPath, bool caseSensitive)
        {
            string normalized;
            try
            {
                normalized = TrimTrailingDirectorySeparatorsPreservingRoot(Path.GetFullPath(folderPath));
            }
            catch
            {
                normalized = TrimTrailingDirectorySeparatorsPreservingRoot(folderPath ?? string.Empty);
            }

            if (!caseSensitive)
            {
                normalized = normalized.ToLowerInvariant();
            }

            int maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(normalized.Length);
            byte[]? rented = null;
            Span<byte> utf8Buf = maxUtf8Bytes <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(maxUtf8Bytes));
            try
            {
                int written = Encoding.UTF8.GetBytes(normalized.AsSpan(), utf8Buf);
                Span<byte> hashBytes = stackalloc byte[32];
                SHA256.HashData(utf8Buf.Slice(0, written), hashBytes);
                return Convert.ToHexStringLower(hashBytes.Slice(0, 8));
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private const int WriteBusyTimeoutSeconds = 60;
        private const int ReadBusyTimeoutSeconds = 5;
        private const int DefaultPageSizeBytes = 8192;
        internal const int ConnectionCacheSizeKiB = -8192;
        private const long ConnectionMmapSizeBytes = 268435456;
        private const long WriteJournalSizeLimitBytes = 67108864;
        private const int WriteWalAutoCheckpointPages = 1000;
        private const int PreviewTouchDebounceMs = 500;
        private const int SqliteErrorGeneric = 1;
        private const int SqliteErrorCantOpen = 14;
        private const int SqliteErrorNotADb = 26;
        internal static readonly int MaxIdleReadConnectionsPerDatabase = 4;
        // Retained for reflection-based contention tests; production writes coordinate per normalized dbPath via ResourceAccessCoordinator.
        private static readonly object WriteGate = new object();

        [ThreadStatic]
        private static Dictionary<string, int>? t_heldWriteKeys;

        internal static IDisposable AcquireWriteLockForDb(string dbPath, CancellationToken cancellationToken = default)
        {
            return AcquireDbWriteLock(dbPath, cancellationToken);
        }

        private static IDisposable AcquireDbWriteLock(string dbPath, CancellationToken cancellationToken = default)
        {
            var key = ResourceAccessCoordinator.ProjectIndexKey(dbPath);
            var held = t_heldWriteKeys ??= new Dictionary<string, int>(ResourceAccessCoordinator.KeyComparer);
            if (held.TryGetValue(key, out var depth))
            {
                cancellationToken.ThrowIfCancellationRequested();
                held[key] = depth + 1;
                return new DbWriteLease(key, innerLease: null);
            }

            var lease = ResourceAccessCoordinator.Shared.AcquireWrite(key, cancellationToken);
            held[key] = 1;
            return new DbWriteLease(key, lease);
        }

        private static IDisposable? TryAcquireDbWriteLock(string dbPath, TimeSpan timeout)
            => TryAcquireDbWriteLockCore(dbPath, timeout, CancellationToken.None);

        private static IDisposable? TryAcquireDbWriteLockCore(string dbPath, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var key = ResourceAccessCoordinator.ProjectIndexKey(dbPath);
            var held = t_heldWriteKeys ??= new Dictionary<string, int>(ResourceAccessCoordinator.KeyComparer);
            if (held.TryGetValue(key, out var depth))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                held[key] = depth + 1;
                return new DbWriteLease(key, innerLease: null);
            }

            if (timeout == Timeout.InfiniteTimeSpan)
            {
                try
                {
                    var infiniteLease = ResourceAccessCoordinator.Shared.AcquireWrite(key, cancellationToken);
                    held[key] = 1;
                    return new DbWriteLease(key, infiniteLease);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }

            if (timeout <= TimeSpan.Zero)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                var probeTaken = false;
                try
                {
                    Monitor.TryEnter(WriteGate, TimeSpan.Zero, ref probeTaken);
                    if (!probeTaken)
                    {
                        return null;
                    }
                }
                finally
                {
                    if (probeTaken)
                    {
                        Monitor.Exit(WriteGate);
                    }
                }

                if (!ResourceAccessCoordinator.Shared.TryAcquireWrite(key, out var immediateLease))
                {
                    return null;
                }

                held[key] = 1;
                return new DbWriteLease(key, immediateLease);
            }

            using var timeoutCts = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : new CancellationTokenSource();
            timeoutCts.CancelAfter(timeout);
            try
            {
                var timedLease = ResourceAccessCoordinator.Shared.AcquireWrite(key, timeoutCts.Token);
                held[key] = 1;
                return new DbWriteLease(key, timedLease);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        private sealed class DbWriteLease : IDisposable
        {
            private readonly string _key;
            private IDisposable? _innerLease;
            private int _disposed;

            public DbWriteLease(string key, IDisposable? innerLease)
            {
                _key = key;
                _innerLease = innerLease;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                var held = t_heldWriteKeys;
                if (held != null && held.TryGetValue(_key, out var depth))
                {
                    if (depth <= 1)
                    {
                        held.Remove(_key);
                    }
                    else
                    {
                        held[_key] = depth - 1;
                    }
                }

                Interlocked.Exchange(ref _innerLease, null)?.Dispose();
            }
        }

        private struct PooledDbTrackingState
        {
            public long Generation;
            public int ActiveOpens;
            public bool HasPooledConnection;
        }

        private static readonly ConcurrentDictionary<string, long> s_dbWriteGenerations =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, int> s_dbActiveOwners =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, PooledDbTrackingState> s_pooledDbStates =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        private static long s_nextPooledDbGeneration;
        private static readonly ConcurrentDictionary<string, ReadConnectionPoolBucket> s_staticReadPools =
            new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        private static readonly object s_dbLifecycleLock = new();
        private readonly string _cacheDir;
        private const string PlayerScopedSignature = "_players1";

        private static bool ContainsMultiplePlayers(ProjectScanResult scan, bool caseSensitive)
        {
            var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            string? firstPlayer = null;
            foreach (var entry in scan.Files)
            {
                var path = entry.Path;
                if (string.IsNullOrEmpty(path))
                    continue;

                var owner = UnityPlayerScope.GetDataDirectory(path);
                if (owner == null)
                {
                    var leaf = Path.GetFileName(path.AsSpan());
                    if (!leaf.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                        && !leaf.Equals("data.unity3d", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var dir = Path.GetDirectoryName(path.AsSpan());
                    if (dir.IsEmpty)
                        continue;
                    var dirStr = dir.ToString();
                    if (dirStr.Contains("..", StringComparison.Ordinal) || dirStr.Contains("/./", StringComparison.Ordinal) || dirStr.Contains("\\.\\", StringComparison.Ordinal))
                    {
                        try { dirStr = Path.GetFullPath(dirStr); }
                        catch { }
                    }
                    owner = dirStr.Replace('\\', '/').TrimEnd('/');
                    if (owner.Length == 0)
                        continue;
                }

                if (firstPlayer == null)
                    firstPlayer = owner;
                else if (!string.Equals(firstPlayer, owner, comparison))
                    return true;
            }
            return false;
        }

        private readonly bool _caseSensitivePaths;
        private readonly StringComparer _pathComparer;
        private readonly StringComparison _pathComparison;
        private readonly ConcurrentDictionary<string, byte> _initializedDbs;
        private readonly ConcurrentDictionary<string, VerifiedDbState> _verifiedDbStates;
        private readonly ConcurrentDictionary<string, OwnedWriteConnectionSlot> _writeConnections;
        private readonly ConcurrentDictionary<string, byte> _ownedDbPaths;
        private readonly ConcurrentDictionary<string, long> _mutatedDbPaths;
        private readonly object _initLock = new object();
        private readonly ConcurrentDictionary<string, long> _projectIdCache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CachedSemanticCacheStatus> _semanticStatusCache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ReadConnectionPoolBucket> _readConnectionPools;
        private readonly object _bgWriteLock = new object();
        private readonly object _shutdownDrainLock = new object();
        private readonly Queue<PendingLazySemanticWrite> _pendingLazySemanticWrites = new();
        private readonly Dictionary<string, PendingLazySemanticWrite> _pendingLazySemanticWritesByKey = new(StringComparer.Ordinal);
        private readonly Queue<PendingPreviewCacheWrite> _pendingPreviewCacheWrites = new();
        private readonly Dictionary<string, PendingPreviewCacheWrite> _pendingPreviewCacheWritesByKey = new(StringComparer.Ordinal);
        private int _pendingLazySemanticWriteCount;
        private int _pendingPreviewWriteCount;
        private long _pendingPreviewQueuedBytes;
        private readonly object _previewTouchLock = new();
        private readonly Dictionary<string, Dictionary<long, string>> _pendingPreviewTouchesByDb;
        private Timer? _previewTouchFlushTimer;
        private int _previewTouchFlushScheduled;
        private readonly CancellationTokenSource _bgWriterCts = new();
        private bool _bgWriterActive;
        private bool _bgWriterIdleEventDisposed;
        private int _bgWriterDraining;
        private int _bgWriterDiscard;
        private int _bgWriterStopped;
        private int _disposeInitiated;
        private Task? _bgWriterTask;
        private readonly ManualResetEventSlim _bgWriterIdleEvent = new(initialState: true);
        private long _physicalReadConnectionsOpened;
        private long _readPoolHits;
        private int _disposed;
        private const int MaxRecentDiagnostics = 64;
        private readonly object _diagnosticsLock = new object();
        private readonly Queue<CacheDiagnosticEvent> _recentDiagnostics = new();
        private CacheDiagnosticEvent? _lastDiagnostic;

        public SQLiteProjectIndexCache()
            : this(ResolveDefaultCacheDirectory())
        {
        }

        private static string ResolveDefaultCacheDirectory()
        {
            var primaryRoot = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions().PrimaryCacheRoot;
            if (!string.IsNullOrWhiteSpace(primaryRoot))
            {
                return AssetStudio.Storage.TempStorageRouter.Default.ResolveCacheRoot("IndexCache");
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "AssetStudio", "IndexCache");
            }

            return Path.Combine(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "IndexCache");
        }

        internal SQLiteProjectIndexCache(string cacheDirectory, bool? caseSensitivePaths = null)
        {
            if (string.IsNullOrWhiteSpace(cacheDirectory))
            {
                throw new ArgumentException("Cache directory must not be empty.", nameof(cacheDirectory));
            }

            _cacheDir = cacheDirectory;
            _caseSensitivePaths = caseSensitivePaths ?? OperatingSystem.IsLinux();
            _pathComparer = _caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            _pathComparison = _caseSensitivePaths ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            _initializedDbs = new ConcurrentDictionary<string, byte>(_pathComparer);
            _verifiedDbStates = new ConcurrentDictionary<string, VerifiedDbState>(_pathComparer);
            _writeConnections = new ConcurrentDictionary<string, OwnedWriteConnectionSlot>(_pathComparer);
            _ownedDbPaths = new ConcurrentDictionary<string, byte>(_pathComparer);
            _mutatedDbPaths = new ConcurrentDictionary<string, long>(_pathComparer);
            _readConnectionPools = new ConcurrentDictionary<string, ReadConnectionPoolBucket>(_pathComparer);
            _pendingPreviewTouchesByDb = new Dictionary<string, Dictionary<long, string>>(_pathComparer);
        }

        internal string CacheDirectory => _cacheDir;
        internal bool CaseSensitivePaths => _caseSensitivePaths;
        internal long PhysicalReadConnectionsOpened => Interlocked.Read(ref _physicalReadConnectionsOpened);
        internal long ReadPoolHits => Interlocked.Read(ref _readPoolHits);
        public int PendingLazySemanticWriteCount => Interlocked.CompareExchange(ref _pendingLazySemanticWriteCount, 0, 0);
        public int PendingPreviewWriteCount => Interlocked.CompareExchange(ref _pendingPreviewWriteCount, 0, 0);
        public long PendingPreviewQueuedBytes => Interlocked.Read(ref _pendingPreviewQueuedBytes);

        private void AddPendingPreviewQueuedBytes(long delta)
        {
            if (delta == 0)
            {
                return;
            }

            if (delta > 0)
            {
                Interlocked.Add(ref _pendingPreviewQueuedBytes, delta);
                return;
            }

            while (true)
            {
                long current = Interlocked.Read(ref _pendingPreviewQueuedBytes);
                long next = current + delta;
                if (next < 0L)
                {
                    next = 0L;
                }

                if (Interlocked.CompareExchange(ref _pendingPreviewQueuedBytes, next, current) == current)
                {
                    return;
                }
            }
        }

        public CacheDiagnosticEvent? LastDiagnostic
        {
            get
            {
                lock (_diagnosticsLock)
                {
                    return _lastDiagnostic;
                }
            }
        }

        public IReadOnlyList<CacheDiagnosticEvent> GetRecentDiagnostics()
        {
            lock (_diagnosticsLock)
            {
                return _recentDiagnostics.ToArray();
            }
        }

        internal void RecordDiagnostic(
            CacheFailureKind failureKind,
            string category,
            string targetPath,
            string message,
            bool recoveredAutomatically = false,
            Exception? exception = null)
        {
            int? errorCode = null;
            if (exception is SqliteException sqliteEx)
            {
                errorCode = sqliteEx.SqliteErrorCode;
            }
            else if (exception != null)
            {
                errorCode = exception.HResult;
            }

            var evt = new CacheDiagnosticEvent(
                DateTime.UtcNow,
                failureKind,
                category,
                targetPath ?? string.Empty,
                message ?? string.Empty,
                recoveredAutomatically,
                exception?.GetType().Name,
                errorCode);

            lock (_diagnosticsLock)
            {
                _lastDiagnostic = evt;
                while (_recentDiagnostics.Count >= MaxRecentDiagnostics)
                {
                    _recentDiagnostics.Dequeue();
                }

                _recentDiagnostics.Enqueue(evt);
            }
        }

        internal void RecordClassifiedException(string category, string targetPath, Exception exception, bool recoveredAutomatically = false)
        {
            var classified = CacheObservabilityService.ClassifyException(exception);
            RecordDiagnostic(
                classified.Kind,
                category,
                targetPath,
                classified.Summary,
                recoveredAutomatically,
                exception);
        }

        internal static bool IsSqliteCorruptionException(SqliteException ex)
        {
            return CacheObservabilityService.IsSqliteCorruption(ex);
        }

        internal static bool HasValidSqliteHeader(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            {
                return true;
            }

            try
            {
                using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length == 0)
                {
                    return true;
                }

                if (fs.Length < 100)
                {
                    return false;
                }

                Span<byte> header = stackalloc byte[16];
                var read = fs.Read(header);
                if (read < 16)
                {
                    return false;
                }

                return header.SequenceEqual("SQLite format 3\0"u8);
            }
            catch
            {
                // Let SQLite report read/access errors without misclassifying locked/unreadable files as corruption.
                return true;
            }
        }

        internal static bool TryCheckDatabaseQuickIntegrity(SqliteConnection conn, out string? failureReason)
        {
            failureReason = null;
            if (conn == null || conn.State != ConnectionState.Open)
            {
                failureReason = "SQLite connection is not open.";
                return false;
            }

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check(1);";
                var result = cmd.ExecuteScalar()?.ToString();
                if (string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                failureReason = string.IsNullOrWhiteSpace(result) ? "PRAGMA quick_check returned empty result." : result;
                return false;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                failureReason = ex.Message;
                return false;
            }
        }

        internal static long ReadCommitGeneration(SqliteConnection connection, SqliteTransaction? transaction = null)
        {
            ArgumentNullException.ThrowIfNull(connection);
            try
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT Value FROM CacheSchema WHERE Key = 'commit_generation' LIMIT 1;";
                var raw = cmd.ExecuteScalar()?.ToString();
                return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 0L;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteErrorGeneric && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
            {
                return 0L;
            }
        }

        internal static long IncrementCommitGeneration(SqliteConnection connection, SqliteTransaction transaction)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(transaction);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        INSERT INTO CacheSchema (Key, Value)
                        VALUES ('commit_generation', '1')
                        ON CONFLICT(Key) DO UPDATE SET
                            Value = CAST(COALESCE(CAST(CacheSchema.Value AS INTEGER), 0) + 1 AS TEXT)
                        RETURNING CAST(Value AS INTEGER);";
                    var result = cmd.ExecuteScalar();
                    return result == null || result == DBNull.Value
                        ? 1L
                        : Convert.ToInt64(result, CultureInfo.InvariantCulture);
                }
                catch (SqliteException ex) when (attempt == 0 && ex.SqliteErrorCode == SqliteErrorGeneric && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
                {
                    using var createCmd = connection.CreateCommand();
                    createCmd.Transaction = transaction;
                    createCmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS CacheSchema (
                            Key TEXT PRIMARY KEY,
                            Value TEXT NOT NULL
                        );";
                    createCmd.ExecuteNonQuery();
                }
            }

            return 1L;
        }

        internal static long ComputeBackgroundQueueMemoryBudgetBytes()
        {
            var info = GC.GetGCMemoryInfo();
            var referenceBytes = info.HighMemoryLoadThresholdBytes > 0
                ? info.HighMemoryLoadThresholdBytes
                : (info.TotalAvailableMemoryBytes > 0 ? info.TotalAvailableMemoryBytes : 512L * 1024 * 1024);
            var available = info.HighMemoryLoadThresholdBytes > 0
                ? Math.Max(0L, info.HighMemoryLoadThresholdBytes - info.MemoryLoadBytes)
                : referenceBytes / 4;
            var headroomShare = Math.Max(8L * 1024 * 1024, available / 8);
            var referenceShare = Math.Max(8L * 1024 * 1024, referenceBytes / 16);
            return Math.Min(headroomShare, referenceShare);
        }

        internal static void ClearStaticReadPoolsForDb(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalizedDbPath = NormalizeDbPath(dbPath);
            if (s_staticReadPools.TryRemove(normalizedDbPath, out var staticBucket))
            {
                InvalidateBucket(staticBucket);
            }
        }

        internal bool IsDatabaseInitializedTracked(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return false;
            }

            if (_initializedDbs.ContainsKey(dbPath))
            {
                return true;
            }

            var normalized = NormalizeDbPath(dbPath);
            return !string.Equals(normalized, dbPath, _pathComparison) && _initializedDbs.ContainsKey(normalized);
        }

        internal void ForgetInitializedDatabase(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            lock (_initLock)
            {
                _initializedDbs.TryRemove(dbPath, out _);
                var normalized = NormalizeDbPath(dbPath);
                _verifiedDbStates.TryRemove(normalized, out _);
                if (!string.Equals(normalized, dbPath, _pathComparison))
                {
                    _initializedDbs.TryRemove(normalized, out _);
                }
            }

            ClearNonNormalizedSourceNameCache(dbPath);
        }

        internal void ClearInitializedDatabaseTracking()
        {
            lock (_initLock)
            {
                _initializedDbs.Clear();
                _verifiedDbStates.Clear();
            }

            _projectIdCache.Clear();
            _semanticStatusCache.Clear();
            ClearNonNormalizedSourceNameCache(null);
        }

        internal bool TryRecoverCorruptSidecar(string idxPath, string reason)
        {
            if (string.IsNullOrWhiteSpace(idxPath) || !File.Exists(idxPath))
            {
                return false;
            }

            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(_cacheDir, idxPath, allowEqualRoot: false, _caseSensitivePaths))
            {
                RecordDiagnostic(
                    CacheFailureKind.BoundaryViolation,
                    "MmapSidecar",
                    idxPath,
                    "Refused to remove corrupt sidecar outside cache directory.",
                    recoveredAutomatically: false);
                return false;
            }

            MmapProjectIndexSidecar.TryDeleteFileQuietly(idxPath);
            MmapProjectIndexSidecar.CleanupOrphanedTempSidecars(idxPath);
            var removed = !File.Exists(idxPath);
            RecordDiagnostic(
                CacheFailureKind.Corruption,
                "MmapSidecar",
                idxPath,
                reason,
                recoveredAutomatically: removed);
            Logger.Warning($"Recovered corrupt or mismatched mmap .idx sidecar '{idxPath}': {reason}");
            return removed;
        }

        internal bool TryRecoverCorruptDatabase(string dbPath, string reason, Exception? cause = null)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return false;
            }

            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(_cacheDir, dbPath, allowEqualRoot: false, _caseSensitivePaths))
            {
                RecordDiagnostic(
                    CacheFailureKind.BoundaryViolation,
                    "SqliteIndex",
                    dbPath,
                    "Refused to quarantine or remove database outside cache directory.",
                    recoveredAutomatically: false,
                    exception: cause);
                return false;
            }

            bool recovered;
            using (AcquireDbWriteLock(dbPath))
            {
                recovered = RecoverCorruptDatabaseLocked(dbPath, reason, cause);
            }

            ForgetInitializedDatabase(dbPath);
            return recovered;
        }

        private bool RecoverCorruptDatabaseLocked(string dbPath, string reason, Exception? cause)
        {
            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(_cacheDir, dbPath, allowEqualRoot: false, _caseSensitivePaths))
            {
                RecordDiagnostic(
                    CacheFailureKind.BoundaryViolation,
                    "SqliteIndex",
                    dbPath,
                    "Refused to recover database outside configured cache directory.",
                    recoveredAutomatically: false,
                    exception: cause);
                return false;
            }

            _initializedDbs.TryRemove(dbPath, out _);
            var normalizedDbPath = NormalizeDbPath(dbPath);
            _initializedDbs.TryRemove(normalizedDbPath, out _);
            _verifiedDbStates.TryRemove(normalizedDbPath, out _);
            DiscardPendingPreviewTouches(dbPath);
            ClearOwnedWriteConnection(dbPath);
            InvalidateReadConnectionPool(dbPath);
            ClearConnectionPoolsForDb(dbPath);
            InvalidateProjectIdCacheForDb(dbPath);
            ClearNonNormalizedSourceNameCache(dbPath);
            NotifyDatabaseMutated(dbPath);
            MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);

            var removedAll = true;
            foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(_cacheDir, file, allowEqualRoot: false, _caseSensitivePaths))
                {
                    removedAll = false;
                    continue;
                }

                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }

                    File.Delete(file);
                }
                catch (Exception deleteEx)
                {
                    removedAll = false;
                    Logger.Warning($"Failed to remove corrupt SQLite cache file '{file}': {deleteEx.Message}");
                }
            }

            RecordDiagnostic(
                CacheFailureKind.Corruption,
                "SqliteIndex",
                dbPath,
                reason,
                recoveredAutomatically: removedAll,
                exception: cause);
            Logger.Warning($"Recovered corrupt SQLite index database '{dbPath}': {reason}");
            return removedAll;
        }

        private sealed class CachedFolderSignature
        {
            public readonly object Sync = new();
            public string? CaseInsensitiveSignature;
            public string? CaseSensitiveSignature;
            public int FileCount;
            public int TotalFiles;
            public long TotalBytes;
            public int UnityBundleCount;
            public int SerializedFileCount;
            public int ResourceFileCount;
            public int EncryptedFileCount;
            public int OtherFileCount;
            public int ErrorCount;
            public string? DecryptionContextDigest;
            public string? RootPath;

            public bool MatchesHeader(ProjectScanResult sr) =>
                FileCount == sr.Files.Count
                && TotalFiles == sr.TotalFiles
                && TotalBytes == sr.TotalBytes
                && UnityBundleCount == sr.UnityBundleCount
                && SerializedFileCount == sr.SerializedFileCount
                && ResourceFileCount == sr.ResourceFileCount
                && EncryptedFileCount == sr.EncryptedFileCount
                && OtherFileCount == sr.OtherFileCount
                && ErrorCount == sr.ErrorCount
                && string.Equals(DecryptionContextDigest, sr.DecryptionContextDigest, StringComparison.Ordinal)
                && string.Equals(RootPath, sr.RootPath, StringComparison.Ordinal);

            public void CaptureHeader(ProjectScanResult sr)
            {
                FileCount = sr.Files.Count;
                TotalFiles = sr.TotalFiles;
                TotalBytes = sr.TotalBytes;
                UnityBundleCount = sr.UnityBundleCount;
                SerializedFileCount = sr.SerializedFileCount;
                ResourceFileCount = sr.ResourceFileCount;
                EncryptedFileCount = sr.EncryptedFileCount;
                OtherFileCount = sr.OtherFileCount;
                ErrorCount = sr.ErrorCount;
                DecryptionContextDigest = sr.DecryptionContextDigest;
                RootPath = sr.RootPath;
            }
        }

        private static readonly ConditionalWeakTable<ProjectScanResult, CachedFolderSignature> s_folderSignatureCache = new();

        public string GetFolderSignature(ProjectScanResult scanResult)
        {
            return ComputeFolderSignature(scanResult, _caseSensitivePaths, forceFullContentHash: false);
        }

        public string GetFolderSignature(ProjectScanResult scanResult, bool forceFullContentHash)
        {
            return ComputeFolderSignature(scanResult, _caseSensitivePaths, forceFullContentHash);
        }

        public FolderManifest ComputeFolderManifest(
            ProjectScanResult scanResult,
            ContentFingerprintMode fingerprintMode = ContentFingerprintMode.Sampled)
        {
            return ComputeFolderManifest(scanResult, _caseSensitivePaths, fingerprintMode);
        }

        public static FolderManifest ComputeFolderManifest(
            string folderPath,
            bool caseSensitive,
            ContentFingerprintMode fingerprintMode = ContentFingerprintMode.Sampled)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            var scanResult = ProjectScanner.ScanFolder(folderPath);
            return ComputeFolderManifest(scanResult, caseSensitive, fingerprintMode);
        }

        public static FolderManifest ComputeFolderManifest(
            ProjectScanResult scanResult,
            bool caseSensitive,
            ContentFingerprintMode fingerprintMode = ContentFingerprintMode.Sampled)
        {
            ArgumentNullException.ThrowIfNull(scanResult);
            var rootFull = string.IsNullOrWhiteSpace(scanResult.RootPath)
                ? string.Empty
                : TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(scanResult.RootPath));

            var signature = ComputeFolderSignatureAndEntries(
                scanResult,
                caseSensitive,
                fingerprintMode,
                out var entries);

            return new FolderManifest(
                rootFull,
                caseSensitive,
                fingerprintMode,
                scanResult.DecryptionContextDigest,
                signature,
                entries);
        }

        public static FolderManifestDiff DiffFolderManifests(
            FolderManifest? baseline,
            FolderManifest current,
            bool verifyFullHashOnTimestampMatch = false)
        {
            ArgumentNullException.ThrowIfNull(current);

            var added = new List<FolderManifestEntry>();
            var removed = new List<FolderManifestEntry>();
            var modified = new List<FolderManifestEntry>();
            var unchanged = new List<FolderManifestEntry>();

            if (baseline == null || baseline.Entries.Count == 0)
            {
                added.AddRange(current.Entries);
                return new FolderManifestDiff(added, removed, modified, unchanged);
            }

            bool caseSensitive = current.CaseSensitive || baseline.CaseSensitive;
            var keyComparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var baselineMap = new Dictionary<string, FolderManifestEntry>(baseline.Entries.Count, keyComparer);
            for (var i = 0; i < baseline.Entries.Count; i++)
            {
                var entry = baseline.Entries[i];
                baselineMap[entry.RelativePath] = entry;
            }

            var matchedKeys = new HashSet<string>(keyComparer);
            for (var i = 0; i < current.Entries.Count; i++)
            {
                var cur = current.Entries[i];
                if (!baselineMap.TryGetValue(cur.RelativePath, out var prev))
                {
                    added.Add(cur);
                    continue;
                }

                matchedKeys.Add(cur.RelativePath);

                bool isDifferent = cur.Size != prev.Size
                    || cur.Kind != prev.Kind
                    || cur.LastWriteTimeUtcTicks != prev.LastWriteTimeUtcTicks
                    || cur.ContentSampleHash != prev.ContentSampleHash
                    || !string.Equals(cur.AppliedDecryptionProvider, prev.AppliedDecryptionProvider, StringComparison.Ordinal);

                if (!isDifferent)
                {
                    bool sameFingerprintPrefix = cur.ContentFingerprint.Length >= 2
                        && prev.ContentFingerprint.Length >= 2
                        && cur.ContentFingerprint[0] == prev.ContentFingerprint[0]
                        && cur.ContentFingerprint[1] == ':';

                    if (sameFingerprintPrefix)
                    {
                        isDifferent = !string.Equals(cur.ContentFingerprint, prev.ContentFingerprint, StringComparison.Ordinal);
                    }
                    else if (verifyFullHashOnTimestampMatch && !string.IsNullOrWhiteSpace(cur.FullPath) && File.Exists(cur.FullPath))
                    {
                        string liveFull = "f:" + FolderContentFingerprinter.ComputeFileContentFingerprint(
                            cur.FullPath,
                            cur.Size,
                            ContentFingerprintMode.Full,
                            out _);
                        string baselineFull = prev.ContentFingerprint.StartsWith("f:", StringComparison.Ordinal)
                            ? prev.ContentFingerprint
                            : (!string.IsNullOrWhiteSpace(prev.FullPath) && File.Exists(prev.FullPath)
                                ? "f:" + FolderContentFingerprinter.ComputeFileContentFingerprint(
                                    prev.FullPath,
                                    prev.Size,
                                    ContentFingerprintMode.Full,
                                    out _)
                                : prev.ContentFingerprint);
                        isDifferent = !string.Equals(liveFull, baselineFull, StringComparison.Ordinal);
                    }
                    else
                    {
                        isDifferent = !string.Equals(cur.ContentFingerprint, prev.ContentFingerprint, StringComparison.Ordinal);
                    }
                }

                if (!isDifferent
                    && verifyFullHashOnTimestampMatch
                    && cur.ContentFingerprint.StartsWith("s:", StringComparison.Ordinal)
                    && prev.ContentFingerprint.StartsWith("f:", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(cur.FullPath)
                    && File.Exists(cur.FullPath))
                {
                    string liveFull = "f:" + FolderContentFingerprinter.ComputeFileContentFingerprint(
                        cur.FullPath,
                        cur.Size,
                        ContentFingerprintMode.Full,
                        out _);
                    isDifferent = !string.Equals(liveFull, prev.ContentFingerprint, StringComparison.Ordinal);
                }

                if (isDifferent)
                {
                    modified.Add(cur);
                }
                else
                {
                    unchanged.Add(cur);
                }
            }

            for (var i = 0; i < baseline.Entries.Count; i++)
            {
                var prev = baseline.Entries[i];
                if (!matchedKeys.Contains(prev.RelativePath))
                {
                    removed.Add(prev);
                }
            }

            return new FolderManifestDiff(added, removed, modified, unchanged);
        }

        internal static string ComputeFolderSignature(ProjectScanResult scanResult, bool caseSensitive)
        {
            return ComputeFolderSignature(scanResult, caseSensitive, forceFullContentHash: false);
        }

        internal static string ComputeFolderSignature(ProjectScanResult scanResult, bool caseSensitive, bool forceFullContentHash)
        {
            ArgumentNullException.ThrowIfNull(scanResult);

            if (forceFullContentHash)
            {
                return ComputeFolderSignatureAndEntries(
                    scanResult,
                    caseSensitive,
                    ContentFingerprintMode.Full,
                    out _);
            }

            var cacheEntry = s_folderSignatureCache.GetOrCreateValue(scanResult);
            lock (cacheEntry.Sync)
            {
                if (cacheEntry.MatchesHeader(scanResult))
                {
                    var cached = caseSensitive ? cacheEntry.CaseSensitiveSignature : cacheEntry.CaseInsensitiveSignature;
                    if (cached != null)
                    {
                        return cached;
                    }
                }
                else
                {
                    cacheEntry.CaseInsensitiveSignature = null;
                    cacheEntry.CaseSensitiveSignature = null;
                    cacheEntry.CaptureHeader(scanResult);
                }
            }

            var computed = ComputeFolderSignatureAndEntries(
                scanResult,
                caseSensitive,
                ContentFingerprintMode.Sampled,
                out _);

            lock (cacheEntry.Sync)
            {
                if (!cacheEntry.MatchesHeader(scanResult))
                {
                    cacheEntry.CaseInsensitiveSignature = null;
                    cacheEntry.CaseSensitiveSignature = null;
                    cacheEntry.CaptureHeader(scanResult);
                }

                if (caseSensitive)
                {
                    cacheEntry.CaseSensitiveSignature = computed;
                }
                else
                {
                    cacheEntry.CaseInsensitiveSignature = computed;
                }
            }

            return computed;
        }

        private static string ComputeFolderSignatureAndEntries(
            ProjectScanResult scanResult,
            bool caseSensitive,
            ContentFingerprintMode fingerprintMode,
            out List<FolderManifestEntry> manifestEntries)
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var utf8Buf = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                var utf8Pos = 0;

                void FlushUtf8()
                {
                    if (utf8Pos > 0)
                    {
                        hasher.AppendData(utf8Buf.AsSpan(0, utf8Pos));
                        utf8Pos = 0;
                    }
                }

                void AppendText(string text)
                {
                    if (text.Length == 0)
                    {
                        return;
                    }

                    var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
                    if (maxBytes > utf8Buf.Length)
                    {
                        FlushUtf8();
                        ArrayPool<byte>.Shared.Return(utf8Buf);
                        utf8Buf = ArrayPool<byte>.Shared.Rent(maxBytes);
                    }
                    else if (utf8Pos + maxBytes > utf8Buf.Length)
                    {
                        FlushUtf8();
                    }

                    utf8Pos += Encoding.UTF8.GetBytes(text.AsSpan(), utf8Buf.AsSpan(utf8Pos));
                }

                void AppendInt64(long value)
                {
                    Span<char> chars = stackalloc char[32];
                    if (value.TryFormat(chars, out var written, default, CultureInfo.InvariantCulture))
                    {
                        if (utf8Pos + written > utf8Buf.Length)
                        {
                            FlushUtf8();
                        }

                        utf8Pos += Encoding.UTF8.GetBytes(chars.Slice(0, written), utf8Buf.AsSpan(utf8Pos));
                    }
                }

                void AppendHexUInt64(ulong value)
                {
                    Span<char> chars = stackalloc char[16];
                    if (value.TryFormat(chars, out var written, "x16", CultureInfo.InvariantCulture))
                    {
                        if (utf8Pos + written > utf8Buf.Length)
                        {
                            FlushUtf8();
                        }

                        utf8Pos += Encoding.UTF8.GetBytes(chars.Slice(0, written), utf8Buf.AsSpan(utf8Pos));
                    }
                }

                var hasIndexRelevantFiles = false;
                var relevantCount = 0;
                long relevantBytes = 0;
                if (scanResult.Files.Count > 0)
                {
                    for (var i = 0; i < scanResult.Files.Count; i++)
                    {
                        var file = scanResult.Files[i];
                        if (IsIndexRelevantScanFile(file))
                        {
                            hasIndexRelevantFiles = true;
                            relevantCount++;
                            relevantBytes += file.Size;
                        }
                    }
                }

                if (hasIndexRelevantFiles)
                {
                    // Real Unity project folders: ignore non-asset noise (ProjectFileKind.Other)
                    // so adding/removing unrelated files never invalidates project index caches.
                    AppendText("manifest-v2-assets\0C|");
                    AppendInt64(relevantCount);
                    AppendText("|");
                    AppendInt64(relevantBytes);
                    AppendText("|");
                    AppendInt64(scanResult.UnityBundleCount);
                    AppendText("|");
                    AppendInt64(scanResult.SerializedFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.ResourceFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.EncryptedFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.ErrorCount);
                    AppendText("\0D|");
                    AppendText(scanResult.DecryptionContextDigest ?? string.Empty);
                    AppendText("\0");
                }
                else
                {
                    AppendText("manifest-v2\0C|");
                    AppendInt64(scanResult.TotalFiles);
                    AppendText("|");
                    AppendInt64(scanResult.TotalBytes);
                    AppendText("|");
                    AppendInt64(scanResult.UnityBundleCount);
                    AppendText("|");
                    AppendInt64(scanResult.SerializedFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.ResourceFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.EncryptedFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.OtherFileCount);
                    AppendText("|");
                    AppendInt64(scanResult.ErrorCount);
                    AppendText("\0D|");
                    AppendText(scanResult.DecryptionContextDigest ?? string.Empty);
                    AppendText("\0");
                }

                manifestEntries = new List<FolderManifestEntry>(
                    scanResult.Files.Count > 0
                        ? (hasIndexRelevantFiles ? relevantCount : scanResult.Files.Count)
                        : 0);

                if (scanResult.Files.Count > 0)
                {
                    var rootFull = string.IsNullOrWhiteSpace(scanResult.RootPath)
                        ? string.Empty
                        : TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(scanResult.RootPath));

                    var entries = new List<(string CanonicalKey, FolderManifestEntry Entry)>(
                        hasIndexRelevantFiles ? relevantCount : scanResult.Files.Count);
                    for (var i = 0; i < scanResult.Files.Count; i++)
                    {
                        var file = scanResult.Files[i];
                        if (hasIndexRelevantFiles && !IsIndexRelevantScanFile(file))
                        {
                            continue;
                        }

                        var canonicalKey = NormalizeRelativeManifestPath(rootFull, file.Path, caseSensitive);
                        var preservedRelPath = NormalizeRelativeManifestPath(rootFull, file.Path, caseSensitive: true);
                        var contentFingerprint = FolderContentFingerprinter.ComputeOrFallbackFingerprint(
                            file,
                            fingerprintMode,
                            requireExactMetadataMatch: fingerprintMode != ContentFingerprintMode.Full);

                        var manifestEntry = new FolderManifestEntry(
                            RelativePath: preservedRelPath,
                            FullPath: file.Path ?? string.Empty,
                            Size: file.Size,
                            LastWriteTimeUtcTicks: file.LastWriteTimeUtcTicks,
                            Kind: file.Kind,
                            ContentSampleHash: file.ContentSampleHash,
                            ContentFingerprint: contentFingerprint,
                            AppliedDecryptionProvider: file.AppliedDecryptionProvider ?? string.Empty);

                        entries.Add((canonicalKey, manifestEntry));
                    }

                    entries.Sort(static (a, b) =>
                    {
                        var cmp = string.CompareOrdinal(a.CanonicalKey, b.CanonicalKey);
                        if (cmp != 0) return cmp;
                        cmp = a.Entry.Size.CompareTo(b.Entry.Size);
                        if (cmp != 0) return cmp;
                        cmp = ((int)a.Entry.Kind).CompareTo((int)b.Entry.Kind);
                        if (cmp != 0) return cmp;
                        cmp = a.Entry.LastWriteTimeUtcTicks.CompareTo(b.Entry.LastWriteTimeUtcTicks);
                        if (cmp != 0) return cmp;
                        cmp = a.Entry.ContentSampleHash.CompareTo(b.Entry.ContentSampleHash);
                        if (cmp != 0) return cmp;
                        cmp = string.CompareOrdinal(a.Entry.ContentFingerprint, b.Entry.ContentFingerprint);
                        if (cmp != 0) return cmp;
                        return string.CompareOrdinal(a.Entry.AppliedDecryptionProvider, b.Entry.AppliedDecryptionProvider);
                    });

                    for (var i = 0; i < entries.Count; i++)
                    {
                        var (canonicalKey, e) = entries[i];
                        manifestEntries.Add(e);
                        AppendText("F|");
                        AppendText(canonicalKey);
                        AppendText("|");
                        AppendInt64(e.Size);
                        AppendText("|");
                        AppendInt64((int)e.Kind);
                        AppendText("|");
                        AppendInt64(e.LastWriteTimeUtcTicks);
                        AppendText("|");
                        AppendHexUInt64(e.ContentSampleHash);
                        AppendText("|");
                        AppendText(e.ContentFingerprint);
                        AppendText("|");
                        AppendText(e.AppliedDecryptionProvider);
                        AppendText("\0");
                    }
                }

                FlushUtf8();
                var hex = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (ContainsMultiplePlayers(scanResult, caseSensitive))
                    hex += PlayerScopedSignature;
                if (scanResult.EncryptedFileCount > 0)
                {
                    return $"v2:{hex}_e{scanResult.EncryptedFileCount}";
                }

                return $"v2:{hex}";
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(utf8Buf);
            }
        }

        internal static bool IsIndexRelevantScanFile(ScannedFileInfo? file)
        {
            if (file == null)
            {
                return false;
            }

            return file.Kind != ProjectFileKind.Other || IsSplitAssetFilePath(file.Path);
        }

        private static bool IsSplitAssetFilePath(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var splitIdx = path.LastIndexOf(".split", StringComparison.OrdinalIgnoreCase);
            if (splitIdx < 0 || splitIdx + 6 >= path.Length)
            {
                return false;
            }

            for (var i = splitIdx + 6; i < path.Length; i++)
            {
                var ch = path[i];
                if (ch < '0' || ch > '9')
                {
                    return false;
                }
            }

            return true;
        }

        internal static string NormalizeRelativeManifestPath(string rootFullPath, string? filePath, bool caseSensitive)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return string.Empty;
            }

            string relative;
            if (!string.IsNullOrWhiteSpace(rootFullPath))
            {
                // Fast path when filePath is already a canonical descendant of rootFullPath (standard ScanFolder output),
                // avoiding tens of thousands of Path.GetFullPath + Path.GetRelativePath allocations.
                var prefixComparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if (filePath.Length > rootFullPath.Length
                    && filePath.StartsWith(rootFullPath, prefixComparison)
                    && (filePath[rootFullPath.Length] == Path.DirectorySeparatorChar || filePath[rootFullPath.Length] == Path.AltDirectorySeparatorChar)
                    && filePath.IndexOf("..", rootFullPath.Length, StringComparison.Ordinal) < 0)
                {
                    relative = filePath.Substring(rootFullPath.Length + 1);
                }
                else
                {
                    try
                    {
                        relative = Path.GetRelativePath(rootFullPath, GetFullPathOrOriginal(filePath));
                    }
                    catch
                    {
                        relative = filePath;
                    }
                }
            }
            else
            {
                relative = filePath;
            }

            var normalized = relative.Contains('\\') ? relative.Replace('\\', '/') : relative;
            return caseSensitive ? normalized : normalized.ToUpperInvariant();
        }

        internal string GetDbPath(string folderPath)
        {
            var folderKey = GetFolderCacheKey(folderPath, _caseSensitivePaths);
            return Path.Combine(_cacheDir, $"project_index_{folderKey}.db");
        }

        internal string GetIdxPath(string folderPath)
        {
            return MmapProjectIndexSidecar.GetSidecarPath(GetDbPath(folderPath));
        }

        public void DeleteIndexCache(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            var dbPath = GetDbPath(folderPath);
            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(_cacheDir, dbPath, allowEqualRoot: false, _caseSensitivePaths))
            {
                RecordDiagnostic(
                    CacheFailureKind.BoundaryViolation,
                    "SqliteIndex",
                    dbPath,
                    "Refused to delete SQLite index cache outside configured cache directory.",
                    recoveredAutomatically: false);
                return;
            }

            var walPath = dbPath + "-wal";
            var shmPath = dbPath + "-shm";
            var journalPath = dbPath + "-journal";

            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    _initializedDbs.TryRemove(dbPath, out _);
                    var normalizedDbPath = NormalizeDbPath(dbPath);
                    _initializedDbs.TryRemove(normalizedDbPath, out _);
                    _verifiedDbStates.TryRemove(normalizedDbPath, out _);
                    DiscardPendingPreviewTouches(dbPath);
                    ClearOwnedWriteConnection(dbPath);
                    InvalidateReadConnectionPool(dbPath);
                    ClearConnectionPoolsForDb(dbPath);
                    InvalidateProjectIdCacheForDb(dbPath);
                    RemoveDatabaseWriteGeneration(dbPath);
                    UntrackOwnedDbPath(dbPath);
                    MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);

                    if (File.Exists(dbPath))
                    {
                        File.Delete(dbPath);
                    }
                    if (File.Exists(walPath))
                    {
                        File.Delete(walPath);
                    }
                    if (File.Exists(shmPath))
                    {
                        File.Delete(shmPath);
                    }
                    if (File.Exists(journalPath))
                    {
                        File.Delete(journalPath);
                    }
                }

                ForgetInitializedDatabase(dbPath);
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: dbPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to delete SQLite index cache files for {folderPath} ({dbPath}): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }

        internal static void ClearConnectionPoolsForDb(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalizedDbPath = NormalizeDbPath(dbPath);
            if (s_staticReadPools.TryRemove(normalizedDbPath, out var staticBucket))
            {
                InvalidateBucket(staticBucket);
            }

            var hadTrackedEntry = false;
            var capturedGeneration = 0L;
            lock (s_dbLifecycleLock)
            {
                if (s_pooledDbStates.TryGetValue(normalizedDbPath, out var state))
                {
                    hadTrackedEntry = true;
                    capturedGeneration = state.Generation;
                }
            }

            using (var writeConn = new SqliteConnection(BuildWriteConnectionString(normalizedDbPath, pooling: true)))
            {
                SqliteConnection.ClearPool(writeConn);
            }
            using (var rawDefaultConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = normalizedDbPath
            }.ToString()))
            {
                SqliteConnection.ClearPool(rawDefaultConn);
            }
            using (var defaultConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = normalizedDbPath,
                Pooling = true
            }.ToString()))
            {
                SqliteConnection.ClearPool(defaultConn);
            }
            using (var readConn = new SqliteConnection(BuildReadConnectionString(normalizedDbPath, pooling: true)))
            {
                SqliteConnection.ClearPool(readConn);
            }
            using (var rwConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = normalizedDbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = true
            }.ToString()))
            {
                SqliteConnection.ClearPool(rwConn);
            }

            if (hadTrackedEntry)
            {
                lock (s_dbLifecycleLock)
                {
                    if (s_pooledDbStates.TryGetValue(normalizedDbPath, out var state)
                        && state.Generation == capturedGeneration)
                    {
                        if (state.ActiveOpens == 0)
                        {
                            s_pooledDbStates.Remove(normalizedDbPath);
                        }
                        else
                        {
                            state.HasPooledConnection = false;
                            s_pooledDbStates[normalizedDbPath] = state;
                        }
                    }
                }
            }
        }

        internal static string GetFolderCacheKey(string folderPath)
        {
            return GetFolderCacheKey(folderPath, OperatingSystem.IsLinux());
        }

        internal static string GetFolderCacheKey(string folderPath, bool caseSensitive)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return string.Empty;
            }

            var normalized = NormalizeFolderPathKey(folderPath, caseSensitive);
            int maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(normalized.Length);
            byte[]? rented = null;
            Span<byte> utf8Buf = maxUtf8Bytes <= 512
                ? stackalloc byte[512]
                : (rented = ArrayPool<byte>.Shared.Rent(maxUtf8Bytes));
            try
            {
                int written = Encoding.UTF8.GetBytes(normalized.AsSpan(), utf8Buf);
                Span<byte> hashBytes = stackalloc byte[16];
                MD5.HashData(utf8Buf.Slice(0, written), hashBytes);
                return Convert.ToHexStringLower(hashBytes);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        internal static string TrimTrailingDirectorySeparatorsPreservingRoot(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length == 0 ? path.Substring(0, 1) : trimmed;
        }

        internal static string NormalizeFolderPathKey(string folderPath, bool caseSensitive)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return string.Empty;
            }

            var normalized = TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(folderPath));
            return caseSensitive ? normalized : normalized.ToUpperInvariant();
        }

        private static string GetFullPathOrOriginal(string path)
        {
            try
            {
                return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(path);
            }
            catch
            {
                return path;
            }
        }

        private string NormalizeProjectPathForCache(string folderPath)
        {
            return NormalizeFolderPathKey(folderPath, _caseSensitivePaths);
        }

        private string BuildProjectIdCacheKey(string dbPath, string folderPath, string signature)
        {
            var normalizedDb = NormalizeDbPathKey(dbPath);
            return $"{normalizedDb}\u001f{NormalizeProjectPathForCache(folderPath)}\u001f{signature}";
        }

        private string NormalizeDbPathKey(string dbPath)
        {
            var full = string.IsNullOrWhiteSpace(dbPath) ? string.Empty : NormalizeDbPath(dbPath);
            return _caseSensitivePaths ? full : full.ToUpperInvariant();
        }

        internal bool TryGetCachedProjectId(string folderPath, string signature, out long projectId)
        {
            var dbPath = GetDbPath(folderPath);
            return _projectIdCache.TryGetValue(BuildProjectIdCacheKey(dbPath, folderPath, signature), out projectId);
        }

        private void CacheProjectId(string dbPath, string folderPath, string signature, long projectId)
        {
            _projectIdCache[BuildProjectIdCacheKey(dbPath, folderPath, signature)] = projectId;
        }

        private void EvictProjectIdCacheEntry(string dbPath, string folderPath, string signature)
        {
            _projectIdCache.TryRemove(BuildProjectIdCacheKey(dbPath, folderPath, signature), out _);
        }

        private void InvalidateProjectIdCacheForDb(string dbPath)
        {
            var normalizedDb = NormalizeDbPathKey(dbPath);
            var prefix = normalizedDb + "\u001f";
            foreach (var key in _projectIdCache.Keys)
            {
                if (key.StartsWith(prefix, _pathComparison))
                {
                    _projectIdCache.TryRemove(key, out _);
                }
            }

            InvalidateSemanticStatusCacheForDb(dbPath);
        }

        private void InvalidateSemanticStatusCacheForDb(string dbPath)
        {
            var normalizedDb = NormalizeDbPathKey(dbPath);
            var prefix = normalizedDb + "\u001f";
            foreach (var key in _semanticStatusCache.Keys)
            {
                if (key.StartsWith(prefix, _pathComparison))
                {
                    _semanticStatusCache.TryRemove(key, out _);
                }
            }
        }

        private void TrackOwnedDbPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalized = NormalizeDbPath(dbPath);
            lock (s_dbLifecycleLock)
            {
                if (_ownedDbPaths.TryAdd(normalized, 0))
                {
                    s_dbActiveOwners.AddOrUpdate(normalized, 1, static (_, current) => current + 1);
                }
            }
        }

        private void UntrackOwnedDbPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalized = NormalizeDbPath(dbPath);
            lock (s_dbLifecycleLock)
            {
                if (_ownedDbPaths.TryRemove(normalized, out _)
                    && s_dbActiveOwners.TryGetValue(normalized, out var count))
                {
                    if (count <= 1)
                    {
                        s_dbActiveOwners.TryRemove(normalized, out _);
                        s_dbWriteGenerations.TryRemove(normalized, out _);
                    }
                    else
                    {
                        s_dbActiveOwners[normalized] = count - 1;
                    }
                }
            }
        }

        private void ReleaseAllOwnedDbPaths()
        {
            var ownedSnapshot = new List<string>(_ownedDbPaths.Keys);
            foreach (var normalized in ownedSnapshot)
            {
                UntrackOwnedDbPath(normalized);
            }
        }

        private static void RemoveDatabaseWriteGeneration(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalized = NormalizeDbPath(dbPath);
            lock (s_dbLifecycleLock)
            {
                s_dbWriteGenerations.TryRemove(normalized, out _);
            }
        }

        internal void NotifyDatabaseMutated(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalized = NormalizeDbPath(dbPath);
            lock (s_dbLifecycleLock)
            {
                var nextGeneration = s_dbWriteGenerations.AddOrUpdate(normalized, 1L, static (_, current) => current + 1L);
                _mutatedDbPaths[normalized] = nextGeneration;
            }

            InvalidateSemanticStatusCacheForDb(dbPath);
        }

        private static long GetDatabaseWriteGeneration(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return 0L;
            }

            var normalized = NormalizeDbPath(dbPath);
            return s_dbWriteGenerations.TryGetValue(normalized, out var gen) ? gen : 0L;
        }

        internal readonly struct CachedSemanticCacheStatus
        {
            public CachedSemanticCacheStatus(string indexingStatus, bool hasRelations, long writeGeneration)
            {
                IndexingStatus = indexingStatus ?? string.Empty;
                HasRelations = hasRelations;
                WriteGeneration = writeGeneration;
            }

            public string IndexingStatus { get; }
            public bool HasRelations { get; }
            public long WriteGeneration { get; }
        }

        private sealed class PendingLazySemanticWrite
        {
            public PendingLazySemanticWrite(string key, string folderPath, string signature, SemanticAssetRelations delta)
            {
                Key = key;
                FolderPath = folderPath;
                Signature = signature;
                Delta = delta;
            }

            public string Key { get; }
            public string FolderPath { get; }
            public string Signature { get; }
            public SemanticAssetRelations Delta { get; }
        }

        private sealed class PendingPreviewCacheWrite
        {
            public PendingPreviewCacheWrite(
                string key,
                string folderPath,
                string signature,
                string assetUniqueId,
                string previewKind,
                int algorithmVersion,
                string parameters,
                byte[]? payloadBytes,
                long payloadLength,
                string? spilledTempPath,
                string? externalFilePathFallback,
                string? payloadHash)
            {
                Key = key;
                FolderPath = folderPath;
                Signature = signature;
                AssetUniqueId = assetUniqueId;
                PreviewKind = previewKind;
                AlgorithmVersion = algorithmVersion;
                Parameters = parameters;
                PayloadBytes = payloadBytes;
                PayloadLength = payloadLength;
                SpilledTempPath = spilledTempPath;
                ExternalFilePathFallback = externalFilePathFallback;
                PayloadHash = payloadHash;
            }

            public string Key { get; }
            public string FolderPath { get; }
            public string Signature { get; }
            public string AssetUniqueId { get; }
            public string PreviewKind { get; }
            public int AlgorithmVersion { get; }
            public string Parameters { get; }
            public byte[]? PayloadBytes { get; }
            public long PayloadLength { get; }
            public string? SpilledTempPath { get; }
            public string? ExternalFilePathFallback { get; }
            public string? PayloadHash { get; }
        }

        private long? TryGetOrResolveProjectId(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            string dbPath,
            string folderPath,
            string signature,
            out bool fromCache)
        {
            var cacheKey = BuildProjectIdCacheKey(dbPath, folderPath, signature);
            if (_projectIdCache.TryGetValue(cacheKey, out var cachedId))
            {
                fromCache = true;
                return cachedId;
            }

            fromCache = false;
            var projectId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
            if (projectId.HasValue)
            {
                _projectIdCache[cacheKey] = projectId.Value;
            }

            return projectId;
        }

        private long? ReverifyProjectId(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            string dbPath,
            string folderPath,
            string signature)
        {
            var cacheKey = BuildProjectIdCacheKey(dbPath, folderPath, signature);
            var projectId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
            if (projectId.HasValue)
            {
                _projectIdCache[cacheKey] = projectId.Value;
            }
            else
            {
                _projectIdCache.TryRemove(cacheKey, out _);
            }

            return projectId;
        }

        private bool IsDatabaseVerifiedCurrent(string dbPath)
        {
            if (!IsDatabaseInitializedTracked(dbPath))
            {
                return false;
            }

            var normalized = NormalizeDbPath(dbPath);
            if (!_verifiedDbStates.TryGetValue(normalized, out var state))
            {
                return File.Exists(dbPath);
            }

            return state.SchemaVersion == SemanticSchemaVersion &&
                state.Identity != default && state.Identity == DatabaseFileIdentity.Read(normalized, requireData: true);
        }

        private bool IsPreviewCacheBlobColumnsVerified(string dbPath)
        {
            var normalized = NormalizeDbPath(dbPath);
            return _verifiedDbStates.TryGetValue(normalized, out var state) && state.HasPreviewBlobColumns;
        }

        private void MarkPreviewCacheBlobColumnsVerified(string dbPath)
        {
            var normalized = NormalizeDbPath(dbPath);
            _verifiedDbStates.AddOrUpdate(
                normalized,
                _ => new VerifiedDbState(SemanticSchemaVersion, DatabaseFileIdentity.Read(normalized), HasPreviewBlobColumns: true),
                static (_, existing) => existing with { HasPreviewBlobColumns = true });
        }

        private void RecordVerifiedDatabaseState(string dbPath, bool hasPreviewBlobColumns)
        {
            var normalized = NormalizeDbPath(dbPath);
            _verifiedDbStates[normalized] = new VerifiedDbState(
                SemanticSchemaVersion,
                DatabaseFileIdentity.Read(normalized),
                hasPreviewBlobColumns);
        }

        internal void EnsureInitialized(string folderPath)
        {
            EnsureInitializedByDbPath(GetDbPath(folderPath));
        }

        private void EnsureInitializedByDbPath(string dbPath)
        {
            lock (_initLock)
            {
                if (IsDatabaseVerifiedCurrent(dbPath))
                {
                    TrackOwnedDbPath(dbPath);
                    return;
                }
            }

            using (AcquireDbWriteLock(dbPath))
            {
                lock (_initLock)
                {
                    if (IsDatabaseVerifiedCurrent(dbPath))
                    {
                        TrackOwnedDbPath(dbPath);
                        return;
                    }
                }

                var initialized = InitializeDatabaseByPathLocked(dbPath, keepConnectionOpen: false, out _);
                UpdateInitializedDatabaseState(dbPath, initialized);
            }
        }

        private SqliteConnection EnsureInitializedAndOpenWriteConnectionLocked(string dbPath)
        {
            bool alreadyInitialized;
            lock (_initLock)
            {
                alreadyInitialized = IsDatabaseVerifiedCurrent(dbPath);
            }

            if (alreadyInitialized)
            {
                TrackOwnedDbPath(dbPath);
                return CreateConnectionByDbPath(dbPath);
            }

            var initialized = InitializeDatabaseByPathLocked(dbPath, keepConnectionOpen: true, out var reusableConn);
            UpdateInitializedDatabaseState(dbPath, initialized);
            if (reusableConn != null)
            {
                return reusableConn;
            }

            return CreateConnectionByDbPath(dbPath);
        }

        private void UpdateInitializedDatabaseState(string dbPath, bool initialized)
        {
            var normalized = NormalizeDbPath(dbPath);
            lock (_initLock)
            {
                if (initialized)
                {
                    _initializedDbs[normalized] = 0;
                    if (!string.Equals(normalized, dbPath, _pathComparison))
                    {
                        _initializedDbs[dbPath] = 0;
                    }
                }
                else
                {
                    _initializedDbs.TryRemove(dbPath, out _);
                    _initializedDbs.TryRemove(normalized, out _);
                    _verifiedDbStates.TryRemove(normalized, out _);
                }
            }

            if (initialized)
            {
                TrackOwnedDbPath(normalized);
            }
        }

        private IEnumerable<string> EnumerateCacheDatabasePaths()
        {
            if (!Directory.Exists(_cacheDir))
            {
                return Array.Empty<string>();
            }

            try
            {
                return Directory.GetFiles(_cacheDir, "project_index_*.db", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static string BuildWriteConnectionString(string dbPath, bool pooling = false)
        {
            return new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = pooling,
                DefaultTimeout = WriteBusyTimeoutSeconds
            }.ToString();
        }

        private static string BuildReadConnectionString(string dbPath, bool pooling = false)
        {
            return new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = pooling,
                DefaultTimeout = ReadBusyTimeoutSeconds
            }.ToString();
        }

        internal SqliteConnection CreateConnection(string folderPath)
        {
            var dbPath = GetDbPath(folderPath);
            TrackOwnedDbPath(dbPath);
            return CreateConnectionByDbPath(dbPath);
        }

        internal static SqliteConnection CreateConnectionByDbPath(string dbPath)
        {
            return CreateConnectionByDbPathCore(dbPath, initializePageSize: false, pooling: false);
        }

        internal static SqliteConnection CreateConnectionByDbPath(string dbPath, bool pooling)
        {
            return CreateConnectionByDbPathCore(dbPath, initializePageSize: false, pooling: pooling);
        }

        private static void BeginPooledOpen(string normalizedDbPath)
        {
            lock (s_dbLifecycleLock)
            {
                s_pooledDbStates.TryGetValue(normalizedDbPath, out var state);
                state.Generation = ++s_nextPooledDbGeneration;
                state.ActiveOpens++;
                s_pooledDbStates[normalizedDbPath] = state;
            }
        }

        private static void CompletePooledOpen(string normalizedDbPath, bool openSucceeded)
        {
            lock (s_dbLifecycleLock)
            {
                if (!s_pooledDbStates.TryGetValue(normalizedDbPath, out var state))
                {
                    if (openSucceeded)
                    {
                        s_pooledDbStates[normalizedDbPath] = new PooledDbTrackingState
                        {
                            Generation = ++s_nextPooledDbGeneration,
                            HasPooledConnection = true
                        };
                    }

                    return;
                }

                if (state.ActiveOpens > 0)
                {
                    state.ActiveOpens--;
                }

                if (openSucceeded)
                {
                    state.Generation = ++s_nextPooledDbGeneration;
                    state.HasPooledConnection = true;
                    s_pooledDbStates[normalizedDbPath] = state;
                }
                else if (state.ActiveOpens == 0 && !state.HasPooledConnection)
                {
                    s_pooledDbStates.Remove(normalizedDbPath);
                }
                else
                {
                    s_pooledDbStates[normalizedDbPath] = state;
                }
            }
        }

        private static SqliteConnection CreateConnectionByDbPathCore(string dbPath, bool initializePageSize, bool pooling)
        {
            string? pooledDbKey = null;
            if (pooling)
            {
                pooledDbKey = NormalizeDbPath(dbPath);
                BeginPooledOpen(pooledDbKey);
            }

            var openSucceeded = false;
            SqliteConnection? conn = null;
            try
            {
                conn = new SqliteConnection(BuildWriteConnectionString(pooledDbKey ?? dbPath, pooling));
                conn.DefaultTimeout = WriteBusyTimeoutSeconds;
                conn.Open();
                openSucceeded = true;
                using var pragma = conn.CreateCommand();
                pragma.CommandText = initializePageSize
                    ? $@"
                    PRAGMA page_size = {DefaultPageSizeBytes};
                    PRAGMA foreign_keys = ON;
                    PRAGMA busy_timeout = {WriteBusyTimeoutSeconds * 1000};
                    PRAGMA synchronous = NORMAL;
                    PRAGMA journal_size_limit = {WriteJournalSizeLimitBytes};
                    PRAGMA wal_autocheckpoint = {WriteWalAutoCheckpointPages};
                    PRAGMA temp_store = MEMORY;
                    PRAGMA cache_size = {ConnectionCacheSizeKiB};
                    PRAGMA mmap_size = {ConnectionMmapSizeBytes};"
                    : $@"
                    PRAGMA foreign_keys = ON;
                    PRAGMA busy_timeout = {WriteBusyTimeoutSeconds * 1000};
                    PRAGMA synchronous = NORMAL;
                    PRAGMA journal_size_limit = {WriteJournalSizeLimitBytes};
                    PRAGMA wal_autocheckpoint = {WriteWalAutoCheckpointPages};
                    PRAGMA temp_store = MEMORY;
                    PRAGMA cache_size = {ConnectionCacheSizeKiB};
                    PRAGMA mmap_size = {ConnectionMmapSizeBytes};";
                pragma.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                if (conn != null)
                {
                    DisposeQuietly(conn);
                }

                throw;
            }
            finally
            {
                if (pooledDbKey != null)
                {
                    CompletePooledOpen(pooledDbKey, openSucceeded);
                }
            }
        }

        internal SqliteConnection CreateReadConnection(string folderPath)
        {
            var dbPath = GetDbPath(folderPath);
            TrackOwnedDbPath(dbPath);
            return CreateReadConnectionByDbPath(dbPath);
        }

        internal static SqliteConnection CreateReadConnectionByDbPath(string dbPath)
        {
            return CreateReadConnectionCore(dbPath, pooling: false);
        }

        internal static SqliteConnection CreateReadConnectionByDbPath(string dbPath, bool pooling)
        {
            return CreateReadConnectionCore(dbPath, pooling);
        }

        private static SqliteConnection CreateReadConnectionCore(string dbPath, bool pooling)
        {
            string? pooledDbKey = null;
            if (pooling)
            {
                pooledDbKey = NormalizeDbPath(dbPath);
                BeginPooledOpen(pooledDbKey);
            }

            var openSucceeded = false;
            SqliteConnection? conn = null;
            try
            {
                conn = new SqliteConnection(BuildReadConnectionString(pooledDbKey ?? dbPath, pooling));
                conn.Open();
                openSucceeded = true;
                using var pragma = conn.CreateCommand();
                pragma.CommandText = $@"
                    PRAGMA query_only = ON;
                    PRAGMA busy_timeout = {ReadBusyTimeoutSeconds * 1000};
                    PRAGMA temp_store = MEMORY;
                    PRAGMA cache_size = {ConnectionCacheSizeKiB};
                    PRAGMA mmap_size = {ConnectionMmapSizeBytes};";
                pragma.ExecuteNonQuery();
                return conn;
            }
            catch
            {
                if (conn != null)
                {
                    DisposeQuietly(conn);
                }

                throw;
            }
            finally
            {
                if (pooledDbKey != null)
                {
                    CompletePooledOpen(pooledDbKey, openSucceeded);
                }
            }
        }

        private static string NormalizeDbPath(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
            }

            return GetFullPathOrOriginal(dbPath.Trim());
        }

        internal int GetIdleReadConnectionCount(string dbPath)
        {
            var normalizedDbPath = NormalizeDbPath(dbPath);
            return _readConnectionPools.TryGetValue(normalizedDbPath, out var bucket)
                ? Volatile.Read(ref bucket.IdleCount)
                : 0;
        }

        internal int GetTotalIdleReadConnectionCount()
        {
            var total = 0;
            foreach (var bucket in _readConnectionPools.Values)
            {
                total += Volatile.Read(ref bucket.IdleCount);
            }

            return total;
        }

        internal long GetReadPoolGeneration(string dbPath)
        {
            var normalizedDbPath = NormalizeDbPath(dbPath);
            return _readConnectionPools.TryGetValue(normalizedDbPath, out var bucket)
                ? Volatile.Read(ref bucket.Generation)
                : 0;
        }

        internal static SqliteConnection RentPooledReadConnection(string dbPath)
        {
            var normalizedDbPath = NormalizeDbPath(dbPath);
            var bucket = s_staticReadPools.GetOrAdd(normalizedDbPath, static _ => new ReadConnectionPoolBucket());
            while (true)
            {
                var generation = Volatile.Read(ref bucket.Generation);
                if (!bucket.IdleConnections.TryTake(out var idleConn))
                {
                    break;
                }

                Interlocked.Decrement(ref bucket.IdleCount);
                if (Volatile.Read(ref bucket.Generation) == generation && idleConn.State == ConnectionState.Open)
                {
                    return idleConn;
                }

                DisposeQuietly(idleConn);
            }

            return CreateReadConnectionCore(normalizedDbPath, pooling: false);
        }

        internal static void ReturnPooledReadConnection(string dbPath, SqliteConnection connection, bool healthy = true)
        {
            if (connection == null)
            {
                return;
            }

            if (!healthy || string.IsNullOrWhiteSpace(dbPath) || connection.State != ConnectionState.Open)
            {
                DisposeQuietly(connection);
                return;
            }

            var normalizedDbPath = NormalizeDbPath(dbPath);
            var bucket = s_staticReadPools.GetOrAdd(normalizedDbPath, static _ => new ReadConnectionPoolBucket());
            var generation = Volatile.Read(ref bucket.Generation);
            Interlocked.Increment(ref bucket.PendingReturns);
            try
            {
                if (connection.State != ConnectionState.Open
                    || Volatile.Read(ref bucket.Invalidated)
                    || Volatile.Read(ref bucket.Generation) != generation
                    || !s_staticReadPools.TryGetValue(normalizedDbPath, out var currentBucket)
                    || !ReferenceEquals(currentBucket, bucket)
                    || !TryReserveIdleSlot(bucket))
                {
                    DisposeQuietly(connection);
                    return;
                }

                bucket.IdleConnections.Add(connection);
                if (Volatile.Read(ref bucket.Invalidated)
                    || Volatile.Read(ref bucket.Generation) != generation
                    || !s_staticReadPools.TryGetValue(normalizedDbPath, out var postAddBucket)
                    || !ReferenceEquals(postAddBucket, bucket))
                {
                    DrainBucket(bucket);
                }
            }
            finally
            {
                Interlocked.Decrement(ref bucket.PendingReturns);
            }
        }

        internal PooledWriteConnectionLease RentWriteConnection(string dbPath)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var normalizedDbPath = NormalizeDbPath(dbPath);
            TrackOwnedDbPath(normalizedDbPath);
            var slot = _writeConnections.GetOrAdd(normalizedDbPath, static _ => new OwnedWriteConnectionSlot());

            SqliteConnection? staleToDispose = null;
            lock (slot.Sync)
            {
                if (!slot.CheckedOut && slot.Connection != null)
                {
                    var identityMatches = slot.Identity != default &&
                        slot.Identity == DatabaseFileIdentity.Read(normalizedDbPath);
                    if (slot.Connection.State == ConnectionState.Open && identityMatches)
                    {
                        slot.CheckedOut = true;
                        return new PooledWriteConnectionLease(this, slot, slot.Connection, slot.Generation, isOwnedSlot: true);
                    }

                    staleToDispose = slot.Connection;
                    slot.Connection = null;
                    slot.Identity = default;
                }
            }

            if (staleToDispose != null)
            {
                DisposeQuietly(staleToDispose);
            }

            var freshConn = CreateConnectionByDbPathCore(normalizedDbPath, initializePageSize: false, pooling: false);
            var identity = DatabaseFileIdentity.Read(normalizedDbPath);
            lock (slot.Sync)
            {
                if (!slot.CheckedOut && slot.Connection == null && Volatile.Read(ref _disposed) == 0)
                {
                    slot.Connection = freshConn;
                    slot.Identity = identity;
                    slot.CheckedOut = true;
                    return new PooledWriteConnectionLease(this, slot, freshConn, slot.Generation, isOwnedSlot: true);
                }
            }

            return new PooledWriteConnectionLease(this, slot, freshConn, generation: 0, isOwnedSlot: false);
        }

        private void ReturnWriteConnection(OwnedWriteConnectionSlot slot, SqliteConnection conn, long generation, bool isOwnedSlot, bool healthy)
        {
            if (!isOwnedSlot)
            {
                DisposeQuietly(conn);
                return;
            }

            var disposeConn = false;
            lock (slot.Sync)
            {
                slot.CheckedOut = false;
                if (!healthy
                    || Volatile.Read(ref _disposed) != 0
                    || conn.State != ConnectionState.Open
                    || slot.Generation != generation
                    || !ReferenceEquals(slot.Connection, conn))
                {
                    if (ReferenceEquals(slot.Connection, conn))
                    {
                        slot.Connection = null;
                        slot.Identity = default;
                    }

                    disposeConn = true;
                }
            }

            if (disposeConn)
            {
                DisposeQuietly(conn);
            }
        }

        internal void ClearOwnedWriteConnection(string? dbPath = null)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                foreach (var slot in _writeConnections.Values)
                {
                    slot.Dispose();
                }

                return;
            }

            var normalizedDbPath = NormalizeDbPath(dbPath);
            if (!_writeConnections.TryGetValue(normalizedDbPath, out var targetSlot))
            {
                return;
            }

            targetSlot.Dispose();
        }

        internal PooledReadConnectionLease RentReadConnection(string dbPath)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var normalizedDbPath = NormalizeDbPath(dbPath);
            TrackOwnedDbPath(normalizedDbPath);
            var bucket = _readConnectionPools.GetOrAdd(normalizedDbPath, static _ => new ReadConnectionPoolBucket());

            while (true)
            {
                var generation = Volatile.Read(ref bucket.Generation);
                if (!bucket.IdleConnections.TryTake(out var idleConn))
                {
                    break;
                }

                Interlocked.Decrement(ref bucket.IdleCount);

                if (Volatile.Read(ref _disposed) == 0
                    && Volatile.Read(ref bucket.Generation) == generation
                    && idleConn.State == ConnectionState.Open)
                {
                    Interlocked.Increment(ref _readPoolHits);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Sqlite);
                    return new PooledReadConnectionLease(this, bucket, idleConn, generation, isPoolHit: true);
                }

                DisposeQuietly(idleConn);
            }

            var openGeneration = Volatile.Read(ref bucket.Generation);
            // Disable Microsoft.Data.Sqlite pooling so our bucket owns deterministic handle disposal on Windows.
            var freshConn = CreateReadConnectionCore(normalizedDbPath, pooling: false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                DisposeQuietly(freshConn);
                throw new ObjectDisposedException(nameof(SQLiteProjectIndexCache));
            }

            Interlocked.Increment(ref _physicalReadConnectionsOpened);
            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Sqlite);
            return new PooledReadConnectionLease(this, bucket, freshConn, openGeneration, isPoolHit: false);
        }

        private void ReturnReadConnection(ReadConnectionPoolBucket bucket, SqliteConnection conn, long leaseGeneration, bool healthy)
        {
            Interlocked.Increment(ref bucket.PendingReturns);
            try
            {
                if (!healthy
                    || Volatile.Read(ref _disposed) != 0
                    || conn.State != ConnectionState.Open
                    || Volatile.Read(ref bucket.Generation) != leaseGeneration
                    || !TryReserveIdleSlot(bucket))
                {
                    DisposeQuietly(conn);
                    return;
                }

                bucket.IdleConnections.Add(conn);

                // Re-check after Add so a racing invalidation never leaves an idle handle in the bag.
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref bucket.Generation) != leaseGeneration)
                {
                    DrainBucket(bucket);
                }
            }
            finally
            {
                Interlocked.Decrement(ref bucket.PendingReturns);
            }
        }

        private static bool TryReserveIdleSlot(ReadConnectionPoolBucket bucket)
        {
            while (true)
            {
                var current = Volatile.Read(ref bucket.IdleCount);
                if (current >= MaxIdleReadConnectionsPerDatabase)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref bucket.IdleCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        private static void DrainBucket(ReadConnectionPoolBucket bucket)
        {
            while (bucket.IdleConnections.TryTake(out var conn))
            {
                Interlocked.Decrement(ref bucket.IdleCount);
                DisposeQuietly(conn);
            }
        }

        private static void InvalidateBucket(ReadConnectionPoolBucket bucket)
        {
            Volatile.Write(ref bucket.Invalidated, true);
            Interlocked.Increment(ref bucket.Generation);
            DrainBucket(bucket);

            var spin = new SpinWait();
            while (Volatile.Read(ref bucket.PendingReturns) > 0)
            {
                spin.SpinOnce(sleep1Threshold: 10);
            }

            DrainBucket(bucket);
        }

        private bool HasReadConnectionPoolBucket(string dbPath)
        {
            return _readConnectionPools.ContainsKey(NormalizeDbPath(dbPath));
        }

        private HashSet<string> CollectOwnedDbPathsSnapshot()
        {
            var result = new HashSet<string>(_pathComparer);
            foreach (var path in _ownedDbPaths.Keys)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result.Add(NormalizeDbPath(path));
                }
            }
            foreach (var path in _initializedDbs.Keys)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result.Add(NormalizeDbPath(path));
                }
            }
            foreach (var path in _readConnectionPools.Keys)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result.Add(NormalizeDbPath(path));
                }
            }
            foreach (var path in _mutatedDbPaths.Keys)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result.Add(NormalizeDbPath(path));
                }
            }
            foreach (var path in _writeConnections.Keys)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    result.Add(NormalizeDbPath(path));
                }
            }

            return result;
        }

        private static bool HasPooledConnectionsForDb(string normalizedDbPath)
        {
            lock (s_dbLifecycleLock)
            {
                return s_pooledDbStates.ContainsKey(normalizedDbPath);
            }
        }

        private void ClearPooledConnectionsIfTracked(string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var normalized = NormalizeDbPath(dbPath);
            if (!HasPooledConnectionsForDb(normalized))
            {
                return;
            }

            ClearConnectionPoolsForDb(normalized);
        }

        private static bool HasNonEmptyWalFile(string fullPath)
        {
            try
            {
                var walInfo = new FileInfo(fullPath + "-wal");
                return walInfo.Exists && walInfo.Length > 0;
            }
            catch
            {
                return true;
            }
        }

        private static bool ShouldCheckpointWalOnClose(string fullPath, bool isMutated)
        {
            _ = isMutated;
            if (HasNonEmptyWalFile(fullPath))
            {
                return true;
            }

            return File.Exists(fullPath + "-wal") || File.Exists(fullPath + "-shm");
        }

        private static (bool HasRow, int Busy, int LogFrames, int CheckpointedFrames) ExecuteWalCheckpointPragma(
            SqliteConnection conn,
            string mode,
            int busyTimeoutSeconds)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandTimeout = Math.Max(1, busyTimeoutSeconds);
            cmd.CommandText = $"PRAGMA wal_checkpoint({mode});";
            using var reader = cmd.ExecuteReader();
            var hasRow = reader.Read();
            var busy = hasRow && reader.FieldCount > 0 && !reader.IsDBNull(0) ? reader.GetInt32(0) : 0;
            var logFrames = hasRow && reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetInt32(1) : 0;
            var checkpointedFrames = hasRow && reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetInt32(2) : 0;
            return (hasRow, busy, logFrames, checkpointedFrames);
        }

        private void CheckpointWalAndClearOwnedPools(string dbPath, int busyTimeoutSeconds = 0)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                return;
            }

            var fullPath = NormalizeDbPath(dbPath);
            ClearOwnedWriteConnection(fullPath);
            var hasMutationEntry = _mutatedDbPaths.TryGetValue(fullPath, out var mutatedGeneration);
            var needsCheckpoint = ShouldCheckpointWalOnClose(fullPath, hasMutationEntry);
            var checkpointCleared = !needsCheckpoint;
            if (needsCheckpoint && File.Exists(fullPath))
            {
                try
                {
                    int effectiveBusyTimeoutMs = busyTimeoutSeconds > 0 ? checked(busyTimeoutSeconds * 1000) : 0;
                    var csb = new SqliteConnectionStringBuilder
                    {
                        DataSource = fullPath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false,
                        DefaultTimeout = Math.Max(1, busyTimeoutSeconds)
                    };
                    using var conn = new SqliteConnection(csb.ToString());
                    conn.Open();
                    using (var busyCmd = conn.CreateCommand())
                    {
                        busyCmd.CommandTimeout = Math.Max(1, busyTimeoutSeconds);
                        busyCmd.CommandText = $"PRAGMA busy_timeout = {effectiveBusyTimeoutMs};";
                        busyCmd.ExecuteNonQuery();
                    }

                    // Run non-blocking PASSIVE checkpoint first so concurrent readers (such as ProjectManagerWindow)
                    // are never stalled; only attempt TRUNCATE when no concurrent reader pins the WAL.
                    var (passiveOk, passiveBusy, passiveLog, passiveCheckpointed) = ExecuteWalCheckpointPragma(conn, "PASSIVE", busyTimeoutSeconds);
                    if (passiveOk && passiveBusy == 0)
                    {
                        var (truncateOk, truncateBusy, truncateLog, truncateCheckpointed) = ExecuteWalCheckpointPragma(conn, "TRUNCATE", busyTimeoutSeconds);
                        checkpointCleared = truncateOk
                            && truncateBusy == 0
                            && (truncateLog <= 0 || truncateCheckpointed >= truncateLog)
                            && !HasNonEmptyWalFile(fullPath);
                    }
                    else
                    {
                        checkpointCleared = passiveOk
                            && passiveBusy == 0
                            && (passiveLog <= 0 || passiveCheckpointed >= passiveLog)
                            && !HasNonEmptyWalFile(fullPath);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    checkpointCleared = false;
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: fullPath);
                    Logger.Warning(
                        $"[{classified.Code}] SQLite WAL checkpoint on close failed for {fullPath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            if (hasMutationEntry && checkpointCleared)
            {
                _mutatedDbPaths.TryRemove(new KeyValuePair<string, long>(fullPath, mutatedGeneration));
            }

            if (HasPooledConnectionsForDb(fullPath))
            {
                ClearConnectionPoolsForDb(fullPath);
            }
            else if (needsCheckpoint && File.Exists(fullPath))
            {
                try
                {
                    using var pooledConn = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = fullPath,
                        Pooling = true
                    }.ToString());
                    SqliteConnection.ClearPool(pooledConn);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: fullPath);
                    Logger.Warning(
                        $"[{classified.Code}] Failed to clear SQLite pool for {fullPath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }
        }

        private void CheckpointTrackedDbs(HashSet<string> trackedDbs)
        {
            if (trackedDbs.Count == 0)
            {
                return;
            }

            if (trackedDbs.Count > 1)
            {
                Parallel.ForEach(trackedDbs, dbPath => CheckpointWalAndClearOwnedPools(dbPath, busyTimeoutSeconds: 0));
                return;
            }

            foreach (var dbPath in trackedDbs)
            {
                CheckpointWalAndClearOwnedPools(dbPath, busyTimeoutSeconds: 0);
            }
        }

        private void StopAndDrainBackgroundWriter(bool discardPendingWrites = false)
        {
            Task? bgTask;
            bool callerHoldsWriteLock = t_heldWriteKeys is { Count: > 0 };

            if (discardPendingWrites)
            {
                Volatile.Write(ref _bgWriterDiscard, 1);
                Volatile.Write(ref _bgWriterDraining, 1);
                Interlocked.Exchange(ref _bgWriterStopped, 1);

                lock (_bgWriteLock)
                {
                    foreach (var pendingPreview in _pendingPreviewCacheWritesByKey.Values)
                    {
                        TryDeleteSpilledTempFile(pendingPreview.SpilledTempPath);
                    }
                    _pendingLazySemanticWrites.Clear();
                    _pendingLazySemanticWritesByKey.Clear();
                    _pendingPreviewCacheWrites.Clear();
                    _pendingPreviewCacheWritesByKey.Clear();
                    Interlocked.Exchange(ref _pendingLazySemanticWriteCount, 0);
                    Interlocked.Exchange(ref _pendingPreviewWriteCount, 0);
                    Interlocked.Exchange(ref _pendingPreviewQueuedBytes, 0L);
                    bgTask = _bgWriterTask;
                    try
                    {
                        _bgWriterCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
            else if (callerHoldsWriteLock)
            {
                Volatile.Write(ref _bgWriterDraining, 1);
                Interlocked.Exchange(ref _bgWriterStopped, 1);

                lock (_bgWriteLock)
                {
                    bgTask = _bgWriterTask;
                    try
                    {
                        _bgWriterCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
            else
            {
                Volatile.Write(ref _bgWriterDraining, 1);
                lock (_bgWriteLock)
                {
                    if (!_bgWriterActive
                        && (_pendingLazySemanticWrites.Count > 0 || _pendingPreviewCacheWrites.Count > 0))
                    {
                        EnsureBackgroundWriterRunningLocked();
                    }

                    bgTask = _bgWriterTask;
                }
            }

            if (bgTask != null)
            {
                try
                {
                    bgTask.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                }
                catch (AggregateException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else
            {
                bool shouldWaitIdleEvent;
                lock (_bgWriteLock)
                {
                    shouldWaitIdleEvent = !_bgWriterIdleEventDisposed;
                }

                if (shouldWaitIdleEvent)
                {
                    try
                    {
                        _bgWriterIdleEvent.Wait();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            Interlocked.Exchange(ref _bgWriterStopped, 1);
            if (!discardPendingWrites)
            {
                DrainQueuedBackgroundWritesOnCallingThread();
            }

            lock (_bgWriteLock)
            {
                try
                {
                    _bgWriterCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        internal void InvalidateReadConnectionPool(string? dbPath = null)
        {
            InvalidateReadConnectionPool(dbPath, clearAllProcessPools: false);
        }

        internal void InvalidateReadConnectionPool(string? dbPath, bool clearAllProcessPools)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                var ownedDbs = CollectOwnedDbPathsSnapshot();
                ClearOwnedWriteConnection(dbPath: null);
                foreach (var bucket in _readConnectionPools.Values)
                {
                    InvalidateBucket(bucket);
                }

                if (clearAllProcessPools)
                {
                    foreach (var key in s_staticReadPools.Keys)
                    {
                        if (s_staticReadPools.TryRemove(key, out var staticBucket))
                        {
                            InvalidateBucket(staticBucket);
                        }
                    }
                }
                else
                {
                    foreach (var ownedDb in ownedDbs)
                    {
                        if (s_staticReadPools.TryRemove(ownedDb, out var staticBucket))
                        {
                            InvalidateBucket(staticBucket);
                        }
                    }
                }

                foreach (var ownedDb in ownedDbs)
                {
                    ClearPooledConnectionsIfTracked(ownedDb);
                }

                if (clearAllProcessPools)
                {
                    SqliteConnection.ClearAllPools();
                }
            }
            else
            {
                var normalizedDbPath = NormalizeDbPath(dbPath);
                ClearOwnedWriteConnection(normalizedDbPath);
                if (_readConnectionPools.TryGetValue(normalizedDbPath, out var bucket))
                {
                    InvalidateBucket(bucket);
                }

                if (s_staticReadPools.TryRemove(normalizedDbPath, out var staticBucket))
                {
                    InvalidateBucket(staticBucket);
                }

                ClearPooledConnectionsIfTracked(normalizedDbPath);
            }
        }

        public void ReleaseReadConnections()
        {
            InvalidateReadConnectionPool(dbPath: null, clearAllProcessPools: false);
        }

        public void ReleaseReadConnections(bool clearAllProcessPools)
        {
            InvalidateReadConnectionPool(dbPath: null, clearAllProcessPools: clearAllProcessPools);
        }

        public void PrepareForShutdown()
        {
            PrepareForShutdown(clearAllProcessPools: false);
        }

        public void PrepareForShutdown(bool clearAllProcessPools)
        {
            lock (_shutdownDrainLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                lock (_previewTouchLock)
                {
                    Volatile.Write(ref _bgWriterDraining, 1);
                }

                StopPreviewTouchTimer();
                StopAndDrainBackgroundWriter(discardPendingWrites: false);
                FlushPendingPreviewTouches(targetDbPath: null, lockTimeout: Timeout.InfiniteTimeSpan, allowWhenDisposed: true);
                SweepOrphanedPreviewSpillFiles();
                var trackedDbs = CollectOwnedDbPathsSnapshot();

                ClearOwnedWriteConnection(dbPath: null);
                InvalidateReadConnectionPool(dbPath: null, clearAllProcessPools: false);
                CheckpointTrackedDbs(trackedDbs);

                if (clearAllProcessPools)
                {
                    SqliteConnection.ClearAllPools();
                }

                _writeConnections.Clear();
                _readConnectionPools.Clear();
                ClearInitializedDatabaseTracking();
                ReleaseAllOwnedDbPaths();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeInitiated, 1) != 0)
            {
                return;
            }

            lock (_shutdownDrainLock)
            {
                lock (_previewTouchLock)
                {
                    Volatile.Write(ref _bgWriterDraining, 1);
                }

                StopPreviewTouchTimer();
                StopAndDrainBackgroundWriter(discardPendingWrites: false);
                FlushPendingPreviewTouches(targetDbPath: null, lockTimeout: Timeout.InfiniteTimeSpan, allowWhenDisposed: true);
                Volatile.Write(ref _disposed, 1);
                SweepOrphanedPreviewSpillFiles();
                var trackedDbs = CollectOwnedDbPathsSnapshot();

                ClearOwnedWriteConnection(dbPath: null);
                _writeConnections.Clear();

                foreach (var bucket in _readConnectionPools.Values)
                {
                    InvalidateBucket(bucket);
                }
                _readConnectionPools.Clear();

                foreach (var dbPath in trackedDbs)
                {
                    if (s_staticReadPools.TryRemove(dbPath, out var staticBucket))
                    {
                        InvalidateBucket(staticBucket);
                    }

                    ClearPooledConnectionsIfTracked(dbPath);
                }

                CheckpointTrackedDbs(trackedDbs);

                ClearInitializedDatabaseTracking();
                ReleaseAllOwnedDbPaths();

                bool disposeEventNow = false;
                lock (_bgWriteLock)
                {
                    if (!_bgWriterIdleEventDisposed)
                    {
                        _bgWriterIdleEventDisposed = true;
                        disposeEventNow = true;
                    }
                }

                if (disposeEventNow)
                {
                    _bgWriterIdleEvent.Dispose();
                }

                try
                {
                    _bgWriterCts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            GC.SuppressFinalize(this);
        }

        internal bool WaitForBackgroundWritesIdle(TimeSpan timeout)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
            {
                return true;
            }

            try
            {
                return _bgWriterIdleEvent.Wait(timeout);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _bgWriterStopped) != 0)
            {
                return true;
            }
        }

        private static void DisposeQuietly(SqliteConnection conn)
        {
            try
            {
                conn.Dispose();
            }
            catch
            {
            }
        }

        private readonly record struct VerifiedDbState(
            int SchemaVersion,
            DatabaseFileIdentity Identity,
            bool HasPreviewBlobColumns);

        internal sealed class OwnedWriteConnectionSlot : IDisposable
        {
            public readonly object Sync = new();
            public SqliteConnection? Connection;
            public long Generation;
            public DatabaseFileIdentity Identity;
            public bool CheckedOut;

            public void Dispose()
            {
                SqliteConnection? toDispose = null;
                lock (Sync)
                {
                    Generation++;
                    if (!CheckedOut && Connection != null)
                    {
                        toDispose = Connection;
                        Connection = null;
                        Identity = default;
                    }
                }

                if (toDispose != null)
                {
                    DisposeQuietly(toDispose);
                }
            }
        }

        internal struct PooledWriteConnectionLease : IDisposable
        {
            private SQLiteProjectIndexCache? _owner;
            private OwnedWriteConnectionSlot? _slot;
            private SqliteConnection? _connection;
            private readonly long _generation;
            private readonly bool _isOwnedSlot;
            private bool _healthy;

            internal PooledWriteConnectionLease(
                SQLiteProjectIndexCache owner,
                OwnedWriteConnectionSlot slot,
                SqliteConnection connection,
                long generation,
                bool isOwnedSlot)
            {
                _owner = owner;
                _slot = slot;
                _connection = connection;
                _generation = generation;
                _isOwnedSlot = isOwnedSlot;
                _healthy = true;
            }

            public SqliteConnection Connection =>
                _connection ?? throw new ObjectDisposedException(nameof(PooledWriteConnectionLease));

            public void MarkUnhealthy()
            {
                _healthy = false;
            }

            public void Dispose()
            {
                var conn = _connection;
                var owner = _owner;
                var slot = _slot;
                if (conn == null || owner == null || slot == null)
                {
                    return;
                }

                _connection = null;
                _owner = null;
                _slot = null;
                owner.ReturnWriteConnection(slot, conn, _generation, _isOwnedSlot, _healthy);
            }
        }

        internal sealed class ReadConnectionPoolBucket
        {
            public readonly ConcurrentBag<SqliteConnection> IdleConnections = new();
            public int IdleCount;
            public long Generation;
            public int PendingReturns;
            public bool Invalidated;
        }

        internal struct PooledReadConnectionLease : IDisposable
        {
            private SQLiteProjectIndexCache? _owner;
            private ReadConnectionPoolBucket? _bucket;
            private SqliteConnection? _connection;
            private readonly long _generation;
            private bool _healthy;

            internal PooledReadConnectionLease(
                SQLiteProjectIndexCache owner,
                ReadConnectionPoolBucket bucket,
                SqliteConnection connection,
                long generation,
                bool isPoolHit)
            {
                _owner = owner;
                _bucket = bucket;
                _connection = connection;
                _generation = generation;
                _healthy = true;
                IsPoolHit = isPoolHit;
            }

            public SqliteConnection Connection =>
                _connection ?? throw new ObjectDisposedException(nameof(PooledReadConnectionLease));

            public bool IsPoolHit { get; }
            public long Generation => _generation;

            public void MarkUnhealthy()
            {
                _healthy = false;
            }

            public void Dispose()
            {
                var conn = _connection;
                var owner = _owner;
                var bucket = _bucket;
                if (conn == null || owner == null || bucket == null)
                {
                    return;
                }

                _connection = null;
                _owner = null;
                _bucket = null;
                owner.ReturnReadConnection(bucket, conn, _generation, _healthy);
            }
        }

        private bool InitializeDatabaseByPathLocked(string dbPath, bool keepConnectionOpen, out SqliteConnection? openConnection)
        {
            openConnection = null;
            ClearNonNormalizedSourceNameCache(dbPath);
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    SqliteConnection? conn = null;
                    try
                    {
                        if (HasReadConnectionPoolBucket(dbPath))
                        {
                            InvalidateReadConnectionPool(dbPath);
                        }

                        if (File.Exists(dbPath) && !HasValidSqliteHeader(dbPath))
                        {
                            RecoverCorruptDatabaseLocked(dbPath, "SQLite database header is truncated or invalid.", cause: null);
                        }

                        var dbDirectory = Path.GetDirectoryName(dbPath);
                        if (!string.IsNullOrWhiteSpace(dbDirectory))
                        {
                            Directory.CreateDirectory(dbDirectory);
                        }

                        var isNewOrEmptyDb = !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0;
                        conn = CreateConnectionByDbPathCore(dbPath, initializePageSize: isNewOrEmptyDb, pooling: false);

                        var migrationResult = MigrateAndEnsureSchemaAtomically(
                            dbPath,
                            _cacheDir,
                            _caseSensitivePaths,
                            isNewOrEmptyDb ? DefaultPageSizeBytes : 0,
                            WriteBusyTimeoutSeconds,
                            existingConnection: conn);

                        if (migrationResult.Outcome is SqliteMigrationOutcome.Migrated
                            or SqliteMigrationOutcome.RebuiltLegacy
                            or SqliteMigrationOutcome.RebuiltFromFutureVersion)
                        {
                            InvalidateProjectIdCacheForDb(dbPath);
                            NotifyDatabaseMutated(dbPath);
                            InvalidateReadConnectionPool(dbPath);
                            MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);
                        }

                        if (migrationResult.Outcome != SqliteMigrationOutcome.InitializedFresh)
                        {
                            EnsureV16SourceFilesColumns(conn, transaction: null);
                            EnsureV16SceneTablesAndIndexes(conn, transaction: null);
                            EnsureIndexingCheckpointTables(conn, transaction: null);
                            EnsurePreviewCacheSchemaUpgrades(conn, transaction: null);
                            EnsureReferenceLookupIndexes(conn, tx: null);
                            EnsureV16SemanticAdditiveIndexes(conn, transaction: null);
                        }

                        RecordVerifiedDatabaseState(dbPath, hasPreviewBlobColumns: true);

                        if (keepConnectionOpen)
                        {
                            openConnection = conn;
                            conn = null;
                        }
                        else if (migrationResult.Outcome != SqliteMigrationOutcome.InitializedFresh)
                        {
                            TryOptimizeDatabase(conn, "database initialization");
                        }

                        return true;
                    }
                    catch (SqliteException ex) when (IsSqliteCorruptionException(ex) && attempt == 0)
                    {
                        if (conn != null)
                        {
                            DisposeQuietly(conn);
                            conn = null;
                        }

                        RecoverCorruptDatabaseLocked(
                            dbPath,
                            $"SQLite database corruption detected during initialization (code {ex.SqliteErrorCode}): {ex.Message}",
                            ex);
                    }
                    catch (SqliteAtomicMigrationException migrationEx) when (migrationEx.InnerException is SqliteException sqliteEx && IsSqliteCorruptionException(sqliteEx) && attempt == 0)
                    {
                        if (conn != null)
                        {
                            DisposeQuietly(conn);
                            conn = null;
                        }

                        RecoverCorruptDatabaseLocked(
                            dbPath,
                            $"SQLite database corruption detected during schema migration (code {sqliteEx.SqliteErrorCode}): {sqliteEx.Message}",
                            sqliteEx);
                    }
                    finally
                    {
                        if (conn != null)
                        {
                            DisposeQuietly(conn);
                        }
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: dbPath);
                Logger.Error(
                    $"[{classified.Code}] Failed to initialize SQLite database cache at {dbPath}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}",
                    ex);
                return false;
            }
        }

        internal static void TryOptimizeDatabase(SqliteConnection conn, string context = "database")
        {
            if (conn == null || conn.State != ConnectionState.Open)
            {
                return;
            }

            try
            {
                using (var roCmd = conn.CreateCommand())
                {
                    roCmd.CommandText = "PRAGMA query_only;";
                    var queryOnly = Convert.ToInt64(roCmd.ExecuteScalar() ?? 0L);
                    if (queryOnly != 0)
                    {
                        return;
                    }
                }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA optimize=0x10002;";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Warning($"SQLite PRAGMA optimize for {context} skipped: {ex.Message}");
            }
        }

        private static void SetSynchronousMode(SqliteConnection conn, string mode)
        {
            if (conn.State != ConnectionState.Open)
            {
                return;
            }

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA synchronous = {mode};";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to set SQLite PRAGMA synchronous = {mode}: {ex.Message}");
            }
        }

        private static void SetForeignKeysMode(SqliteConnection conn, bool enabled)
        {
            if (conn.State != ConnectionState.Open)
            {
                return;
            }

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = enabled ? "PRAGMA foreign_keys = ON;" : "PRAGMA foreign_keys = OFF;";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to set SQLite PRAGMA foreign_keys = {(enabled ? "ON" : "OFF")}: {ex.Message}");
            }
        }

        private static void TryAnalyzeDatabase(SqliteConnection conn, string context)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "ANALYZE;";
                cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Logger.Warning($"SQLite ANALYZE for {context} failed: {ex.Message}");
            }
        }

        private static bool IsDatabaseBusy(SqliteException ex)
        {
            return ex.SqliteErrorCode == 5 || ex.SqliteErrorCode == 6;
        }

        private void TryCheckpointWalTruncateOrPassive(SqliteConnection conn, string dbPath, string context)
        {
            var normalizedDbPath = NormalizeDbPath(dbPath);
            var generationBeforeCheckpoint = GetDatabaseWriteGeneration(normalizedDbPath);
            var busyTimeoutReset = false;
            var fallbackToPassive = false;
            try
            {
                // Avoid stalling the write lock behind concurrent readers; fall back to PASSIVE immediately when busy.
                using (var timeoutCmd = conn.CreateCommand())
                {
                    timeoutCmd.CommandText = "PRAGMA busy_timeout = 0;";
                    timeoutCmd.ExecuteNonQuery();
                    busyTimeoutReset = true;
                }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = cmd.ExecuteReader();
                var hasRow = reader.Read();
                var busy = hasRow && reader.FieldCount > 0 && !reader.IsDBNull(0) ? reader.GetInt32(0) : 0;
                var logFrames = hasRow && reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetInt32(1) : 0;
                var checkpointedFrames = hasRow && reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetInt32(2) : 0;

                if (hasRow
                    && busy == 0
                    && (logFrames <= 0 || checkpointedFrames >= logFrames)
                    && !HasNonEmptyWalFile(normalizedDbPath))
                {
                    _mutatedDbPaths.TryRemove(new KeyValuePair<string, long>(normalizedDbPath, generationBeforeCheckpoint));
                }
                else
                {
                    fallbackToPassive = true;
                }
            }
            catch (SqliteException ex) when (IsDatabaseBusy(ex))
            {
                fallbackToPassive = true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"SQLite WAL truncate checkpoint for {context} failed: {ex.Message}");
            }
            finally
            {
                if (busyTimeoutReset && conn.State == ConnectionState.Open)
                {
                    try
                    {
                        using var restoreCmd = conn.CreateCommand();
                        restoreCmd.CommandText = $"PRAGMA busy_timeout = {WriteBusyTimeoutSeconds * 1000};";
                        restoreCmd.ExecuteNonQuery();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: normalizedDbPath);
                        Logger.Warning(
                            $"[{classified.Code}] Failed to restore SQLite busy_timeout for {context}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                    }
                }
            }

            if (fallbackToPassive)
            {
                TryCheckpointWal(conn, context);
            }
        }

        private static void TryCheckpointWal(SqliteConnection conn, string context)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                // PASSIVE does not wait for active readers. TRUNCATE can hold the
                // only writer for the full busy timeout while previews are reading.
                cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var busy = reader.FieldCount > 0 && !reader.IsDBNull(0) ? reader.GetInt32(0) : 0;
                    var logFrames = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetInt32(1) : 0;
                    var checkpointedFrames = reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetInt32(2) : 0;
                    if (busy != 0)
                    {
                        Logger.Warning($"SQLite WAL checkpoint for {context} could not finish now: {checkpointedFrames:N0}/{logFrames:N0} frames checkpointed, busy={busy}.");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"SQLite WAL checkpoint for {context} failed: {ex.Message}");
            }
        }

        private static long? FindProjectId(SqliteConnection conn, SqliteTransaction? transaction, string folderPath, string signature)
        {
            return FindProjectId(conn, transaction, folderPath, signature, OperatingSystem.IsLinux());
        }

        private static long? FindProjectId(SqliteConnection conn, SqliteTransaction? transaction, string folderPath, string signature, bool caseSensitivePaths)
        {
            var folderPathKey = NormalizeFolderPathKey(folderPath, caseSensitivePaths);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT Id FROM Projects
                WHERE FolderPathKey = @folderPathKey
                  AND SignatureHash = @signature
                ORDER BY LastIndexed DESC, Id DESC
                LIMIT 1";
            cmd.Parameters.AddWithValue("@folderPathKey", folderPathKey);
            cmd.Parameters.AddWithValue("@signature", signature);
            var id = cmd.ExecuteScalar();
            return id == null ? null : Convert.ToInt64(id);
        }

        private static long? FindLatestProjectId(SqliteConnection conn, SqliteTransaction? transaction, string folderPath)
        {
            return FindLatestProjectId(conn, transaction, folderPath, OperatingSystem.IsLinux());
        }

        private static long? FindLatestProjectId(SqliteConnection conn, SqliteTransaction? transaction, string folderPath, bool caseSensitivePaths)
        {
            var folderPathKey = NormalizeFolderPathKey(folderPath, caseSensitivePaths);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT Id
                FROM Projects
                WHERE FolderPathKey = @folderPathKey
                ORDER BY LastIndexed DESC, Id DESC
                LIMIT 1";
            cmd.Parameters.AddWithValue("@folderPathKey", folderPathKey);
            var id = cmd.ExecuteScalar();
            return id == null ? null : Convert.ToInt64(id);
        }

        internal void ExecuteProjectReadQuery(
            string folderPath,
            string signature,
            string errorContext,
            Action<SqliteConnection, SqliteTransaction, long> query)
        {
            var dbPath = GetDbPath(folderPath);
            if (!IsDatabaseInitializedTracked(dbPath))
            {
                EnsureInitializedByDbPath(dbPath);
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
                SqliteException? recoveryCause = null;
                var inspectedInnerError = false;
                try
                {
                    using var lease = RentReadConnection(dbPath);
                    var conn = lease.Connection;
                    try
                    {
                        using var transaction = conn.BeginTransaction(deferred: true);
                        var projectId = TryGetOrResolveProjectId(conn, transaction, dbPath, folderPath, signature, out _);
                        if (projectId == null)
                        {
                            return;
                        }

                        query(conn, transaction, projectId.Value);
                        return;
                    }
                    catch (SqliteException ex)
                    {
                        lease.MarkUnhealthy();
                        inspectedInnerError = true;
                        if (attempt == 0 && ShouldRecoverDatabaseAfterReadError(dbPath, conn, ex))
                        {
                            recoveryCause = ex;
                        }
                        else
                        {
                            throw;
                        }
                    }
                    catch
                    {
                        lease.MarkUnhealthy();
                        throw;
                    }
                }
                catch (SqliteException ex) when (attempt == 0 && !inspectedInnerError && IsRecoverableReadOpenException(dbPath, ex))
                {
                    recoveryCause = ex;
                }
                catch (Exception ex)
                {
                    EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                    Logger.Warning($"Failed to load {errorContext} from SQLite: {ex.Message}");
                    return;
                }

                if (recoveryCause != null)
                {
                    RecoverDatabaseForReadRetry(dbPath, errorContext, recoveryCause);
                }
            }
        }

        private static bool IsRecoverableReadOpenException(string dbPath, SqliteException ex)
        {
            return ex.SqliteErrorCode == SqliteErrorCantOpen
                || ex.SqliteErrorCode == SqliteErrorNotADb
                || IsSqliteCorruptionException(ex)
                || !File.Exists(dbPath);
        }

        private static bool ShouldRecoverDatabaseAfterReadError(string dbPath, SqliteConnection conn, SqliteException ex)
        {
            if (ex.SqliteErrorCode == SqliteErrorCantOpen
                || ex.SqliteErrorCode == SqliteErrorNotADb
                || IsSqliteCorruptionException(ex)
                || !File.Exists(dbPath)
                || !HasValidSqliteHeader(dbPath))
            {
                return true;
            }

            if (ex.SqliteErrorCode == SqliteErrorGeneric
                && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
            {
                return !HasCoreSchemaTables(conn);
            }

            return false;
        }

        private static bool HasCoreSchemaTables(SqliteConnection conn)
        {
            if (conn == null || conn.State != ConnectionState.Open)
            {
                return false;
            }

            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('CacheSchema', 'Projects');";
                return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) == 2L;
            }
            catch
            {
                return false;
            }
        }

        private void RecoverDatabaseForReadRetry(string dbPath, string errorContext, SqliteException cause)
        {
            ForgetInitializedDatabase(dbPath);
            InvalidateReadConnectionPool(dbPath);
            InvalidateProjectIdCacheForDb(dbPath);

            if (IsSqliteCorruptionException(cause) || (File.Exists(dbPath) && !HasValidSqliteHeader(dbPath)))
            {
                TryRecoverCorruptDatabase(
                    dbPath,
                    $"SQLite database corruption detected while loading {errorContext} (code {cause.SqliteErrorCode}): {cause.Message}",
                    cause);
            }

            EnsureInitializedByDbPath(dbPath);
        }

        private static DateTime? ReadNullableDateTime(SqliteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
            {
                return null;
            }

            return DateTime.TryParse(reader.GetString(ordinal), out var value)
                ? value
                : null;
        }

        private sealed class ThrottledProgressReporter
        {
            private readonly Action<int, int, string>? _progress;
            private readonly int _minWorkDelta;
            private int _lastReportedWork = -1;
            private long _lastReportedTicks;

            public ThrottledProgressReporter(int totalWork, Action<int, int, string>? progress)
            {
                TotalWork = Math.Max(1, totalWork);
                _progress = progress;
                _minWorkDelta = Math.Max(1, TotalWork / 100000);
            }

            public int TotalWork { get; }
            public int ProcessedWork { get; private set; }
            public string CurrentStage { get; private set; } = string.Empty;

            public void Report(string stage, bool force = false)
            {
                if (_progress == null)
                {
                    return;
                }

                var nowTicks = Stopwatch.GetTimestamp();
                var elapsedMs = _lastReportedTicks == 0
                    ? double.MaxValue
                    : (nowTicks - _lastReportedTicks) * 1000.0 / Stopwatch.Frequency;

                if (!force && ProcessedWork < TotalWork && ProcessedWork - _lastReportedWork < _minWorkDelta && elapsedMs < 100)
                {
                    return;
                }

                _lastReportedWork = ProcessedWork;
                _lastReportedTicks = nowTicks;
                _progress(Math.Clamp(ProcessedWork, 0, TotalWork), TotalWork, stage);
            }

            public void Advance(string stage)
            {
                ProcessedWork++;
                CurrentStage = stage;
                Report(stage);
            }

            public void Skip(int amount, string stage)
            {
                ProcessedWork += amount;
                CurrentStage = stage;
                Report(stage, force: true);
            }

            public void MarkCompleted(string stage)
            {
                ProcessedWork = TotalWork;
                CurrentStage = stage;
            }
        }
    }
}
