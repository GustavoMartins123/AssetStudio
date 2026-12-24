#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public enum CacheArtifactKind
    {
        Index = 0,
        Metadata = 1,
        Preview = 2,
        Intermediate = 3
    }

    public sealed record CacheKeyVersion
    {
        public int IndexSchemaVersion { get; }
        public string DecoderVersion { get; }
        public int FormatRevision { get; }

        public CacheKeyVersion(
            int indexSchemaVersion = SQLiteProjectIndexCache.SemanticSchemaVersion,
            string decoderVersion = "1.0",
            int formatRevision = 1)
        {
            if (indexSchemaVersion <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(indexSchemaVersion), indexSchemaVersion, "Index schema version must be positive.");
            }
            if (string.IsNullOrWhiteSpace(decoderVersion))
            {
                throw new ArgumentException("Decoder version must not be empty.", nameof(decoderVersion));
            }
            if (formatRevision <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(formatRevision), formatRevision, "Format revision must be positive.");
            }

            IndexSchemaVersion = indexSchemaVersion;
            DecoderVersion = decoderVersion.Trim();
            FormatRevision = formatRevision;
        }

        public static CacheKeyVersion Default { get; } = new();
    }

    public sealed record CompositeCacheKey(
        string FileIdentity,
        string ContentFingerprint,
        CacheKeyVersion Version,
        CacheArtifactKind ArtifactKind,
        string ArtifactQualifier,
        string CanonicalKey,
        string Digest);

    public sealed record TrackedProjectFileState(
        string RelativePath,
        string FullPath,
        long FileSize,
        long LastWriteUtcTicks,
        string ContentSha256,
        ulong ContentSampleHash,
        ProjectFileKind FileKind)
    {
        internal string EffectiveContentKey => !string.IsNullOrEmpty(ContentSha256)
            ? "sha256:" + ContentSha256
            : ContentSampleHash != 0
                ? $"sample:{ContentSampleHash:x16}"
                : string.Empty;
    }

    public sealed record MovedProjectFile(
        string PreviousRelativePath,
        string CurrentRelativePath,
        long FileSize,
        string ContentSha256);

    public sealed record DuplicateFileGroup(
        string ContentFingerprint,
        long FileSize,
        IReadOnlyList<string> RelativePaths);

    public sealed class IncrementalFilePlan
    {
        public string PreviousRootPath { get; init; } = string.Empty;
        public string CurrentRootPath { get; init; } = string.Empty;
        public bool ProjectRelocated { get; init; }
        public IReadOnlyList<TrackedProjectFileState> UnchangedFiles { get; init; } = Array.Empty<TrackedProjectFileState>();
        public IReadOnlyList<TrackedProjectFileState> AddedFiles { get; init; } = Array.Empty<TrackedProjectFileState>();
        public IReadOnlyList<TrackedProjectFileState> ModifiedFiles { get; init; } = Array.Empty<TrackedProjectFileState>();
        public IReadOnlyList<TrackedProjectFileState> RemovedFiles { get; init; } = Array.Empty<TrackedProjectFileState>();
        public IReadOnlyList<MovedProjectFile> MovedFiles { get; init; } = Array.Empty<MovedProjectFile>();
        public IReadOnlyList<DuplicateFileGroup> DuplicateGroups { get; init; } = Array.Empty<DuplicateFileGroup>();
        public IReadOnlyList<TrackedProjectFileState> FilesRequiringReindex { get; init; } = Array.Empty<TrackedProjectFileState>();

        public int UntouchedFilesSkippedCount => UnchangedFiles.Count;
        public bool RequiresAnyWork => AddedFiles.Count > 0 || ModifiedFiles.Count > 0 || RemovedFiles.Count > 0 || MovedFiles.Count > 0;
    }

    public sealed record CachedArtifactEntry(
        string SourceRelativePath,
        CacheArtifactKind ArtifactKind,
        string ArtifactQualifier,
        string CompositeKeyDigest,
        int SchemaVersion,
        string DecoderVersion,
        string ContentFingerprint,
        string PayloadPath,
        byte[]? PayloadBlob,
        long ByteSize,
        string CreatedUtc,
        string LastAccessedUtc);

    public sealed record SelectiveInvalidationResult(
        int RemovedArtifactEntries,
        int RemappedMovedEntries,
        int RemovedPreviewEntries,
        int RetainedArtifactEntries,
        int DeletedExternalFiles);

    public sealed record CacheSchemaMigrationStep(
        int FromVersion,
        int ToVersion,
        string Description,
        Action<SqliteConnection, SqliteTransaction> Migrate);

    public sealed record CacheMigrationResult(
        bool Migrated,
        int InitialVersion,
        int FinalVersion,
        int AppliedStepCount,
        bool RolledBackOnError,
        string? ErrorMessage = null);

    public sealed record DatabaseIntegrityRecoveryResult(
        string DatabasePath,
        bool WasHealthy,
        bool WasRecovered,
        bool IntegrityCheckPassed,
        bool SchemaConsistent,
        string IntegrityCheckDetail,
        string? FailureReason,
        IReadOnlyList<string> QuarantinedFiles,
        bool RebuiltSuccessfully);

    public sealed class CacheDiskBudgetPolicy
    {
        public const long DefaultMaxDiskCacheBytes = 2L * 1024 * 1024 * 1024;
        public static readonly TimeSpan DefaultMaxRetentionAge = TimeSpan.FromDays(30);
        public const double DefaultHighWaterRatio = 0.85;

        private readonly long _maxDiskCacheBytes = DefaultMaxDiskCacheBytes;
        private readonly TimeSpan? _maxRetentionAge = DefaultMaxRetentionAge;
        private readonly double _highWaterRatio = DefaultHighWaterRatio;

        public long MaxDiskCacheBytes
        {
            get => _maxDiskCacheBytes;
            init
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(MaxDiskCacheBytes), value, "Max disk cache bytes must be non-negative.");
                }
                _maxDiskCacheBytes = value;
            }
        }

        public TimeSpan? MaxRetentionAge
        {
            get => _maxRetentionAge;
            init
            {
                if (value.HasValue && value.Value <= TimeSpan.Zero)
                {
                    throw new ArgumentOutOfRangeException(nameof(MaxRetentionAge), value, "Max retention age must be positive.");
                }
                _maxRetentionAge = value;
            }
        }

        public double HighWaterRatio
        {
            get => _highWaterRatio;
            init
            {
                if (double.IsNaN(value) || value <= 0.0 || value > 1.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(HighWaterRatio), value, "High water ratio must be in (0, 1].");
                }
                _highWaterRatio = value;
            }
        }

        public bool RunVacuumOnReclaim { get; init; } = true;
        public Func<DateTime>? UtcNowProvider { get; init; }
    }

    public sealed record DiskBudgetCleanupResult(
        long BytesBefore,
        long BytesAfter,
        long ReclaimedBytes,
        int ExpiredPreviewEntriesRemoved,
        int ExpiredArtifactEntriesRemoved,
        int LruPreviewEntriesRemoved,
        int LruArtifactEntriesRemoved,
        int RemovedDecompressedBundleDirs,
        int DeletedExternalFiles,
        int RemovedOrphanTempFiles,
        int VacuumedDatabases,
        bool WithinBudget,
        string Summary);

    /// <summary>
    /// Coordinates composite cache keys, incremental session diffing (additions, edits, deletions,
    /// moves/renames, duplicates, and project relocation), selective artifact invalidation,
    /// transactional schema migrations, corrupt-index recovery, and disk-budget retention cleanup.
    /// </summary>
    public static class CacheLifecycleManager
    {
        private const int Sha256BufferSize = 128 * 1024;
        private static readonly string[] RequiredCoreTables =
        {
            "Projects",
            "SourceFiles",
            "Assets",
            "PreviewCacheEntries",
            "ProjectIndexingState",
            "CacheSchema"
        };

        // =========================================================================
        // 1. Composite Cache Keys & Content Fingerprinting
        // =========================================================================

        public static string ComputeFileSha256(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("File path must not be empty.", nameof(filePath));
            }

            var buffer = ArrayPool<byte>.Shared.Rent(Sha256BufferSize);
            try
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    Sha256BufferSize,
                    FileOptions.SequentialScan);

                int bytesRead;
                while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hasher.AppendData(buffer, 0, bytesRead);
                }

                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public static string ComputeContentFingerprint(
            long fileSize,
            long lastWriteUtcTicks,
            string? contentSha256 = null,
            ulong contentSampleHash = 0)
        {
            if (!string.IsNullOrWhiteSpace(contentSha256))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"len:{fileSize}|sha256:{contentSha256.Trim().ToLowerInvariant()}");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"len:{fileSize}|mtime:{lastWriteUtcTicks}|sample:{contentSampleHash:x16}");
        }

        public static string ComputeContentFingerprint(string filePath, bool computeFullSha256 = true)
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
            {
                throw new FileNotFoundException($"File not found for cache fingerprinting: {filePath}", filePath);
            }

            string? sha256 = computeFullSha256 ? ComputeFileSha256(filePath) : null;
            return ComputeContentFingerprint(info.Length, info.LastWriteTimeUtc.Ticks, sha256);
        }

        public static CompositeCacheKey ComputeCompositeKey(
            string fileRelativeIdentity,
            string contentFingerprint,
            CacheKeyVersion? version = null,
            CacheArtifactKind artifactKind = CacheArtifactKind.Index,
            string? artifactQualifier = null,
            bool? caseSensitivePaths = null)
        {
            if (string.IsNullOrWhiteSpace(fileRelativeIdentity))
            {
                throw new ArgumentException("File relative identity must not be empty.", nameof(fileRelativeIdentity));
            }
            if (string.IsNullOrWhiteSpace(contentFingerprint))
            {
                throw new ArgumentException("Content fingerprint must not be empty.", nameof(contentFingerprint));
            }

            var resolvedVersion = version ?? CacheKeyVersion.Default;
            var caseSensitive = caseSensitivePaths ?? OperatingSystem.IsLinux();
            var normalizedIdentity = NormalizeRelativePath(fileRelativeIdentity, caseSensitive);
            var normalizedQualifier = artifactQualifier?.Trim() ?? string.Empty;

            var canonical = string.Create(
                CultureInfo.InvariantCulture,
                $"r{resolvedVersion.FormatRevision}|s{resolvedVersion.IndexSchemaVersion}|d:{resolvedVersion.DecoderVersion}|k:{artifactKind}|q:{normalizedQualifier}|f:{normalizedIdentity}|c:{contentFingerprint}");
            var digestBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            var digest = $"v{resolvedVersion.FormatRevision}:{Convert.ToHexStringLower(digestBytes)}";

            return new CompositeCacheKey(
                FileIdentity: normalizedIdentity,
                ContentFingerprint: contentFingerprint,
                Version: resolvedVersion,
                ArtifactKind: artifactKind,
                ArtifactQualifier: normalizedQualifier,
                CanonicalKey: canonical,
                Digest: digest);
        }

        // =========================================================================
        // 2. Incremental Session File Diffing (Add/Modify/Remove/Move/Duplicate)
        // =========================================================================

        public static IReadOnlyList<TrackedProjectFileState> CaptureDirectoryFileStates(
            string rootDirectory,
            bool computeFullSha256 = true,
            bool includeOtherFiles = false,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
            }

            var fullRoot = SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(Path.GetFullPath(rootDirectory));
            var scan = ProjectScanner.ScanFolder(fullRoot, cancellationToken);
            return CaptureFromScanResult(scan, computeFullSha256, includeOtherFiles, cancellationToken);
        }

        public static IReadOnlyList<TrackedProjectFileState> CaptureFromScanResult(
            ProjectScanResult scanResult,
            bool computeFullSha256 = true,
            bool includeOtherFiles = false,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(scanResult);

            var rootFull = string.IsNullOrWhiteSpace(scanResult.RootPath)
                ? string.Empty
                : SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(Path.GetFullPath(scanResult.RootPath));
            var states = new List<TrackedProjectFileState>(scanResult.Files.Count);

            for (int i = 0; i < scanResult.Files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = scanResult.Files[i];
                if (!includeOtherFiles && !SQLiteProjectIndexCache.IsIndexRelevantScanFile(file))
                {
                    continue;
                }

                var relPath = SQLiteProjectIndexCache.NormalizeRelativeManifestPath(rootFull, file.Path, caseSensitive: true);
                var sha256 = computeFullSha256 && File.Exists(file.Path)
                    ? ComputeFileSha256(file.Path)
                    : string.Empty;

                states.Add(new TrackedProjectFileState(
                    RelativePath: relPath,
                    FullPath: file.Path,
                    FileSize: file.Size,
                    LastWriteUtcTicks: file.LastWriteTimeUtcTicks,
                    ContentSha256: sha256,
                    ContentSampleHash: file.ContentSampleHash,
                    FileKind: file.Kind));
            }

            states.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            return states;
        }

        public static IncrementalFilePlan ComputeIncrementalFilePlan(
            IReadOnlyList<TrackedProjectFileState> previousFiles,
            IReadOnlyList<TrackedProjectFileState> currentFiles,
            string? previousRootPath = null,
            string? currentRootPath = null,
            bool? caseSensitivePaths = null)
        {
            ArgumentNullException.ThrowIfNull(previousFiles);
            ArgumentNullException.ThrowIfNull(currentFiles);

            bool caseSensitive = caseSensitivePaths ?? OperatingSystem.IsLinux();
            var pathComparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            var prevByKey = new Dictionary<string, TrackedProjectFileState>(previousFiles.Count, pathComparer);
            for (int i = 0; i < previousFiles.Count; i++)
            {
                var entry = previousFiles[i];
                prevByKey[NormalizeRelativePath(entry.RelativePath, caseSensitive)] = entry;
            }

            var currByKey = new Dictionary<string, TrackedProjectFileState>(currentFiles.Count, pathComparer);
            for (int i = 0; i < currentFiles.Count; i++)
            {
                var entry = currentFiles[i];
                currByKey[NormalizeRelativePath(entry.RelativePath, caseSensitive)] = entry;
            }

            var unchanged = new List<TrackedProjectFileState>();
            var modified = new List<TrackedProjectFileState>();
            var candidateAdded = new List<TrackedProjectFileState>();
            var candidateRemoved = new List<TrackedProjectFileState>();

            foreach (var (key, current) in currByKey.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (prevByKey.TryGetValue(key, out var previous))
                {
                    if (AreFileContentsEquivalent(previous, current))
                    {
                        unchanged.Add(current);
                    }
                    else
                    {
                        modified.Add(current);
                    }
                }
                else
                {
                    candidateAdded.Add(current);
                }
            }

            foreach (var (key, previous) in prevByKey.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                if (!currByKey.ContainsKey(key))
                {
                    candidateRemoved.Add(previous);
                }
            }

            // Pair removed and added entries as moves/renames only when (FileSize, EffectiveContentKey)
            // uniquely identifies one removed file and one added file. Duplicate groups stay remove + add.
            var removedByContent = new Dictionary<(long Size, string ContentKey), List<TrackedProjectFileState>>();
            for (int i = 0; i < candidateRemoved.Count; i++)
            {
                var removed = candidateRemoved[i];
                var contentKey = removed.EffectiveContentKey;
                if (string.IsNullOrEmpty(contentKey))
                {
                    continue;
                }

                var tuple = (removed.FileSize, contentKey);
                if (!removedByContent.TryGetValue(tuple, out var list))
                {
                    list = new List<TrackedProjectFileState>();
                    removedByContent[tuple] = list;
                }
                list.Add(removed);
            }

            var addedCountsByContent = new Dictionary<(long Size, string ContentKey), int>();
            for (int i = 0; i < candidateAdded.Count; i++)
            {
                var addedItem = candidateAdded[i];
                var contentKey = addedItem.EffectiveContentKey;
                if (string.IsNullOrEmpty(contentKey))
                {
                    continue;
                }

                var tuple = (addedItem.FileSize, contentKey);
                addedCountsByContent.TryGetValue(tuple, out var count);
                addedCountsByContent[tuple] = count + 1;
            }

            var added = new List<TrackedProjectFileState>();
            var moved = new List<MovedProjectFile>();
            var matchedRemovedKeys = new HashSet<string>(pathComparer);

            for (int i = 0; i < candidateAdded.Count; i++)
            {
                var addedItem = candidateAdded[i];
                var contentKey = addedItem.EffectiveContentKey;
                var tuple = (addedItem.FileSize, contentKey);
                if (!string.IsNullOrEmpty(contentKey)
                    && removedByContent.TryGetValue(tuple, out var removedMatches)
                    && removedMatches.Count == 1
                    && addedCountsByContent.TryGetValue(tuple, out var addedCount)
                    && addedCount == 1)
                {
                    var oldItem = removedMatches[0];
                    matchedRemovedKeys.Add(NormalizeRelativePath(oldItem.RelativePath, caseSensitive));
                    moved.Add(new MovedProjectFile(
                        PreviousRelativePath: oldItem.RelativePath,
                        CurrentRelativePath: addedItem.RelativePath,
                        FileSize: addedItem.FileSize,
                        ContentSha256: !string.IsNullOrEmpty(addedItem.ContentSha256) ? addedItem.ContentSha256 : oldItem.ContentSha256));
                }
                else
                {
                    added.Add(addedItem);
                }
            }

            var removedFinal = new List<TrackedProjectFileState>();
            for (int i = 0; i < candidateRemoved.Count; i++)
            {
                var item = candidateRemoved[i];
                if (!matchedRemovedKeys.Contains(NormalizeRelativePath(item.RelativePath, caseSensitive)))
                {
                    removedFinal.Add(item);
                }
            }

            // Detect duplicate content groups across the current file set.
            var duplicatesByContent = new Dictionary<(long Size, string ContentKey), List<string>>();
            foreach (var current in currByKey.Values)
            {
                var contentKey = current.EffectiveContentKey;
                if (string.IsNullOrEmpty(contentKey))
                {
                    continue;
                }

                var tuple = (current.FileSize, contentKey);
                if (!duplicatesByContent.TryGetValue(tuple, out var paths))
                {
                    paths = new List<string>();
                    duplicatesByContent[tuple] = paths;
                }
                paths.Add(current.RelativePath);
            }

            var duplicateGroups = new List<DuplicateFileGroup>();
            foreach (var ((size, contentKey), paths) in duplicatesByContent)
            {
                if (paths.Count >= 2)
                {
                    paths.Sort(StringComparer.Ordinal);
                    duplicateGroups.Add(new DuplicateFileGroup(contentKey, size, paths));
                }
            }
            duplicateGroups.Sort(static (a, b) => string.CompareOrdinal(a.RelativePaths[0], b.RelativePaths[0]));

            var reindexList = new List<TrackedProjectFileState>(added.Count + modified.Count);
            reindexList.AddRange(added);
            reindexList.AddRange(modified);

            bool projectRelocated = !string.IsNullOrWhiteSpace(previousRootPath)
                && !string.IsNullOrWhiteSpace(currentRootPath)
                && !string.Equals(
                    SQLiteProjectIndexCache.NormalizeFolderPathKey(previousRootPath, caseSensitive),
                    SQLiteProjectIndexCache.NormalizeFolderPathKey(currentRootPath, caseSensitive),
                    StringComparison.Ordinal)
                && unchanged.Count > 0
                && added.Count == 0
                && modified.Count == 0
                && removedFinal.Count == 0;

            return new IncrementalFilePlan
            {
                PreviousRootPath = previousRootPath ?? string.Empty,
                CurrentRootPath = currentRootPath ?? string.Empty,
                ProjectRelocated = projectRelocated,
                UnchangedFiles = unchanged,
                AddedFiles = added,
                ModifiedFiles = modified,
                RemovedFiles = removedFinal,
                MovedFiles = moved,
                DuplicateGroups = duplicateGroups,
                FilesRequiringReindex = reindexList
            };
        }

        // =========================================================================
        // 3. Selective Persistent Artifact Storage & Invalidation
        // =========================================================================

        public static void EnsureArtifactTable(SqliteConnection conn, SqliteTransaction? transaction = null)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS CacheArtifactEntries (
                    ProjectId INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE CASCADE,
                    SourceRelativePath TEXT NOT NULL,
                    ArtifactKind TEXT NOT NULL,
                    ArtifactQualifier TEXT NOT NULL DEFAULT '',
                    CompositeKeyDigest TEXT NOT NULL,
                    SchemaVersion INTEGER NOT NULL,
                    DecoderVersion TEXT NOT NULL,
                    ContentFingerprint TEXT NOT NULL,
                    PayloadPath TEXT NOT NULL DEFAULT '',
                    PayloadBlob BLOB,
                    ByteSize INTEGER NOT NULL DEFAULT 0,
                    CreatedUtc TEXT NOT NULL,
                    LastAccessedUtc TEXT NOT NULL,
                    PRIMARY KEY (ProjectId, SourceRelativePath, ArtifactKind, ArtifactQualifier)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_cache_artifacts_lru ON CacheArtifactEntries(LastAccessedUtc, CreatedUtc);
                CREATE INDEX IF NOT EXISTS idx_cache_artifacts_version ON CacheArtifactEntries(ProjectId, ArtifactKind, SchemaVersion, DecoderVersion);";
            cmd.ExecuteNonQuery();
        }

        public static bool UpsertArtifactEntry(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            CompositeCacheKey key,
            byte[]? payloadBlob,
            string? payloadPath = null,
            DateTime? utcNow = null)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(key);

            cache.EnsureInitialized(folderPath);
            var dbPath = cache.GetDbPath(folderPath);
            var timestamp = (utcNow ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture);
            long byteSize = payloadBlob != null
                ? payloadBlob.LongLength
                : (!string.IsNullOrWhiteSpace(payloadPath) && File.Exists(payloadPath) ? new FileInfo(payloadPath).Length : 0L);

            using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
            using var tx = conn.BeginTransaction();
            EnsureArtifactTable(conn, tx);

            var projectId = ResolveProjectIdLocked(conn, tx, folderPath, signature, cache.CaseSensitivePaths);
            if (!projectId.HasValue)
            {
                return false;
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    INSERT INTO CacheArtifactEntries (
                        ProjectId, SourceRelativePath, ArtifactKind, ArtifactQualifier,
                        CompositeKeyDigest, SchemaVersion, DecoderVersion, ContentFingerprint,
                        PayloadPath, PayloadBlob, ByteSize, CreatedUtc, LastAccessedUtc)
                    VALUES (
                        @projectId, @sourcePath, @kind, @qualifier,
                        @digest, @schemaVer, @decoderVer, @fingerprint,
                        @payloadPath, @payloadBlob, @byteSize, @nowUtc, @nowUtc)
                    ON CONFLICT(ProjectId, SourceRelativePath, ArtifactKind, ArtifactQualifier)
                    DO UPDATE SET
                        CompositeKeyDigest = excluded.CompositeKeyDigest,
                        SchemaVersion = excluded.SchemaVersion,
                        DecoderVersion = excluded.DecoderVersion,
                        ContentFingerprint = excluded.ContentFingerprint,
                        PayloadPath = excluded.PayloadPath,
                        PayloadBlob = excluded.PayloadBlob,
                        ByteSize = excluded.ByteSize,
                        LastAccessedUtc = excluded.LastAccessedUtc;";
                cmd.Parameters.AddWithValue("@projectId", projectId.Value);
                cmd.Parameters.AddWithValue("@sourcePath", key.FileIdentity);
                cmd.Parameters.AddWithValue("@kind", key.ArtifactKind.ToString());
                cmd.Parameters.AddWithValue("@qualifier", key.ArtifactQualifier);
                cmd.Parameters.AddWithValue("@digest", key.Digest);
                cmd.Parameters.AddWithValue("@schemaVer", key.Version.IndexSchemaVersion);
                cmd.Parameters.AddWithValue("@decoderVer", key.Version.DecoderVersion);
                cmd.Parameters.AddWithValue("@fingerprint", key.ContentFingerprint);
                cmd.Parameters.AddWithValue("@payloadPath", payloadPath ?? string.Empty);
                var blobParam = cmd.Parameters.Add("@payloadBlob", SqliteType.Blob);
                blobParam.Value = payloadBlob != null ? payloadBlob : DBNull.Value;
                cmd.Parameters.AddWithValue("@byteSize", byteSize);
                cmd.Parameters.AddWithValue("@nowUtc", timestamp);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            cache.ReleaseReadConnections();
            return true;
        }

        public static bool TryLoadArtifactEntry(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            CompositeCacheKey expectedKey,
            out CachedArtifactEntry? entry,
            DateTime? utcNow = null)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(expectedKey);
            entry = null;

            cache.EnsureInitialized(folderPath);
            var dbPath = cache.GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return false;
            }

            using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
            if (!TableExists(conn, null, "CacheArtifactEntries"))
            {
                return false;
            }

            var projectId = ResolveProjectIdLocked(conn, null, folderPath, signature, cache.CaseSensitivePaths);
            if (!projectId.HasValue)
            {
                return false;
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT SourceRelativePath, ArtifactKind, ArtifactQualifier, CompositeKeyDigest,
                           SchemaVersion, DecoderVersion, ContentFingerprint, PayloadPath,
                           PayloadBlob, ByteSize, CreatedUtc, LastAccessedUtc
                    FROM CacheArtifactEntries
                    WHERE ProjectId = @projectId
                      AND SourceRelativePath = @sourcePath
                      AND ArtifactKind = @kind
                      AND ArtifactQualifier = @qualifier
                    LIMIT 1;";
                cmd.Parameters.AddWithValue("@projectId", projectId.Value);
                cmd.Parameters.AddWithValue("@sourcePath", expectedKey.FileIdentity);
                cmd.Parameters.AddWithValue("@kind", expectedKey.ArtifactKind.ToString());
                cmd.Parameters.AddWithValue("@qualifier", expectedKey.ArtifactQualifier);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return false;
                }

                var storedDigest = reader.GetString(3);
                var storedSchema = reader.GetInt32(4);
                var storedDecoder = reader.GetString(5);
                var storedFingerprint = reader.GetString(6);

                if (!string.Equals(storedDigest, expectedKey.Digest, StringComparison.Ordinal)
                    || storedSchema != expectedKey.Version.IndexSchemaVersion
                    || !string.Equals(storedDecoder, expectedKey.Version.DecoderVersion, StringComparison.Ordinal)
                    || !string.Equals(storedFingerprint, expectedKey.ContentFingerprint, StringComparison.Ordinal))
                {
                    return false;
                }

                var parsedKind = Enum.TryParse<CacheArtifactKind>(reader.GetString(1), ignoreCase: true, out var k)
                    ? k
                    : expectedKey.ArtifactKind;

                entry = new CachedArtifactEntry(
                    SourceRelativePath: reader.GetString(0),
                    ArtifactKind: parsedKind,
                    ArtifactQualifier: reader.GetString(2),
                    CompositeKeyDigest: storedDigest,
                    SchemaVersion: storedSchema,
                    DecoderVersion: storedDecoder,
                    ContentFingerprint: storedFingerprint,
                    PayloadPath: reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    PayloadBlob: reader.IsDBNull(8) ? null : (byte[])reader.GetValue(8),
                    ByteSize: reader.GetInt64(9),
                    CreatedUtc: reader.GetString(10),
                    LastAccessedUtc: reader.GetString(11));
            }

            using (var touchCmd = conn.CreateCommand())
            {
                touchCmd.CommandText = @"
                    UPDATE CacheArtifactEntries
                    SET LastAccessedUtc = @nowUtc
                    WHERE ProjectId = @projectId
                      AND SourceRelativePath = @sourcePath
                      AND ArtifactKind = @kind
                      AND ArtifactQualifier = @qualifier;";
                touchCmd.Parameters.AddWithValue("@nowUtc", (utcNow ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture));
                touchCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                touchCmd.Parameters.AddWithValue("@sourcePath", expectedKey.FileIdentity);
                touchCmd.Parameters.AddWithValue("@kind", expectedKey.ArtifactKind.ToString());
                touchCmd.Parameters.AddWithValue("@qualifier", expectedKey.ArtifactQualifier);
                touchCmd.ExecuteNonQuery();
            }

            return true;
        }

        public static SelectiveInvalidationResult InvalidateSelectively(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            IncrementalFilePlan? filePlan = null,
            CacheKeyVersion? currentVersion = null,
            CacheArtifactKind? artifactKindFilter = null)
        {
            ArgumentNullException.ThrowIfNull(cache);
            cache.EnsureInitialized(folderPath);
            var dbPath = cache.GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return new SelectiveInvalidationResult(0, 0, 0, 0, 0);
            }

            int removedArtifacts = 0;
            int remappedMoves = 0;
            int removedPreviews = 0;
            int retainedArtifacts = 0;
            var externalFilesToDelete = new HashSet<string>(
                cache.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

            var mutated = false;
            var shouldDeleteIdxSidecar = false;
            using (SQLiteProjectIndexCache.AcquireWriteLockForDb(dbPath))
            using (var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false))
            using (var tx = conn.BeginTransaction())
            {
                var projectId = ResolveProjectIdLocked(conn, tx, folderPath, signature, cache.CaseSensitivePaths);
                if (!projectId.HasValue)
                {
                    return new SelectiveInvalidationResult(0, 0, 0, 0, 0);
                }

                bool hasArtifactTable = TableExists(conn, tx, "CacheArtifactEntries");
                if (hasArtifactTable)
                {
                    // 1. Invalidate modified and removed files selectively.
                    if (filePlan != null)
                    {
                        var dirtyPaths = new List<string>(filePlan.ModifiedFiles.Count + filePlan.RemovedFiles.Count);
                        foreach (var m in filePlan.ModifiedFiles)
                        {
                            dirtyPaths.Add(NormalizeRelativePath(m.RelativePath, cache.CaseSensitivePaths));
                        }
                        foreach (var r in filePlan.RemovedFiles)
                        {
                            dirtyPaths.Add(NormalizeRelativePath(r.RelativePath, cache.CaseSensitivePaths));
                        }

                        foreach (var dirtyRelPath in dirtyPaths)
                        {
                            CollectArtifactExternalPaths(conn, tx, projectId.Value, dirtyRelPath, artifactKindFilter, externalFilesToDelete);
                            using var delCmd = conn.CreateCommand();
                            delCmd.Transaction = tx;
                            delCmd.CommandText = artifactKindFilter.HasValue
                                ? @"DELETE FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId AND SourceRelativePath = @path AND ArtifactKind = @kind;"
                                : @"DELETE FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId AND SourceRelativePath = @path;";
                            delCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            delCmd.Parameters.AddWithValue("@path", dirtyRelPath);
                            if (artifactKindFilter.HasValue)
                            {
                                delCmd.Parameters.AddWithValue("@kind", artifactKindFilter.Value.ToString());
                            }
                            removedArtifacts += delCmd.ExecuteNonQuery();
                        }

                        // 2. Remap moved/renamed files so valid content-identical artifacts follow the new identity
                        // with recomputed composite keys instead of forcing unnecessary decode/index work.
                        foreach (var moved in filePlan.MovedFiles)
                        {
                            var oldKey = NormalizeRelativePath(moved.PreviousRelativePath, cache.CaseSensitivePaths);
                            var newKey = NormalizeRelativePath(moved.CurrentRelativePath, cache.CaseSensitivePaths);
                            if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var rows = new List<(string Kind, string Qualifier, int SchemaVer, string DecoderVer, string Fingerprint)>();
                            using (var selCmd = conn.CreateCommand())
                            {
                                selCmd.Transaction = tx;
                                selCmd.CommandText = @"
                                    SELECT ArtifactKind, ArtifactQualifier, SchemaVersion, DecoderVersion, ContentFingerprint
                                    FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId AND SourceRelativePath = @oldPath;";
                                selCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                                selCmd.Parameters.AddWithValue("@oldPath", oldKey);
                                using var reader = selCmd.ExecuteReader();
                                while (reader.Read())
                                {
                                    rows.Add((
                                        reader.GetString(0),
                                        reader.GetString(1),
                                        reader.GetInt32(2),
                                        reader.GetString(3),
                                        reader.GetString(4)));
                                }
                            }

                            foreach (var row in rows)
                            {
                                var kindEnum = Enum.TryParse<CacheArtifactKind>(row.Kind, true, out var parsed)
                                    ? parsed
                                    : CacheArtifactKind.Index;
                                var version = new CacheKeyVersion(row.SchemaVer, row.DecoderVer);
                                var recomputed = ComputeCompositeKey(
                                    newKey,
                                    row.Fingerprint,
                                    version,
                                    kindEnum,
                                    row.Qualifier,
                                    cache.CaseSensitivePaths);

                                using var delExistingTarget = conn.CreateCommand();
                                delExistingTarget.Transaction = tx;
                                delExistingTarget.CommandText = @"
                                    DELETE FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId AND SourceRelativePath = @newPath
                                      AND ArtifactKind = @kind AND ArtifactQualifier = @qualifier;";
                                delExistingTarget.Parameters.AddWithValue("@projectId", projectId.Value);
                                delExistingTarget.Parameters.AddWithValue("@newPath", newKey);
                                delExistingTarget.Parameters.AddWithValue("@kind", row.Kind);
                                delExistingTarget.Parameters.AddWithValue("@qualifier", row.Qualifier);
                                delExistingTarget.ExecuteNonQuery();

                                using var updCmd = conn.CreateCommand();
                                updCmd.Transaction = tx;
                                updCmd.CommandText = @"
                                    UPDATE CacheArtifactEntries
                                    SET SourceRelativePath = @newPath,
                                        CompositeKeyDigest = @newDigest
                                    WHERE ProjectId = @projectId AND SourceRelativePath = @oldPath
                                      AND ArtifactKind = @kind AND ArtifactQualifier = @qualifier;";
                                updCmd.Parameters.AddWithValue("@newPath", newKey);
                                updCmd.Parameters.AddWithValue("@newDigest", recomputed.Digest);
                                updCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                                updCmd.Parameters.AddWithValue("@oldPath", oldKey);
                                updCmd.Parameters.AddWithValue("@kind", row.Kind);
                                updCmd.Parameters.AddWithValue("@qualifier", row.Qualifier);
                                remappedMoves += updCmd.ExecuteNonQuery();
                            }
                        }
                    }

                    // 3. Selectively invalidate entries whose schema or decoder version no longer matches.
                    if (currentVersion != null)
                    {
                        using (var pathCmd = conn.CreateCommand())
                        {
                            pathCmd.Transaction = tx;
                            pathCmd.CommandText = artifactKindFilter.HasValue
                                ? @"SELECT PayloadPath FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId AND ArtifactKind = @kind
                                      AND (SchemaVersion <> @schemaVer OR DecoderVersion <> @decoderVer)
                                      AND PayloadPath <> '';"
                                : @"SELECT PayloadPath FROM CacheArtifactEntries
                                    WHERE ProjectId = @projectId
                                      AND (SchemaVersion <> @schemaVer OR DecoderVersion <> @decoderVer)
                                      AND PayloadPath <> '';";
                            pathCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            pathCmd.Parameters.AddWithValue("@schemaVer", currentVersion.IndexSchemaVersion);
                            pathCmd.Parameters.AddWithValue("@decoderVer", currentVersion.DecoderVersion);
                            if (artifactKindFilter.HasValue)
                            {
                                pathCmd.Parameters.AddWithValue("@kind", artifactKindFilter.Value.ToString());
                            }
                            using var reader = pathCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                if (!reader.IsDBNull(0))
                                {
                                    externalFilesToDelete.Add(reader.GetString(0));
                                }
                            }
                        }

                        using var verDelCmd = conn.CreateCommand();
                        verDelCmd.Transaction = tx;
                        verDelCmd.CommandText = artifactKindFilter.HasValue
                            ? @"DELETE FROM CacheArtifactEntries
                                WHERE ProjectId = @projectId AND ArtifactKind = @kind
                                  AND (SchemaVersion <> @schemaVer OR DecoderVersion <> @decoderVer);"
                            : @"DELETE FROM CacheArtifactEntries
                                WHERE ProjectId = @projectId
                                  AND (SchemaVersion <> @schemaVer OR DecoderVersion <> @decoderVer);";
                        verDelCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        verDelCmd.Parameters.AddWithValue("@schemaVer", currentVersion.IndexSchemaVersion);
                        verDelCmd.Parameters.AddWithValue("@decoderVer", currentVersion.DecoderVersion);
                        if (artifactKindFilter.HasValue)
                        {
                            verDelCmd.Parameters.AddWithValue("@kind", artifactKindFilter.Value.ToString());
                        }
                        removedArtifacts += verDelCmd.ExecuteNonQuery();
                    }

                    using (var countCmd = conn.CreateCommand())
                    {
                        countCmd.Transaction = tx;
                        countCmd.CommandText = "SELECT COUNT(*) FROM CacheArtifactEntries WHERE ProjectId = @projectId;";
                        countCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        retainedArtifacts = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
                    }
                }

                // 4. Selectively remove stale PreviewCacheEntries belonging to modified or removed source files.
                if (filePlan != null && (filePlan.ModifiedFiles.Count > 0 || filePlan.RemovedFiles.Count > 0))
                {
                    var dirtyRelSet = new HashSet<string>(cache.CaseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                    foreach (var m in filePlan.ModifiedFiles)
                    {
                        dirtyRelSet.Add(NormalizeRelativePath(m.RelativePath, cache.CaseSensitivePaths));
                    }
                    foreach (var r in filePlan.RemovedFiles)
                    {
                        dirtyRelSet.Add(NormalizeRelativePath(r.RelativePath, cache.CaseSensitivePaths));
                    }

                    var dirtySourceIds = new List<long>();
                    using (var sfCmd = conn.CreateCommand())
                    {
                        sfCmd.Transaction = tx;
                        sfCmd.CommandText = "SELECT Id, RelativePath, OriginalPath FROM SourceFiles WHERE ProjectId = @projectId;";
                        sfCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        using var reader = sfCmd.ExecuteReader();
                        var rootFull = SQLiteProjectIndexCache.TrimTrailingDirectorySeparatorsPreservingRoot(Path.GetFullPath(folderPath));
                        while (reader.Read())
                        {
                            long sfId = reader.GetInt64(0);
                            string storedRel = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                            string origPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                            string effectiveRel = !string.IsNullOrWhiteSpace(storedRel)
                                ? NormalizeRelativePath(storedRel, cache.CaseSensitivePaths)
                                : SQLiteProjectIndexCache.NormalizeRelativeManifestPath(rootFull, origPath, cache.CaseSensitivePaths);
                            if (dirtyRelSet.Contains(effectiveRel))
                            {
                                dirtySourceIds.Add(sfId);
                            }
                        }
                    }

                    if (dirtySourceIds.Count > 0)
                    {
                        var invalidateDerivedIndexState = !artifactKindFilter.HasValue
                            || artifactKindFilter.Value == CacheArtifactKind.Index;
                        removedPreviews += InvalidateDependentDatabaseRowsLocked(
                            conn,
                            tx,
                            projectId.Value,
                            dirtySourceIds,
                            invalidateDerivedIndexState,
                            cache.CaseSensitivePaths,
                            externalFilesToDelete);
                        if (invalidateDerivedIndexState)
                        {
                            if (TableExists(conn, tx, "CacheSchema"))
                            {
                                SQLiteProjectIndexCache.IncrementCommitGeneration(conn, tx);
                            }

                            shouldDeleteIdxSidecar = true;
                        }
                    }
                }

                tx.Commit();
                if (shouldDeleteIdxSidecar)
                {
                    MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);
                }

                mutated = removedArtifacts > 0 || remappedMoves > 0 || removedPreviews > 0 || shouldDeleteIdxSidecar;
                if (mutated)
                {
                    cache.NotifyDatabaseMutated(dbPath);
                }
            }

            if (mutated)
            {
                cache.ReleaseReadConnections();
            }

            int deletedFiles = 0;
            foreach (var file in externalFilesToDelete)
            {
                if (CacheObservabilityService.IsPathStrictlyInsideCacheRoot(cache.CacheDirectory, file, allowEqualRoot: false, cache.CaseSensitivePaths)
                    && TryDeleteFileSafe(file, out _))
                {
                    deletedFiles++;
                }
            }

            return new SelectiveInvalidationResult(
                RemovedArtifactEntries: removedArtifacts,
                RemappedMovedEntries: remappedMoves,
                RemovedPreviewEntries: removedPreviews,
                RetainedArtifactEntries: retainedArtifacts,
                DeletedExternalFiles: deletedFiles);
        }

        // =========================================================================
        // 4. Transactional Schema Migration & Corrupt-Index Recovery
        // =========================================================================

        public static CacheMigrationResult RunTransactionalMigration(
            string dbPath,
            int targetVersion,
            IReadOnlyList<CacheSchemaMigrationStep> steps,
            string schemaVersionKey = "LifecycleSchemaVersion")
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
            }
            if (targetVersion < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetVersion), targetVersion, "Target schema version must be non-negative.");
            }
            ArgumentNullException.ThrowIfNull(steps);
            if (string.IsNullOrWhiteSpace(schemaVersionKey))
            {
                throw new ArgumentException("Schema version key must not be empty.", nameof(schemaVersionKey));
            }

            using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
            using var tx = conn.BeginTransaction();
            int initialVersion = 0;
            int currentVersion = 0;
            int appliedSteps = 0;

            try
            {
                using (var ensureCmd = conn.CreateCommand())
                {
                    ensureCmd.Transaction = tx;
                    ensureCmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS CacheSchema (
                            Key TEXT PRIMARY KEY,
                            Value TEXT NOT NULL
                        );";
                    ensureCmd.ExecuteNonQuery();
                }

                initialVersion = ReadSchemaVersion(conn, tx, schemaVersionKey);
                currentVersion = initialVersion;

                if (currentVersion >= targetVersion)
                {
                    tx.Commit();
                    return new CacheMigrationResult(
                        Migrated: false,
                        InitialVersion: initialVersion,
                        FinalVersion: currentVersion,
                        AppliedStepCount: 0,
                        RolledBackOnError: false);
                }

                var orderedSteps = steps.OrderBy(static s => s.FromVersion).ThenBy(static s => s.ToVersion).ToList();
                while (currentVersion < targetVersion)
                {
                    var nextStep = orderedSteps.FirstOrDefault(s => s.FromVersion == currentVersion && s.ToVersion > currentVersion && s.ToVersion <= targetVersion);
                    if (nextStep == null)
                    {
                        throw new InvalidOperationException(
                            $"No schema migration step found from version {currentVersion} toward target version {targetVersion}.");
                    }

                    nextStep.Migrate(conn, tx);
                    currentVersion = nextStep.ToVersion;
                    appliedSteps++;
                    WriteSchemaVersion(conn, tx, schemaVersionKey, currentVersion);
                }

                tx.Commit();
                return new CacheMigrationResult(
                    Migrated: appliedSteps > 0,
                    InitialVersion: initialVersion,
                    FinalVersion: currentVersion,
                    AppliedStepCount: appliedSteps,
                    RolledBackOnError: false);
            }
            catch (Exception ex)
            {
                Exception? rollbackEx = null;
                try
                {
                    tx.Rollback();
                }
                catch (Exception rbEx)
                {
                    rollbackEx = rbEx;
                    var rbClassified = DiagnosticExceptionClassifier.Classify(rbEx, AssetOperationStage.Write, isRecoveryOperation: true);
                    Logger.Error(
                        $"[{rbClassified.Code}] Failed to roll back SQLite cache schema migration from v{initialVersion} to v{targetVersion}: {DiagnosticExceptionClassifier.FormatCompactSummary(rbEx)}",
                        rbEx);
                }

                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write);
                var errorMessage = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                if (rollbackEx != null)
                {
                    errorMessage += $" | Rollback error: {DiagnosticExceptionClassifier.FormatCompactSummary(rollbackEx)}";
                }

                return new CacheMigrationResult(
                    Migrated: false,
                    InitialVersion: initialVersion,
                    FinalVersion: initialVersion,
                    AppliedStepCount: 0,
                    RolledBackOnError: rollbackEx == null,
                    ErrorMessage: errorMessage);
            }
        }

        public static DatabaseIntegrityRecoveryResult VerifyAndRecoverDatabase(
            SQLiteProjectIndexCache cache,
            string folderPath,
            bool quarantineCorruptFiles = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                throw new ArgumentException("Folder path must not be empty.", nameof(folderPath));
            }

            var dbPath = cache.GetDbPath(folderPath);
            return VerifyAndRecoverDatabaseByPath(dbPath, cache.CacheDirectory, cache, quarantineCorruptFiles, cache.CaseSensitivePaths);
        }

        public static DatabaseIntegrityRecoveryResult VerifyAndRecoverDatabaseByPath(
            string dbPath,
            string cacheRoot,
            SQLiteProjectIndexCache? cache = null,
            bool quarantineCorruptFiles = true,
            bool? caseSensitivePaths = null)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                throw new ArgumentException("Database path must not be empty.", nameof(dbPath));
            }
            if (string.IsNullOrWhiteSpace(cacheRoot))
            {
                throw new ArgumentException("Cache root must not be empty.", nameof(cacheRoot));
            }

            bool caseSensitive = caseSensitivePaths ?? cache?.CaseSensitivePaths ?? OperatingSystem.IsLinux();
            if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(cacheRoot, dbPath, allowEqualRoot: false, caseSensitive))
            {
                return new DatabaseIntegrityRecoveryResult(
                    DatabasePath: dbPath,
                    WasHealthy: false,
                    WasRecovered: false,
                    IntegrityCheckPassed: false,
                    SchemaConsistent: false,
                    IntegrityCheckDetail: "Boundary violation",
                    FailureReason: "Refused to inspect or recover database outside configured cache root.",
                    QuarantinedFiles: Array.Empty<string>(),
                    RebuiltSuccessfully: false);
            }

            bool integrityPassed = false;
            bool schemaConsistent = false;
            string integrityDetail = string.Empty;
            string? failureReason = null;

            if (!File.Exists(dbPath))
            {
                // Missing DB: initialize fresh DB directly.
                bool created = RebuildCleanDatabase(dbPath, cache);
                return new DatabaseIntegrityRecoveryResult(
                    DatabasePath: dbPath,
                    WasHealthy: false,
                    WasRecovered: created,
                    IntegrityCheckPassed: created,
                    SchemaConsistent: created,
                    IntegrityCheckDetail: created ? "ok" : "missing",
                    FailureReason: created ? null : "Database file did not exist and could not be initialized.",
                    QuarantinedFiles: Array.Empty<string>(),
                    RebuiltSuccessfully: created);
            }

            if (!SQLiteProjectIndexCache.HasValidSqliteHeader(dbPath))
            {
                failureReason = "SQLite database header is truncated or invalid.";
                integrityDetail = failureReason;
            }
            else
            {
                try
                {
                    var csb = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false,
                        DefaultTimeout = 5
                    };
                    using var conn = new SqliteConnection(csb.ToString());
                    conn.Open();

                    integrityPassed = RunFullIntegrityCheck(conn, out integrityDetail);
                    if (!integrityPassed)
                    {
                        failureReason = $"PRAGMA integrity_check failed: {integrityDetail}";
                    }
                    else
                    {
                        schemaConsistent = VerifyCoreSchemaConsistency(conn, out var schemaReason);
                        if (!schemaConsistent)
                        {
                            failureReason = schemaReason;
                        }
                    }
                }
                catch (Exception ex)
                {
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: dbPath);
                    var summary = $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}";
                    integrityPassed = false;
                    schemaConsistent = false;
                    integrityDetail = summary;
                    failureReason = $"Unable to open or verify SQLite index database '{dbPath}': {summary}";
                }
            }

            if (integrityPassed && schemaConsistent)
            {
                return new DatabaseIntegrityRecoveryResult(
                    DatabasePath: dbPath,
                    WasHealthy: true,
                    WasRecovered: false,
                    IntegrityCheckPassed: true,
                    SchemaConsistent: true,
                    IntegrityCheckDetail: integrityDetail,
                    FailureReason: null,
                    QuarantinedFiles: Array.Empty<string>(),
                    RebuiltSuccessfully: false);
            }

            // Recover: release all handles, quarantine or delete corrupt artifacts, and rebuild cleanly.
            cache?.InvalidateReadConnectionPool(dbPath);
            cache?.ForgetInitializedDatabase(dbPath);
            SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);

            var quarantinedFiles = new List<string>();
            var relatedFiles = new[]
            {
                dbPath,
                dbPath + "-wal",
                dbPath + "-shm",
                dbPath + "-journal",
                MmapProjectIndexSidecar.GetSidecarPath(dbPath),
                UnreadableFilesSidecar.GetPath(dbPath)
            };

            string? quarantineDir = null;
            if (quarantineCorruptFiles)
            {
                quarantineDir = Path.Combine(cacheRoot, "Quarantine");
                Directory.CreateDirectory(quarantineDir);
            }

            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            foreach (var file in relatedFiles)
            {
                if (!File.Exists(file)
                    || !CacheObservabilityService.IsPathStrictlyInsideCacheRoot(cacheRoot, file, allowEqualRoot: false, caseSensitive))
                {
                    continue;
                }

                if (quarantineCorruptFiles && quarantineDir != null)
                {
                    var dest = Path.Combine(quarantineDir, $"{stamp}_{Path.GetFileName(file)}");
                    try
                    {
                        File.Move(file, dest, overwrite: true);
                        quarantinedFiles.Add(dest);
                        continue;
                    }
                    catch
                    {
                        // Fall back to direct deletion if move fails.
                    }
                }

                TryDeleteFileSafe(file, out _);
            }

            bool rebuilt = RebuildCleanDatabase(dbPath, cache);
            cache?.RecordDiagnostic(
                CacheFailureKind.Corruption,
                "SqliteIndex",
                dbPath,
                failureReason ?? "Corrupt or inconsistent SQLite index database recovered.",
                recoveredAutomatically: rebuilt);

            return new DatabaseIntegrityRecoveryResult(
                DatabasePath: dbPath,
                WasHealthy: false,
                WasRecovered: rebuilt,
                IntegrityCheckPassed: false,
                SchemaConsistent: false,
                IntegrityCheckDetail: integrityDetail,
                FailureReason: failureReason,
                QuarantinedFiles: quarantinedFiles,
                RebuiltSuccessfully: rebuilt);
        }

        // =========================================================================
        // 5. Automatic Disk-Budget & Retention Cleanup
        // =========================================================================

        public static DiskBudgetCleanupResult EnforceDiskBudget(
            SQLiteProjectIndexCache? sqliteCache,
            CacheDiskBudgetPolicy policy,
            string? indexCacheRoot = null,
            string? previewCacheRoot = null,
            string? decompressedCacheRoot = null)
        {
            ArgumentNullException.ThrowIfNull(policy);

            var utcNow = policy.UtcNowProvider?.Invoke() ?? DateTime.UtcNow;
            var effectiveIndexRoot = !string.IsNullOrWhiteSpace(indexCacheRoot)
                ? Path.GetFullPath(indexCacheRoot)
                : sqliteCache != null
                    ? Path.GetFullPath(sqliteCache.CacheDirectory)
                    : CacheObservabilityService.GetDefaultIndexCacheRoot();
            var effectivePreviewRoot = !string.IsNullOrWhiteSpace(previewCacheRoot)
                ? Path.GetFullPath(previewCacheRoot)
                : null;
            var effectiveDecompressedRoot = !string.IsNullOrWhiteSpace(decompressedCacheRoot)
                ? Path.GetFullPath(decompressedCacheRoot)
                : null;
            bool caseSensitive = sqliteCache?.CaseSensitivePaths ?? OperatingSystem.IsLinux();

            var activeRoots = new List<string> { effectiveIndexRoot };
            if (!string.IsNullOrWhiteSpace(effectivePreviewRoot)
                && !activeRoots.Contains(effectivePreviewRoot, caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase))
            {
                activeRoots.Add(effectivePreviewRoot);
            }
            if (!string.IsNullOrWhiteSpace(effectiveDecompressedRoot)
                && !activeRoots.Contains(effectiveDecompressedRoot, caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase))
            {
                activeRoots.Add(effectiveDecompressedRoot);
            }

            long bytesBefore = MeasureTotalDiskBytes(activeRoots);

            int expiredPreviews = 0;
            int expiredArtifacts = 0;
            int lruPreviews = 0;
            int lruArtifacts = 0;
            int removedDecompressedDirs = 0;
            int deletedExternalFiles = 0;
            int removedOrphanTemps = 0;
            var vacuumedDbSet = new HashSet<string>(caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            var modifiedDbs = new HashSet<string>(caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

            // Step 1: Delete orphaned .tmp files and expired quarantine/preview files strictly inside cache roots.
            DateTime? cutoffUtc = policy.MaxRetentionAge.HasValue ? utcNow - policy.MaxRetentionAge.Value : null;
            string? cutoffIso = cutoffUtc?.ToString("O", CultureInfo.InvariantCulture);

            foreach (var root in activeRoots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (var file in EnumerateFilesSafe(root))
                {
                    if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(root, file, allowEqualRoot: false, caseSensitive))
                    {
                        continue;
                    }

                    var fileName = Path.GetFileName(file);
                    if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        if (TryDeleteFileSafe(file, out _))
                        {
                            removedOrphanTemps++;
                        }
                        continue;
                    }

                    if (cutoffUtc.HasValue)
                    {
                        var rel = Path.GetRelativePath(root, file);
                        if (rel.StartsWith("Quarantine" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            || rel.StartsWith("Quarantine" + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                if (File.GetLastWriteTimeUtc(file) < cutoffUtc.Value && TryDeleteFileSafe(file, out _))
                                {
                                    deletedExternalFiles++;
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }

            // Step 2: Age-based retention pruning in SQLite databases (PreviewCacheEntries + CacheArtifactEntries).
            var dbFiles = Directory.Exists(effectiveIndexRoot)
                ? Directory.GetFiles(effectiveIndexRoot, "project_index_*.db", SearchOption.TopDirectoryOnly)
                : Array.Empty<string>();

            if (cutoffIso != null)
            {
                foreach (var dbPath in dbFiles)
                {
                    if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveIndexRoot, dbPath, allowEqualRoot: false, caseSensitive)
                        || !SQLiteProjectIndexCache.HasValidSqliteHeader(dbPath))
                    {
                        continue;
                    }

                    var externalToRemove = new List<string>();
                    int dbRemovedPreviews = 0;
                    int dbRemovedArtifacts = 0;

                    try
                    {
                        using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
                        using var tx = conn.BeginTransaction();

                        if (TableExists(conn, tx, "PreviewCacheEntries"))
                        {
                            using (var selCmd = conn.CreateCommand())
                            {
                                selCmd.Transaction = tx;
                                selCmd.CommandText = @"
                                    SELECT Id, PayloadPath
                                    FROM PreviewCacheEntries
                                    WHERE COALESCE(NULLIF(LastAccessedUtc, ''), NULLIF(UpdatedUtc, ''), CreatedAt) < @cutoff;";
                                selCmd.Parameters.AddWithValue("@cutoff", cutoffIso);
                                var ids = new List<long>();
                                using (var reader = selCmd.ExecuteReader())
                                {
                                    while (reader.Read())
                                    {
                                        ids.Add(reader.GetInt64(0));
                                        if (!reader.IsDBNull(1))
                                        {
                                            var p = reader.GetString(1);
                                            if (!string.IsNullOrWhiteSpace(p))
                                            {
                                                externalToRemove.Add(p);
                                            }
                                        }
                                    }
                                }

                                if (ids.Count > 0)
                                {
                                    using var delCmd = conn.CreateCommand();
                                    delCmd.Transaction = tx;
                                    delCmd.CommandText = "DELETE FROM PreviewCacheEntries WHERE Id = @id;";
                                    var pId = delCmd.Parameters.Add("@id", SqliteType.Integer);
                                    for (int i = 0; i < ids.Count; i++)
                                    {
                                        pId.Value = ids[i];
                                        dbRemovedPreviews += delCmd.ExecuteNonQuery();
                                    }
                                }
                            }
                        }

                        if (TableExists(conn, tx, "CacheArtifactEntries"))
                        {
                            using (var selCmd = conn.CreateCommand())
                            {
                                selCmd.Transaction = tx;
                                selCmd.CommandText = @"
                                    SELECT PayloadPath FROM CacheArtifactEntries
                                    WHERE COALESCE(NULLIF(LastAccessedUtc, ''), CreatedUtc) < @cutoff
                                      AND PayloadPath <> '';";
                                selCmd.Parameters.AddWithValue("@cutoff", cutoffIso);
                                using var reader = selCmd.ExecuteReader();
                                while (reader.Read())
                                {
                                    if (!reader.IsDBNull(0))
                                    {
                                        externalToRemove.Add(reader.GetString(0));
                                    }
                                }
                            }

                            using var delCmd = conn.CreateCommand();
                            delCmd.Transaction = tx;
                            delCmd.CommandText = @"
                                DELETE FROM CacheArtifactEntries
                                WHERE COALESCE(NULLIF(LastAccessedUtc, ''), CreatedUtc) < @cutoff;";
                            delCmd.Parameters.AddWithValue("@cutoff", cutoffIso);
                            dbRemovedArtifacts += delCmd.ExecuteNonQuery();
                        }

                        if (externalToRemove.Count > 0)
                        {
                            externalToRemove = FilterUnreferencedExternalPaths(conn, tx, externalToRemove);
                        }

                        tx.Commit();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        sqliteCache?.RecordClassifiedException("SqliteIndex", dbPath, ex);
                        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: dbPath);
                        Logger.Warning(
                            $"[{classified.Code}] Retention pruning skipped SQLite database '{dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        continue;
                    }

                    if (dbRemovedPreviews > 0 || dbRemovedArtifacts > 0)
                    {
                        expiredPreviews += dbRemovedPreviews;
                        expiredArtifacts += dbRemovedArtifacts;
                        modifiedDbs.Add(dbPath);
                    }

                    foreach (var ext in externalToRemove)
                    {
                        if (IsInsideAnyRoot(activeRoots, ext, caseSensitive) && TryDeleteFileSafe(ext, out _))
                        {
                            deletedExternalFiles++;
                        }
                    }
                }

                // Prune expired external preview files & decompressed bundle directories.
                if (!string.IsNullOrWhiteSpace(effectivePreviewRoot) && Directory.Exists(effectivePreviewRoot))
                {
                    foreach (var file in EnumerateFilesSafe(effectivePreviewRoot))
                    {
                        try
                        {
                            if (File.GetLastWriteTimeUtc(file) < cutoffUtc!.Value
                                && CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectivePreviewRoot, file, allowEqualRoot: false, caseSensitive)
                                && TryDeleteFileSafe(file, out _))
                            {
                                deletedExternalFiles++;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            sqliteCache?.RecordClassifiedException("PreviewCache", file, ex);
                            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: file);
                            Logger.Warning(
                                $"[{classified.Code}] Retention pruning failed for expired preview file '{file}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        }
                    }
                }

                DecompressedBundleCache? retentionDecompCache = null;
                if (!string.IsNullOrWhiteSpace(effectiveDecompressedRoot) && Directory.Exists(effectiveDecompressedRoot))
                {
                    retentionDecompCache = new DecompressedBundleCache(effectiveDecompressedRoot);
                    foreach (var bundleDir in EnumerateDecompressedBundleDirectories(effectiveDecompressedRoot))
                    {
                        try
                        {
                            if (bundleDir.LastAccessUtc < cutoffUtc!.Value
                                && CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveDecompressedRoot, bundleDir.DirectoryPath, allowEqualRoot: false, caseSensitive)
                                && !AssetStudio.Storage.StoragePathProtection.IsProtectedPath(bundleDir.DirectoryPath)
                                && retentionDecompCache.TryEvictBundleDirectory(bundleDir.DirectoryPath, out _))
                            {
                                removedDecompressedDirs++;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            sqliteCache?.RecordClassifiedException("DecompressedBundles", bundleDir.DirectoryPath, ex);
                            var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Write, filePath: bundleDir.DirectoryPath);
                            Logger.Warning(
                                $"[{classified.Code}] Retention pruning failed for expired decompressed bundle directory '{bundleDir.DirectoryPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                        }
                    }
                }
            }

            // Reclaim space from Step 2 (expired rows + uncheckpointed WAL frames) before deciding
            // how many live LRU entries need eviction in Step 3 so hot entries are never over-evicted.
            if (policy.RunVacuumOnReclaim && dbFiles.Length > 0)
            {
                bool anyWalOrModified = modifiedDbs.Count > 0
                    || dbFiles.Any(static p => File.Exists(p + "-wal") && TryGetFileMeta(p + "-wal", out var walLen, out _) && walLen > 0);
                if (anyWalOrModified)
                {
                    sqliteCache?.ReleaseReadConnections();
                    foreach (var dbPath in dbFiles)
                    {
                        SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
                    }

                    foreach (var dbPath in dbFiles)
                    {
                        if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveIndexRoot, dbPath, allowEqualRoot: false, caseSensitive)
                            || !SQLiteProjectIndexCache.HasValidSqliteHeader(dbPath))
                        {
                            continue;
                        }

                        if (modifiedDbs.Contains(dbPath))
                        {
                            if (TryVacuumAndCheckpointDatabase(dbPath))
                            {
                                vacuumedDbSet.Add(dbPath);
                            }
                        }
                        else if (File.Exists(dbPath + "-wal"))
                        {
                            TryCheckpointDatabaseWalTruncate(dbPath);
                        }
                    }

                    modifiedDbs.Clear();
                    foreach (var dbPath in dbFiles)
                    {
                        SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
                    }
                }
            }

            // Step 3: Enforce MaxDiskCacheBytes using LRU eviction down to HighWaterRatio * MaxDiskCacheBytes.
            long currentBytes = MeasureTotalDiskBytes(activeRoots);
            if (currentBytes > policy.MaxDiskCacheBytes)
            {
                long targetBytes = policy.MaxDiskCacheBytes == 0
                    ? 0L
                    : Math.Max(0L, (long)Math.Floor(policy.MaxDiskCacheBytes * policy.HighWaterRatio));
                long bytesToReclaim = Math.Max(0L, currentBytes - targetBytes);

                if (bytesToReclaim > 0 && !string.IsNullOrWhiteSpace(effectiveDecompressedRoot) && Directory.Exists(effectiveDecompressedRoot))
                {
                    var decompCache = new DecompressedBundleCache(effectiveDecompressedRoot);
                    var bundleDirs = EnumerateDecompressedBundleDirectories(effectiveDecompressedRoot)
                        .OrderBy(static d => d.LastAccessUtc)
                        .ToList();
                    foreach (var dir in bundleDirs)
                    {
                        if (bytesToReclaim <= 0)
                        {
                            break;
                        }

                        if (CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveDecompressedRoot, dir.DirectoryPath, allowEqualRoot: false, caseSensitive)
                            && !AssetStudio.Storage.StoragePathProtection.IsProtectedPath(dir.DirectoryPath)
                            && decompCache.TryEvictBundleDirectory(dir.DirectoryPath, out long evictedDirBytes))
                        {
                            removedDecompressedDirs++;
                            bytesToReclaim -= evictedDirBytes > 0 ? evictedDirBytes : dir.TotalBytes;
                        }
                    }
                }

                if (bytesToReclaim > 0)
                {
                    var externalPreviewCandidates = new List<(string FilePath, string Root, DateTime LastAccessUtc, long Bytes)>();
                    if (!string.IsNullOrWhiteSpace(effectivePreviewRoot) && Directory.Exists(effectivePreviewRoot))
                    {
                        foreach (var file in EnumerateFilesSafe(effectivePreviewRoot))
                        {
                            if (!AssetStudio.Storage.StoragePathProtection.IsProtectedPath(file)
                                && !string.Equals(Path.GetFileName(file), AssetStudio.Storage.StoragePathProtection.OwnerMarkerFileName, StringComparison.OrdinalIgnoreCase)
                                && TryGetFileMeta(file, out var len, out var mtime))
                            {
                                externalPreviewCandidates.Add((file, effectivePreviewRoot, mtime, len));
                            }
                        }
                    }

                    var inlinePayloadsDir = Path.Combine(effectiveIndexRoot, "PreviewPayloads");
                    if (Directory.Exists(inlinePayloadsDir))
                    {
                        foreach (var file in EnumerateFilesSafe(inlinePayloadsDir))
                        {
                            if (!AssetStudio.Storage.StoragePathProtection.IsProtectedPath(file)
                                && !string.Equals(Path.GetFileName(file), AssetStudio.Storage.StoragePathProtection.OwnerMarkerFileName, StringComparison.OrdinalIgnoreCase)
                                && TryGetFileMeta(file, out var len, out var mtime))
                            {
                                externalPreviewCandidates.Add((file, effectiveIndexRoot, mtime, len));
                            }
                        }
                    }

                    var dbReferencesByPath = BuildExternalPayloadReferenceMap(effectiveIndexRoot, dbFiles, caseSensitive, out bool allDatabasesReadable);
                    var pathComparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

                    foreach (var candidate in externalPreviewCandidates.OrderBy(static c => c.LastAccessUtc))
                    {
                        if (bytesToReclaim <= 0)
                        {
                            break;
                        }

                        if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(candidate.Root, candidate.FilePath, allowEqualRoot: false, caseSensitive)
                            || AssetStudio.Storage.StoragePathProtection.IsProtectedPath(candidate.FilePath))
                        {
                            continue;
                        }

                        string normalizedCandidate;
                        try
                        {
                            normalizedCandidate = AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(candidate.FilePath);
                        }
                        catch
                        {
                            continue;
                        }

                        if (!allDatabasesReadable)
                        {
                            continue;
                        }

                        bool rowsCleared = true;
                        if (dbReferencesByPath.TryGetValue(normalizedCandidate, out var referencingDbs))
                        {
                            foreach (var refDb in referencingDbs)
                            {
                                if (!TryDeleteExternalPayloadRows(
                                        refDb,
                                        candidate.FilePath,
                                        normalizedCandidate,
                                        pathComparer,
                                        out int deletedArtifacts,
                                        out int deletedPreviews))
                                {
                                    rowsCleared = false;
                                    break;
                                }

                                if (deletedArtifacts > 0 || deletedPreviews > 0)
                                {
                                    lruArtifacts += deletedArtifacts;
                                    lruPreviews += deletedPreviews;
                                    modifiedDbs.Add(refDb);
                                }
                            }
                        }

                        if (rowsCleared && TryDeleteFileSafe(candidate.FilePath, out var removedLen))
                        {
                            deletedExternalFiles++;
                            bytesToReclaim -= removedLen;
                            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(
                                AssetStudio.Caching.CacheCategory.Thumbnail,
                                null,
                                removedLen);
                        }
                    }
                }

                // 3c. Prune LRU SQLite CacheArtifactEntries and PreviewCacheEntries across databases.
                if (bytesToReclaim > 0)
                {
                    foreach (var dbPath in dbFiles)
                    {
                        if (bytesToReclaim <= 0)
                        {
                            break;
                        }

                        if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveIndexRoot, dbPath, allowEqualRoot: false, caseSensitive)
                            || !SQLiteProjectIndexCache.HasValidSqliteHeader(dbPath))
                        {
                            continue;
                        }

                        var externalToRemove = new List<string>();
                        bool dbModified = false;
                        long dbBytesRemaining = bytesToReclaim;
                        long dbReclaimedEstimate = 0;
                        int dbLruArtifacts = 0;
                        int dbLruPreviews = 0;

                        try
                        {
                            using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
                            using var tx = conn.BeginTransaction();

                            if (TableExists(conn, tx, "CacheArtifactEntries"))
                            {
                                var rows = new List<(long ProjectId, string SourcePath, string Kind, string Qualifier, string PayloadPath, long ByteSize)>();
                                using (var selCmd = conn.CreateCommand())
                                {
                                    selCmd.Transaction = tx;
                                    selCmd.CommandText = @"
                                        SELECT ProjectId, SourceRelativePath, ArtifactKind, ArtifactQualifier, PayloadPath,
                                               CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END
                                        FROM CacheArtifactEntries
                                        ORDER BY LastAccessedUtc ASC, CreatedUtc ASC;";
                                    using var reader = selCmd.ExecuteReader();
                                    while (reader.Read() && dbBytesRemaining > 0)
                                    {
                                        long sz = Math.Max(0L, reader.GetInt64(5));
                                        long step = Math.Max(1L, sz);
                                        rows.Add((
                                            reader.GetInt64(0),
                                            reader.GetString(1),
                                            reader.GetString(2),
                                            reader.GetString(3),
                                            reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                                            sz));
                                        dbBytesRemaining -= step;
                                        dbReclaimedEstimate += step;
                                    }
                                }

                                if (rows.Count > 0)
                                {
                                    using var delCmd = conn.CreateCommand();
                                    delCmd.Transaction = tx;
                                    delCmd.CommandText = @"
                                        DELETE FROM CacheArtifactEntries
                                        WHERE ProjectId = @pid AND SourceRelativePath = @path
                                          AND ArtifactKind = @kind AND ArtifactQualifier = @qual;";
                                    var pPid = delCmd.Parameters.Add("@pid", SqliteType.Integer);
                                    var pPath = delCmd.Parameters.Add("@path", SqliteType.Text);
                                    var pKind = delCmd.Parameters.Add("@kind", SqliteType.Text);
                                    var pQual = delCmd.Parameters.Add("@qual", SqliteType.Text);
                                    foreach (var r in rows)
                                    {
                                        pPid.Value = r.ProjectId;
                                        pPath.Value = r.SourcePath;
                                        pKind.Value = r.Kind;
                                        pQual.Value = r.Qualifier;
                                        dbLruArtifacts += delCmd.ExecuteNonQuery();
                                        if (!string.IsNullOrWhiteSpace(r.PayloadPath))
                                        {
                                            externalToRemove.Add(r.PayloadPath);
                                        }
                                    }
                                    dbModified = true;
                                }
                            }

                            if (dbBytesRemaining > 0 && TableExists(conn, tx, "PreviewCacheEntries"))
                            {
                                var rows = new List<(long Id, string PayloadPath, long ByteSize)>();
                                using (var selCmd = conn.CreateCommand())
                                {
                                    selCmd.Transaction = tx;
                                    selCmd.CommandText = @"
                                        SELECT Id, COALESCE(PayloadPath, ''),
                                               CASE WHEN ByteSize > 0 THEN ByteSize ELSE COALESCE(LENGTH(PayloadBlob), 0) END
                                        FROM PreviewCacheEntries
                                        ORDER BY LastAccessedUtc ASC, UpdatedUtc ASC, Id ASC;";
                                    using var reader = selCmd.ExecuteReader();
                                    while (reader.Read() && dbBytesRemaining > 0)
                                    {
                                        long sz = Math.Max(0L, reader.GetInt64(2));
                                        long step = Math.Max(1L, sz);
                                        rows.Add((reader.GetInt64(0), reader.GetString(1), sz));
                                        dbBytesRemaining -= step;
                                        dbReclaimedEstimate += step;
                                    }
                                }

                                if (rows.Count > 0)
                                {
                                    using var delCmd = conn.CreateCommand();
                                    delCmd.Transaction = tx;
                                    delCmd.CommandText = "DELETE FROM PreviewCacheEntries WHERE Id = @id;";
                                    var pId = delCmd.Parameters.Add("@id", SqliteType.Integer);
                                    foreach (var r in rows)
                                    {
                                        pId.Value = r.Id;
                                        dbLruPreviews += delCmd.ExecuteNonQuery();
                                        if (!string.IsNullOrWhiteSpace(r.PayloadPath))
                                        {
                                            externalToRemove.Add(r.PayloadPath);
                                        }
                                    }
                                    dbModified = true;
                                }
                            }

                            if (externalToRemove.Count > 0)
                            {
                                externalToRemove = FilterUnreferencedExternalPaths(conn, tx, externalToRemove);
                            }

                            tx.Commit();
                        }
                        catch
                        {
                            continue;
                        }

                        lruArtifacts += dbLruArtifacts;
                        lruPreviews += dbLruPreviews;
                        bytesToReclaim = Math.Max(0L, bytesToReclaim - dbReclaimedEstimate);

                        if (dbModified)
                        {
                            modifiedDbs.Add(dbPath);
                        }

                        foreach (var ext in externalToRemove)
                        {
                            if (IsInsideAnyRoot(activeRoots, ext, caseSensitive) && TryDeleteFileSafe(ext, out _))
                            {
                                deletedExternalFiles++;
                            }
                        }
                    }
                }
            }

            // Step 4: Checkpoint WAL + VACUUM modified databases so reclaimed SQLite pages shrink on disk.
            if (policy.RunVacuumOnReclaim && modifiedDbs.Count > 0)
            {
                sqliteCache?.ReleaseReadConnections();
                foreach (var dbPath in modifiedDbs)
                {
                    SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
                }

                foreach (var dbPath in modifiedDbs)
                {
                    if (TryVacuumAndCheckpointDatabase(dbPath))
                    {
                        vacuumedDbSet.Add(dbPath);
                    }
                }

                foreach (var dbPath in modifiedDbs)
                {
                    SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
                }
            }

            int vacuumedDbs = vacuumedDbSet.Count;
            long bytesAfter = MeasureTotalDiskBytes(activeRoots);
            long reclaimed = Math.Max(0L, bytesBefore - bytesAfter);
            if (reclaimed > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordReclaimedBytes(
                    AssetStudio.Caching.CacheCategory.Sqlite,
                    null,
                    reclaimed);
            }
            bool withinBudget = bytesAfter <= policy.MaxDiskCacheBytes;
            var summary = string.Create(
                CultureInfo.InvariantCulture,
                $"Cache disk budget cleanup: {CacheObservabilityService.FormatBytes(bytesBefore)} -> {CacheObservabilityService.FormatBytes(bytesAfter)} (reclaimed {CacheObservabilityService.FormatBytes(reclaimed)}, expired={expiredPreviews + expiredArtifacts}, lru={lruPreviews + lruArtifacts}, vacuumed={vacuumedDbs}, withinBudget={withinBudget}).");

            return new DiskBudgetCleanupResult(
                BytesBefore: bytesBefore,
                BytesAfter: bytesAfter,
                ReclaimedBytes: reclaimed,
                ExpiredPreviewEntriesRemoved: expiredPreviews,
                ExpiredArtifactEntriesRemoved: expiredArtifacts,
                LruPreviewEntriesRemoved: lruPreviews,
                LruArtifactEntriesRemoved: lruArtifacts,
                RemovedDecompressedBundleDirs: removedDecompressedDirs,
                DeletedExternalFiles: deletedExternalFiles,
                RemovedOrphanTempFiles: removedOrphanTemps,
                VacuumedDatabases: vacuumedDbs,
                WithinBudget: withinBudget,
                Summary: summary);
        }

        // =========================================================================
        // Internal Helpers
        // =========================================================================

        private static Dictionary<string, List<string>> BuildExternalPayloadReferenceMap(
            string effectiveIndexRoot,
            string[] dbFiles,
            bool caseSensitive,
            out bool allDatabasesReadable)
        {
            allDatabasesReadable = true;
            var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var map = new Dictionary<string, List<string>>(comparer);

            void RecordRef(string? rawPath, string dbPath)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    return;
                }

                string normalized;
                try
                {
                    normalized = AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(rawPath);
                }
                catch
                {
                    return;
                }

                if (!map.TryGetValue(normalized, out var list))
                {
                    list = new List<string>(1);
                    map[normalized] = list;
                }

                if (!list.Contains(dbPath, comparer))
                {
                    list.Add(dbPath);
                }
            }

            foreach (var dbPath in dbFiles)
            {
                if (!CacheObservabilityService.IsPathStrictlyInsideCacheRoot(effectiveIndexRoot, dbPath, allowEqualRoot: false, caseSensitive))
                {
                    allDatabasesReadable = false;
                    continue;
                }

                if (!SQLiteProjectIndexCache.HasValidSqliteHeader(dbPath))
                {
                    allDatabasesReadable = false;
                    continue;
                }

                try
                {
                    using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
                    using var tx = conn.BeginTransaction();

                    if (TableExists(conn, tx, "PreviewCacheEntries"))
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "SELECT DISTINCT PayloadPath FROM PreviewCacheEntries WHERE PayloadPath <> '';";
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            if (!reader.IsDBNull(0))
                            {
                                RecordRef(reader.GetString(0), dbPath);
                            }
                        }
                    }

                    if (TableExists(conn, tx, "CacheArtifactEntries"))
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "SELECT DISTINCT PayloadPath FROM CacheArtifactEntries WHERE PayloadPath <> '';";
                        using var reader = cmd.ExecuteReader();
                        while (reader.Read())
                        {
                            if (!reader.IsDBNull(0))
                            {
                                RecordRef(reader.GetString(0), dbPath);
                            }
                        }
                    }
                }
                catch
                {
                    allDatabasesReadable = false;
                }
            }

            return map;
        }

        private static bool TryDeleteExternalPayloadRows(
            string dbPath,
            string rawPath,
            string normalizedTarget,
            StringComparer pathComparer,
            out int deletedArtifacts,
            out int deletedPreviews)
        {
            deletedArtifacts = 0;
            deletedPreviews = 0;
            try
            {
                using var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false);
                using var tx = conn.BeginTransaction();

                if (TableExists(conn, tx, "PreviewCacheEntries"))
                {
                    var matchingIds = new List<long>();
                    using (var selCmd = conn.CreateCommand())
                    {
                        selCmd.Transaction = tx;
                        selCmd.CommandText = "SELECT Id, PayloadPath FROM PreviewCacheEntries WHERE PayloadPath <> '';";
                        using var reader = selCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            if (!reader.IsDBNull(1))
                            {
                                string rowPath = reader.GetString(1);
                                if (pathComparer.Equals(rowPath, rawPath) || pathComparer.Equals(TryNormalizeSafe(rowPath), normalizedTarget))
                                {
                                    matchingIds.Add(reader.GetInt64(0));
                                }
                            }
                        }
                    }

                    if (matchingIds.Count > 0)
                    {
                        using var delCmd = conn.CreateCommand();
                        delCmd.Transaction = tx;
                        delCmd.CommandText = "DELETE FROM PreviewCacheEntries WHERE Id = @id;";
                        var pId = delCmd.Parameters.Add("@id", SqliteType.Integer);
                        for (int i = 0; i < matchingIds.Count; i++)
                        {
                            pId.Value = matchingIds[i];
                            deletedPreviews += delCmd.ExecuteNonQuery();
                        }
                    }
                }

                if (TableExists(conn, tx, "CacheArtifactEntries"))
                {
                    var matchingArtifacts = new List<(long ProjectId, string SourcePath, string Kind, string Qualifier)>();
                    using (var selCmd = conn.CreateCommand())
                    {
                        selCmd.Transaction = tx;
                        selCmd.CommandText = "SELECT ProjectId, SourceRelativePath, ArtifactKind, ArtifactQualifier, PayloadPath FROM CacheArtifactEntries WHERE PayloadPath <> '';";
                        using var reader = selCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            if (!reader.IsDBNull(4))
                            {
                                string rowPath = reader.GetString(4);
                                if (pathComparer.Equals(rowPath, rawPath) || pathComparer.Equals(TryNormalizeSafe(rowPath), normalizedTarget))
                                {
                                    matchingArtifacts.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
                                }
                            }
                        }
                    }

                    if (matchingArtifacts.Count > 0)
                    {
                        using var delCmd = conn.CreateCommand();
                        delCmd.Transaction = tx;
                        delCmd.CommandText = @"
                            DELETE FROM CacheArtifactEntries
                            WHERE ProjectId = @pid AND SourceRelativePath = @path
                              AND ArtifactKind = @kind AND ArtifactQualifier = @qual;";
                        var pPid = delCmd.Parameters.Add("@pid", SqliteType.Integer);
                        var pPath = delCmd.Parameters.Add("@path", SqliteType.Text);
                        var pKind = delCmd.Parameters.Add("@kind", SqliteType.Text);
                        var pQual = delCmd.Parameters.Add("@qual", SqliteType.Text);
                        for (int i = 0; i < matchingArtifacts.Count; i++)
                        {
                            var item = matchingArtifacts[i];
                            pPid.Value = item.ProjectId;
                            pPath.Value = item.SourcePath;
                            pKind.Value = item.Kind;
                            pQual.Value = item.Qualifier;
                            deletedArtifacts += delCmd.ExecuteNonQuery();
                        }
                    }
                }

                tx.Commit();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string TryNormalizeSafe(string path)
        {
            try
            {
                return AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static List<string> FilterUnreferencedExternalPaths(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<string> candidatePaths)
        {
            var uniquePaths = new HashSet<string>(
                candidatePaths.Where(static p => !string.IsNullOrWhiteSpace(p)),
                OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            var unreferenced = new List<string>(uniquePaths.Count);
            if (uniquePaths.Count == 0)
            {
                return unreferenced;
            }

            bool hasPreviewTable = TableExists(conn, tx, "PreviewCacheEntries");
            bool hasArtifactTable = TableExists(conn, tx, "CacheArtifactEntries");
            string collationClause = OperatingSystem.IsLinux() ? string.Empty : " COLLATE NOCASE";

            SqliteCommand? previewRefCmd = null;
            SqliteParameter? previewPathParam = null;
            SqliteCommand? artifactRefCmd = null;
            SqliteParameter? artifactPathParam = null;

            try
            {
                if (hasPreviewTable)
                {
                    previewRefCmd = conn.CreateCommand();
                    previewRefCmd.Transaction = tx;
                    previewRefCmd.CommandText = $"SELECT COUNT(*) FROM PreviewCacheEntries WHERE PayloadPath = @path{collationClause};";
                    previewPathParam = previewRefCmd.Parameters.Add("@path", SqliteType.Text);
                    previewRefCmd.Prepare();
                }

                if (hasArtifactTable)
                {
                    artifactRefCmd = conn.CreateCommand();
                    artifactRefCmd.Transaction = tx;
                    artifactRefCmd.CommandText = $"SELECT COUNT(*) FROM CacheArtifactEntries WHERE PayloadPath = @path{collationClause};";
                    artifactPathParam = artifactRefCmd.Parameters.Add("@path", SqliteType.Text);
                    artifactRefCmd.Prepare();
                }

                foreach (var path in uniquePaths)
                {
                    long refCount = 0;
                    if (previewRefCmd != null && previewPathParam != null)
                    {
                        previewPathParam.Value = path;
                        refCount += Convert.ToInt64(previewRefCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                    }

                    if (refCount == 0 && artifactRefCmd != null && artifactPathParam != null)
                    {
                        artifactPathParam.Value = path;
                        refCount += Convert.ToInt64(artifactRefCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                    }

                    if (refCount == 0)
                    {
                        unreferenced.Add(path);
                    }
                }
            }
            finally
            {
                previewRefCmd?.Dispose();
                artifactRefCmd?.Dispose();
            }

            return unreferenced;
        }

        private static bool AreFileContentsEquivalent(TrackedProjectFileState previous, TrackedProjectFileState current)
        {
            if (previous.FileSize != current.FileSize || previous.FileKind != current.FileKind)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(previous.ContentSha256) && !string.IsNullOrEmpty(current.ContentSha256))
            {
                return string.Equals(previous.ContentSha256, current.ContentSha256, StringComparison.OrdinalIgnoreCase);
            }

            return previous.LastWriteUtcTicks == current.LastWriteUtcTicks
                && previous.ContentSampleHash == current.ContentSampleHash;
        }

        private static string NormalizeRelativePath(string relativePath, bool caseSensitive)
        {
            var normalized = relativePath.Trim().Replace('\\', '/').TrimStart('/');
            return caseSensitive ? normalized : normalized.ToLowerInvariant();
        }

        private static long? ResolveProjectIdLocked(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            string folderPath,
            string signature,
            bool caseSensitive)
        {
            var folderKey = SQLiteProjectIndexCache.NormalizeFolderPathKey(folderPath, caseSensitive);
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = @"
                    SELECT Id FROM Projects
                    WHERE FolderPathKey = @folderPathKey AND SignatureHash = @signature
                    ORDER BY LastIndexed DESC, Id DESC
                    LIMIT 1;";
                cmd.Parameters.AddWithValue("@folderPathKey", folderKey);
                cmd.Parameters.AddWithValue("@signature", signature);
                var raw = cmd.ExecuteScalar();
                if (raw != null && raw != DBNull.Value)
                {
                    return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                }
            }

            using (var latestCmd = conn.CreateCommand())
            {
                latestCmd.Transaction = transaction;
                latestCmd.CommandText = @"
                    SELECT Id FROM Projects
                    WHERE FolderPathKey = @folderPathKey
                    ORDER BY LastIndexed DESC, Id DESC
                    LIMIT 1;";
                latestCmd.Parameters.AddWithValue("@folderPathKey", folderKey);
                var raw = latestCmd.ExecuteScalar();
                return raw != null && raw != DBNull.Value
                    ? Convert.ToInt64(raw, CultureInfo.InvariantCulture)
                    : null;
            }
        }

        private static void CollectArtifactExternalPaths(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string sourceRelativePath,
            CacheArtifactKind? kindFilter,
            HashSet<string> targetPaths)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = kindFilter.HasValue
                ? @"SELECT PayloadPath FROM CacheArtifactEntries
                    WHERE ProjectId = @projectId AND SourceRelativePath = @path AND ArtifactKind = @kind AND PayloadPath <> '';"
                : @"SELECT PayloadPath FROM CacheArtifactEntries
                    WHERE ProjectId = @projectId AND SourceRelativePath = @path AND PayloadPath <> '';";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@path", sourceRelativePath);
            if (kindFilter.HasValue)
            {
                cmd.Parameters.AddWithValue("@kind", kindFilter.Value.ToString());
            }
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                {
                    targetPaths.Add(reader.GetString(0));
                }
            }
        }

        private static int InvalidateDependentDatabaseRowsLocked(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            IReadOnlyList<long> dirtySourceIds,
            bool invalidateDerivedIndexState,
            bool caseSensitivePaths,
            HashSet<string> externalFilesToDelete)
        {
            var removedPreviews = 0;
            var hasAssets = TableExists(conn, tx, "Assets");
            var hasPreviewCache = TableExists(conn, tx, "PreviewCacheEntries");
            var hasSourceFileExternals = invalidateDerivedIndexState && TableExists(conn, tx, "SourceFileExternals");
            var hasScenes = invalidateDerivedIndexState && TableExists(conn, tx, "Scenes");
            var hasSceneHierarchyCache = invalidateDerivedIndexState && TableExists(conn, tx, "SceneHierarchyCache");
            var hasScene3DLayoutCache = invalidateDerivedIndexState && TableExists(conn, tx, "Scene3DLayoutCache");

            using (var setupCmd = conn.CreateCommand())
            {
                setupCmd.Transaction = tx;
                setupCmd.CommandText = @"
                    CREATE TEMP TABLE IF NOT EXISTS _inv_dirty_sources (Id INTEGER PRIMARY KEY);
                    CREATE TEMP TABLE IF NOT EXISTS _inv_sem_sources (Id INTEGER PRIMARY KEY);
                    CREATE TEMP TABLE IF NOT EXISTS _inv_dirty_assets (UniqueID TEXT PRIMARY KEY) WITHOUT ROWID;
                    CREATE TEMP TABLE IF NOT EXISTS _inv_sem_assets (UniqueID TEXT PRIMARY KEY) WITHOUT ROWID;
                    DELETE FROM temp._inv_dirty_sources;
                    DELETE FROM temp._inv_sem_sources;
                    DELETE FROM temp._inv_dirty_assets;
                    DELETE FROM temp._inv_sem_assets;";
                setupCmd.ExecuteNonQuery();
            }

            try
            {
                using (var insCmd = conn.CreateCommand())
                {
                    insCmd.Transaction = tx;
                    insCmd.CommandText = @"
                        INSERT OR IGNORE INTO temp._inv_dirty_sources (Id) VALUES (@id);
                        INSERT OR IGNORE INTO temp._inv_sem_sources (Id) VALUES (@id);";
                    var pId = insCmd.Parameters.Add("@id", SqliteType.Integer);
                    insCmd.Prepare();
                    for (var i = 0; i < dirtySourceIds.Count; i++)
                    {
                        pId.Value = dirtySourceIds[i];
                        insCmd.ExecuteNonQuery();
                    }
                }

                if (hasSourceFileExternals)
                {
                    using var bfsCmd = conn.CreateCommand();
                    bfsCmd.Transaction = tx;
                    var pathCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    bfsCmd.CommandText = $@"
                        INSERT OR IGNORE INTO temp._inv_sem_sources (Id)
                        SELECT DISTINCT ext.SourceFileId
                        FROM SourceFileExternals ext
                        JOIN SourceFiles target
                          ON target.ProjectId = @projectId
                         AND target.Id IN (SELECT Id FROM temp._inv_sem_sources)
                        WHERE ext.ProjectId = @projectId
                          AND (
                              (ext.ExternalFileName <> '' AND target.SerializedFileName <> '' AND ext.ExternalFileName COLLATE NOCASE = target.SerializedFileName)
                              OR (ext.ExternalPathName <> '' AND (
                                  (target.OriginalPath <> '' AND ext.ExternalPathName{pathCollation} = target.OriginalPath)
                                  OR (target.RelativePath <> '' AND ext.ExternalPathName{pathCollation} = target.RelativePath)
                              ))
                          );";
                    bfsCmd.Parameters.AddWithValue("@projectId", projectId);
                    bfsCmd.Prepare();
                    while (bfsCmd.ExecuteNonQuery() > 0)
                    {
                    }
                }

                if (hasAssets)
                {
                    using var collectDirtyCmd = conn.CreateCommand();
                    collectDirtyCmd.Transaction = tx;
                    collectDirtyCmd.CommandText = @"
                        INSERT OR IGNORE INTO temp._inv_dirty_assets (UniqueID)
                        SELECT UniqueID FROM Assets
                        WHERE ProjectId = @projectId
                          AND SourceFileId IN (SELECT Id FROM temp._inv_dirty_sources);";
                    collectDirtyCmd.Parameters.AddWithValue("@projectId", projectId);
                    collectDirtyCmd.ExecuteNonQuery();

                    if (invalidateDerivedIndexState)
                    {
                        using var collectSemCmd = conn.CreateCommand();
                        collectSemCmd.Transaction = tx;
                        collectSemCmd.CommandText = @"
                            INSERT OR IGNORE INTO temp._inv_sem_assets (UniqueID)
                            SELECT UniqueID FROM Assets
                            WHERE ProjectId = @projectId
                              AND SourceFileId IN (SELECT Id FROM temp._inv_sem_sources);";
                        collectSemCmd.Parameters.AddWithValue("@projectId", projectId);
                        collectSemCmd.ExecuteNonQuery();
                    }
                }

                if (hasPreviewCache && hasAssets)
                {
                    using (var pPathCmd = conn.CreateCommand())
                    {
                        pPathCmd.Transaction = tx;
                        pPathCmd.CommandText = @"
                            SELECT PayloadPath FROM PreviewCacheEntries
                            WHERE ProjectId = @projectId
                              AND PayloadPath IS NOT NULL AND PayloadPath <> ''
                              AND AssetUniqueID IN (SELECT UniqueID FROM temp._inv_dirty_assets);";
                        pPathCmd.Parameters.AddWithValue("@projectId", projectId);
                        using var reader = pPathCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            if (!reader.IsDBNull(0))
                            {
                                externalFilesToDelete.Add(reader.GetString(0));
                            }
                        }
                    }

                    using var delPrevCmd = conn.CreateCommand();
                    delPrevCmd.Transaction = tx;
                    delPrevCmd.CommandText = @"
                        DELETE FROM PreviewCacheEntries
                        WHERE ProjectId = @projectId
                          AND AssetUniqueID IN (SELECT UniqueID FROM temp._inv_dirty_assets);";
                    delPrevCmd.Parameters.AddWithValue("@projectId", projectId);
                    removedPreviews = delPrevCmd.ExecuteNonQuery();
                }

                if (!invalidateDerivedIndexState)
                {
                    return removedPreviews;
                }

                if (hasSceneHierarchyCache)
                {
                    var nameCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        hasScenes
                            ? $@"DELETE FROM SceneHierarchyCache
                                WHERE ProjectId = @projectId
                                  AND (
                                      (SerializedFileName <> '' AND SerializedFileName{nameCollation} IN (
                                          SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                          WHERE ProjectId = @projectId
                                            AND SerializedFileName <> ''
                                            AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                                      ))
                                      OR (SceneKey <> '' AND SceneKey IN (
                                          SELECT ScenePath FROM Scenes
                                          WHERE ProjectId = @projectId
                                            AND EntrySourceFileId IN (SELECT Id FROM temp._inv_sem_sources)
                                            AND ScenePath <> ''
                                      ))
                                      OR (SceneKey <> '' AND SceneKey IN (
                                          SELECT ContainerKey FROM Scenes
                                          WHERE ProjectId = @projectId
                                            AND EntrySourceFileId IN (SELECT Id FROM temp._inv_sem_sources)
                                            AND ContainerKey <> ''
                                      ))
                                  );"
                            : $@"DELETE FROM SceneHierarchyCache
                                WHERE ProjectId = @projectId
                                  AND SerializedFileName <> ''
                                  AND SerializedFileName{nameCollation} IN (
                                      SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                      WHERE ProjectId = @projectId
                                        AND SerializedFileName <> ''
                                        AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                                  );");
                }

                if (hasScene3DLayoutCache && hasScenes)
                {
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        @"DELETE FROM Scene3DLayoutCache
                          WHERE ProjectId = @projectId
                            AND SceneKey <> ''
                            AND (
                                SceneKey IN (
                                    SELECT ScenePath FROM Scenes
                                    WHERE ProjectId = @projectId
                                      AND EntrySourceFileId IN (SELECT Id FROM temp._inv_sem_sources)
                                      AND ScenePath <> ''
                                )
                                OR SceneKey IN (
                                    SELECT ContainerKey FROM Scenes
                                    WHERE ProjectId = @projectId
                                      AND EntrySourceFileId IN (SELECT Id FROM temp._inv_sem_sources)
                                      AND ContainerKey <> ''
                                )
                            );");
                }

                if (hasSourceFileExternals)
                {
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        @"DELETE FROM SourceFileExternals
                          WHERE ProjectId = @projectId
                            AND SourceFileId IN (SELECT Id FROM temp._inv_dirty_sources);");
                }

                if (hasScenes)
                {
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        @"DELETE FROM Scenes
                          WHERE ProjectId = @projectId
                            AND EntrySourceFileId IN (SELECT Id FROM temp._inv_dirty_sources);");
                }

                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "AssetEdges",
                    @"DELETE FROM AssetEdges
                      WHERE ProjectId = @projectId
                        AND (SourceAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR TargetAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "MeshRenderers",
                    @"DELETE FROM MeshRenderers
                      WHERE ProjectId = @projectId
                        AND (MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR RendererAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "MeshMaterials",
                    @"DELETE FROM MeshMaterials
                      WHERE ProjectId = @projectId
                        AND (MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR MaterialAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR RendererAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "MaterialTextures",
                    @"DELETE FROM MaterialTextures
                      WHERE ProjectId = @projectId
                        AND (MaterialAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR TextureAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "MaterialCache",
                    @"DELETE FROM MaterialCache
                      WHERE ProjectId = @projectId
                        AND (MaterialAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR MainTextureAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "MeshMaterialResolvedCache",
                    @"DELETE FROM MeshMaterialResolvedCache
                      WHERE ProjectId = @projectId
                        AND (MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR MaterialAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");

                if (TableExists(conn, tx, "CompositeAssetParts"))
                {
                    var nameCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    var hasCompositeAssets = TableExists(conn, tx, "CompositeAssets");
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        hasCompositeAssets
                            ? $@"DELETE FROM CompositeAssetParts
                                WHERE ProjectId = @projectId
                                  AND (CompositeAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR CompositeAssetUniqueID IN (
                                        SELECT CompositeAssetUniqueID FROM CompositeAssets
                                        WHERE ProjectId = @projectId
                                          AND SourceFileName <> ''
                                          AND SourceFileName{nameCollation} IN (
                                              SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                              WHERE ProjectId = @projectId
                                                AND SerializedFileName <> ''
                                                AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                                          )
                                    ));"
                            : @"DELETE FROM CompositeAssetParts
                                WHERE ProjectId = @projectId
                                  AND (CompositeAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                }

                {
                    var nameCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    DeleteIfTableExists(
                        conn,
                        tx,
                        projectId,
                        "CompositeAssets",
                        $@"DELETE FROM CompositeAssets
                          WHERE ProjectId = @projectId
                            AND (CompositeAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                              OR RootGameObjectAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                              OR (SourceFileName <> '' AND SourceFileName{nameCollation} IN (
                                  SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                  WHERE ProjectId = @projectId
                                    AND SerializedFileName <> ''
                                    AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                              )));");
                }

                if (TableExists(conn, tx, "ModelGroupMeshes"))
                {
                    var nameCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    var hasModelGroups = TableExists(conn, tx, "ModelGroups");
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        hasModelGroups
                            ? $@"DELETE FROM ModelGroupMeshes
                                WHERE ProjectId = @projectId
                                  AND (GroupAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR GroupAssetUniqueID IN (
                                        SELECT GroupAssetUniqueID FROM ModelGroups
                                        WHERE ProjectId = @projectId
                                          AND SourceFileName <> ''
                                          AND SourceFileName{nameCollation} IN (
                                              SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                              WHERE ProjectId = @projectId
                                                AND SerializedFileName <> ''
                                                AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                                          )
                                    ));"
                            : @"DELETE FROM ModelGroupMeshes
                                WHERE ProjectId = @projectId
                                  AND (GroupAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                                    OR MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");
                }

                {
                    var nameCollation = caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                    DeleteIfTableExists(
                        conn,
                        tx,
                        projectId,
                        "ModelGroups",
                        $@"DELETE FROM ModelGroups
                          WHERE ProjectId = @projectId
                            AND (GroupAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                              OR RootGameObjectAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                              OR (SourceFileName <> '' AND SourceFileName{nameCollation} IN (
                                  SELECT SerializedFileName{nameCollation} FROM SourceFiles
                                  WHERE ProjectId = @projectId
                                    AND SerializedFileName <> ''
                                    AND Id IN (SELECT Id FROM temp._inv_sem_sources)
                              )));");
                }

                DeleteIfTableExists(
                    conn,
                    tx,
                    projectId,
                    "AnimationClipTargets",
                    @"DELETE FROM AnimationClipTargets
                      WHERE ProjectId = @projectId
                        AND (ClipAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR AvatarAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets)
                          OR MeshAssetUniqueID IN (SELECT UniqueID FROM temp._inv_sem_assets));");

                if (hasAssets)
                {
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        @"DELETE FROM Assets
                          WHERE ProjectId = @projectId
                            AND SourceFileId IN (SELECT Id FROM temp._inv_dirty_sources);");
                }

                if (TableExists(conn, tx, "SourceFiles"))
                {
                    ExecuteProjectDelete(
                        conn,
                        tx,
                        projectId,
                        @"DELETE FROM SourceFiles
                          WHERE ProjectId = @projectId
                            AND Id IN (SELECT Id FROM temp._inv_dirty_sources);");
                }

                return removedPreviews;
            }
            finally
            {
                try
                {
                    using var dropCmd = conn.CreateCommand();
                    dropCmd.Transaction = tx;
                    dropCmd.CommandText = @"
                        DROP TABLE IF EXISTS temp._inv_dirty_sources;
                        DROP TABLE IF EXISTS temp._inv_sem_sources;
                        DROP TABLE IF EXISTS temp._inv_dirty_assets;
                        DROP TABLE IF EXISTS temp._inv_sem_assets;";
                    dropCmd.ExecuteNonQuery();
                }
                catch
                {
                    // Preserve the original failure when transaction teardown already aborted temp cleanup.
                }
            }
        }

        private static void DeleteIfTableExists(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            string tableName,
            string sql)
        {
            if (TableExists(conn, tx, tableName))
            {
                ExecuteProjectDelete(conn, tx, projectId, sql);
            }
        }

        private static void ExecuteProjectDelete(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.ExecuteNonQuery();
        }

        private static bool TableExists(SqliteConnection conn, SqliteTransaction? transaction, string tableName)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name;";
            cmd.Parameters.AddWithValue("@name", tableName);
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) > 0;
        }

        private static int ReadSchemaVersion(SqliteConnection conn, SqliteTransaction transaction, string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT Value FROM CacheSchema WHERE Key = @key LIMIT 1;";
            cmd.Parameters.AddWithValue("@key", key);
            var text = cmd.ExecuteScalar()?.ToString();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }

        private static void WriteSchemaVersion(SqliteConnection conn, SqliteTransaction transaction, string key, int version)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR REPLACE INTO CacheSchema (Key, Value) VALUES (@key, @value);";
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@value", version.ToString(CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }

        private static bool RunFullIntegrityCheck(SqliteConnection conn, out string detail)
        {
            var messages = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                {
                    messages.Add(reader.GetString(0));
                }
            }

            if (messages.Count == 1 && string.Equals(messages[0], "ok", StringComparison.OrdinalIgnoreCase))
            {
                detail = "ok";
                return true;
            }

            detail = messages.Count == 0
                ? "PRAGMA integrity_check returned no rows."
                : string.Join("; ", messages.Take(5));
            return false;
        }

        private static bool VerifyCoreSchemaConsistency(SqliteConnection conn, out string? failureReason)
        {
            failureReason = null;
            foreach (var table in RequiredCoreTables)
            {
                if (!TableExists(conn, null, table))
                {
                    failureReason = $"SQLite index database is missing required table '{table}'.";
                    return false;
                }
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM CacheSchema WHERE Key = 'SemanticSchemaVersion' LIMIT 1;";
            var versionText = cmd.ExecuteScalar()?.ToString();
            if (!int.TryParse(versionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                || version != SQLiteProjectIndexCache.SemanticSchemaVersion)
            {
                failureReason = $"SQLite index schema version mismatch: found '{versionText ?? "<null>"}', expected '{SQLiteProjectIndexCache.SemanticSchemaVersion}'.";
                return false;
            }

            return true;
        }

        private static bool RebuildCleanDatabase(string dbPath, SQLiteProjectIndexCache? cache)
        {
            try
            {
                var dir = Path.GetDirectoryName(dbPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (cache != null)
                {
                    cache.ForgetInitializedDatabase(dbPath);
                }

                using (var conn = SQLiteProjectIndexCache.CreateConnectionByDbPath(dbPath, pooling: false))
                {
                    using (var pragma = conn.CreateCommand())
                    {
                        pragma.CommandText = @"
                            PRAGMA journal_mode = WAL;
                            PRAGMA synchronous = NORMAL;
                            PRAGMA wal_autocheckpoint = 1000;";
                        pragma.ExecuteNonQuery();
                    }
                    SQLiteProjectIndexCache.CreateSchemaForRecovery(conn, cache?.CaseSensitivePaths ?? OperatingSystem.IsLinux());
                    if (!RunFullIntegrityCheck(conn, out _))
                    {
                        return false;
                    }
                }

                SQLiteProjectIndexCache.ClearConnectionPoolsForDb(dbPath);
                return File.Exists(dbPath);
            }
            catch
            {
                return false;
            }
        }

        private static bool TryCheckpointDatabaseWalTruncate(string dbPath)
        {
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 30
                };
                using var conn = new SqliteConnection(csb.ToString());
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryVacuumAndCheckpointDatabase(string dbPath)
        {
            try
            {
                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 30
                };
                using var conn = new SqliteConnection(csb.ToString());
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    PRAGMA wal_checkpoint(TRUNCATE);
                    VACUUM;
                    PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static long MeasureTotalDiskBytes(IReadOnlyList<string> roots)
        {
            long total = 0;
            for (int i = 0; i < roots.Count; i++)
            {
                var root = roots[i];
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (var file in EnumerateFilesSafe(root))
                {
                    try
                    {
                        total += new FileInfo(file).Length;
                    }
                    catch
                    {
                    }
                }
            }

            return total;
        }

        private static IEnumerable<string> EnumerateFilesSafe(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files;
                try
                {
                    files = Directory.GetFiles(dir);
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < files.Length; i++)
                {
                    yield return files[i];
                }

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(dir);
                }
                catch
                {
                    continue;
                }

                for (int i = 0; i < subDirs.Length; i++)
                {
                    stack.Push(subDirs[i]);
                }
            }
        }

        private static List<(string DirectoryPath, DateTime LastAccessUtc, long TotalBytes)> EnumerateDecompressedBundleDirectories(string decompressedRoot)
        {
            var result = new List<(string, DateTime, long)>();
            if (!Directory.Exists(decompressedRoot))
            {
                return result;
            }

            var seenDirs = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (var file in EnumerateFilesSafe(decompressedRoot))
            {
                var name = Path.GetFileName(file);
                if (!string.Equals(name, "blocks.bin", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var dir = Path.GetDirectoryName(file);
                if (string.IsNullOrWhiteSpace(dir) || !seenDirs.Add(dir))
                {
                    continue;
                }

                long dirBytes = 0;
                DateTime latestWrite = DateTime.MinValue;
                foreach (var dirFile in EnumerateFilesSafe(dir))
                {
                    if (TryGetFileMeta(dirFile, out var len, out var mtime))
                    {
                        dirBytes += len;
                        if (mtime > latestWrite)
                        {
                            latestWrite = mtime;
                        }
                    }
                }

                if (latestWrite == DateTime.MinValue)
                {
                    latestWrite = Directory.GetLastWriteTimeUtc(dir);
                }

                result.Add((dir, latestWrite, dirBytes));
            }

            return result;
        }

        private static bool TryGetFileMeta(string path, out long length, out DateTime lastWriteUtc)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    length = info.Length;
                    lastWriteUtc = info.LastWriteTimeUtc;
                    return true;
                }
            }
            catch
            {
            }

            length = 0;
            lastWriteUtc = DateTime.MinValue;
            return false;
        }

        private static bool IsInsideAnyRoot(IReadOnlyList<string> roots, string candidatePath, bool caseSensitive)
        {
            for (int i = 0; i < roots.Count; i++)
            {
                if (CacheObservabilityService.IsPathStrictlyInsideCacheRoot(roots[i], candidatePath, allowEqualRoot: false, caseSensitive))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryDeleteFileSafe(string path, out long reclaimedBytes)
        {
            reclaimedBytes = 0;
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                var info = new FileInfo(path);
                reclaimedBytes = info.Length;
                if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, info.Attributes & ~FileAttributes.ReadOnly);
                }
                File.Delete(path);
                return true;
            }
            catch
            {
                reclaimedBytes = 0;
                return false;
            }
        }
    }
}
