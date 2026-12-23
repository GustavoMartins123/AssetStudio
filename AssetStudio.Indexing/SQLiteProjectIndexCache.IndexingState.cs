using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public partial class SQLiteProjectIndexCache
    {
        internal void SaveIndexingProgress(
            string folderPath,
            string signature,
            ProjectScanResult scanResult,
            IndexingProgressUpdate update)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || scanResult == null || update == null)
            {
                return;
            }

            var dbPath = GetDbPath(folderPath);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                EnsureInitialized(folderPath);
                try
                {
                    using (AcquireDbWriteLock(dbPath))
                    {
                        using var conn = CreateConnectionByDbPath(dbPath);
                        using var transaction = conn.BeginTransaction();
                        var isLightweightProgressUpdate = update.NewlyReadFiles.Count == 0
                            && !IsTerminalIndexingStatus(update.Status)
                            && (string.Equals(update.Status, "connecting", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(update.Status, "saving_connections", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(update.Status, "building_structure", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(update.Status, "saving_index", StringComparison.OrdinalIgnoreCase));

                        long projectId;
                        var signatureChanged = false;
                        if (isLightweightProgressUpdate)
                        {
                            var existingId = FindProjectId(conn, transaction, folderPath, signature, _caseSensitivePaths);
                            if (existingId.HasValue)
                            {
                                projectId = existingId.Value;
                            }
                            else
                            {
                                InvalidateProjectIdCacheForDb(dbPath);
                                projectId = EnsureProject(conn, transaction, folderPath, signature, scanResult, _caseSensitivePaths, out signatureChanged);
                            }
                        }
                        else
                        {
                            InvalidateProjectIdCacheForDb(dbPath);
                            projectId = EnsureProject(conn, transaction, folderPath, signature, scanResult, _caseSensitivePaths, out signatureChanged);
                        }

                        if (signatureChanged)
                        {
                            MmapProjectIndexSidecar.TryDeleteFileQuietly(MmapProjectIndexSidecar.GetSidecarPath(dbPath));
                            InvalidateStalePreviewsForChangedProject(conn, transaction, projectId, folderPath, scanResult, signatureChanged: true);
                        }

                        if (update.ProcessedFiles == 0
                            && update.NewlyReadFiles.Count == 0
                            && string.Equals(update.Status, "running", StringComparison.OrdinalIgnoreCase))
                        {
                            using var clearCmd = conn.CreateCommand();
                            clearCmd.Transaction = transaction;
                            clearCmd.CommandText = "DELETE FROM IndexingReadFiles WHERE ProjectId = @projectId";
                            clearCmd.Parameters.AddWithValue("@projectId", projectId);
                            clearCmd.ExecuteNonQuery();
                        }

                        UpsertProjectIndexingStateRow(
                            conn,
                            transaction,
                            projectId,
                            update.Status ?? string.Empty,
                            update.TotalFiles,
                            update.ProcessedFiles,
                            update.PendingFiles,
                            update.PercentComplete,
                            update.CurrentFile ?? string.Empty,
                            update.LastReadFile ?? string.Empty,
                            IsTerminalIndexingStatus(update.Status));

                        if (update.NewlyReadFiles.Count > 0)
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.Transaction = transaction;
                            cmd.CommandText = @"
                                INSERT INTO IndexingReadFiles (ProjectId, FilePath, FileName, ReadOrder, Status)
                                VALUES (@projectId, @filePath, @fileName, @readOrder, 'read')
                                ON CONFLICT(ProjectId, FilePath)
                                DO UPDATE SET
                                    FileName = excluded.FileName,
                                    ReadOrder = excluded.ReadOrder,
                                    ReadAt = CURRENT_TIMESTAMP,
                                    Status = excluded.Status";

                            var pProjectId = cmd.Parameters.Add("@projectId", SqliteType.Integer);
                            var pFilePath = cmd.Parameters.Add("@filePath", SqliteType.Text);
                            var pFileName = cmd.Parameters.Add("@fileName", SqliteType.Text);
                            var pReadOrder = cmd.Parameters.Add("@readOrder", SqliteType.Integer);
                            cmd.Prepare();
                            pProjectId.Value = projectId;

                            var firstReadOrder = Math.Max(1, update.ProcessedFiles - update.NewlyReadFiles.Count + 1);
                            for (var i = 0; i < update.NewlyReadFiles.Count; i++)
                            {
                                var filePath = update.NewlyReadFiles[i] ?? string.Empty;
                                pFilePath.Value = filePath;
                                pFileName.Value = Path.GetFileName(filePath);
                                pReadOrder.Value = firstReadOrder + i;
                                cmd.ExecuteNonQuery();
                            }
                        }

                        transaction.Commit();
                        CacheProjectId(dbPath, folderPath, signature, projectId);
                        if (!isLightweightProgressUpdate || signatureChanged)
                        {
                            NotifyDatabaseMutated(dbPath);
                        }
                        return;
                    }
                }
                catch (SqliteException ex) when (IsSqliteCorruptionException(ex) && attempt == 0)
                {
                    TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while saving indexing progress: {ex.Message}", ex);
                }
                catch (Exception ex)
                {
                    RecordClassifiedException("SqliteIndex", dbPath, ex);
                    Logger.Warning($"Failed to save indexing progress: {ex.Message}");
                    return;
                }
            }
        }

        internal ProjectIndexingState? LoadIndexingState(string folderPath, string signature)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var projectId = TryGetOrResolveProjectId(conn, null, dbPath, folderPath, signature, out var fromCache);
                    if (projectId == null)
                    {
                        return null;
                    }

                    var state = LoadIndexingState(conn, null, projectId.Value);
                    if (state == null && fromCache)
                    {
                        var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                        if (verifiedProjectId == null)
                        {
                            return null;
                        }

                        if (verifiedProjectId.Value != projectId.Value)
                        {
                            state = LoadIndexingState(conn, null, verifiedProjectId.Value);
                        }
                    }

                    return state;
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsDatabaseBusy(ex))
            {
                return null;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while loading indexing state: {ex.Message}", ex);
                EnsureInitializedByDbPath(dbPath);
                return null;
            }
            catch (Exception ex)
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to load indexing progress: {ex.Message}");
                return null;
            }
        }

        internal ProjectIndexingState? LoadLatestIndexingState(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            var dbPath = GetDbPath(folderPath);
            // Fast, read-only lookup for project list cards: never create empty DBs, take a DB write lock,
            // run schema DDL, or scan full B-trees when displaying saved project metadata.
            if (!File.Exists(dbPath))
            {
                return null;
            }

            try
            {
                var info = new FileInfo(dbPath);
                if (info.Length == 0 || !HasValidSqliteHeader(dbPath))
                {
                    return null;
                }

                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var projectId = FindLatestProjectId(conn, null, folderPath, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return null;
                    }

                    return LoadIndexingState(conn, null, projectId.Value, includeReadFilePaths: false);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsDatabaseBusy(ex))
            {
                return null;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                return null;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 1)
            {
                // Older/incomplete DB missing v16 columns/tables; defer schema upgrade until the project is opened.
                return null;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to load latest indexing progress: {ex.Message}");
                return null;
            }
        }

        private static ProjectIndexingState? LoadIndexingState(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            bool includeReadFilePaths = true)
        {
            ProjectIndexingState? state = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = @"
                    SELECT Status, TotalFiles, ProcessedFiles, PendingFiles, PercentComplete,
                           CurrentFile, LastReadFile, StartedAt, UpdatedAt, CompletedAt
                    FROM ProjectIndexingState
                    WHERE ProjectId = @projectId
                    LIMIT 1";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    state = new ProjectIndexingState
                    {
                        Status = reader.GetString(0),
                        TotalFiles = reader.GetInt32(1),
                        ProcessedFiles = reader.GetInt32(2),
                        PendingFiles = reader.GetInt32(3),
                        PercentComplete = reader.GetDouble(4),
                        CurrentFile = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                        LastReadFile = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                        StartedAt = ReadNullableDateTime(reader, 7),
                        UpdatedAt = ReadNullableDateTime(reader, 8),
                        CompletedAt = ReadNullableDateTime(reader, 9)
                    };
                }
            }

            if (state == null)
            {
                return null;
            }

            if (IsSemanticReadyStatus(state.Status)
                && !HasAnyMaterialSemanticRelations(conn, transaction, projectId))
            {
                state = new ProjectIndexingState
                {
                    Status = "connections_failed",
                    TotalFiles = state.TotalFiles,
                    ProcessedFiles = state.ProcessedFiles,
                    PendingFiles = state.PendingFiles,
                    PercentComplete = state.PercentComplete,
                    CurrentFile = "Saved connections missing",
                    LastReadFile = string.Empty,
                    StartedAt = state.StartedAt,
                    UpdatedAt = state.UpdatedAt,
                    CompletedAt = null
                };
            }

            if (includeReadFilePaths)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = @"
                    SELECT FilePath
                    FROM IndexingReadFiles
                    WHERE ProjectId = @projectId
                    ORDER BY ReadOrder, Id";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    state.ReadFiles.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
                }

                return state;
            }

            var readFileCount = 0;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = transaction;
                countCmd.CommandText = "SELECT COUNT(*) FROM IndexingReadFiles WHERE ProjectId = @projectId";
                countCmd.Parameters.AddWithValue("@projectId", projectId);
                readFileCount = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0);
            }

            if (readFileCount > 0)
            {
                state = new ProjectIndexingState
                {
                    Status = state.Status,
                    TotalFiles = state.TotalFiles,
                    ProcessedFiles = state.ProcessedFiles,
                    PendingFiles = state.PendingFiles,
                    PercentComplete = state.PercentComplete,
                    CurrentFile = state.CurrentFile,
                    LastReadFile = state.LastReadFile,
                    StartedAt = state.StartedAt,
                    UpdatedAt = state.UpdatedAt,
                    CompletedAt = state.CompletedAt,
                    ReadFileCount = readFileCount
                };
            }

            return state;
        }

        private static bool IsSemanticReadyStatus(string? status)
        {
            return string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "building_structure", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_failed", StringComparison.OrdinalIgnoreCase);
        }

        internal bool CanUseSemanticRelationCache(string folderPath, string signature)
        {
            var status = GetOrResolveSemanticCacheStatus(folderPath, signature);
            return status.HasRelations && IsSemanticReadyStatus(status.IndexingStatus);
        }

        internal bool HasCompletedLazyStructureStatus(string folderPath, string signature)
        {
            var status = GetOrResolveSemanticCacheStatus(folderPath, signature);
            return status.HasRelations
                && string.Equals(status.IndexingStatus, "structure_completed", StringComparison.OrdinalIgnoreCase);
        }

        internal CachedSemanticCacheStatus GetOrResolveSemanticCacheStatus(string folderPath, string signature)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return default;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            var cacheKey = BuildProjectIdCacheKey(dbPath, folderPath, signature);
            var currentGen = GetDatabaseWriteGeneration(dbPath);
            if (_semanticStatusCache.TryGetValue(cacheKey, out var cached)
                && cached.WriteGeneration == currentGen)
            {
                return cached;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var projectId = TryGetOrResolveProjectId(conn, null, dbPath, folderPath, signature, out var fromCache);
                    if (projectId == null)
                    {
                        var empty = new CachedSemanticCacheStatus(string.Empty, false, currentGen);
                        _semanticStatusCache[cacheKey] = empty;
                        return empty;
                    }

                    var indexingStatus = LoadProjectIndexingStatusFast(conn, null, projectId.Value);
                    var hasRelations = HasAnyMaterialSemanticRelations(conn, null, projectId.Value);
                    if (!hasRelations && string.IsNullOrEmpty(indexingStatus) && fromCache)
                    {
                        var verifiedProjectId = ReverifyProjectId(conn, null, dbPath, folderPath, signature);
                        if (verifiedProjectId == null)
                        {
                            var empty = new CachedSemanticCacheStatus(string.Empty, false, currentGen);
                            _semanticStatusCache[cacheKey] = empty;
                            return empty;
                        }

                        if (verifiedProjectId.Value != projectId.Value)
                        {
                            indexingStatus = LoadProjectIndexingStatusFast(conn, null, verifiedProjectId.Value);
                            hasRelations = HasAnyMaterialSemanticRelations(conn, null, verifiedProjectId.Value);
                        }
                    }

                    var resolved = new CachedSemanticCacheStatus(indexingStatus, hasRelations, GetDatabaseWriteGeneration(dbPath));
                    _semanticStatusCache[cacheKey] = resolved;
                    return resolved;
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsDatabaseBusy(ex))
            {
                return default;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                _semanticStatusCache.TryRemove(cacheKey, out _);
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while inspecting semantic relation cache status: {ex.Message}", ex);
                EnsureInitializedByDbPath(dbPath);
                return default;
            }
            catch (Exception ex)
            {
                EvictProjectIdCacheEntry(dbPath, folderPath, signature);
                _semanticStatusCache.TryRemove(cacheKey, out _);
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to inspect semantic relation cache status: {ex.Message}");
                return default;
            }
        }

        private static string LoadProjectIndexingStatusFast(SqliteConnection conn, SqliteTransaction? transaction, long projectId)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT Status FROM ProjectIndexingState WHERE ProjectId = @projectId LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
        }

        private static bool HasAnyMaterialSemanticRelations(SqliteConnection conn, SqliteTransaction? transaction, long projectId)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT
                    CASE
                        WHEN EXISTS (SELECT 1 FROM MeshMaterialResolvedCache WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM MeshMaterials WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM MaterialCache WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM MaterialTextures WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM AnimationClipTargets WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM ModelGroups WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM ModelGroupMeshes WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM CompositeAssets WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        WHEN EXISTS (SELECT 1 FROM AssetEdges WHERE ProjectId = @projectId LIMIT 1) THEN 1
                        ELSE 0
                    END";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0) != 0;
        }

        private static void SaveProjectIndexingState(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string status,
            int processed,
            int total,
            string stage,
            bool completed)
        {
            var safeTotal = Math.Max(1, total);
            var safeProcessed = Math.Clamp(processed, 0, safeTotal);
            var percent = Math.Min(100, Math.Max(0, safeProcessed * 100.0 / safeTotal));
            var safeStage = stage ?? string.Empty;

            UpsertProjectIndexingStateRow(
                conn,
                transaction,
                projectId,
                status ?? string.Empty,
                safeTotal,
                safeProcessed,
                Math.Max(0, safeTotal - safeProcessed),
                percent,
                safeStage,
                safeStage,
                completed);
        }

        private static void UpsertProjectIndexingStateRow(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string status,
            int totalFiles,
            int processedFiles,
            int pendingFiles,
            double percentComplete,
            string currentFile,
            string lastReadFile,
            bool completed)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO ProjectIndexingState (
                    ProjectId, Status, TotalFiles, ProcessedFiles, PendingFiles, PercentComplete,
                    CurrentFile, LastReadFile, StartedAt, UpdatedAt, CompletedAt)
                VALUES (
                    @projectId, @status, @totalFiles, @processedFiles, @pendingFiles, @percentComplete,
                    @currentFile, @lastReadFile, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, @completedAt)
                ON CONFLICT(ProjectId)
                DO UPDATE SET
                    Status = excluded.Status,
                    TotalFiles = excluded.TotalFiles,
                    ProcessedFiles = excluded.ProcessedFiles,
                    PendingFiles = excluded.PendingFiles,
                    PercentComplete = excluded.PercentComplete,
                    CurrentFile = excluded.CurrentFile,
                    LastReadFile = excluded.LastReadFile,
                    UpdatedAt = CURRENT_TIMESTAMP,
                    CompletedAt = excluded.CompletedAt";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@status", status);
            cmd.Parameters.AddWithValue("@totalFiles", totalFiles);
            cmd.Parameters.AddWithValue("@processedFiles", processedFiles);
            cmd.Parameters.AddWithValue("@pendingFiles", pendingFiles);
            cmd.Parameters.AddWithValue("@percentComplete", percentComplete);
            cmd.Parameters.AddWithValue("@currentFile", currentFile);
            cmd.Parameters.AddWithValue("@lastReadFile", lastReadFile);
            cmd.Parameters.AddWithValue("@completedAt", completed ? DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") : DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        internal bool HasCompletedIndexForSignature(string folderPath, string signature)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return false;
                    }

                    var status = LoadProjectIndexingStatusFast(conn, null, projectId.Value);
                    return !IsIncompleteIndexCacheStatus(status);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: dbPath);
                Logger.Warning(
                    $"[{classified.Code}] Failed to verify completed index state for '{dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                return false;
            }
        }

        internal static bool IsInterruptedOrIncompleteIndexingStatus(string? status)
        {
            return IsIncompleteIndexCacheStatus(status);
        }

        internal bool HasInterruptedIndexingState(
            string folderPath,
            string? expectedSignature,
            out ProjectIndexingState? state,
            out bool signatureMismatched)
        {
            state = null;
            signatureMismatched = false;
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return false;
            }

            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            if (!File.Exists(dbPath))
            {
                return false;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var latestProjectId = FindLatestProjectId(conn, null, folderPath, _caseSensitivePaths);
                    if (latestProjectId == null)
                    {
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(expectedSignature))
                    {
                        using var sigCmd = conn.CreateCommand();
                        sigCmd.CommandText = "SELECT SignatureHash FROM Projects WHERE Id = @projectId LIMIT 1;";
                        sigCmd.Parameters.AddWithValue("@projectId", latestProjectId.Value);
                        var storedSignature = sigCmd.ExecuteScalar()?.ToString() ?? string.Empty;
                        signatureMismatched = !string.Equals(storedSignature, expectedSignature, StringComparison.Ordinal);
                    }

                    state = LoadIndexingState(conn, null, latestProjectId.Value);
                    return state != null && IsIncompleteIndexCacheStatus(state.Status);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while inspecting interrupted indexing state: {ex.Message}", ex);
                return false;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                return false;
            }
        }

        internal bool TryRecoverInterruptedIndexing(string folderPath, string? expectedSignature = null)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return false;
            }

            if (!HasInterruptedIndexingState(folderPath, expectedSignature, out var state, out var signatureMismatched))
            {
                return false;
            }

            var dbPath = GetDbPath(folderPath);
            var idxPath = MmapProjectIndexSidecar.GetSidecarPath(dbPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    InvalidateReadConnectionPool(dbPath);
                    InvalidateProjectIdCacheForDb(dbPath);
                    MmapProjectIndexSidecar.DeleteSidecarFiles(dbPath);

                    using var conn = CreateConnectionByDbPath(dbPath);
                    using var tx = conn.BeginTransaction();
                    var projectId = FindLatestProjectId(conn, tx, folderPath, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return false;
                    }

                    DropSemanticStagingTables(conn, tx);
                    ClearIndexTablesForProject(conn, tx, projectId.Value, preserveSemanticRelations: false);

                    using (var clearPrevCmd = conn.CreateCommand())
                    {
                        clearPrevCmd.Transaction = tx;
                        clearPrevCmd.CommandText = @"
                            DELETE FROM PreviewCacheEntries WHERE ProjectId = @projectId;
                            DELETE FROM IndexingReadFiles WHERE ProjectId = @projectId;
                            DELETE FROM IndexingCheckpointFiles WHERE ProjectId = @projectId;
                            DELETE FROM IndexingCheckpoints WHERE ProjectId = @projectId;";
                        clearPrevCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        clearPrevCmd.ExecuteNonQuery();
                    }

                    DeleteTableRowsIfExists(conn, tx, "CacheArtifactEntries", projectId.Value);

                    UpsertProjectIndexingStateRow(
                        conn,
                        tx,
                        projectId.Value,
                        "failed",
                        Math.Max(0, state?.TotalFiles ?? 0),
                        0,
                        Math.Max(0, state?.TotalFiles ?? 0),
                        0.0,
                        signatureMismatched
                            ? "Recovered interrupted indexing with mismatched signature; rebuild required"
                            : "Recovered interrupted indexing; rebuild required",
                        string.Empty,
                        completed: false);

                    IncrementCommitGeneration(conn, tx);
                    tx.Commit();
                    NotifyDatabaseMutated(dbPath);
                }

                try
                {
                    _ = UnreadableFilesSidecar.Load(dbPath);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    UnreadableFilesSidecar.Delete(dbPath);
                }

                RecordDiagnostic(
                    CacheFailureKind.InterruptedIndexing,
                    "SqliteIndex",
                    dbPath,
                    $"Cleared partial index and stale sidecar after interrupted indexing state '{state?.Status ?? "unknown"}'"
                        + (signatureMismatched ? " (signature mismatch)" : string.Empty)
                        + ".",
                    recoveredAutomatically: true);
                MmapProjectIndexSidecar.CleanupOrphanedTempSidecars(idxPath);
                return true;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                return TryRecoverCorruptDatabase(dbPath, $"SQLite corruption during interrupted indexing recovery: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to recover interrupted indexing for '{folderPath}': {ex.Message}");
                return false;
            }
        }

        internal static void ClearIndexingCheckpointRows(SqliteConnection conn, SqliteTransaction transaction, long projectId)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                DELETE FROM IndexingCheckpointFiles WHERE ProjectId = @projectId;
                DELETE FROM IndexingCheckpoints WHERE ProjectId = @projectId;";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.ExecuteNonQuery();
        }

        public bool SaveIndexingCheckpoint(
            string folderPath,
            ProjectScanResult scanResult,
            string stage,
            IReadOnlyCollection<IndexingCheckpointFile> newlyCommittedFiles,
            IReadOnlyCollection<AssetHandle>? newlyCommittedHandles = null,
            string? unityVersion = null,
            bool clearPreviousFiles = false)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || scanResult == null)
            {
                return false;
            }

            var signature = GetFolderSignature(scanResult);
            var dbPath = GetDbPath(folderPath);
            var idxPath = MmapProjectIndexSidecar.GetSidecarPath(dbPath);
            EnsureInitialized(folderPath);

            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    EnsureIndexingCheckpointTables(conn, transaction: null);
                    InvalidateProjectIdCacheForDb(dbPath);

                    var scanLookup = BuildScanFileLookup(folderPath, scanResult, _caseSensitivePaths);
                    var normalizedStage = string.IsNullOrWhiteSpace(stage) ? "running" : stage.Trim();
                    var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                    using var tx = conn.BeginTransaction();
                    var projectId = EnsureProject(
                        conn,
                        tx,
                        folderPath,
                        signature,
                        scanResult,
                        _caseSensitivePaths,
                        out var signatureChanged,
                        unityVersion);

                    if (signatureChanged)
                    {
                        MmapProjectIndexSidecar.TryDeleteFileQuietly(idxPath);
                    }

                    if (clearPreviousFiles)
                    {
                        using var clearFilesCmd = conn.CreateCommand();
                        clearFilesCmd.Transaction = tx;
                        clearFilesCmd.CommandText = "DELETE FROM IndexingCheckpointFiles WHERE ProjectId = @projectId;";
                        clearFilesCmd.Parameters.AddWithValue("@projectId", projectId);
                        clearFilesCmd.ExecuteNonQuery();
                    }

                    if (newlyCommittedFiles != null && newlyCommittedFiles.Count > 0)
                    {
                        using var upsertFileCmd = conn.CreateCommand();
                        upsertFileCmd.Transaction = tx;
                        upsertFileCmd.CommandText = @"
                            INSERT INTO IndexingCheckpointFiles (
                                ProjectId, RelativePathKey, RelativePath, OriginalPath,
                                FileSize, LastWriteUtcTicks, ContentFingerprint, Stage, CommittedAtUtc)
                            VALUES (
                                @projectId, @relKey, @relPath, @origPath,
                                @fileSize, @lastWriteTicks, @fingerprint, @stage, @committedAt)
                            ON CONFLICT(ProjectId, RelativePathKey)
                            DO UPDATE SET
                                RelativePath = excluded.RelativePath,
                                OriginalPath = excluded.OriginalPath,
                                FileSize = excluded.FileSize,
                                LastWriteUtcTicks = excluded.LastWriteUtcTicks,
                                ContentFingerprint = excluded.ContentFingerprint,
                                Stage = excluded.Stage,
                                CommittedAtUtc = excluded.CommittedAtUtc;";
                        var pProjectId = upsertFileCmd.Parameters.Add("@projectId", SqliteType.Integer);
                        var pRelKey = upsertFileCmd.Parameters.Add("@relKey", SqliteType.Text);
                        var pRelPath = upsertFileCmd.Parameters.Add("@relPath", SqliteType.Text);
                        var pOrigPath = upsertFileCmd.Parameters.Add("@origPath", SqliteType.Text);
                        var pFileSize = upsertFileCmd.Parameters.Add("@fileSize", SqliteType.Integer);
                        var pLastWrite = upsertFileCmd.Parameters.Add("@lastWriteTicks", SqliteType.Integer);
                        var pFingerprint = upsertFileCmd.Parameters.Add("@fingerprint", SqliteType.Text);
                        var pStage = upsertFileCmd.Parameters.Add("@stage", SqliteType.Text);
                        var pCommittedAt = upsertFileCmd.Parameters.Add("@committedAt", SqliteType.Text);
                        upsertFileCmd.Prepare();
                        pProjectId.Value = projectId;

                        foreach (var file in newlyCommittedFiles)
                        {
                            if (file == null)
                            {
                                continue;
                            }

                            var relNormalized = (file.RelativePath ?? string.Empty).Replace('\\', '/');
                            if (string.IsNullOrEmpty(relNormalized) && !string.IsNullOrEmpty(file.OriginalPath))
                            {
                                relNormalized = NormalizeRelativeManifestPath(scanLookup.RootFullPath, file.OriginalPath, caseSensitive: true);
                            }

                            var relKey = _caseSensitivePaths ? relNormalized : relNormalized.ToUpperInvariant();
                            pRelKey.Value = relKey;
                            pRelPath.Value = relNormalized;
                            pOrigPath.Value = file.OriginalPath ?? string.Empty;
                            pFileSize.Value = file.FileSize;
                            pLastWrite.Value = file.LastWriteTimeUtcTicks;
                            pFingerprint.Value = file.ContentFingerprint ?? string.Empty;
                            pStage.Value = string.IsNullOrWhiteSpace(file.Stage) ? normalizedStage : file.Stage;
                            pCommittedAt.Value = file.CommittedAtUtc == default
                                ? nowUtc
                                : file.CommittedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
                            upsertFileCmd.ExecuteNonQuery();
                        }
                    }

                    if (newlyCommittedHandles != null && newlyCommittedHandles.Count > 0)
                    {
                        InsertSourceFilesAndAssets(
                            conn,
                            tx,
                            projectId,
                            folderPath,
                            scanLookup,
                            newlyCommittedHandles,
                            _caseSensitivePaths);
                    }

                    int committedCount;
                    using (var countCmd = conn.CreateCommand())
                    {
                        countCmd.Transaction = tx;
                        countCmd.CommandText = "SELECT COUNT(*) FROM IndexingCheckpointFiles WHERE ProjectId = @projectId;";
                        countCmd.Parameters.AddWithValue("@projectId", projectId);
                        committedCount = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
                    }

                    int totalFiles = Math.Max(committedCount, Math.Max(1, scanResult.TotalFiles));
                    using (var upsertCpCmd = conn.CreateCommand())
                    {
                        upsertCpCmd.Transaction = tx;
                        upsertCpCmd.CommandText = @"
                            INSERT INTO IndexingCheckpoints (ProjectId, FolderSignature, Stage, SchemaVersion, TotalFiles, UpdatedAtUtc)
                            VALUES (@projectId, @sig, @stage, @schemaVersion, @totalFiles, @updatedAt)
                            ON CONFLICT(ProjectId)
                            DO UPDATE SET
                                FolderSignature = excluded.FolderSignature,
                                Stage = excluded.Stage,
                                SchemaVersion = excluded.SchemaVersion,
                                TotalFiles = excluded.TotalFiles,
                                UpdatedAtUtc = excluded.UpdatedAtUtc;";
                        upsertCpCmd.Parameters.AddWithValue("@projectId", projectId);
                        upsertCpCmd.Parameters.AddWithValue("@sig", signature);
                        upsertCpCmd.Parameters.AddWithValue("@stage", normalizedStage);
                        upsertCpCmd.Parameters.AddWithValue("@schemaVersion", SemanticSchemaVersion);
                        upsertCpCmd.Parameters.AddWithValue("@totalFiles", totalFiles);
                        upsertCpCmd.Parameters.AddWithValue("@updatedAt", nowUtc);
                        upsertCpCmd.ExecuteNonQuery();
                    }

                    var lastFile = newlyCommittedFiles?.LastOrDefault()?.OriginalPath ?? string.Empty;
                    double pct = Math.Clamp(committedCount * 100.0 / totalFiles, 0.0, 99.9);
                    UpsertProjectIndexingStateRow(
                        conn,
                        tx,
                        projectId,
                        status: "running",
                        totalFiles: totalFiles,
                        processedFiles: committedCount,
                        pendingFiles: Math.Max(0, totalFiles - committedCount),
                        percentComplete: pct,
                        currentFile: normalizedStage,
                        lastReadFile: lastFile,
                        completed: false);

                    if (newlyCommittedHandles != null && newlyCommittedHandles.Count > 0)
                    {
                        IncrementCommitGeneration(conn, tx);
                    }

                    tx.Commit();
                    CacheProjectId(dbPath, folderPath, signature, projectId);
                    NotifyDatabaseMutated(dbPath);
                    return true;
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while saving indexing checkpoint: {ex.Message}", ex);
                return false;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to save indexing checkpoint for '{folderPath}': {ex.Message}");
                return false;
            }
        }

        public IndexingCheckpoint? LoadIndexingCheckpoint(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return null;
            }

            EnsureInitialized(folderPath);
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    var projectId = FindLatestProjectId(conn, null, folderPath, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return null;
                    }

                    string folderSignature;
                    string stage;
                    int schemaVersion;
                    int totalFiles;
                    DateTime updatedAtUtc;

                    using (var cpCmd = conn.CreateCommand())
                    {
                        cpCmd.CommandText = @"
                            SELECT FolderSignature, Stage, SchemaVersion, TotalFiles, UpdatedAtUtc
                            FROM IndexingCheckpoints
                            WHERE ProjectId = @projectId
                            LIMIT 1;";
                        cpCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        using var reader = cpCmd.ExecuteReader();
                        if (!reader.Read())
                        {
                            return null;
                        }

                        folderSignature = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                        stage = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        schemaVersion = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                        totalFiles = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                        var updatedText = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                        updatedAtUtc = DateTime.TryParse(updatedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                            ? parsed.ToUniversalTime()
                            : DateTime.MinValue;
                    }

                    var files = new List<IndexingCheckpointFile>();
                    using (var filesCmd = conn.CreateCommand())
                    {
                        filesCmd.CommandText = @"
                            SELECT RelativePath, OriginalPath, FileSize, LastWriteUtcTicks, ContentFingerprint, Stage, CommittedAtUtc
                            FROM IndexingCheckpointFiles
                            WHERE ProjectId = @projectId
                            ORDER BY RelativePathKey;";
                        filesCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        using var reader = filesCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            var committedText = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
                            var committedAt = DateTime.TryParse(committedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs)
                                ? parsedTs.ToUniversalTime()
                                : DateTime.MinValue;
                            files.Add(new IndexingCheckpointFile(
                                RelativePath: reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                                OriginalPath: reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                                FileSize: reader.IsDBNull(2) ? 0L : reader.GetInt64(2),
                                LastWriteTimeUtcTicks: reader.IsDBNull(3) ? 0L : reader.GetInt64(3),
                                ContentFingerprint: reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                                Stage: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                                CommittedAtUtc: committedAt));
                        }
                    }

                    return new IndexingCheckpoint
                    {
                        FolderPath = folderPath,
                        FolderSignature = folderSignature,
                        SchemaVersion = schemaVersion,
                        Stage = stage,
                        TotalFiles = totalFiles,
                        UpdatedAtUtc = updatedAtUtc,
                        CommittedFiles = files
                    };
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while loading indexing checkpoint: {ex.Message}", ex);
                return null;
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to load indexing checkpoint for '{folderPath}': {ex.Message}");
                return null;
            }
        }

        public IndexingResumePlan PlanResumableIndexing(
            string folderPath,
            ProjectScanResult currentScanResult,
            ContentFingerprintMode fingerprintMode = ContentFingerprintMode.Sampled)
        {
            ArgumentNullException.ThrowIfNull(currentScanResult);
            var manifest = ComputeFolderManifest(currentScanResult, _caseSensitivePaths, fingerprintMode);
            return PlanResumableIndexing(folderPath, manifest);
        }

        public IndexingResumePlan PlanResumableIndexing(string folderPath, FolderManifest currentManifest)
        {
            ArgumentNullException.ThrowIfNull(currentManifest);
            var checkpoint = LoadIndexingCheckpoint(folderPath);
            if (checkpoint == null || checkpoint.CommittedFiles.Count == 0)
            {
                return new IndexingResumePlan
                {
                    CanResume = false,
                    ResumeBlockedReason = "No committed indexing checkpoint exists.",
                    Checkpoint = checkpoint,
                    PendingFiles = currentManifest.Entries.ToList()
                };
            }

            if (checkpoint.SchemaVersion != SemanticSchemaVersion)
            {
                return new IndexingResumePlan
                {
                    CanResume = false,
                    ResumeBlockedReason = $"Checkpoint schema version {checkpoint.SchemaVersion} does not match current schema version {SemanticSchemaVersion}.",
                    Checkpoint = checkpoint,
                    PendingFiles = currentManifest.Entries.ToList(),
                    StaleCommittedFiles = checkpoint.CommittedFiles.ToList()
                };
            }

            var keyComparer = _caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var committedRelKeys = new HashSet<string>(keyComparer);
            var committedFullKeys = new HashSet<string>(keyComparer);
            var verifiedSourceDb = false;
            var dbPath = GetDbPath(folderPath);
            if (File.Exists(dbPath))
            {
                try
                {
                    using var lease = RentReadConnection(dbPath);
                    var conn = lease.Connection;
                    try
                    {
                        var projectId = !string.IsNullOrWhiteSpace(checkpoint.FolderSignature)
                            ? FindProjectId(conn, null, folderPath, checkpoint.FolderSignature, _caseSensitivePaths)
                            : FindLatestProjectId(conn, null, folderPath, _caseSensitivePaths);
                        if (projectId.HasValue)
                        {
                            var rootFull = string.IsNullOrWhiteSpace(currentManifest.RootPath)
                                ? string.Empty
                                : TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(currentManifest.RootPath));
                            using var sfCmd = conn.CreateCommand();
                            sfCmd.CommandText = @"
                                SELECT sf.RelativePath, sf.OriginalPath
                                FROM SourceFiles sf
                                WHERE sf.ProjectId = @projectId;";
                            sfCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            using var reader = sfCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                var rel = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                                var orig = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                                if (!string.IsNullOrWhiteSpace(rel))
                                {
                                    committedRelKeys.Add(rel.Replace('\\', '/'));
                                }
                                else if (!string.IsNullOrWhiteSpace(orig))
                                {
                                    committedRelKeys.Add(NormalizeRelativeManifestPath(rootFull, orig, caseSensitive: _caseSensitivePaths));
                                }

                                if (!string.IsNullOrWhiteSpace(orig))
                                {
                                    committedFullKeys.Add(NormalizeFolderPathKey(orig, _caseSensitivePaths));
                                }
                            }
                            verifiedSourceDb = true;
                        }
                    }
                    catch
                    {
                        lease.MarkUnhealthy();
                        throw;
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException)
                {
                    Logger.Warning($"Failed to verify committed SourceFiles for resumable indexing plan '{folderPath}': {ex.Message}");
                }
            }

            if (!verifiedSourceDb)
            {
                return new IndexingResumePlan
                {
                    CanResume = false,
                    ResumeBlockedReason = "Unable to verify committed SourceFiles rows matching the checkpoint signature.",
                    Checkpoint = checkpoint,
                    PendingFiles = currentManifest.Entries.ToList(),
                    StaleCommittedFiles = checkpoint.CommittedFiles.ToList()
                };
            }

            var committedByRel = new Dictionary<string, IndexingCheckpointFile>(checkpoint.CommittedFiles.Count, keyComparer);
            for (var i = 0; i < checkpoint.CommittedFiles.Count; i++)
            {
                var cpFile = checkpoint.CommittedFiles[i];
                var rel = cpFile.RelativePath.Replace('\\', '/');
                committedByRel[rel] = cpFile;
            }

            var skipped = new List<FolderManifestEntry>();
            var pending = new List<FolderManifestEntry>();
            var stale = new List<IndexingCheckpointFile>();
            var matchedKeys = new HashSet<string>(keyComparer);
            var missingCommittedCount = 0;

            for (var i = 0; i < currentManifest.Entries.Count; i++)
            {
                var entry = currentManifest.Entries[i];
                var relKey = entry.RelativePath.Replace('\\', '/');
                if (committedByRel.TryGetValue(relKey, out var committed))
                {
                    matchedKeys.Add(relKey);
                    bool fingerprintMatches = committed.FileSize == entry.Size
                        && committed.LastWriteTimeUtcTicks == entry.LastWriteTimeUtcTicks
                        && string.Equals(committed.ContentFingerprint, entry.ContentFingerprint, StringComparison.Ordinal);
                    bool hasCommittedRows = committedRelKeys.Contains(relKey)
                        || (!string.IsNullOrWhiteSpace(committed.OriginalPath)
                            && committedFullKeys.Contains(NormalizeFolderPathKey(committed.OriginalPath, _caseSensitivePaths)))
                        || (!string.IsNullOrWhiteSpace(entry.FullPath)
                            && committedFullKeys.Contains(NormalizeFolderPathKey(entry.FullPath, _caseSensitivePaths)));

                    if (fingerprintMatches && hasCommittedRows)
                    {
                        skipped.Add(entry);
                    }
                    else
                    {
                        if (fingerprintMatches && !hasCommittedRows)
                        {
                            missingCommittedCount++;
                        }
                        stale.Add(committed);
                        pending.Add(entry);
                    }
                }
                else
                {
                    pending.Add(entry);
                }
            }

            for (var i = 0; i < checkpoint.CommittedFiles.Count; i++)
            {
                var cpFile = checkpoint.CommittedFiles[i];
                var relKey = cpFile.RelativePath.Replace('\\', '/');
                if (!matchedKeys.Contains(relKey))
                {
                    stale.Add(cpFile);
                }
            }

            string? blockedReason = null;
            if (skipped.Count == 0)
            {
                blockedReason = missingCommittedCount > 0
                    ? "Checkpointed files are missing committed SourceFiles rows."
                    : "All checkpointed files changed or were removed.";
            }

            return new IndexingResumePlan
            {
                CanResume = skipped.Count > 0,
                ResumeBlockedReason = blockedReason,
                Checkpoint = checkpoint,
                SkippedCommittedFiles = skipped,
                PendingFiles = pending,
                StaleCommittedFiles = stale
            };
        }

        public bool FinalizeResumedIndexing(
            string folderPath,
            ProjectScanResult finalScanResult,
            string unityVersion,
            IReadOnlyCollection<AssetHandle>? remainingHandles = null,
            IReadOnlyCollection<string>? staleSourcePathsToRemove = null)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || finalScanResult == null)
            {
                return false;
            }

            var signature = GetFolderSignature(finalScanResult);
            var dbPath = GetDbPath(folderPath);
            var idxPath = MmapProjectIndexSidecar.GetSidecarPath(dbPath);
            var stagedIdxPath = string.Empty;
            EnsureInitialized(folderPath);

            var committedGeneration = 0L;
            var hasCommitted = false;
            try
            {
                long committedProjectId;
                long committedLastIndexedUtcTicks;
                long committedAssetCount;
                bool finalizeComplete;
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    EnsureIndexingCheckpointTables(conn, transaction: null);
                    InvalidateProjectIdCacheForDb(dbPath);

                    var scanLookup = BuildScanFileLookup(folderPath, finalScanResult, _caseSensitivePaths);
                    var resourceSnapshot = BuildResourceFileManifestSnapshot(finalScanResult, scanLookup.RootFullPath, _caseSensitivePaths);
                    var unreadableKeys = LoadUnreadableFileKeys(dbPath, folderPath, finalScanResult, _caseSensitivePaths);

                    SetTempStoreMode(conn, "FILE");
                    SetForeignKeysMode(conn, enabled: false);
                    try
                    {
                        using var tx = conn.BeginTransaction();
                        var projectId = EnsureProject(
                            conn,
                            tx,
                            folderPath,
                            signature,
                            finalScanResult,
                            _caseSensitivePaths,
                            out _,
                            unityVersion);

                        if (staleSourcePathsToRemove != null && staleSourcePathsToRemove.Count > 0)
                        {
                            var storedSources = LoadStoredSourceFiles(conn, tx, projectId);
                            var dirtyIds = ResolveMatchingSourceFileIds(folderPath, storedSources, staleSourcePathsToRemove, _caseSensitivePaths);
                            if (dirtyIds.Count > 0)
                            {
                                DeleteDirtySourceRowsAndAffectedData(
                                    conn,
                                    tx,
                                    projectId,
                                    dirtyIds,
                                    preserveSemanticRelations: false,
                                    requiresFullSemanticClear: false,
                                    caseSensitivePaths: _caseSensitivePaths);
                            }
                        }

                        if (remainingHandles != null && remainingHandles.Count > 0)
                        {
                            InsertSourceFilesAndAssets(
                                conn,
                                tx,
                                projectId,
                                folderPath,
                                scanLookup,
                                remainingHandles,
                                _caseSensitivePaths);
                        }

                        var postCommitSources = LoadStoredSourceFiles(conn, tx, projectId);
                        var missingFiles = FindMissingScanAssetFiles(
                            folderPath,
                            finalScanResult,
                            postCommitSources,
                            unreadableKeys.FullKeys,
                            unreadableKeys.RelKeys,
                            _caseSensitivePaths);
                        finalizeComplete = missingFiles.Count == 0;

                        using (var countCmd = conn.CreateCommand())
                        {
                            countCmd.Transaction = tx;
                            countCmd.CommandText = "SELECT COUNT(*) FROM Assets WHERE ProjectId = @projectId;";
                            countCmd.Parameters.AddWithValue("@projectId", projectId);
                            committedAssetCount = Convert.ToInt64(countCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
                        }

                        SaveResourceFileManifest(conn, tx, projectId, resourceSnapshot);

                        var totalFiles = Math.Max(1, finalScanResult.TotalFiles);
                        if (finalizeComplete)
                        {
                            SaveProjectIndexingState(
                                conn,
                                tx,
                                projectId,
                                "completed",
                                totalFiles,
                                totalFiles,
                                "Resumed indexing completed",
                                completed: true);
                            ClearIndexingCheckpointRows(conn, tx, projectId);
                        }
                        else
                        {
                            var sample = string.Join(", ", missingFiles.Take(3));
                            var processedFiles = Math.Clamp(totalFiles - missingFiles.Count, 0, totalFiles);
                            SaveProjectIndexingState(
                                conn,
                                tx,
                                projectId,
                                "failed",
                                processedFiles,
                                totalFiles,
                                $"Resumed indexing incomplete ({missingFiles.Count} missing)",
                                completed: false);
                            Logger.Warning(
                                $"Resumed indexing for '{folderPath}' committed available files, but {missingFiles.Count} asset file(s) lack committed SourceFiles rows (e.g. {sample}); leaving index incomplete.");
                        }

                        committedGeneration = IncrementCommitGeneration(conn, tx);
                        committedLastIndexedUtcTicks = DateTime.UtcNow.Ticks;
                        MmapProjectIndexSidecar.TryDeleteFileQuietly(idxPath);

                        tx.Commit();
                        hasCommitted = true;
                        committedProjectId = projectId;
                    }
                    finally
                    {
                        SetForeignKeysMode(conn, enabled: true);
                        SetTempStoreMode(conn, "MEMORY");
                    }

                    CacheProjectId(dbPath, folderPath, signature, committedProjectId);
                    NotifyDatabaseMutated(dbPath);
                    TryCheckpointWal(conn, "resumed indexing finalize");
                }

                if (finalizeComplete && committedAssetCount > 0)
                {
                    var outcome = StageAndPublishSidecarFromSqlite(
                        dbPath,
                        idxPath,
                        folderPath,
                        signature,
                        committedProjectId,
                        committedGeneration,
                        committedLastIndexedUtcTicks,
                        out stagedIdxPath);
                    if (outcome == SidecarPublishOutcome.Published)
                    {
                        stagedIdxPath = string.Empty;
                    }
                    else if (outcome == SidecarPublishOutcome.Failed)
                    {
                        TryDeleteSidecarIfGenerationMatches(dbPath, idxPath, committedGeneration);
                    }
                }

                MmapProjectIndexSidecar.CleanupOrphanedTempSidecars(idxPath);
                return finalizeComplete;
            }
            catch (SqliteException ex) when (IsSqliteCorruptionException(ex))
            {
                MmapProjectIndexSidecar.TryDeleteFileQuietly(idxPath);
                TryRecoverCorruptDatabase(dbPath, $"SQLite corruption while finalizing resumed indexing: {ex.Message}", ex);
                return false;
            }
            catch (Exception ex)
            {
                if (hasCommitted)
                {
                    TryDeleteSidecarIfGenerationMatchesQuietly(dbPath, idxPath, committedGeneration);
                }
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                Logger.Warning($"Failed to finalize resumed indexing for '{folderPath}': {ex.Message}");
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(stagedIdxPath))
                {
                    MmapProjectIndexSidecar.TryDeleteFileQuietly(stagedIdxPath);
                }

                MmapProjectIndexSidecar.CleanupOrphanedTempSidecars(idxPath);
            }
        }

        public bool ClearIndexingCheckpoint(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return false;
            }

            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return true;
            }

            EnsureInitialized(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    EnsureIndexingCheckpointTables(conn, transaction: null);
                    using var tx = conn.BeginTransaction();
                    var projectId = FindLatestProjectId(conn, tx, folderPath, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return true;
                    }

                    ClearIndexingCheckpointRows(conn, tx, projectId.Value);
                    tx.Commit();
                    NotifyDatabaseMutated(dbPath);
                    return true;
                }
            }
            catch (Exception ex)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                return false;
            }
        }

        private static void DeleteTableRowsIfExists(SqliteConnection conn, SqliteTransaction tx, string tableName, long projectId)
        {
            using var existsCmd = conn.CreateCommand();
            existsCmd.Transaction = tx;
            existsCmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name LIMIT 1;";
            existsCmd.Parameters.AddWithValue("@name", tableName);
            if (existsCmd.ExecuteScalar() == null)
            {
                return;
            }

            using var deleteCmd = conn.CreateCommand();
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = $"DELETE FROM {tableName} WHERE ProjectId = @projectId;";
            deleteCmd.Parameters.AddWithValue("@projectId", projectId);
            deleteCmd.ExecuteNonQuery();
        }

        private static (HashSet<string> FullKeys, HashSet<string> RelKeys) LoadUnreadableFileKeys(
            string dbPath,
            string folderPath,
            ProjectScanResult finalScanResult,
            bool caseSensitivePaths)
        {
            var comparer = caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var fullKeys = new HashSet<string>(comparer);
            var relKeys = new HashSet<string>(comparer);
            IReadOnlyList<UnreadableFileRecord> records;
            try
            {
                records = UnreadableFilesSidecar.Load(dbPath);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return (fullKeys, relKeys);
            }

            if (records.Count == 0)
            {
                return (fullKeys, relKeys);
            }

            var rootSource = !string.IsNullOrWhiteSpace(finalScanResult.RootPath) ? finalScanResult.RootPath : folderPath;
            var rootFull = string.IsNullOrWhiteSpace(rootSource)
                ? string.Empty
                : TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(rootSource));
            var scanByFull = new Dictionary<string, ScannedFileInfo>(finalScanResult.Files.Count, comparer);
            var scanByRel = new Dictionary<string, ScannedFileInfo>(finalScanResult.Files.Count, comparer);
            for (var i = 0; i < finalScanResult.Files.Count; i++)
            {
                var file = finalScanResult.Files[i];
                if (file == null || string.IsNullOrWhiteSpace(file.Path))
                {
                    continue;
                }

                scanByFull[NormalizeFolderPathKey(file.Path, caseSensitivePaths)] = file;
                scanByRel[NormalizeRelativeManifestPath(rootFull, file.Path, caseSensitivePaths)] = file;
            }

            for (var i = 0; i < records.Count; i++)
            {
                var rec = records[i];
                if (rec == null)
                {
                    continue;
                }

                ScannedFileInfo? matched = null;
                if (!string.IsNullOrWhiteSpace(rec.SourcePath))
                {
                    var srcFull = NormalizeFolderPathKey(rec.SourcePath, caseSensitivePaths);
                    var srcRel = NormalizeRelativeManifestPath(rootFull, rec.SourcePath, caseSensitivePaths);
                    if (!scanByFull.TryGetValue(srcFull, out matched))
                    {
                        scanByRel.TryGetValue(srcRel, out matched);
                    }
                }

                if (matched == null && !string.IsNullOrWhiteSpace(rec.Path))
                {
                    var pathFull = NormalizeFolderPathKey(rec.Path, caseSensitivePaths);
                    var pathRel = NormalizeRelativeManifestPath(rootFull, rec.Path, caseSensitivePaths);
                    if (!scanByFull.TryGetValue(pathFull, out matched))
                    {
                        scanByRel.TryGetValue(pathRel, out matched);
                    }
                }

                if (matched == null
                    || matched.Size != rec.SourceSize
                    || matched.LastWriteTimeUtcTicks != rec.SourceLastWriteUtcTicks)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(rec.SourcePath))
                {
                    fullKeys.Add(NormalizeFolderPathKey(rec.SourcePath, caseSensitivePaths));
                    relKeys.Add(NormalizeRelativeManifestPath(rootFull, rec.SourcePath, caseSensitivePaths));
                }

                if (!string.IsNullOrWhiteSpace(rec.Path))
                {
                    fullKeys.Add(NormalizeFolderPathKey(rec.Path, caseSensitivePaths));
                    relKeys.Add(NormalizeRelativeManifestPath(rootFull, rec.Path, caseSensitivePaths));
                }
            }

            return (fullKeys, relKeys);
        }

        private static List<string> FindMissingScanAssetFiles(
            string folderPath,
            ProjectScanResult finalScanResult,
            IReadOnlyList<StoredSourceFileEntry> committedSources,
            HashSet<string> unreadableFullKeys,
            HashSet<string> unreadableRelKeys,
            bool caseSensitivePaths)
        {
            var comparer = caseSensitivePaths ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var committedRelKeys = new HashSet<string>(committedSources.Count, comparer);
            var committedFullKeys = new HashSet<string>(committedSources.Count, comparer);
            for (var i = 0; i < committedSources.Count; i++)
            {
                var src = committedSources[i];
                var relKey = ResolveStoredSourceRelativeKey(folderPath, src, caseSensitivePaths);
                if (!string.IsNullOrEmpty(relKey))
                {
                    committedRelKeys.Add(relKey);
                }

                if (!string.IsNullOrWhiteSpace(src.OriginalPath))
                {
                    committedFullKeys.Add(NormalizeFolderPathKey(src.OriginalPath, caseSensitivePaths));
                }
            }

            var rootSource = !string.IsNullOrWhiteSpace(finalScanResult.RootPath) ? finalScanResult.RootPath : folderPath;
            var rootFull = string.IsNullOrWhiteSpace(rootSource)
                ? string.Empty
                : TrimTrailingDirectorySeparatorsPreservingRoot(GetFullPathOrOriginal(rootSource));

            var missing = new List<string>();
            for (var i = 0; i < finalScanResult.Files.Count; i++)
            {
                var file = finalScanResult.Files[i];
                if (file == null
                    || (file.Kind != ProjectFileKind.UnityBundle && file.Kind != ProjectFileKind.SerializedFile)
                    || string.IsNullOrWhiteSpace(file.Path))
                {
                    continue;
                }

                var relKey = NormalizeRelativeManifestPath(rootFull, file.Path, caseSensitivePaths);
                var fullKey = NormalizeFolderPathKey(file.Path, caseSensitivePaths);
                if (unreadableRelKeys.Contains(relKey) || unreadableFullKeys.Contains(fullKey))
                {
                    continue;
                }

                if (!committedRelKeys.Contains(relKey) && !committedFullKeys.Contains(fullKey))
                {
                    missing.Add(file.Path);
                }
            }

            return missing;
        }

        private static bool IsTerminalIndexingStatus(string? status)
        {
            return string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "connections_failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "structure_failed", StringComparison.OrdinalIgnoreCase);
        }
    }
}
