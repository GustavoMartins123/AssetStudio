using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public sealed class SourceFileExternalRecord
    {
        public long SourceFileId { get; init; }
        public string SourceSerializedFileName { get; init; } = string.Empty;
        public string SourceOriginalPath { get; init; } = string.Empty;
        public int ExternalIndex { get; init; }
        public string ExternalFileName { get; init; } = string.Empty;
        public string ExternalPathName { get; init; } = string.Empty;
        public string ExternalGuid { get; init; } = string.Empty;
    }

    public sealed class IndexedSceneRecord
    {
        public int SceneId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string ScenePath { get; init; } = string.Empty;
        public int BuildIndex { get; init; } = -1;
        public long EntrySourceFileId { get; init; }
        public string EntrySerializedFileName { get; init; } = string.Empty;
        public string EntryOriginalPath { get; init; } = string.Empty;
        public string ContainerKey { get; init; } = string.Empty;
        public string SourceKind { get; init; } = string.Empty;
        public int GameObjectCount { get; init; } = -1;
        public int RendererCount { get; init; } = -1;
    }

    public partial class SQLiteProjectIndexCache
    {
        public long? TryGetProjectId(string folderPath, string signature)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return null;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return null;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    return TryGetOrResolveProjectId(conn, null, dbPath, folderPath, signature, out _);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to resolve project id from SQLite: {ex.Message}");
                return null;
            }
        }

        public bool SaveSourceFileExternals(
            string folderPath,
            string signature,
            IReadOnlyList<SourceFileExternalRecord> externals,
            bool replaceExisting = true)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return false;
                    }

                    return SaveSourceFileExternalsOnConnection(conn, dbPath, projectId.Value, externals, replaceExisting);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save SourceFileExternals to SQLite: {ex.Message}");
                return false;
            }
        }

        public bool SaveSourceFileExternals(
            string folderPath,
            long projectId,
            IReadOnlyList<SourceFileExternalRecord> externals,
            bool replaceExisting = true)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || projectId <= 0)
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    return SaveSourceFileExternalsOnConnection(conn, dbPath, projectId, externals, replaceExisting);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save SourceFileExternals to SQLite: {ex.Message}");
                return false;
            }
        }

        public List<SourceFileExternalRecord> GetSourceFileExternals(
            string folderPath,
            string signature,
            string? sourceSerializedFileName = null)
        {
            var result = new List<SourceFileExternalRecord>();
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return result;
            }

            ExecuteProjectReadQuery(folderPath, signature, "SourceFileExternals", (conn, tx, projectId) =>
            {
                ReadSourceFileExternalsCore(conn, tx, projectId, sourceFileId: null, sourceSerializedFileName, result);
            });
            return result;
        }

        public List<SourceFileExternalRecord> GetSourceFileExternals(
            string folderPath,
            long projectId,
            long? sourceFileId = null,
            string? sourceSerializedFileName = null)
        {
            var result = new List<SourceFileExternalRecord>();
            if (string.IsNullOrWhiteSpace(folderPath) || projectId <= 0)
            {
                return result;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return result;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    ReadSourceFileExternalsCore(conn, null, projectId, sourceFileId, sourceSerializedFileName, result);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to read SourceFileExternals from SQLite: {ex.Message}");
            }

            return result;
        }

        public List<SourceFileExternalRecord> GetSourceFileExternals(
            int projectId,
            long? sourceFileId = null,
            string? sourceSerializedFileName = null)
        {
            var result = new List<SourceFileExternalRecord>();
            if (projectId <= 0)
            {
                return result;
            }

            var dbPath = TryFindDbPathForProjectId(projectId);
            if (string.IsNullOrEmpty(dbPath))
            {
                return result;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    ReadSourceFileExternalsCore(conn, null, projectId, sourceFileId, sourceSerializedFileName, result);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to read SourceFileExternals by project id from SQLite: {ex.Message}");
            }

            return result;
        }

        public ISceneDependencyIndex ForSource(string sourcePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
            return new ScopedSceneIndex(this, sourcePath);
        }

        private sealed class OwnerLeafComparer(StringComparer comparer) : IEqualityComparer<(string OwnerKey, string Leaf)>
        {
            public bool Equals((string OwnerKey, string Leaf) x, (string OwnerKey, string Leaf) y) =>
                comparer.Equals(x.OwnerKey, y.OwnerKey) && comparer.Equals(x.Leaf, y.Leaf);

            public int GetHashCode((string OwnerKey, string Leaf) obj) =>
                HashCode.Combine(
                    comparer.GetHashCode(obj.OwnerKey ?? string.Empty),
                    comparer.GetHashCode(obj.Leaf ?? string.Empty));
        }

        private readonly record struct FrontierNode(string OwnerKey, string Leaf, string OriginPath, string ExternalPath);

        private sealed class ReferenceSnapshot(StringComparer comparer)
        {
            private readonly Dictionary<string, List<(string Owner, string External)>> _referencesByLeaf = new(comparer);

            public void Remember(string leaf, string owner, string external)
            {
                if (string.IsNullOrEmpty(leaf))
                    return;
                if (!_referencesByLeaf.TryGetValue(leaf, out var list))
                {
                    list = new List<(string Owner, string External)>(1);
                    _referencesByLeaf[leaf] = list;
                }
                for (var i = 0; i < list.Count; i++)
                {
                    if (comparer.Equals(list[i].Owner, owner) && comparer.Equals(list[i].External, external))
                        return;
                }
                list.Add((owner, external));
            }

            public bool Matches(string leaf, string candidate, string? defaultSourcePath)
            {
                if (_referencesByLeaf.TryGetValue(leaf, out var list) && list.Count > 0)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (UnityPlayerScope.MatchesReference(list[i].Owner, list[i].External, candidate))
                            return true;
                    }
                    return false;
                }

                return defaultSourcePath == null || UnityPlayerScope.IsSamePlayer(defaultSourcePath, candidate);
            }
        }

        private sealed class ReferenceSnapshotSlot
        {
            public ReferenceSnapshot? Value;
        }

        private readonly struct ScopedSceneIndex(SQLiteProjectIndexCache cache, string? sourcePath) : ISceneDependencyIndex
        {
            private readonly ReferenceSnapshotSlot _lastSnapshot = new();

            internal string? SourcePath => sourcePath;

            internal void PublishSnapshot(ReferenceSnapshot snapshot) =>
                Volatile.Write(ref _lastSnapshot.Value, snapshot);

            internal bool Matches(string leaf, string candidate)
            {
                var snapshot = Volatile.Read(ref _lastSnapshot.Value);
                return snapshot != null
                    ? snapshot.Matches(leaf, candidate, sourcePath)
                    : sourcePath == null || UnityPlayerScope.IsSamePlayer(sourcePath, candidate);
            }

            public List<string> GetTransitiveExternalFileNames(
                string folderPath, string signature, IEnumerable<string> seedSourceFiles, int maxDepth) =>
                cache.GetTransitiveExternalFileNames(folderPath, signature, seedSourceFiles, maxDepth, this);

            public Dictionary<string, string> GetSourceFilePathsByNames(
                string folderPath, string signature, IEnumerable<string> serializedFileNames) =>
                cache.GetSourceFilePathsByNames(folderPath, signature, serializedFileNames, this);
        }

        public List<string> GetTransitiveExternalFileNames(
            string folderPath,
            string signature,
            IEnumerable<string> seedSourceFiles,
            int maxDepth = 4) =>
            GetTransitiveExternalFileNames(folderPath, signature, seedSourceFiles, maxDepth, null);

        private List<string> GetTransitiveExternalFileNames(
            string folderPath, string signature, IEnumerable<string> seedSourceFiles, int maxDepth, ScopedSceneIndex? scope)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature) || seedSourceFiles == null || maxDepth <= 0)
            {
                return result;
            }

            ExecuteProjectReadQuery(folderPath, signature, "transitive SourceFileExternals", (conn, tx, projectId) =>
            {
                result.AddRange(ComputeTransitiveExternalFileNamesCore(conn, tx, projectId, seedSourceFiles, maxDepth, scope));
            });
            return result;
        }

        public List<string> GetTransitiveExternalFileNames(
            string folderPath,
            long projectId,
            IEnumerable<string> seedSourceFiles,
            int maxDepth = 4)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || projectId <= 0 || seedSourceFiles == null || maxDepth <= 0)
            {
                return new List<string>();
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return new List<string>();
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    return ComputeTransitiveExternalFileNamesCore(conn, null, projectId, seedSourceFiles, maxDepth);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to resolve transitive SourceFileExternals from SQLite: {ex.Message}");
                return new List<string>();
            }
        }

        public List<string> GetTransitiveExternalFileNames(
            string folderPath,
            int projectId,
            IEnumerable<string> seedSourceFiles,
            int maxDepth = 4)
        {
            return GetTransitiveExternalFileNames(folderPath, (long)projectId, seedSourceFiles, maxDepth);
        }

        public List<string> GetTransitiveExternalFileNames(
            int projectId,
            IEnumerable<string> seedSourceFiles,
            int maxDepth = 4)
        {
            if (projectId <= 0 || seedSourceFiles == null || maxDepth <= 0)
            {
                return new List<string>();
            }

            var dbPath = TryFindDbPathForProjectId(projectId);
            if (string.IsNullOrEmpty(dbPath))
            {
                return new List<string>();
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    return ComputeTransitiveExternalFileNamesCore(conn, null, projectId, seedSourceFiles, maxDepth);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to resolve transitive SourceFileExternals by project id: {ex.Message}");
                return new List<string>();
            }
        }

        public bool SaveScenes(
            string folderPath,
            string signature,
            IReadOnlyList<IndexedSceneRecord> scenes,
            bool replaceExisting = true)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return false;
                    }

                    return SaveScenesOnConnection(conn, dbPath, projectId.Value, scenes, replaceExisting);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save Scenes to SQLite: {ex.Message}");
                return false;
            }
        }

        public bool SaveScenes(
            string folderPath,
            long projectId,
            IReadOnlyList<IndexedSceneRecord> scenes,
            bool replaceExisting = true)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || projectId <= 0)
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var conn = CreateConnectionByDbPath(dbPath);
                    return SaveScenesOnConnection(conn, dbPath, projectId, scenes, replaceExisting);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save Scenes to SQLite: {ex.Message}");
                return false;
            }
        }

        public List<IndexedSceneRecord> GetIndexedScenes(string folderPath, string signature)
        {
            var result = new List<IndexedSceneRecord>();
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
            {
                return result;
            }

            ExecuteProjectReadQuery(folderPath, signature, "Scenes", (conn, tx, projectId) =>
            {
                ReadIndexedScenesCore(conn, tx, projectId, result);
            });
            return result;
        }

        public List<IndexedSceneRecord> GetIndexedScenes(string folderPath, long projectId)
        {
            var result = new List<IndexedSceneRecord>();
            if (string.IsNullOrWhiteSpace(folderPath) || projectId <= 0)
            {
                return result;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);
            if (!File.Exists(dbPath))
            {
                return result;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    ReadIndexedScenesCore(conn, null, projectId, result);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load Scenes from SQLite: {ex.Message}");
            }

            return result;
        }

        public List<IndexedSceneRecord> GetIndexedScenes(string folderPath, int projectId)
        {
            return GetIndexedScenes(folderPath, (long)projectId);
        }

        public List<IndexedSceneRecord> GetIndexedScenes(int projectId)
        {
            var result = new List<IndexedSceneRecord>();
            if (projectId <= 0)
            {
                return result;
            }

            var dbPath = TryFindDbPathForProjectId(projectId);
            if (string.IsNullOrEmpty(dbPath))
            {
                return result;
            }

            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    ReadIndexedScenesCore(conn, null, projectId, result);
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load Scenes by project id from SQLite: {ex.Message}");
            }

            return result;
        }

        private readonly ConcurrentDictionary<long, string> _dbPathByProjectId = new();

        public Dictionary<string, string> GetSourceFilePathsByNames(
            string folderPath,
            string signature,
            IEnumerable<string> serializedFileNames) =>
            GetSourceFilePathsByNames(folderPath, signature, serializedFileNames, null);

        private Dictionary<string, string> GetSourceFilePathsByNames(
            string folderPath, string signature, IEnumerable<string> serializedFileNames, ScopedSceneIndex? scope)
        {
            var result = new Dictionary<string, string>(_pathComparer);
            var ambiguous = new HashSet<string>(_pathComparer);

            void RecordPath(string name, string matchLeaf, string path)
            {
                if (ambiguous.Contains(name) || (scope is { } view && !view.Matches(matchLeaf, path)))
                    return;
                if (!result.TryGetValue(name, out var previous))
                    result.Add(name, path);
                else if (!_pathComparer.Equals(previous, path))
                {
                    result.Remove(name);
                    ambiguous.Add(name);
                    Logger.Warning($"Scene dependency '{name}' has multiple matching origins. No file was selected.");
                }
            }
            if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature) || serializedFileNames == null)
            {
                return result;
            }

            var requested = new HashSet<string>(_pathComparer);
            var requestedBareLeaves = new HashSet<string>(_pathComparer);
            var requestedList = new List<string>();
            var requestedFullPathsByLeaf = new Dictionary<string, List<string>>(_pathComparer);
            var totalRequestedKeys = 0;
            foreach (var raw in serializedFileNames)
            {
                var leaf = NormalizeExternalLeafName(raw);
                if (string.IsNullOrEmpty(leaf))
                {
                    continue;
                }

                bool isPath = raw.AsSpan().IndexOfAny('/', '\\') >= 0;
                if (isPath)
                {
                    if (!requestedFullPathsByLeaf.TryGetValue(leaf, out var pathList))
                    {
                        pathList = new List<string>(1);
                        requestedFullPathsByLeaf[leaf] = pathList;
                    }
                    if (!pathList.Contains(raw, _pathComparer))
                    {
                        pathList.Add(raw);
                        totalRequestedKeys++;
                    }
                }
                else if (requestedBareLeaves.Add(leaf))
                {
                    totalRequestedKeys++;
                }

                if (requested.Add(leaf))
                {
                    requestedList.Add(leaf);
                }
            }

            if (requestedList.Count == 0)
            {
                return result;
            }

            ExecuteProjectReadQuery(folderPath, signature, "SourceFile paths by name", (conn, tx, projectId) =>
            {
                const int chunkSize = 400;
                var collation = _caseSensitivePaths ? string.Empty : " COLLATE NOCASE";

                void RecordLeafOrFullPath(string leafName, string origPath)
                {
                    if (requestedFullPathsByLeaf.TryGetValue(leafName, out var fullPaths))
                    {
                        var normalizedOrig = NormalizeFolderPathKey(origPath, _caseSensitivePaths);
                        for (var i = 0; i < fullPaths.Count; i++)
                        {
                            var rawKey = fullPaths[i];
                            if (string.Equals(NormalizeFolderPathKey(rawKey, _caseSensitivePaths), normalizedOrig, _pathComparison))
                            {
                                RecordPath(rawKey, leafName, origPath);
                            }
                        }
                    }

                    if (requestedBareLeaves.Contains(leafName))
                    {
                        RecordPath(leafName, leafName, origPath);
                    }
                }

                void ConsumeRow(SqliteDataReader reader)
                {
                    var sfName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var origPath = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(origPath))
                    {
                        return;
                    }

                    var normalizedSf = NormalizeExternalLeafName(sfName);
                    if (!string.IsNullOrEmpty(normalizedSf) && requested.Contains(normalizedSf))
                    {
                        RecordLeafOrFullPath(normalizedSf, origPath);
                    }

                    var origLeaf = NormalizeExternalLeafName(origPath);
                    if (!string.IsNullOrEmpty(origLeaf) && requested.Contains(origLeaf))
                    {
                        RecordLeafOrFullPath(origLeaf, origPath);
                    }
                }

                SqliteCommand? fullChunkCmd = null;
                SqliteParameter[]? fullChunkParams = null;
                try
                {
                    for (var offset = 0; offset < requestedList.Count; offset += chunkSize)
                    {
                        var chunkCount = Math.Min(chunkSize, requestedList.Count - offset);
                        if (chunkCount == chunkSize)
                        {
                            if (fullChunkCmd == null)
                            {
                                fullChunkCmd = CreateSourceFilePathsByNamesCommand(conn, tx, projectId, chunkSize, collation, out fullChunkParams);
                                fullChunkCmd.Prepare();
                            }

                            for (var i = 0; i < chunkSize; i++)
                            {
                                fullChunkParams![i].Value = requestedList[offset + i];
                            }

                            using var reader = fullChunkCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeRow(reader);
                            }
                        }
                        else
                        {
                            using var tailCmd = CreateSourceFilePathsByNamesCommand(conn, tx, projectId, chunkCount, collation, out var tailParams);
                            for (var i = 0; i < chunkCount; i++)
                            {
                                tailParams[i].Value = requestedList[offset + i];
                            }

                            using var reader = tailCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeRow(reader);
                            }
                        }
                    }
                }
                finally
                {
                    fullChunkCmd?.Dispose();
                }

                if (result.Count + ambiguous.Count < totalRequestedKeys)
                {
                    var missing = new List<string>();
                    for (var i = 0; i < requestedList.Count; i++)
                    {
                        var leaf = requestedList[i];
                        bool hasMissing = requestedBareLeaves.Contains(leaf)
                            && !result.ContainsKey(leaf)
                            && !ambiguous.Contains(leaf);
                        if (!hasMissing && requestedFullPathsByLeaf.TryGetValue(leaf, out var fullPaths))
                        {
                            for (var j = 0; j < fullPaths.Count; j++)
                            {
                                var rawKey = fullPaths[j];
                                if (!result.ContainsKey(rawKey) && !ambiguous.Contains(rawKey))
                                {
                                    hasMissing = true;
                                    break;
                                }
                            }
                        }

                        if (hasMissing)
                        {
                            missing.Add(leaf);
                        }
                    }

                    if (missing.Count > 200)
                    {
                        using var fallbackCmd = conn.CreateCommand();
                        fallbackCmd.Transaction = tx;
                        fallbackCmd.CommandText = @"
                            SELECT SerializedFileName, OriginalPath
                            FROM SourceFiles
                            WHERE ProjectId = @projectId
                              AND OriginalPath <> '';";
                        fallbackCmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
                        using var reader = fallbackCmd.ExecuteReader();
                        while (reader.Read())
                        {
                            ConsumeRow(reader);
                        }
                    }
                    else
                    {
                        const int likeChunkSize = 50;
                        for (var offset = 0; offset < missing.Count; offset += likeChunkSize)
                        {
                            var count = Math.Min(likeChunkSize, missing.Count - offset);
                            using var likeCmd = conn.CreateCommand();
                            likeCmd.Transaction = tx;
                            likeCmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
                            var predicates = new string[count];
                            for (var i = 0; i < count; i++)
                            {
                                var name = missing[offset + i];
                                var escaped = EscapeLikePattern(name);
                                var idx = i.ToString(CultureInfo.InvariantCulture);
                                var pExact = "@e" + idx;
                                var pSlash = "@s" + idx;
                                var pBackslash = "@b" + idx;
                                likeCmd.Parameters.Add(pExact, SqliteType.Text).Value = name;
                                likeCmd.Parameters.Add(pSlash, SqliteType.Text).Value = "%/" + escaped;
                                likeCmd.Parameters.Add(pBackslash, SqliteType.Text).Value = "%\\" + escaped;
                                predicates[i] = $"(OriginalPath = {pExact}{collation} OR OriginalPath LIKE {pSlash} ESCAPE '\\' OR OriginalPath LIKE {pBackslash} ESCAPE '\\')";
                            }

                            likeCmd.CommandText = $@"
                                SELECT SerializedFileName, OriginalPath
                                FROM SourceFiles
                                WHERE ProjectId = @projectId
                                  AND OriginalPath <> ''
                                  AND ({string.Join(" OR ", predicates)});";
                            using var reader = likeCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeRow(reader);
                            }
                        }
                    }
                }
            });

            return result;
        }

        private static SqliteCommand CreateSourceFilePathsByNamesCommand(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            int paramCount,
            string collation,
            out SqliteParameter[] nameParameters)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            nameParameters = new SqliteParameter[paramCount];
            var placeholders = new string[paramCount];
            for (var i = 0; i < paramCount; i++)
            {
                var pName = "@n" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = pName;
                nameParameters[i] = cmd.Parameters.Add(pName, SqliteType.Text);
            }

            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            cmd.CommandText = $@"
                SELECT SerializedFileName, OriginalPath
                FROM SourceFiles
                WHERE ProjectId = @projectId
                  AND SerializedFileName{collation} IN ({string.Join(",", placeholders)});";
            return cmd;
        }

        private bool SaveSourceFileExternalsOnConnection(
            SqliteConnection conn,
            string dbPath,
            long projectId,
            IReadOnlyList<SourceFileExternalRecord>? externals,
            bool replaceExisting)
        {
            SetSynchronousMode(conn, "OFF");
            try
            {
            using var transaction = conn.BeginTransaction();

            if (replaceExisting)
            {
                using var clearCmd = conn.CreateCommand();
                clearCmd.Transaction = transaction;
                clearCmd.CommandText = "DELETE FROM SourceFileExternals WHERE ProjectId = @projectId;";
                clearCmd.Parameters.AddWithValue("@projectId", projectId);
                clearCmd.ExecuteNonQuery();
            }

            if (externals != null && externals.Count > 0)
            {
                var lookup = LoadSourceFileIdLookupForExternalRecords(conn, transaction, projectId, externals);
                var prepared = new List<(long SourceFileId, int ExternalIndex, string ExternalFileName, string ExternalPathName, string ExternalGuid)>(externals.Count);
                var touchedSourceIds = replaceExisting ? null : new HashSet<long>();

                for (var i = 0; i < externals.Count; i++)
                {
                    var rec = externals[i];
                    if (rec == null)
                    {
                        continue;
                    }

                    var sourceFileId = rec.SourceFileId > 0
                        ? rec.SourceFileId
                        : ResolveOrInsertSourceFileId(conn, transaction, projectId, lookup, rec.SourceSerializedFileName, rec.SourceOriginalPath);
                    if (sourceFileId <= 0)
                    {
                        continue;
                    }

                    var extPath = rec.ExternalPathName ?? string.Empty;
                    var extFile = !string.IsNullOrWhiteSpace(rec.ExternalFileName)
                        ? rec.ExternalFileName.Trim()
                        : NormalizeExternalLeafName(extPath);
                    var extGuid = rec.ExternalGuid ?? string.Empty;

                    prepared.Add((sourceFileId, Math.Max(0, rec.ExternalIndex), extFile, extPath, extGuid));
                    touchedSourceIds?.Add(sourceFileId);
                }

                if (touchedSourceIds is { Count: > 0 })
                {
                    using var delPerSource = conn.CreateCommand();
                    delPerSource.Transaction = transaction;
                    delPerSource.CommandText = "DELETE FROM SourceFileExternals WHERE ProjectId = @projectId AND SourceFileId = @sourceFileId;";
                    var pDelProj = delPerSource.Parameters.Add("@projectId", SqliteType.Integer);
                    var pDelSrc = delPerSource.Parameters.Add("@sourceFileId", SqliteType.Integer);
                    pDelProj.Value = projectId;
                    delPerSource.Prepare();
                    foreach (var sid in touchedSourceIds)
                    {
                        pDelSrc.Value = sid;
                        delPerSource.ExecuteNonQuery();
                    }
                }

                // Insert in PK order (ProjectId, SourceFileId, ExternalIndex) for sequential WITHOUT ROWID B-tree writes.
                prepared.Sort(static (a, b) =>
                {
                    var cmp = a.SourceFileId.CompareTo(b.SourceFileId);
                    return cmp != 0 ? cmp : a.ExternalIndex.CompareTo(b.ExternalIndex);
                });

                using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = @"
                    INSERT OR REPLACE INTO SourceFileExternals (
                        ProjectId, SourceFileId, ExternalIndex, ExternalFileName, ExternalPathName, ExternalGuid)
                    VALUES (
                        @projectId, @sourceFileId, @externalIndex, @externalFileName, @externalPathName, @externalGuid);";
                var pProj = insertCmd.Parameters.Add("@projectId", SqliteType.Integer);
                var pSrc = insertCmd.Parameters.Add("@sourceFileId", SqliteType.Integer);
                var pIdx = insertCmd.Parameters.Add("@externalIndex", SqliteType.Integer);
                var pFile = insertCmd.Parameters.Add("@externalFileName", SqliteType.Text);
                var pPath = insertCmd.Parameters.Add("@externalPathName", SqliteType.Text);
                var pGuid = insertCmd.Parameters.Add("@externalGuid", SqliteType.Text);
                pProj.Value = projectId;
                insertCmd.Prepare();

                for (var i = 0; i < prepared.Count; i++)
                {
                    var row = prepared[i];
                    pSrc.Value = row.SourceFileId;
                    pIdx.Value = row.ExternalIndex;
                    pFile.Value = row.ExternalFileName;
                    pPath.Value = row.ExternalPathName;
                    pGuid.Value = row.ExternalGuid;
                    insertCmd.ExecuteNonQuery();
                }
            }

            transaction.Commit();
            }
            finally
            {
                SetSynchronousMode(conn, "NORMAL");
            }
            NotifyDatabaseMutated(dbPath);
            return true;
        }

        private bool SaveScenesOnConnection(
            SqliteConnection conn,
            string dbPath,
            long projectId,
            IReadOnlyList<IndexedSceneRecord>? scenes,
            bool replaceExisting)
        {
            using var transaction = conn.BeginTransaction();

            if (replaceExisting)
            {
                using var clearCmd = conn.CreateCommand();
                clearCmd.Transaction = transaction;
                clearCmd.CommandText = "DELETE FROM Scenes WHERE ProjectId = @projectId;";
                clearCmd.Parameters.AddWithValue("@projectId", projectId);
                clearCmd.ExecuteNonQuery();
            }

            if (scenes != null && scenes.Count > 0)
            {
                var lookup = LoadSourceFileIdLookupForSceneRecords(conn, transaction, projectId, scenes);
                var usedIds = new HashSet<int>();
                if (!replaceExisting)
                {
                    using var existingCmd = conn.CreateCommand();
                    existingCmd.Transaction = transaction;
                    existingCmd.CommandText = "SELECT SceneId FROM Scenes WHERE ProjectId = @projectId;";
                    existingCmd.Parameters.AddWithValue("@projectId", projectId);
                    using var reader = existingCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        usedIds.Add(reader.GetInt32(0));
                    }
                }

                var ordered = scenes
                    .Where(static s => s != null)
                    .OrderBy(static s => s.BuildIndex >= 0 ? 0 : 1)
                    .ThenBy(static s => s.BuildIndex)
                    .ThenBy(static s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static s => s.ScenePath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static s => s.ContainerKey, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var nextAutoId = 1;
                var rows = new List<(int SceneId, string Name, string ScenePath, int BuildIndex, long EntrySourceFileId, string ContainerKey, string SourceKind, int GameObjectCount, int RendererCount)>(ordered.Count);

                foreach (var scene in ordered)
                {
                    int sceneId;
                    if (scene.SceneId > 0 && usedIds.Add(scene.SceneId))
                    {
                        sceneId = scene.SceneId;
                    }
                    else
                    {
                        while (!usedIds.Add(nextAutoId))
                        {
                            nextAutoId++;
                        }
                        sceneId = nextAutoId++;
                    }

                    var entrySourceFileId = scene.EntrySourceFileId > 0
                        ? scene.EntrySourceFileId
                        : ResolveSourceFileId(lookup, scene.EntrySerializedFileName, scene.EntryOriginalPath);

                    rows.Add((
                        sceneId,
                        scene.Name ?? string.Empty,
                        scene.ScenePath ?? string.Empty,
                        scene.BuildIndex,
                        entrySourceFileId,
                        scene.ContainerKey ?? string.Empty,
                        scene.SourceKind ?? string.Empty,
                        scene.GameObjectCount,
                        scene.RendererCount));
                }

                rows.Sort(static (a, b) => a.SceneId.CompareTo(b.SceneId));

                using var insertCmd = conn.CreateCommand();
                insertCmd.Transaction = transaction;
                insertCmd.CommandText = @"
                    INSERT OR REPLACE INTO Scenes (
                        ProjectId, SceneId, Name, ScenePath, BuildIndex, EntrySourceFileId, ContainerKey, SourceKind, GameObjectCount, RendererCount)
                    VALUES (
                        @projectId, @sceneId, @name, @scenePath, @buildIndex, @entrySourceFileId, @containerKey, @sourceKind, @goCount, @rendererCount);";
                var pProj = insertCmd.Parameters.Add("@projectId", SqliteType.Integer);
                var pSceneId = insertCmd.Parameters.Add("@sceneId", SqliteType.Integer);
                var pName = insertCmd.Parameters.Add("@name", SqliteType.Text);
                var pPath = insertCmd.Parameters.Add("@scenePath", SqliteType.Text);
                var pBuildIdx = insertCmd.Parameters.Add("@buildIndex", SqliteType.Integer);
                var pEntrySrc = insertCmd.Parameters.Add("@entrySourceFileId", SqliteType.Integer);
                var pContainer = insertCmd.Parameters.Add("@containerKey", SqliteType.Text);
                var pKind = insertCmd.Parameters.Add("@sourceKind", SqliteType.Text);
                var pGoCount = insertCmd.Parameters.Add("@goCount", SqliteType.Integer);
                var pRendererCount = insertCmd.Parameters.Add("@rendererCount", SqliteType.Integer);
                pProj.Value = projectId;
                insertCmd.Prepare();

                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    pSceneId.Value = row.SceneId;
                    pName.Value = row.Name;
                    pPath.Value = row.ScenePath;
                    pBuildIdx.Value = row.BuildIndex;
                    pEntrySrc.Value = row.EntrySourceFileId;
                    pContainer.Value = row.ContainerKey;
                    pKind.Value = row.SourceKind;
                    pGoCount.Value = row.GameObjectCount;
                    pRendererCount.Value = row.RendererCount;
                    insertCmd.ExecuteNonQuery();
                }
            }

            transaction.Commit();
            NotifyDatabaseMutated(dbPath);
            return true;
        }

        private void ReadSourceFileExternalsCore(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            long? sourceFileId,
            string? sourceSerializedFileName,
            List<SourceFileExternalRecord> output)
        {
            var normalizedFilter = string.IsNullOrWhiteSpace(sourceSerializedFileName)
                ? null
                : NormalizeExternalLeafName(sourceSerializedFileName);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            if (sourceFileId.HasValue)
            {
                cmd.CommandText = @"
                    SELECT ext.SourceFileId, COALESCE(sf.SerializedFileName, ''), COALESCE(sf.OriginalPath, ''),
                           ext.ExternalIndex, ext.ExternalFileName, ext.ExternalPathName, ext.ExternalGuid
                    FROM SourceFileExternals ext
                    LEFT JOIN SourceFiles sf
                      ON sf.ProjectId = ext.ProjectId
                     AND sf.Id = ext.SourceFileId
                    WHERE ext.ProjectId = @projectId
                      AND ext.SourceFileId = @sourceFileId
                    ORDER BY ext.SourceFileId, ext.ExternalIndex;";
                cmd.Parameters.Add("@sourceFileId", SqliteType.Integer).Value = sourceFileId.Value;
            }
            else if (normalizedFilter != null)
            {
                var collation = _caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
                cmd.CommandText = $@"
                    SELECT ext.SourceFileId, COALESCE(sf.SerializedFileName, ''), COALESCE(sf.OriginalPath, ''),
                           ext.ExternalIndex, ext.ExternalFileName, ext.ExternalPathName, ext.ExternalGuid
                    FROM SourceFiles sf
                    INNER JOIN SourceFileExternals ext
                      ON ext.ProjectId = sf.ProjectId
                     AND ext.SourceFileId = sf.Id
                    WHERE sf.ProjectId = @projectId
                      AND sf.SerializedFileName{collation} = @sourceName
                    ORDER BY ext.SourceFileId, ext.ExternalIndex;";
                cmd.Parameters.Add("@sourceName", SqliteType.Text).Value = normalizedFilter;
            }
            else
            {
                cmd.CommandText = @"
                    SELECT ext.SourceFileId, COALESCE(sf.SerializedFileName, ''), COALESCE(sf.OriginalPath, ''),
                           ext.ExternalIndex, ext.ExternalFileName, ext.ExternalPathName, ext.ExternalGuid
                    FROM SourceFileExternals ext
                    LEFT JOIN SourceFiles sf
                      ON sf.ProjectId = ext.ProjectId
                     AND sf.Id = ext.SourceFileId
                    WHERE ext.ProjectId = @projectId
                    ORDER BY ext.SourceFileId, ext.ExternalIndex;";
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var srcName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                if (normalizedFilter != null
                    && !string.Equals(NormalizeExternalLeafName(srcName), normalizedFilter, _pathComparison))
                {
                    continue;
                }

                output.Add(new SourceFileExternalRecord
                {
                    SourceFileId = reader.GetInt64(0),
                    SourceSerializedFileName = srcName,
                    SourceOriginalPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    ExternalIndex = reader.GetInt32(3),
                    ExternalFileName = reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    ExternalPathName = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    ExternalGuid = reader.IsDBNull(6) ? string.Empty : reader.GetString(6)
                });
            }
        }

        private string ResolveSceneOwnerKey(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            var dataDir = UnityPlayerScope.GetDataDirectory(path);
            if (dataDir != null)
                return dataDir;
            var normalized = NormalizeFolderPathKey(path, _caseSensitivePaths);
            int lastSlash = normalized.LastIndexOfAny(['/', '\\']);
            return lastSlash > 0 ? normalized[..lastSlash] : (lastSlash == 0 ? normalized[..1] : normalized);
        }

        private string ResolveTargetOwnerKey(string? ownerPath, string? externalPath)
        {
            if (string.IsNullOrEmpty(externalPath)
                || externalPath.AsSpan().IndexOfAny('/', '\\') < 0
                || externalPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Library\\", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                || externalPath.StartsWith("Resources\\", StringComparison.OrdinalIgnoreCase))
            {
                return ResolveSceneOwnerKey(ownerPath);
            }

            if (string.IsNullOrWhiteSpace(ownerPath))
                return ResolveSceneOwnerKey(externalPath);

            try
            {
                string extNormalized = externalPath.Replace('\\', Path.DirectorySeparatorChar);
                string? dir = Path.GetDirectoryName(ownerPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string target = Path.GetFullPath(extNormalized, Path.GetFullPath(dir));
                    return ResolveSceneOwnerKey(target);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
            }

            return ResolveSceneOwnerKey(externalPath);
        }

        private List<string> ComputeTransitiveExternalFileNamesCore(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            IEnumerable<string> seedSourceFiles,
            int maxDepth,
            ScopedSceneIndex? scope = null)
        {
            var ownerLeafComparer = new OwnerLeafComparer(_pathComparer);
            var visited = new HashSet<(string OwnerKey, string Leaf)>(ownerLeafComparer);
            var currentFrontier = new List<FrontierNode>();
            var snapshot = new ReferenceSnapshot(_pathComparer);
            foreach (var rawSeed in seedSourceFiles)
            {
                var seedLeaf = NormalizeExternalLeafName(rawSeed);
                if (string.IsNullOrEmpty(seedLeaf))
                    continue;

                bool seedHasPath = !string.IsNullOrWhiteSpace(rawSeed) && rawSeed.AsSpan().IndexOfAny('/', '\\') >= 0;
                string seedOrigin = seedHasPath ? rawSeed : (scope?.SourcePath ?? string.Empty);
                string seedOwnerKey = seedHasPath
                    ? ResolveSceneOwnerKey(rawSeed)
                    : (scope is { SourcePath: { } scopeSource } ? ResolveSceneOwnerKey(scopeSource) : string.Empty);
                var key = (seedOwnerKey, seedLeaf);
                if (visited.Add(key))
                {
                    if (seedHasPath)
                        snapshot.Remember(seedLeaf, seedOrigin, string.Empty);
                    currentFrontier.Add(new FrontierNode(seedOwnerKey, seedLeaf, seedOrigin, string.Empty));
                }
            }

            var discoveredNodes = new List<FrontierNode>();
            if (currentFrontier.Count == 0 || maxDepth <= 0)
            {
                scope?.PublishSnapshot(snapshot);
                return new List<string>();
            }

            const int chunkSize = 400;
            var collation = _caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
            var nonNormalizedSourceIdsByLeaf = LoadNonNormalizedSourceFileIdsByLeaf(conn, transaction, projectId);
            SqliteCommand? fullChunkCmd = null;
            SqliteParameter[]? fullChunkParams = null;

            try
            {
                for (var depth = 0; depth < maxDepth && currentFrontier.Count > 0; depth++)
                {
                    var frontierByLeaf = new Dictionary<string, List<FrontierNode>>(_pathComparer);
                    var uniqueFrontierLeaves = new List<string>(currentFrontier.Count);
                    for (var i = 0; i < currentFrontier.Count; i++)
                    {
                        var node = currentFrontier[i];
                        if (!frontierByLeaf.TryGetValue(node.Leaf, out var bucket))
                        {
                            bucket = new List<FrontierNode>(1);
                            frontierByLeaf[node.Leaf] = bucket;
                            uniqueFrontierLeaves.Add(node.Leaf);
                        }
                        bucket.Add(node);
                    }

                    var isMultiChunk = uniqueFrontierLeaves.Count > chunkSize;
                    var extraSourceIds = CollectMatchingNonNormalizedSourceIds(uniqueFrontierLeaves, nonNormalizedSourceIdsByLeaf);
                    var hasExtraSourceIds = extraSourceIds != null && extraSourceIds.Count > 0;
                    var origins = new Dictionary<(string OwnerKey, string Leaf), long>(ownerLeafComparer);
                    Dictionary<(string OwnerKey, string Leaf), string>? resolvedSeedOwners = null;
                    var frontierEdges = new Dictionary<(string OwnerKey, string Leaf), (List<FrontierNode> Targets, HashSet<(string OwnerKey, string Leaf)> Seen)>(ownerLeafComparer);
                    Dictionary<(string OwnerKey, string Leaf), List<(long SourceFileId, int ExternalIndex, FrontierNode Target)>>? orderedEdges =
                        (isMultiChunk || hasExtraSourceIds)
                            ? new Dictionary<(string OwnerKey, string Leaf), List<(long, int, FrontierNode)>>(ownerLeafComparer)
                            : null;
                    HashSet<((string OwnerKey, string Leaf) NodeKey, long SourceFileId, int ExternalIndex)>? seenEdgeRows =
                        hasExtraSourceIds ? new HashSet<((string, string), long, int)>() : null;

                    void ConsumeFrontierRow(SqliteDataReader reader)
                    {
                        var srcLeaf = NormalizeExternalLeafName(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
                        if (string.IsNullOrEmpty(srcLeaf) || !frontierByLeaf.TryGetValue(srcLeaf, out var matchingNodes))
                        {
                            return;
                        }

                        var origin = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                        var originId = reader.GetInt64(3);
                        var rawExtFile = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        var rawExtPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                        var extLeaf = NormalizeExternalLeafName(!string.IsNullOrWhiteSpace(rawExtFile) ? rawExtFile : rawExtPath);
                        var hasValidExt = !string.IsNullOrEmpty(extLeaf) && !IsStreamingSidecarName(extLeaf);
                        var externalIndex = hasValidExt && !reader.IsDBNull(4) ? reader.GetInt32(4) : 0;

                        for (var n = 0; n < matchingNodes.Count; n++)
                        {
                            var node = matchingNodes[n];
                            if (!string.IsNullOrEmpty(node.OriginPath)
                                && !UnityPlayerScope.MatchesReference(node.OriginPath, node.ExternalPath, origin))
                            {
                                continue;
                            }

                            var nodeKey = (node.OwnerKey, node.Leaf);
                            if (origins.TryGetValue(nodeKey, out var firstId) && firstId != originId)
                            {
                                if (firstId != 0)
                                    Logger.Warning($"External references for '{srcLeaf}' are ambiguous across source files.");
                                origins[nodeKey] = 0;
                                resolvedSeedOwners?.Remove(nodeKey);
                                continue;
                            }
                            origins[nodeKey] = originId;
                            if (node.OwnerKey.Length == 0 && node.OriginPath.Length == 0 && !string.IsNullOrEmpty(origin))
                            {
                                resolvedSeedOwners ??= new Dictionary<(string OwnerKey, string Leaf), string>(ownerLeafComparer);
                                resolvedSeedOwners[nodeKey] = ResolveSceneOwnerKey(origin);
                            }

                            if (!hasValidExt)
                            {
                                continue;
                            }

                            var effectiveExtPath = (!string.IsNullOrEmpty(rawExtPath) && rawExtPath.AsSpan().IndexOfAny('/', '\\') >= 0)
                                ? rawExtPath
                                : (rawExtFile.AsSpan().IndexOfAny('/', '\\') >= 0 ? rawExtFile : rawExtPath);
                            var targetOwnerKey = ResolveTargetOwnerKey(origin, effectiveExtPath);
                            snapshot.Remember(extLeaf, origin, effectiveExtPath);
                            var targetNode = new FrontierNode(targetOwnerKey, extLeaf, origin, effectiveExtPath);

                            if (orderedEdges != null)
                            {
                                if (seenEdgeRows != null && !seenEdgeRows.Add((nodeKey, originId, externalIndex)))
                                {
                                    continue;
                                }

                                if (!orderedEdges.TryGetValue(nodeKey, out var list))
                                {
                                    list = new List<(long, int, FrontierNode)>();
                                    orderedEdges[nodeKey] = list;
                                }

                                list.Add((originId, externalIndex, targetNode));
                                continue;
                            }

                            if (!frontierEdges.TryGetValue(nodeKey, out var bucket))
                            {
                                bucket = (new List<FrontierNode>(), new HashSet<(string OwnerKey, string Leaf)>(ownerLeafComparer));
                                frontierEdges[nodeKey] = bucket;
                            }

                            if (bucket.Seen.Add((targetOwnerKey, extLeaf)))
                            {
                                bucket.Targets.Add(targetNode);
                            }
                        }
                    }

                    for (var offset = 0; offset < uniqueFrontierLeaves.Count; offset += chunkSize)
                    {
                        var chunkCount = Math.Min(chunkSize, uniqueFrontierLeaves.Count - offset);
                        if (chunkCount == chunkSize)
                        {
                            if (fullChunkCmd == null)
                            {
                                fullChunkCmd = CreateFrontierExternalsCommand(conn, transaction, projectId, chunkSize, collation, out fullChunkParams);
                                fullChunkCmd.Prepare();
                            }

                            for (var i = 0; i < chunkSize; i++)
                            {
                                fullChunkParams![i].Value = uniqueFrontierLeaves[offset + i];
                            }

                            using var reader = fullChunkCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeFrontierRow(reader);
                            }
                        }
                        else
                        {
                            using var tailCmd = CreateFrontierExternalsCommand(conn, transaction, projectId, chunkCount, collation, out var tailParams);
                            for (var i = 0; i < chunkCount; i++)
                            {
                                tailParams[i].Value = uniqueFrontierLeaves[offset + i];
                            }

                            using var reader = tailCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeFrontierRow(reader);
                            }
                        }
                    }

                    if (hasExtraSourceIds)
                    {
                        for (var offset = 0; offset < extraSourceIds!.Count; offset += chunkSize)
                        {
                            var chunkCount = Math.Min(chunkSize, extraSourceIds.Count - offset);
                            using var extraCmd = CreateFrontierExternalsBySourceIdsCommand(conn, transaction, projectId, chunkCount, out var idParams);
                            for (var i = 0; i < chunkCount; i++)
                            {
                                idParams[i].Value = extraSourceIds[offset + i];
                            }

                            using var reader = extraCmd.ExecuteReader();
                            while (reader.Read())
                            {
                                ConsumeFrontierRow(reader);
                            }
                        }
                    }

                    var nextFrontier = new List<FrontierNode>();
                    for (var i = 0; i < currentFrontier.Count; i++)
                    {
                        var current = currentFrontier[i];
                        var currentKey = (current.OwnerKey, current.Leaf);
                        if (origins.GetValueOrDefault(currentKey) == 0)
                            continue;
                        if (resolvedSeedOwners != null && resolvedSeedOwners.TryGetValue(currentKey, out var seedOwner))
                            visited.Add((seedOwner, current.Leaf));
                        if (orderedEdges != null)
                        {
                            if (!orderedEdges.TryGetValue(currentKey, out var weightedTargets))
                            {
                                continue;
                            }

                            weightedTargets.Sort(static (a, b) =>
                            {
                                var cmp = a.SourceFileId.CompareTo(b.SourceFileId);
                                return cmp != 0 ? cmp : a.ExternalIndex.CompareTo(b.ExternalIndex);
                            });

                            for (var j = 0; j < weightedTargets.Count; j++)
                            {
                                var next = weightedTargets[j].Target;
                                if (visited.Add((next.OwnerKey, next.Leaf)))
                                {
                                    discoveredNodes.Add(next);
                                    nextFrontier.Add(next);
                                }
                            }
                        }
                        else if (frontierEdges.TryGetValue(currentKey, out var bucket))
                        {
                            for (var j = 0; j < bucket.Targets.Count; j++)
                            {
                                var next = bucket.Targets[j];
                                if (visited.Add((next.OwnerKey, next.Leaf)))
                                {
                                    discoveredNodes.Add(next);
                                    nextFrontier.Add(next);
                                }
                            }
                        }
                    }

                    currentFrontier = nextFrontier;
                }
            }
            finally
            {
                fullChunkCmd?.Dispose();
            }

            scope?.PublishSnapshot(snapshot);

            var leafCounts = new Dictionary<string, int>(discoveredNodes.Count, _pathComparer);
            List<string>? collidingLeaves = null;
            for (var i = 0; i < discoveredNodes.Count; i++)
            {
                var leaf = discoveredNodes[i].Leaf;
                if (!leafCounts.TryGetValue(leaf, out var count))
                {
                    leafCounts[leaf] = 1;
                }
                else
                {
                    leafCounts[leaf] = count + 1;
                    if (count == 1)
                    {
                        collidingLeaves ??= new List<string>();
                        collidingLeaves.Add(leaf);
                    }
                }
            }

            if (collidingLeaves == null)
            {
                var leaves = new List<string>(discoveredNodes.Count);
                for (var i = 0; i < discoveredNodes.Count; i++)
                    leaves.Add(discoveredNodes[i].Leaf);
                return leaves;
            }

            var collidingPathsByLeaf = new Dictionary<string, List<string>>(collidingLeaves.Count, _pathComparer);
            for (var offset = 0; offset < collidingLeaves.Count; offset += chunkSize)
            {
                var chunkCount = Math.Min(chunkSize, collidingLeaves.Count - offset);
                using var pathCmd = CreateSourceFilePathsByNamesCommand(conn, transaction, projectId, chunkCount, collation, out var pathParams);
                for (var i = 0; i < chunkCount; i++)
                    pathParams[i].Value = collidingLeaves[offset + i];
                using var reader = pathCmd.ExecuteReader();
                while (reader.Read())
                {
                    var sfName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    var origPath = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(origPath))
                        continue;

                    var leafKey = NormalizeExternalLeafName(sfName);
                    if (string.IsNullOrEmpty(leafKey))
                        leafKey = NormalizeExternalLeafName(origPath);
                    if (string.IsNullOrEmpty(leafKey))
                        continue;

                    if (!collidingPathsByLeaf.TryGetValue(leafKey, out var paths))
                    {
                        paths = new List<string>(2);
                        collidingPathsByLeaf[leafKey] = paths;
                    }
                    paths.Add(origPath);
                }
            }

            var discovered = new List<string>(discoveredNodes.Count);
            var emitted = new HashSet<string>(_pathComparer);
            for (var i = 0; i < discoveredNodes.Count; i++)
            {
                var node = discoveredNodes[i];
                if (leafCounts[node.Leaf] == 1)
                {
                    if (emitted.Add(node.Leaf))
                        discovered.Add(node.Leaf);
                    continue;
                }

                string? matchedPath = null;
                if (collidingPathsByLeaf.TryGetValue(node.Leaf, out var candidates))
                {
                    for (var c = 0; c < candidates.Count; c++)
                    {
                        var candidate = candidates[c];
                        if (UnityPlayerScope.MatchesReference(node.OriginPath, node.ExternalPath, candidate))
                        {
                            if (matchedPath != null && !string.Equals(matchedPath, candidate, _pathComparison))
                            {
                                matchedPath = null;
                                break;
                            }
                            matchedPath = candidate;
                        }
                    }
                }

                var entry = matchedPath ?? node.Leaf;
                if (emitted.Add(entry))
                    discovered.Add(entry);
            }

            return discovered;
        }

        private readonly ConcurrentDictionary<(string DbKey, long ProjectId), (long CommitGeneration, bool HasNonNormalized)> _nonNormalizedSourceNameCache = new();

        private void ClearNonNormalizedSourceNameCache(string? dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath))
            {
                _nonNormalizedSourceNameCache.Clear();
                return;
            }

            var targetDbKey = NormalizeDbPathKey(dbPath);
            foreach (var key in _nonNormalizedSourceNameCache.Keys)
            {
                if (string.Equals(key.DbKey, targetDbKey, _pathComparison))
                {
                    _nonNormalizedSourceNameCache.TryRemove(key, out _);
                }
            }
        }

        private Dictionary<string, List<long>>? LoadNonNormalizedSourceFileIdsByLeaf(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId)
        {
            var dataSource = conn.DataSource;
            var canCache = !string.IsNullOrWhiteSpace(dataSource)
                && !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase);
            var cacheKey = canCache ? (NormalizeDbPathKey(dataSource), projectId) : default;
            var commitGeneration = 0L;
            if (canCache)
            {
                commitGeneration = ReadCommitGeneration(conn, transaction);
                if (commitGeneration > 0
                    && _nonNormalizedSourceNameCache.TryGetValue(cacheKey, out var cached)
                    && cached.CommitGeneration == commitGeneration
                    && !cached.HasNonNormalized)
                {
                    return null;
                }
            }

            Dictionary<string, List<long>>? byLeaf = null;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            cmd.CommandText = @"
                SELECT Id, SerializedFileName
                FROM SourceFiles
                WHERE ProjectId = @projectId
                  AND SerializedFileName <> ''
                  AND (SerializedFileName <> TRIM(SerializedFileName)
                       OR INSTR(SerializedFileName, '/') > 0
                       OR INSTR(SerializedFileName, '\') > 0
                       OR INSTR(SerializedFileName, char(9)) > 0
                       OR INSTR(SerializedFileName, char(10)) > 0
                       OR INSTR(SerializedFileName, char(13)) > 0);";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var leaf = NormalizeExternalLeafName(reader.GetString(1));
                if (string.IsNullOrEmpty(leaf))
                {
                    continue;
                }

                byLeaf ??= new Dictionary<string, List<long>>(_pathComparer);
                if (!byLeaf.TryGetValue(leaf, out var ids))
                {
                    ids = new List<long>();
                    byLeaf[leaf] = ids;
                }

                ids.Add(reader.GetInt64(0));
            }

            if (canCache && commitGeneration > 0)
            {
                _nonNormalizedSourceNameCache[cacheKey] = (commitGeneration, byLeaf != null && byLeaf.Count > 0);
            }

            return byLeaf;
        }

        private static List<long>? CollectMatchingNonNormalizedSourceIds(
            List<string> frontier,
            Dictionary<string, List<long>>? nonNormalizedByLeaf)
        {
            if (nonNormalizedByLeaf == null || nonNormalizedByLeaf.Count == 0)
            {
                return null;
            }

            List<long>? matched = null;
            HashSet<long>? seen = null;
            for (var i = 0; i < frontier.Count; i++)
            {
                if (!nonNormalizedByLeaf.TryGetValue(frontier[i], out var ids))
                {
                    continue;
                }

                matched ??= new List<long>();
                seen ??= new HashSet<long>();
                for (var j = 0; j < ids.Count; j++)
                {
                    if (seen.Add(ids[j]))
                    {
                        matched.Add(ids[j]);
                    }
                }
            }

            return matched;
        }

        private static SqliteCommand CreateFrontierExternalsBySourceIdsCommand(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            int paramCount,
            out SqliteParameter[] idParameters)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            idParameters = new SqliteParameter[paramCount];
            var placeholders = new string[paramCount];
            for (var i = 0; i < paramCount; i++)
            {
                var pName = "@sid" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = pName;
                idParameters[i] = cmd.Parameters.Add(pName, SqliteType.Integer);
            }

            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            cmd.CommandText = $@"
                SELECT COALESCE(sf.SerializedFileName, ''), ext.ExternalFileName, ext.ExternalPathName, sf.Id, ext.ExternalIndex, sf.OriginalPath
                FROM SourceFiles sf
                LEFT JOIN SourceFileExternals ext
                  ON ext.ProjectId = sf.ProjectId
                 AND ext.SourceFileId = sf.Id
                WHERE sf.ProjectId = @projectId
                  AND sf.Id IN ({string.Join(",", placeholders)})
                ORDER BY ext.SourceFileId, ext.ExternalIndex;";
            return cmd;
        }

        private static SqliteCommand CreateFrontierExternalsCommand(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            int paramCount,
            string collation,
            out SqliteParameter[] nameParameters)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            nameParameters = new SqliteParameter[paramCount];
            var placeholders = new string[paramCount];
            for (var i = 0; i < paramCount; i++)
            {
                var pName = "@f" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = pName;
                nameParameters[i] = cmd.Parameters.Add(pName, SqliteType.Text);
            }

            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            cmd.CommandText = $@"
                SELECT COALESCE(sf.SerializedFileName, ''), ext.ExternalFileName, ext.ExternalPathName, sf.Id, ext.ExternalIndex, sf.OriginalPath
                FROM SourceFiles sf
                LEFT JOIN SourceFileExternals ext
                  ON ext.ProjectId = sf.ProjectId
                 AND ext.SourceFileId = sf.Id
                WHERE sf.ProjectId = @projectId
                  AND sf.SerializedFileName{collation} IN ({string.Join(",", placeholders)})
                ORDER BY ext.SourceFileId, ext.ExternalIndex;";
            return cmd;
        }

        private static void ReadIndexedScenesCore(
            SqliteConnection conn,
            SqliteTransaction? transaction,
            long projectId,
            List<IndexedSceneRecord> output)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT s.SceneId, s.Name, s.ScenePath, s.BuildIndex, s.EntrySourceFileId,
                       COALESCE(sf.SerializedFileName, ''), COALESCE(sf.OriginalPath, ''),
                       s.ContainerKey, s.SourceKind, s.GameObjectCount, s.RendererCount
                FROM Scenes s
                LEFT JOIN SourceFiles sf
                  ON sf.ProjectId = s.ProjectId
                 AND sf.Id = s.EntrySourceFileId
                WHERE s.ProjectId = @projectId
                ORDER BY CASE WHEN s.BuildIndex >= 0 THEN 0 ELSE 1 END, s.BuildIndex ASC, s.Name ASC, s.SceneId ASC;";
            cmd.Parameters.AddWithValue("@projectId", projectId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                output.Add(new IndexedSceneRecord
                {
                    SceneId = reader.GetInt32(0),
                    Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    ScenePath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    BuildIndex = reader.GetInt32(3),
                    EntrySourceFileId = reader.GetInt64(4),
                    EntrySerializedFileName = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                    EntryOriginalPath = reader.IsDBNull(6) ? string.Empty : reader.GetString(6),
                    ContainerKey = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                    SourceKind = reader.IsDBNull(8) ? string.Empty : reader.GetString(8),
                    GameObjectCount = reader.IsDBNull(9) ? -1 : reader.GetInt32(9),
                    RendererCount = reader.IsDBNull(10) ? -1 : reader.GetInt32(10)
                });
            }
        }

        private sealed class SourceFileIdLookup
        {
            public SourceFileIdLookup(StringComparer comparer)
            {
                ByCompositeKey = new Dictionary<string, long>(comparer);
                ByOriginalPathKey = new Dictionary<string, long>(comparer);
                BySerializedFileName = new Dictionary<string, long>(comparer);
            }

            public Dictionary<string, long> ByCompositeKey { get; }
            public Dictionary<string, long> ByOriginalPathKey { get; }
            public Dictionary<string, long> BySerializedFileName { get; }
        }

        private SourceFileIdLookup LoadSourceFileIdLookupForExternalRecords(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<SourceFileExternalRecord> externals)
        {
            var names = new List<string>();
            var seenNames = new HashSet<string>(_pathComparer);
            var needsFullScan = false;
            var needsLookup = false;

            for (var i = 0; i < externals.Count; i++)
            {
                var rec = externals[i];
                if (rec == null || rec.SourceFileId > 0)
                {
                    continue;
                }

                needsLookup = true;
                var sfName = NormalizeExternalLeafName(rec.SourceSerializedFileName);
                if (string.IsNullOrEmpty(sfName))
                {
                    needsFullScan = true;
                    break;
                }

                if (seenNames.Add(sfName))
                {
                    names.Add(sfName);
                    if (names.Count > 256)
                    {
                        needsFullScan = true;
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(rec.SourceOriginalPath))
                {
                    var origLeaf = NormalizeExternalLeafName(rec.SourceOriginalPath);
                    if (!string.IsNullOrEmpty(origLeaf) && !string.Equals(origLeaf, sfName, _pathComparison))
                    {
                        needsFullScan = true;
                        break;
                    }
                }
            }

            if (!needsLookup)
            {
                return new SourceFileIdLookup(_pathComparer);
            }

            if (needsFullScan)
            {
                return LoadSourceFileIdLookup(conn, transaction, projectId);
            }

            var lookup = LoadSourceFileIdLookupBySerializedNames(conn, transaction, projectId, names);
            for (var i = 0; i < externals.Count; i++)
            {
                var rec = externals[i];
                if (rec != null && rec.SourceFileId <= 0 && !string.IsNullOrWhiteSpace(rec.SourceOriginalPath)
                    && ResolveSourceFileId(lookup, rec.SourceSerializedFileName, rec.SourceOriginalPath) == 0)
                {
                    return LoadSourceFileIdLookup(conn, transaction, projectId);
                }
            }

            return lookup;
        }

        private SourceFileIdLookup LoadSourceFileIdLookupForSceneRecords(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<IndexedSceneRecord> scenes)
        {
            var names = new List<string>();
            var seenNames = new HashSet<string>(_pathComparer);
            var needsFullScan = false;
            var needsLookup = false;

            for (var i = 0; i < scenes.Count; i++)
            {
                var scene = scenes[i];
                if (scene == null || scene.EntrySourceFileId > 0)
                {
                    continue;
                }

                needsLookup = true;
                var sfName = NormalizeExternalLeafName(scene.EntrySerializedFileName);
                if (string.IsNullOrEmpty(sfName))
                {
                    needsFullScan = true;
                    break;
                }

                if (seenNames.Add(sfName))
                {
                    names.Add(sfName);
                    if (names.Count > 256)
                    {
                        needsFullScan = true;
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(scene.EntryOriginalPath))
                {
                    var origLeaf = NormalizeExternalLeafName(scene.EntryOriginalPath);
                    if (!string.IsNullOrEmpty(origLeaf) && !string.Equals(origLeaf, sfName, _pathComparison))
                    {
                        needsFullScan = true;
                        break;
                    }
                }
            }

            if (!needsLookup)
            {
                return new SourceFileIdLookup(_pathComparer);
            }

            if (needsFullScan)
            {
                return LoadSourceFileIdLookup(conn, transaction, projectId);
            }

            var lookup = LoadSourceFileIdLookupBySerializedNames(conn, transaction, projectId, names);
            for (var i = 0; i < scenes.Count; i++)
            {
                var scene = scenes[i];
                if (scene != null && scene.EntrySourceFileId <= 0 && !string.IsNullOrWhiteSpace(scene.EntryOriginalPath)
                    && ResolveSourceFileId(lookup, scene.EntrySerializedFileName, scene.EntryOriginalPath) == 0)
                {
                    return LoadSourceFileIdLookup(conn, transaction, projectId);
                }
            }

            return lookup;
        }

        private SourceFileIdLookup LoadSourceFileIdLookupBySerializedNames(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            List<string> serializedNames)
        {
            var lookup = new SourceFileIdLookup(_pathComparer);
            if (serializedNames.Count == 0)
            {
                return lookup;
            }

            var collation = _caseSensitivePaths ? string.Empty : " COLLATE NOCASE";
            using var cmd = CreateSourceFilePathsByNamesCommand(conn, transaction, projectId, serializedNames.Count, collation, out var nameParams);
            cmd.CommandText = cmd.CommandText.Replace(
                "SELECT SerializedFileName, OriginalPath",
                "SELECT Id, SerializedFileName, OriginalPath",
                StringComparison.Ordinal);
            for (var i = 0; i < serializedNames.Count; i++)
            {
                nameParams[i].Value = serializedNames[i];
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var sfName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var origPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                RegisterSourceFileLookup(lookup, id, sfName, origPath);
            }

            return lookup;
        }

        private SourceFileIdLookup LoadSourceFileIdLookup(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId)
        {
            var lookup = new SourceFileIdLookup(_pathComparer);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT Id, SerializedFileName, OriginalPath
                FROM SourceFiles
                WHERE ProjectId = @projectId;";
            cmd.Parameters.AddWithValue("@projectId", projectId);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var sfName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var origPath = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                RegisterSourceFileLookup(lookup, id, sfName, origPath);
            }

            return lookup;
        }

        private void RegisterSourceFileLookup(SourceFileIdLookup lookup, long id, string sfName, string origPath)
        {
            var normalizedOrig = string.IsNullOrWhiteSpace(origPath)
                ? string.Empty
                : NormalizeFolderPathKey(origPath, _caseSensitivePaths);
            var normalizedSf = NormalizeExternalLeafName(sfName);

            if (!string.IsNullOrEmpty(normalizedSf) && !string.IsNullOrEmpty(normalizedOrig))
            {
                lookup.ByCompositeKey.TryAdd(GetSourceFileKey(normalizedSf, normalizedOrig), id);
            }

            if (!string.IsNullOrEmpty(normalizedOrig))
            {
                if (!lookup.ByOriginalPathKey.TryAdd(normalizedOrig, id) && lookup.ByOriginalPathKey[normalizedOrig] != id)
                    lookup.ByOriginalPathKey[normalizedOrig] = 0;
            }

            if (!string.IsNullOrEmpty(normalizedSf))
            {
                if (!lookup.BySerializedFileName.TryAdd(normalizedSf, id) && lookup.BySerializedFileName[normalizedSf] != id)
                    lookup.BySerializedFileName[normalizedSf] = 0;
            }
        }

        private long ResolveSourceFileId(SourceFileIdLookup lookup, string? serializedFileName, string? originalPath)
        {
            var normalizedSf = NormalizeExternalLeafName(serializedFileName);
            var normalizedOrig = string.IsNullOrWhiteSpace(originalPath)
                ? string.Empty
                : NormalizeFolderPathKey(originalPath, _caseSensitivePaths);

            if (!string.IsNullOrEmpty(normalizedOrig))
            {
                return string.IsNullOrEmpty(normalizedSf)
                    ? lookup.ByOriginalPathKey.GetValueOrDefault(normalizedOrig)
                    : lookup.ByCompositeKey.GetValueOrDefault(GetSourceFileKey(normalizedSf, normalizedOrig));
            }

            return lookup.BySerializedFileName.GetValueOrDefault(normalizedSf);
        }

        private long ResolveOrInsertSourceFileId(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            SourceFileIdLookup lookup,
            string? serializedFileName,
            string? originalPath)
        {
            var existingId = ResolveSourceFileId(lookup, serializedFileName, originalPath);
            if (existingId > 0)
            {
                return existingId;
            }

            var sfName = NormalizeExternalLeafName(serializedFileName);
            var origPath = originalPath ?? string.Empty;
            if (string.IsNullOrEmpty(origPath) && lookup.BySerializedFileName.ContainsKey(sfName))
            {
                Logger.Warning($"Source file '{sfName}' needs a physical origin to identify its player.");
                return 0;
            }
            if (string.IsNullOrEmpty(sfName))
            {
                sfName = NormalizeExternalLeafName(origPath);
            }

            if (string.IsNullOrEmpty(sfName))
            {
                return 0;
            }

            using var upsertCmd = conn.CreateCommand();
            upsertCmd.Transaction = transaction;
            upsertCmd.CommandText = @"
                INSERT INTO SourceFiles (ProjectId, SerializedFileName, OriginalPath, UnityVersion, ObjectCount)
                VALUES (@projectId, @serializedFileName, @originalPath, '', 0)
                ON CONFLICT(ProjectId, SerializedFileName, OriginalPath)
                DO UPDATE SET LastSeen = CURRENT_TIMESTAMP
                RETURNING Id;";
            upsertCmd.Parameters.AddWithValue("@projectId", projectId);
            upsertCmd.Parameters.AddWithValue("@serializedFileName", sfName);
            upsertCmd.Parameters.AddWithValue("@originalPath", origPath);
            var idObj = upsertCmd.ExecuteScalar();
            if (idObj == null || idObj == DBNull.Value)
            {
                return 0;
            }

            var newId = Convert.ToInt64(idObj);
            RegisterSourceFileLookup(lookup, newId, sfName, origPath);
            return newId;
        }

        private string? TryFindDbPathForProjectId(long projectId)
        {
            if (_dbPathByProjectId.TryGetValue(projectId, out var cachedDbPath))
            {
                if (File.Exists(cachedDbPath) && DoesDatabaseContainProjectId(cachedDbPath, projectId))
                {
                    return cachedDbPath;
                }

                _dbPathByProjectId.TryRemove(new KeyValuePair<long, string>(projectId, cachedDbPath));
            }

            foreach (var entry in _projectIdCache)
            {
                if (entry.Value == projectId)
                {
                    var sep = entry.Key.IndexOf('\u001f');
                    if (sep > 0)
                    {
                        var candidateDb = entry.Key.Substring(0, sep);
                        if (File.Exists(candidateDb) && DoesDatabaseContainProjectId(candidateDb, projectId))
                        {
                            _dbPathByProjectId[projectId] = candidateDb;
                            return candidateDb;
                        }
                    }
                }
            }

            foreach (var dbPath in EnumerateCacheDatabasePaths())
            {
                if (DoesDatabaseContainProjectId(dbPath, projectId))
                {
                    _dbPathByProjectId[projectId] = dbPath;
                    return dbPath;
                }
            }

            return null;
        }

        private bool DoesDatabaseContainProjectId(string dbPath, long projectId)
        {
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT 1 FROM Projects WHERE Id = @projectId LIMIT 1;";
                    cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
                    return cmd.ExecuteScalar() != null;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    lease.MarkUnhealthy();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lease.MarkUnhealthy();
                    RecordClassifiedException("SqliteIndex", dbPath, ex);
                    var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: dbPath);
                    Logger.Warning(
                        $"[{classified.Code}] Failed querying Projects table in '{dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordClassifiedException("SqliteIndex", dbPath, ex);
                var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read, filePath: dbPath);
                Logger.Warning(
                    $"[{classified.Code}] Skipping unreadable SQLite index cache database '{dbPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return false;
        }

        internal static string NormalizeExternalLeafName(string? rawName) =>
            SceneGlbExporter.NormalizeExternalLeafName(rawName);

        private static bool IsStreamingSidecarName(string fileName)
        {
            return fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
        }
    }
}
