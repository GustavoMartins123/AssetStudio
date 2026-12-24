using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Indexing.Graph;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public sealed record SemanticGraphUsageItem(
        string AssetUniqueId,
        string Name,
        ClassIDType AssetType,
        string TypeName,
        string Relation,
        string Detail,
        long PathId,
        string SerializedFileName,
        string OriginalPath)
    {
        public string PathIdText => PathId != 0
            ? PathId.ToString(CultureInfo.InvariantCulture)
            : "-";

        public bool IsNavigable => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;

        public string DisplaySummary
        {
            get
            {
                var rel = string.IsNullOrWhiteSpace(Relation) ? "Usage" : Relation;
                return string.IsNullOrWhiteSpace(Detail)
                    ? $"{TypeName} • {rel}"
                    : $"{TypeName} • {rel} • {Detail}";
            }
        }
    }

    public sealed class SemanticGraphUsageResult
    {
        public static readonly SemanticGraphUsageResult Empty = new();

        public string QueryKind { get; init; } = "Empty";
        public string TargetAssetUniqueId { get; init; } = string.Empty;
        public string TargetName { get; init; } = string.Empty;
        public ClassIDType TargetType { get; init; }
        public string Summary { get; init; } = "No usages found.";
        public bool IsTruncated { get; init; }
        public IReadOnlyList<SemanticGraphUsageItem> Items { get; init; } = Array.Empty<SemanticGraphUsageItem>();
    }

    public sealed record BuildDiffAssetSnapshot(
        string AssetUniqueId,
        string SerializedFileName,
        string OriginalPath,
        long PathId,
        string Name,
        ClassIDType Type,
        string Container,
        long ByteStart,
        long ByteSize);

    public sealed class BuildDiffSnapshotLoadResult
    {
        public static BuildDiffSnapshotLoadResult Unavailable(string note) => new()
        {
            HasSnapshots = false,
            Source = "None",
            DiagnosticNote = note ?? string.Empty
        };

        public bool HasSnapshots { get; init; }
        public string Source { get; init; } = "None";
        public string Signature { get; init; } = string.Empty;
        public string DiagnosticNote { get; init; } = string.Empty;
        public IReadOnlyList<BuildDiffAssetSnapshot> Snapshots { get; init; } = Array.Empty<BuildDiffAssetSnapshot>();
    }

    public sealed class IndexedAssetProvenanceRecord
    {
        public string AssetUniqueId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public ClassIDType AssetType { get; init; }
        public string Container { get; init; } = string.Empty;
        public long PathId { get; init; }
        public long ByteStart { get; init; }
        public long ByteSize { get; init; }
        public string SerializedFileName { get; init; } = string.Empty;
        public string OriginalPath { get; init; } = string.Empty;
        public string RelativePath { get; init; } = string.Empty;
        public string UnityVersion { get; init; } = string.Empty;
        public IReadOnlyList<AssetReferenceItem> IncomingReferences { get; init; } = Array.Empty<AssetReferenceItem>();
        public IReadOnlyList<AssetReferenceItem> OutgoingReferences { get; init; } = Array.Empty<AssetReferenceItem>();
    }
}

namespace AssetStudio.Indexing
{
    public partial class SQLiteProjectIndexCache
    {
        // Analysis queries are complete by default. Callers that need a bounded
        // view can pass an explicit positive maxResults value. Keeping the
        // default unbounded avoids silently dropping graph edges once a project
        // has more than 500 references.
        internal const int DefaultAnalysisGraphMaxResults = int.MaxValue;

        public SemanticGraphUsageResult FindMaterialsUsingShader(
            string folderPath,
            string signature,
            string shaderNameOrAssetId,
            int maxResults = DefaultAnalysisGraphMaxResults)
        {
            return FindMaterialsUsingShaderCore(folderPath, signature, shaderNameOrAssetId, maxResults, CancellationToken.None);
        }

        public SemanticGraphUsageResult FindMaterialsUsingShader(
            string folderPath,
            string signature,
            string shaderNameOrAssetId,
            CancellationToken cancellationToken)
        {
            return FindMaterialsUsingShaderCore(folderPath, signature, shaderNameOrAssetId, DefaultAnalysisGraphMaxResults, cancellationToken);
        }

        public SemanticGraphUsageResult FindMaterialsUsingShader(
            string folderPath,
            string signature,
            string shaderNameOrAssetId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            return FindMaterialsUsingShaderCore(folderPath, signature, shaderNameOrAssetId, maxResults, cancellationToken);
        }

        private SemanticGraphUsageResult FindMaterialsUsingShaderCore(
            string folderPath,
            string signature,
            string shaderNameOrAssetId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(shaderNameOrAssetId))
            {
                return SemanticGraphUsageResult.Empty;
            }

            if (!File.Exists(GetDbPath(folderPath)))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "Shader",
                    TargetAssetUniqueId = shaderNameOrAssetId.Trim(),
                    TargetName = shaderNameOrAssetId.Trim(),
                    TargetType = ClassIDType.Shader,
                    Summary = "No SQLite project cache found for this folder."
                };
            }

            var limit = ClampAnalysisLimit(maxResults);
            var fetchLimit = GetFetchLimit(limit);
            var queryKey = shaderNameOrAssetId.Trim();
            var items = new List<SemanticGraphUsageItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var resolvedTargetUid = queryKey;
            var resolvedTargetName = queryKey;
            var truncated = false;

            ExecuteProjectReadQueryCancelable(folderPath, signature, "materials using shader", cancellationToken, (conn, transaction, projectId) =>
            {
                var shaderIds = new HashSet<string>(StringComparer.Ordinal);
                var shaderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Resolve whether input is an Asset UniqueID or a Shader name (or both).
                using (var lookupCmd = conn.CreateCommand())
                {
                    lookupCmd.Transaction = transaction;
                    lookupCmd.CommandText = @"
                        SELECT UniqueID, Name, Type
                        FROM Assets
                        WHERE ProjectId = @projectId
                          AND UniqueID = @key
                        LIMIT 1";
                    lookupCmd.Parameters.AddWithValue("@projectId", projectId);
                    lookupCmd.Parameters.AddWithValue("@key", queryKey);
                    using var cancelReg = RegisterCommandCancellation(lookupCmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(lookupCmd, cancellationToken);
                    if (reader.Read())
                    {
                        var uid = reader.GetString(0);
                        var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        shaderIds.Add(uid);
                        resolvedTargetUid = uid;
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            shaderNames.Add(name);
                            resolvedTargetName = name;
                        }
                    }
                }

                if (shaderIds.Count == 0)
                {
                    shaderNames.Add(queryKey);
                    // Also check if queryKey matches any Shader assets by name so AssetEdges can resolve them.
                    using var nameLookupCmd = conn.CreateCommand();
                    nameLookupCmd.Transaction = transaction;
                    nameLookupCmd.CommandText = @"
                        SELECT UniqueID, Name
                        FROM Assets
                        WHERE ProjectId = @projectId
                          AND Type = @shaderType
                          AND Name = @name COLLATE NOCASE
                        LIMIT 32";
                    nameLookupCmd.Parameters.AddWithValue("@projectId", projectId);
                    nameLookupCmd.Parameters.AddWithValue("@shaderType", (int)ClassIDType.Shader);
                    nameLookupCmd.Parameters.AddWithValue("@name", queryKey);
                    using var cancelReg = RegisterCommandCancellation(nameLookupCmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(nameLookupCmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var uid = reader.GetString(0);
                        var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                        if (!string.IsNullOrWhiteSpace(uid))
                        {
                            shaderIds.Add(uid);
                        }
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            shaderNames.Add(name);
                        }
                    }

                    // Allow AssetEdges direct lookup even when Assets row wasn't present (e.g. synthetic test DB).
                    shaderIds.Add(queryKey);
                }

                // MaterialCache lookup by ShaderName in a single batched pass per chunk (exact matches ranked ahead of substrings).
                var shaderNameList = new List<string>(shaderNames);
                if (shaderNameList.Count > 0 && items.Count < limit)
                {
                    const int shaderNameChunkSize = 100;
                    if (shaderNameList.Count <= shaderNameChunkSize)
                    {
                        using var cmd = CreateMaterialShaderNameCommand(conn, transaction, projectId, shaderNameList, 0, shaderNameList.Count, includeOrderAndLimit: true, fetchLimit);
                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var matId = reader.GetString(0);
                            if (string.IsNullOrWhiteSpace(matId))
                            {
                                continue;
                            }

                            if (!seen.Add($"MAT|{matId}"))
                            {
                                continue;
                            }

                            if (items.Count >= limit)
                            {
                                truncated = true;
                                break;
                            }

                            items.Add(ReadMaterialShaderUsageItem(reader, matId));
                        }
                    }
                    else
                    {
                        var candidates = new Dictionary<string, (int MatchRank, string SortName, SemanticGraphUsageItem Item)>(StringComparer.Ordinal);
                        for (var offset = 0; offset < shaderNameList.Count; offset += shaderNameChunkSize)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var count = Math.Min(shaderNameChunkSize, shaderNameList.Count - offset);
                            using var cmd = CreateMaterialShaderNameCommand(conn, transaction, projectId, shaderNameList, offset, count, includeOrderAndLimit: false, fetchLimit);
                            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                            while (reader.Read())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var matId = reader.GetString(0);
                                if (string.IsNullOrWhiteSpace(matId))
                                {
                                    continue;
                                }

                                var matchRank = reader.GetInt32(8);
                                var sortName = reader.GetString(1);
                                if (candidates.TryGetValue(matId, out var existing))
                                {
                                    if (matchRank < existing.MatchRank)
                                    {
                                        candidates[matId] = (matchRank, sortName, ReadMaterialShaderUsageItem(reader, matId));
                                    }

                                    continue;
                                }

                                candidates[matId] = (matchRank, sortName, ReadMaterialShaderUsageItem(reader, matId));
                            }
                        }

                        var ordered = new List<(int MatchRank, string SortName, string MatId, SemanticGraphUsageItem Item)>(candidates.Count);
                        foreach (var kv in candidates)
                        {
                            ordered.Add((kv.Value.MatchRank, kv.Value.SortName, kv.Key, kv.Value.Item));
                        }

                        ordered.Sort(static (a, b) =>
                        {
                            var cmp = a.MatchRank.CompareTo(b.MatchRank);
                            if (cmp != 0) return cmp;
                            cmp = string.CompareOrdinal(a.SortName, b.SortName);
                            if (cmp != 0) return cmp;
                            return string.CompareOrdinal(a.MatId, b.MatId);
                        });

                        for (var i = 0; i < ordered.Count; i++)
                        {
                            if (!seen.Add($"MAT|{ordered[i].MatId}"))
                            {
                                continue;
                            }

                            if (items.Count >= limit)
                            {
                                truncated = true;
                                break;
                            }

                            items.Add(ordered[i].Item);
                        }
                    }
                }

                // AssetEdges incoming lookup (idx_asset_edges_target_kind) for shader AssetUniqueIDs.
                var shaderIdList = new List<string>(shaderIds);
                if (shaderIdList.Count > 0 && items.Count < limit)
                {
                    const int shaderIdChunkSize = 400;
                    if (shaderIdList.Count <= shaderIdChunkSize)
                    {
                        using var cmd = CreateShaderEdgeLookupCommand(conn, transaction, projectId, shaderIdList.Count, includeOrderAndLimit: true, fetchLimit, out var idParams);
                        for (var i = 0; i < shaderIdList.Count; i++)
                        {
                            idParams[i].Value = shaderIdList[i];
                        }

                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var sourceId = reader.GetString(0);
                            if (string.IsNullOrWhiteSpace(sourceId) || !seen.Add($"MAT|{sourceId}"))
                            {
                                continue;
                            }

                            if (items.Count >= limit)
                            {
                                truncated = true;
                                break;
                            }

                            items.Add(ReadShaderEdgeUsageItem(reader, sourceId));
                        }
                    }
                    else
                    {
                        var edgeCandidates = new Dictionary<string, (string SortName, SemanticGraphUsageItem Item)>(StringComparer.Ordinal);
                        SqliteCommand? fullChunkCmd = null;
                        SqliteParameter[]? fullChunkParams = null;
                        try
                        {
                            for (var offset = 0; offset < shaderIdList.Count; offset += shaderIdChunkSize)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var chunkCount = Math.Min(shaderIdChunkSize, shaderIdList.Count - offset);
                                if (chunkCount == shaderIdChunkSize)
                                {
                                    if (fullChunkCmd == null)
                                    {
                                        fullChunkCmd = CreateShaderEdgeLookupCommand(conn, transaction, projectId, shaderIdChunkSize, includeOrderAndLimit: false, fetchLimit, out fullChunkParams);
                                        fullChunkCmd.Prepare();
                                    }

                                    for (var i = 0; i < shaderIdChunkSize; i++)
                                    {
                                        fullChunkParams![i].Value = shaderIdList[offset + i];
                                    }

                                    using var cancelReg = RegisterCommandCancellation(fullChunkCmd, cancellationToken);
                                    using var reader = ExecuteReaderCancelable(fullChunkCmd, cancellationToken);
                                    while (reader.Read())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        var sourceId = reader.GetString(0);
                                        if (!string.IsNullOrWhiteSpace(sourceId) && !edgeCandidates.ContainsKey(sourceId))
                                        {
                                            edgeCandidates[sourceId] = (reader.GetString(3), ReadShaderEdgeUsageItem(reader, sourceId));
                                        }
                                    }
                                }
                                else
                                {
                                    using var tailCmd = CreateShaderEdgeLookupCommand(conn, transaction, projectId, chunkCount, includeOrderAndLimit: false, fetchLimit, out var tailParams);
                                    for (var i = 0; i < chunkCount; i++)
                                    {
                                        tailParams[i].Value = shaderIdList[offset + i];
                                    }

                                    using var cancelReg = RegisterCommandCancellation(tailCmd, cancellationToken);
                                    using var reader = ExecuteReaderCancelable(tailCmd, cancellationToken);
                                    while (reader.Read())
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();
                                        var sourceId = reader.GetString(0);
                                        if (!string.IsNullOrWhiteSpace(sourceId) && !edgeCandidates.ContainsKey(sourceId))
                                        {
                                            edgeCandidates[sourceId] = (reader.GetString(3), ReadShaderEdgeUsageItem(reader, sourceId));
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            fullChunkCmd?.Dispose();
                        }

                        var orderedEdges = new List<(string SortName, string SourceId, SemanticGraphUsageItem Item)>(edgeCandidates.Count);
                        foreach (var kv in edgeCandidates)
                        {
                            orderedEdges.Add((kv.Value.SortName, kv.Key, kv.Value.Item));
                        }

                        orderedEdges.Sort(static (a, b) =>
                        {
                            var cmp = string.CompareOrdinal(a.SortName, b.SortName);
                            return cmp != 0 ? cmp : string.CompareOrdinal(a.SourceId, b.SourceId);
                        });

                        for (var i = 0; i < orderedEdges.Count; i++)
                        {
                            if (!seen.Add($"MAT|{orderedEdges[i].SourceId}"))
                            {
                                continue;
                            }

                            if (items.Count >= limit)
                            {
                                truncated = true;
                                break;
                            }

                            items.Add(orderedEdges[i].Item);
                        }
                    }
                }
            });

            var summary = items.Count == 0
                ? $"No materials found using shader '{resolvedTargetName}'."
                : truncated
                    ? $"Found {items.Count:N0}+ materials using shader '{resolvedTargetName}' (truncated at {limit:N0})."
                    : $"Found {items.Count:N0} material(s) using shader '{resolvedTargetName}'.";

            return new SemanticGraphUsageResult
            {
                QueryKind = "Shader",
                TargetAssetUniqueId = resolvedTargetUid,
                TargetName = resolvedTargetName,
                TargetType = ClassIDType.Shader,
                Summary = summary,
                IsTruncated = truncated,
                Items = items
            };
        }

        private static SqliteCommand CreateMaterialShaderNameCommand(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            List<string> shaderNames,
            int offset,
            int count,
            bool includeOrderAndLimit,
            int fetchLimit)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;

            string exactPredicate;
            string wherePredicate;
            if (count == 1)
            {
                var shaderName = shaderNames[offset];
                cmd.Parameters.Add("@e0", SqliteType.Text).Value = shaderName;
                cmd.Parameters.Add("@l0", SqliteType.Text).Value = $"%{EscapeLikePattern(shaderName)}%";
                exactPredicate = "LOWER(mc.ShaderName) = LOWER(@e0)";
                wherePredicate = "(LOWER(mc.ShaderName) = LOWER(@e0) OR LOWER(mc.ShaderName) LIKE LOWER(@l0) ESCAPE '\\')";
            }
            else
            {
                var exactTerms = new string[count];
                var likeTerms = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var idx = i.ToString(CultureInfo.InvariantCulture);
                    var pExact = "@e" + idx;
                    var pLike = "@l" + idx;
                    var shaderName = shaderNames[offset + i];
                    cmd.Parameters.Add(pExact, SqliteType.Text).Value = shaderName;
                    cmd.Parameters.Add(pLike, SqliteType.Text).Value = $"%{EscapeLikePattern(shaderName)}%";
                    exactTerms[i] = $"LOWER({pExact})";
                    likeTerms[i] = $"LOWER(mc.ShaderName) LIKE LOWER({pLike}) ESCAPE '\\'";
                }

                var exactIn = $"LOWER(mc.ShaderName) IN ({string.Join(",", exactTerms)})";
                exactPredicate = exactIn;
                wherePredicate = $"({exactIn} OR {string.Join(" OR ", likeTerms)})";
            }

            var tail = includeOrderAndLimit
                ? "\nORDER BY MatchRank ASC, COALESCE(NULLIF(mc.MaterialName, ''), a.Name, '') ASC, mc.MaterialAssetUniqueID ASC\nLIMIT @limit"
                : string.Empty;
            if (includeOrderAndLimit)
            {
                cmd.Parameters.Add("@limit", SqliteType.Integer).Value = fetchLimit;
            }

            cmd.CommandText = $@"
                SELECT
                    mc.MaterialAssetUniqueID,
                    COALESCE(NULLIF(mc.MaterialName, ''), a.Name, ''),
                    COALESCE(a.Type, 21),
                    COALESCE(a.PathID, 0),
                    COALESCE(sf.SerializedFileName, ''),
                    COALESCE(sf.OriginalPath, ''),
                    mc.ShaderName,
                    mc.TextureSlotCount,
                    CASE WHEN {exactPredicate} THEN 0 ELSE 1 END AS MatchRank
                FROM MaterialCache mc
                LEFT JOIN Assets a
                  ON a.ProjectId = mc.ProjectId
                 AND a.UniqueID = mc.MaterialAssetUniqueID
                LEFT JOIN SourceFiles sf
                  ON sf.ProjectId = a.ProjectId
                 AND sf.Id = a.SourceFileId
                WHERE mc.ProjectId = @projectId
                  AND mc.ShaderName <> ''
                  AND {wherePredicate}{tail}";
            return cmd;
        }

        private static SemanticGraphUsageItem ReadMaterialShaderUsageItem(SqliteDataReader reader, string matId)
        {
            var name = reader.GetString(1);
            var type = (ClassIDType)reader.GetInt32(2);
            if (type == ClassIDType.UnknownType)
            {
                type = ClassIDType.Material;
            }

            var pathId = reader.GetInt64(3);
            var sfName = reader.GetString(4);
            var origPath = reader.GetString(5);
            var matchedShader = reader.GetString(6);
            var texSlots = reader.GetInt32(7);
            var detail = texSlots > 0
                ? $"Shader: {matchedShader} ({texSlots} texture slot(s))"
                : $"Shader: {matchedShader}";

            return new SemanticGraphUsageItem(
                AssetUniqueId: matId,
                Name: string.IsNullOrWhiteSpace(name) ? $"Material ({pathId})" : name,
                AssetType: type,
                TypeName: AssetItem.GetCachedTypeString(type),
                Relation: "Material (ShaderName)",
                Detail: detail,
                PathId: pathId,
                SerializedFileName: sfName,
                OriginalPath: origPath);
        }

        private static SqliteCommand CreateShaderEdgeLookupCommand(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            int paramCount,
            bool includeOrderAndLimit,
            int fetchLimit,
            out SqliteParameter[] idParams)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            idParams = new SqliteParameter[paramCount];
            var placeholders = new string[paramCount];
            for (var i = 0; i < paramCount; i++)
            {
                var pName = "@s" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = pName;
                idParams[i] = cmd.Parameters.Add(pName, SqliteType.Text);
            }

            var targetFilter = paramCount == 1
                ? $"ae.TargetAssetUniqueID = {placeholders[0]}"
                : $"ae.TargetAssetUniqueID IN ({string.Join(",", placeholders)})";
            const string selfExclude = "AND ae.SourceAssetUniqueID <> ae.TargetAssetUniqueID";
            var tail = includeOrderAndLimit
                ? "\nORDER BY COALESCE(a.Name, '') ASC, ae.SourceAssetUniqueID ASC\nLIMIT @limit"
                : string.Empty;
            if (includeOrderAndLimit)
            {
                cmd.Parameters.Add("@limit", SqliteType.Integer).Value = fetchLimit;
            }

            cmd.CommandText = $@"
                SELECT
                    ae.SourceAssetUniqueID,
                    ae.EdgeKind,
                    ae.SlotName,
                    COALESCE(a.Name, ''),
                    COALESCE(a.Type, 21),
                    COALESCE(a.PathID, ae.SourcePathID),
                    COALESCE(sf.SerializedFileName, ''),
                    COALESCE(sf.OriginalPath, '')
                FROM AssetEdges ae
                LEFT JOIN Assets a
                  ON a.ProjectId = ae.ProjectId
                 AND a.UniqueID = ae.SourceAssetUniqueID
                LEFT JOIN SourceFiles sf
                  ON sf.ProjectId = a.ProjectId
                 AND sf.Id = a.SourceFileId
                WHERE ae.ProjectId = @projectId
                  AND {targetFilter}
                  AND ae.SourceAssetUniqueID <> ''
                  {selfExclude}{tail}";
            return cmd;
        }

        private static SemanticGraphUsageItem ReadShaderEdgeUsageItem(SqliteDataReader reader, string sourceId)
        {
            var edgeKind = reader.GetString(1);
            var slotName = reader.GetString(2);
            var name = reader.GetString(3);
            var type = (ClassIDType)reader.GetInt32(4);
            if (type == ClassIDType.UnknownType)
            {
                type = ClassIDType.Material;
            }

            var pathId = reader.GetInt64(5);
            var sfName = reader.GetString(6);
            var origPath = reader.GetString(7);
            var detail = string.IsNullOrWhiteSpace(slotName)
                ? $"Edge: {edgeKind}"
                : $"Edge: {edgeKind} ({slotName})";

            return new SemanticGraphUsageItem(
                AssetUniqueId: sourceId,
                Name: string.IsNullOrWhiteSpace(name) ? $"{AssetItem.GetCachedTypeString(type)} ({pathId})" : name,
                AssetType: type,
                TypeName: AssetItem.GetCachedTypeString(type),
                Relation: "Material (Shader Edge)",
                Detail: detail,
                PathId: pathId,
                SerializedFileName: sfName,
                OriginalPath: origPath);
        }

        public SemanticGraphUsageResult FindUsagesOfTexture(
            string folderPath,
            string signature,
            string textureAssetUniqueId,
            int maxResults = DefaultAnalysisGraphMaxResults)
        {
            return FindUsagesOfTextureCore(folderPath, signature, textureAssetUniqueId, maxResults, CancellationToken.None);
        }

        public SemanticGraphUsageResult FindUsagesOfTexture(
            string folderPath,
            string signature,
            string textureAssetUniqueId,
            CancellationToken cancellationToken)
        {
            return FindUsagesOfTextureCore(folderPath, signature, textureAssetUniqueId, DefaultAnalysisGraphMaxResults, cancellationToken);
        }

        public SemanticGraphUsageResult FindUsagesOfTexture(
            string folderPath,
            string signature,
            string textureAssetUniqueId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            return FindUsagesOfTextureCore(folderPath, signature, textureAssetUniqueId, maxResults, cancellationToken);
        }

        private SemanticGraphUsageResult FindUsagesOfTextureCore(
            string folderPath,
            string signature,
            string textureAssetUniqueId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(textureAssetUniqueId))
            {
                return SemanticGraphUsageResult.Empty;
            }

            var targetId = textureAssetUniqueId.Trim();
            if (!File.Exists(GetDbPath(folderPath)))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "Texture",
                    TargetAssetUniqueId = targetId,
                    TargetName = targetId,
                    TargetType = ClassIDType.Texture2D,
                    Summary = "No SQLite project cache found for this folder."
                };
            }

            var limit = ClampAnalysisLimit(maxResults);
            var fetchLimit = GetFetchLimit(limit);
            var items = new List<SemanticGraphUsageItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var materialIds = new List<string>();
            var seenMaterialIds = new HashSet<string>(StringComparer.Ordinal);
            var materialNamesById = new Dictionary<string, string>(StringComparer.Ordinal);
            var targetName = targetId;
            var targetType = ClassIDType.Texture2D;
            var truncated = false;

            ExecuteProjectReadQueryCancelable(folderPath, signature, "usages of texture", cancellationToken, (conn, transaction, projectId) =>
            {
                ResolveAssetHeader(conn, transaction, projectId, targetId, ref targetName, ref targetType, cancellationToken);

                // Direct Materials via MaterialCache (idx_material_cache_main_tex).
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        SELECT
                            mc.MaterialAssetUniqueID,
                            mc.MainTextureSlotName,
                            COALESCE(NULLIF(mc.MaterialName, ''), a.Name, ''),
                            COALESCE(a.Type, 21),
                            COALESCE(a.PathID, 0),
                            COALESCE(sf.SerializedFileName, ''),
                            COALESCE(sf.OriginalPath, ''),
                            mc.ShaderName
                        FROM MaterialCache mc
                        LEFT JOIN Assets a
                          ON a.ProjectId = mc.ProjectId
                         AND a.UniqueID = mc.MaterialAssetUniqueID
                        LEFT JOIN SourceFiles sf
                          ON sf.ProjectId = a.ProjectId
                         AND sf.Id = a.SourceFileId
                        WHERE mc.ProjectId = @projectId
                          AND mc.MainTextureAssetUniqueID = @texId
                          AND mc.MaterialAssetUniqueID <> ''
                        ORDER BY COALESCE(NULLIF(mc.MaterialName, ''), a.Name, '') ASC, mc.MaterialAssetUniqueID ASC
                        LIMIT @limit";
                    cmd.Parameters.AddWithValue("@projectId", projectId);
                    cmd.Parameters.AddWithValue("@texId", targetId);
                    cmd.Parameters.AddWithValue("@limit", fetchLimit);
                    using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var matId = reader.GetString(0);
                        if (string.IsNullOrWhiteSpace(matId))
                        {
                            continue;
                        }

                        var slotName = reader.GetString(1);
                        var name = reader.GetString(2);
                        var type = (ClassIDType)reader.GetInt32(3);
                        if (type == ClassIDType.UnknownType) type = ClassIDType.Material;
                        var pathId = reader.GetInt64(4);
                        var sfName = reader.GetString(5);
                        var origPath = reader.GetString(6);
                        var shaderName = reader.GetString(7);
                        var displayName = string.IsNullOrWhiteSpace(name) ? $"Material ({pathId})" : name;

                        if (seenMaterialIds.Add(matId))
                        {
                            materialIds.Add(matId);
                            materialNamesById[matId] = displayName;
                        }

                        if (!seen.Add($"MAT|{matId}"))
                        {
                            continue;
                        }

                        if (items.Count >= limit)
                        {
                            truncated = true;
                            break;
                        }

                        var detail = BuildTextureSlotDetail(slotName, isMain: true, shaderName);
                        items.Add(new SemanticGraphUsageItem(
                            AssetUniqueId: matId,
                            Name: displayName,
                            AssetType: type,
                            TypeName: AssetItem.GetCachedTypeString(type),
                            Relation: "Material (Main Texture)",
                            Detail: detail,
                            PathId: pathId,
                            SerializedFileName: sfName,
                            OriginalPath: origPath));
                    }
                }

                // Direct Materials via MaterialTextures (catches non-main texture slots like _BumpMap / _EmissionMap).
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        SELECT
                            mt.MaterialAssetUniqueID,
                            mt.SlotName,
                            mt.IsMainTexture,
                            COALESCE(a.Name, ''),
                            COALESCE(a.Type, 21),
                            COALESCE(a.PathID, 0),
                            COALESCE(sf.SerializedFileName, ''),
                            COALESCE(sf.OriginalPath, '')
                        FROM MaterialTextures mt
                        LEFT JOIN Assets a
                          ON a.ProjectId = mt.ProjectId
                         AND a.UniqueID = mt.MaterialAssetUniqueID
                        LEFT JOIN SourceFiles sf
                          ON sf.ProjectId = a.ProjectId
                         AND sf.Id = a.SourceFileId
                        WHERE mt.ProjectId = @projectId
                          AND mt.TextureAssetUniqueID = @texId
                          AND mt.MaterialAssetUniqueID <> ''
                        ORDER BY mt.IsMainTexture DESC, mt.SlotIndex ASC, mt.MaterialAssetUniqueID ASC
                        LIMIT @limit";
                    cmd.Parameters.AddWithValue("@projectId", projectId);
                    cmd.Parameters.AddWithValue("@texId", targetId);
                    cmd.Parameters.AddWithValue("@limit", fetchLimit);
                    using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var matId = reader.GetString(0);
                        if (string.IsNullOrWhiteSpace(matId))
                        {
                            continue;
                        }

                        var slotName = reader.GetString(1);
                        var isMain = reader.GetInt32(2) != 0;
                        var name = reader.GetString(3);
                        var type = (ClassIDType)reader.GetInt32(4);
                        if (type == ClassIDType.UnknownType) type = ClassIDType.Material;
                        var pathId = reader.GetInt64(5);
                        var sfName = reader.GetString(6);
                        var origPath = reader.GetString(7);
                        var displayName = string.IsNullOrWhiteSpace(name) ? $"Material ({pathId})" : name;

                        if (seenMaterialIds.Add(matId))
                        {
                            materialIds.Add(matId);
                            materialNamesById[matId] = displayName;
                        }

                        if (!seen.Add($"MAT|{matId}"))
                        {
                            continue;
                        }

                        if (items.Count >= limit)
                        {
                            truncated = true;
                            break;
                        }

                        items.Add(new SemanticGraphUsageItem(
                            AssetUniqueId: matId,
                            Name: displayName,
                            AssetType: type,
                            TypeName: AssetItem.GetCachedTypeString(type),
                            Relation: isMain ? "Material (Main Texture)" : "Material (Texture Slot)",
                            Detail: BuildTextureSlotDetail(slotName, isMain, string.Empty),
                            PathId: pathId,
                            SerializedFileName: sfName,
                            OriginalPath: origPath));
                    }
                }

                // Direct incoming AssetEdges (e.g. Sprite -> Texture2D, SpriteAtlas, or Material edge).
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        SELECT
                            ae.SourceAssetUniqueID,
                            ae.EdgeKind,
                            ae.SlotName,
                            COALESCE(a.Name, ''),
                            COALESCE(a.Type, 0),
                            COALESCE(a.PathID, ae.SourcePathID),
                            COALESCE(sf.SerializedFileName, ''),
                            COALESCE(sf.OriginalPath, '')
                        FROM AssetEdges ae
                        LEFT JOIN Assets a
                          ON a.ProjectId = ae.ProjectId
                         AND a.UniqueID = ae.SourceAssetUniqueID
                        LEFT JOIN SourceFiles sf
                          ON sf.ProjectId = a.ProjectId
                         AND sf.Id = a.SourceFileId
                        WHERE ae.ProjectId = @projectId
                          AND ae.TargetAssetUniqueID = @texId
                          AND ae.SourceAssetUniqueID <> ''
                          AND ae.SourceAssetUniqueID <> @texId
                        LIMIT @limit";
                    cmd.Parameters.AddWithValue("@projectId", projectId);
                    cmd.Parameters.AddWithValue("@texId", targetId);
                    cmd.Parameters.AddWithValue("@limit", fetchLimit);
                    using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var sourceId = reader.GetString(0);
                        if (string.IsNullOrWhiteSpace(sourceId))
                        {
                            continue;
                        }

                        var edgeKind = reader.GetString(1);
                        var slotName = reader.GetString(2);
                        var name = reader.GetString(3);
                        var type = (ClassIDType)reader.GetInt32(4);
                        var pathId = reader.GetInt64(5);
                        var sfName = reader.GetString(6);
                        var origPath = reader.GetString(7);
                        var displayName = string.IsNullOrWhiteSpace(name)
                            ? $"{AssetItem.GetCachedTypeString(type)} ({pathId})"
                            : name;

                        if (type == ClassIDType.Material && seenMaterialIds.Add(sourceId))
                        {
                            materialIds.Add(sourceId);
                            materialNamesById[sourceId] = displayName;
                        }

                        var dedupKey = type == ClassIDType.Material ? $"MAT|{sourceId}" : $"EDGE|{sourceId}";
                        if (!seen.Add(dedupKey))
                        {
                            continue;
                        }

                        if (items.Count >= limit)
                        {
                            truncated = true;
                            break;
                        }

                        items.Add(new SemanticGraphUsageItem(
                            AssetUniqueId: sourceId,
                            Name: displayName,
                            AssetType: type,
                            TypeName: AssetItem.GetCachedTypeString(type),
                            Relation: $"Direct Reference ({edgeKind})",
                            Detail: string.IsNullOrWhiteSpace(slotName) ? edgeKind : $"Slot: {slotName}",
                            PathId: pathId,
                            SerializedFileName: sfName,
                            OriginalPath: origPath));
                    }
                }

                // Downstream Meshes & Models using those Materials (MeshMaterialResolvedCache + CompositeAssetParts + ModelGroups).
                if (materialIds.Count > 0 && items.Count < limit)
                {
                    CollectDownstreamMeshesAndModelsForMaterials(
                        conn,
                        transaction,
                        projectId,
                        materialIds,
                        materialNamesById,
                        items,
                        seen,
                        limit,
                        ref truncated,
                        cancellationToken);
                }
            });

            var matCount = materialIds.Count;
            var downstreamCount = Math.Max(0, items.Count - matCount);
            var summary = items.Count == 0
                ? $"No usages found for '{targetName}'."
                : truncated
                    ? $"Found {items.Count:N0}+ usages for '{targetName}' ({matCount:N0} material(s), {downstreamCount:N0} downstream mesh/model/reference usage(s); truncated)."
                    : $"Found {items.Count:N0} usage(s) for '{targetName}' ({matCount:N0} material(s), {downstreamCount:N0} downstream usage(s)).";

            return new SemanticGraphUsageResult
            {
                QueryKind = "Texture",
                TargetAssetUniqueId = targetId,
                TargetName = targetName,
                TargetType = targetType,
                Summary = summary,
                IsTruncated = truncated,
                Items = items
            };
        }

        public SemanticGraphUsageResult FindModelsUsingMaterial(
            string folderPath,
            string signature,
            string materialAssetUniqueId,
            int maxResults = DefaultAnalysisGraphMaxResults)
        {
            return FindModelsUsingMaterialCore(folderPath, signature, materialAssetUniqueId, maxResults, CancellationToken.None);
        }

        public SemanticGraphUsageResult FindModelsUsingMaterial(
            string folderPath,
            string signature,
            string materialAssetUniqueId,
            CancellationToken cancellationToken)
        {
            return FindModelsUsingMaterialCore(folderPath, signature, materialAssetUniqueId, DefaultAnalysisGraphMaxResults, cancellationToken);
        }

        public SemanticGraphUsageResult FindModelsUsingMaterial(
            string folderPath,
            string signature,
            string materialAssetUniqueId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            return FindModelsUsingMaterialCore(folderPath, signature, materialAssetUniqueId, maxResults, cancellationToken);
        }

        private SemanticGraphUsageResult FindModelsUsingMaterialCore(
            string folderPath,
            string signature,
            string materialAssetUniqueId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(materialAssetUniqueId))
            {
                return SemanticGraphUsageResult.Empty;
            }

            var targetId = materialAssetUniqueId.Trim();
            if (!File.Exists(GetDbPath(folderPath)))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "Material",
                    TargetAssetUniqueId = targetId,
                    TargetName = targetId,
                    TargetType = ClassIDType.Material,
                    Summary = "No SQLite project cache found for this folder."
                };
            }

            var limit = ClampAnalysisLimit(maxResults);
            var items = new List<SemanticGraphUsageItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var targetName = targetId;
            var targetType = ClassIDType.Material;
            var truncated = false;

            ExecuteProjectReadQueryCancelable(folderPath, signature, "models using material", cancellationToken, (conn, transaction, projectId) =>
            {
                ResolveAssetHeader(conn, transaction, projectId, targetId, ref targetName, ref targetType, cancellationToken);

                var materialNamesById = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [targetId] = targetName
                };

                CollectDownstreamMeshesAndModelsForMaterials(
                    conn,
                    transaction,
                    projectId,
                    new[] { targetId },
                    materialNamesById,
                    items,
                    seen,
                    limit,
                    ref truncated,
                    cancellationToken);
            });

            var summary = items.Count == 0
                ? $"No meshes or models found using material '{targetName}'."
                : truncated
                    ? $"Found {items.Count:N0}+ mesh/model usages for material '{targetName}' (truncated at {limit:N0})."
                    : $"Found {items.Count:N0} mesh/model usage(s) for material '{targetName}'.";

            return new SemanticGraphUsageResult
            {
                QueryKind = "Material",
                TargetAssetUniqueId = targetId,
                TargetName = targetName,
                TargetType = targetType,
                Summary = summary,
                IsTruncated = truncated,
                Items = items
            };
        }

        public SemanticGraphUsageResult FindAnimationsForAvatarOrRig(
            string folderPath,
            string signature,
            string avatarOrModelGroupId,
            int maxResults = DefaultAnalysisGraphMaxResults)
        {
            return FindAnimationsForAvatarOrRigCore(folderPath, signature, avatarOrModelGroupId, maxResults, CancellationToken.None);
        }

        public SemanticGraphUsageResult FindAnimationsForAvatarOrRig(
            string folderPath,
            string signature,
            string avatarOrModelGroupId,
            CancellationToken cancellationToken)
        {
            return FindAnimationsForAvatarOrRigCore(folderPath, signature, avatarOrModelGroupId, DefaultAnalysisGraphMaxResults, cancellationToken);
        }

        public SemanticGraphUsageResult FindAnimationsForAvatarOrRig(
            string folderPath,
            string signature,
            string avatarOrModelGroupId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            return FindAnimationsForAvatarOrRigCore(folderPath, signature, avatarOrModelGroupId, maxResults, cancellationToken);
        }

        private SemanticGraphUsageResult FindAnimationsForAvatarOrRigCore(
            string folderPath,
            string signature,
            string avatarOrModelGroupId,
            int maxResults,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(avatarOrModelGroupId))
            {
                return SemanticGraphUsageResult.Empty;
            }

            var targetId = avatarOrModelGroupId.Trim();
            if (!File.Exists(GetDbPath(folderPath)))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "AnimationRig",
                    TargetAssetUniqueId = targetId,
                    TargetName = targetId,
                    TargetType = ClassIDType.Avatar,
                    Summary = "No SQLite project cache found for this folder."
                };
            }

            var limit = ClampAnalysisLimit(maxResults);
            var fetchLimit = GetFetchLimit(limit);
            var items = new List<SemanticGraphUsageItem>();
            var seenClips = new HashSet<string>(StringComparer.Ordinal);
            var targetName = targetId;
            var targetType = ClassIDType.Avatar;
            var truncated = false;

            ExecuteProjectReadQueryCancelable(folderPath, signature, "animations for avatar or rig", cancellationToken, (conn, transaction, projectId) =>
            {
                ResolveAssetHeader(conn, transaction, projectId, targetId, ref targetName, ref targetType, cancellationToken);

                var avatarIds = new HashSet<string>(StringComparer.Ordinal) { targetId };
                var meshIds = new HashSet<string>(StringComparer.Ordinal) { targetId };
                var modelGroupIds = new HashSet<string>(StringComparer.Ordinal) { targetId };
                var animatorIds = new HashSet<string>(StringComparer.Ordinal) { targetId };

                // Expand linked rig identities via indexed ModelGroups & CompositeAssets lookups.
                using (var grpCmd = conn.CreateCommand())
                {
                    grpCmd.Transaction = transaction;
                    grpCmd.CommandText = @"
                        SELECT GroupAssetUniqueID, AvatarAssetUniqueID, AnimatorAssetUniqueID, GroupName
                        FROM ModelGroups
                        WHERE ProjectId = @projectId
                          AND (GroupAssetUniqueID = @id
                               OR AvatarAssetUniqueID = @id
                               OR AnimatorAssetUniqueID = @id
                               OR RootGameObjectAssetUniqueID = @id)
                        LIMIT 32";
                    grpCmd.Parameters.AddWithValue("@projectId", projectId);
                    grpCmd.Parameters.AddWithValue("@id", targetId);
                    using var cancelReg = RegisterCommandCancellation(grpCmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(grpCmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AddNonEmpty(modelGroupIds, reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
                        AddNonEmpty(avatarIds, reader.IsDBNull(1) ? string.Empty : reader.GetString(1));
                        AddNonEmpty(animatorIds, reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
                        if (string.Equals(targetName, targetId, StringComparison.Ordinal) && !reader.IsDBNull(3))
                        {
                            var grpName = reader.GetString(3);
                            if (!string.IsNullOrWhiteSpace(grpName))
                            {
                                targetName = grpName;
                            }
                        }
                    }
                }

                using (var compCmd = conn.CreateCommand())
                {
                    compCmd.Transaction = transaction;
                    compCmd.CommandText = @"
                        SELECT CompositeAssetUniqueID, AvatarAssetUniqueID, AnimatorAssetUniqueID, DisplayName
                        FROM CompositeAssets
                        WHERE ProjectId = @projectId
                          AND (CompositeAssetUniqueID = @id
                               OR AvatarAssetUniqueID = @id
                               OR AnimatorAssetUniqueID = @id
                               OR RootGameObjectAssetUniqueID = @id)
                        LIMIT 32";
                    compCmd.Parameters.AddWithValue("@projectId", projectId);
                    compCmd.Parameters.AddWithValue("@id", targetId);
                    using var cancelReg = RegisterCommandCancellation(compCmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(compCmd, cancellationToken);
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AddNonEmpty(modelGroupIds, reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
                        AddNonEmpty(avatarIds, reader.IsDBNull(1) ? string.Empty : reader.GetString(1));
                        AddNonEmpty(animatorIds, reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
                        if (string.Equals(targetName, targetId, StringComparison.Ordinal) && !reader.IsDBNull(3))
                        {
                            var dispName = reader.GetString(3);
                            if (!string.IsNullOrWhiteSpace(dispName))
                            {
                                targetName = dispName;
                            }
                        }
                    }
                }

                var rawCandidates = new List<(string ClipId, string ClipName, long PathId, string SfName, string OrigPath, string RelKind, int MatchScore, int MatchedBones, int TotalBones)>();

                void QueryTargetsByColumn(string columnName, HashSet<string> ids)
                {
                    var idList = new List<string>(ids.Count);
                    foreach (var id in ids)
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            idList.Add(id);
                        }
                    }

                    if (idList.Count == 0)
                    {
                        return;
                    }

                    const int chunkSize = 400;
                    var applyOrderAndLimit = limit != int.MaxValue && idList.Count <= chunkSize;
                    var nonEmptyGuard = string.Equals(columnName, "ModelGroupId", StringComparison.Ordinal)
                        ? " AND t.ModelGroupId <> ''"
                        : string.Empty;
                    var tail = applyOrderAndLimit
                        ? "\nORDER BY t.MatchScore DESC, t.MatchedBoneCount DESC, t.ClipAssetUniqueID ASC\nLIMIT @limit"
                        : string.Empty;

                    void ExecuteTargetChunk(SqliteCommand cmd)
                    {
                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            rawCandidates.Add((
                                reader.GetString(0),
                                reader.GetString(1),
                                reader.GetInt64(2),
                                reader.GetString(3),
                                reader.GetString(4),
                                reader.GetString(5),
                                reader.GetInt32(6),
                                reader.GetInt32(7),
                                reader.GetInt32(8)));
                        }
                    }

                    SqliteCommand CreateChunkCommand(int paramCount, out SqliteParameter[] idParams)
                    {
                        var cmd = conn.CreateCommand();
                        cmd.Transaction = transaction;
                        cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
                        idParams = new SqliteParameter[paramCount];
                        var placeholders = new string[paramCount];
                        for (var i = 0; i < paramCount; i++)
                        {
                            var pName = "@p" + i.ToString(CultureInfo.InvariantCulture);
                            placeholders[i] = pName;
                            idParams[i] = cmd.Parameters.Add(pName, SqliteType.Text);
                        }

                        if (applyOrderAndLimit)
                        {
                            cmd.Parameters.Add("@limit", SqliteType.Integer).Value = fetchLimit;
                        }

                        cmd.CommandText = $@"
                            SELECT
                                t.ClipAssetUniqueID,
                                COALESCE(c.Name, ''),
                                COALESCE(c.PathID, 0),
                                COALESCE(sf.SerializedFileName, ''),
                                COALESCE(sf.OriginalPath, ''),
                                t.RelationKind,
                                t.MatchScore,
                                t.MatchedBoneCount,
                                t.TotalClipBoneCount
                            FROM AnimationClipTargets t
                            LEFT JOIN Assets c
                              ON c.ProjectId = t.ProjectId
                             AND c.UniqueID = t.ClipAssetUniqueID
                            LEFT JOIN SourceFiles sf
                              ON sf.ProjectId = c.ProjectId
                             AND sf.Id = c.SourceFileId
                            WHERE t.ProjectId = @projectId{nonEmptyGuard}
                              AND t.{columnName} IN ({string.Join(",", placeholders)})
                              AND t.ClipAssetUniqueID <> ''{tail}";
                        return cmd;
                    }

                    SqliteCommand? fullChunkCmd = null;
                    SqliteParameter[]? fullChunkParams = null;
                    try
                    {
                        for (var offset = 0; offset < idList.Count; offset += chunkSize)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var chunkCount = Math.Min(chunkSize, idList.Count - offset);
                            if (chunkCount == chunkSize)
                            {
                                if (fullChunkCmd == null)
                                {
                                    fullChunkCmd = CreateChunkCommand(chunkSize, out fullChunkParams);
                                    fullChunkCmd.Prepare();
                                }

                                for (var i = 0; i < chunkSize; i++)
                                {
                                    fullChunkParams![i].Value = idList[offset + i];
                                }

                                ExecuteTargetChunk(fullChunkCmd);
                            }
                            else
                            {
                                using var tailCmd = CreateChunkCommand(chunkCount, out var tailParams);
                                for (var i = 0; i < chunkCount; i++)
                                {
                                    tailParams[i].Value = idList[offset + i];
                                }

                                ExecuteTargetChunk(tailCmd);
                            }
                        }
                    }
                    finally
                    {
                        fullChunkCmd?.Dispose();
                    }
                }

                // Indexed queries on AvatarAssetUniqueID & MeshAssetUniqueID
                QueryTargetsByColumn("AvatarAssetUniqueID", avatarIds);
                QueryTargetsByColumn("MeshAssetUniqueID", meshIds);
                // ModelGroupId & AnimatorAssetUniqueID
                QueryTargetsByColumn("ModelGroupId", modelGroupIds);
                QueryTargetsByColumn("AnimatorAssetUniqueID", animatorIds);

                rawCandidates.Sort(static (a, b) =>
                {
                    var cmp = b.MatchScore.CompareTo(a.MatchScore);
                    if (cmp != 0) return cmp;
                    cmp = b.MatchedBones.CompareTo(a.MatchedBones);
                    if (cmp != 0) return cmp;
                    cmp = string.Compare(a.ClipName, b.ClipName, StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp;
                    return string.CompareOrdinal(a.ClipId, b.ClipId);
                });

                foreach (var c in rawCandidates)
                {
                    if (!seenClips.Add(c.ClipId))
                    {
                        continue;
                    }

                    if (items.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    var relLabel = string.IsNullOrWhiteSpace(c.RelKind)
                        ? "Compatible AnimationClip"
                        : $"Animation ({c.RelKind})";
                    var detailParts = new List<string>(2);
                    if (c.MatchScore > 0)
                    {
                        detailParts.Add($"Score {c.MatchScore}");
                    }
                    if (c.TotalBones > 0)
                    {
                        detailParts.Add($"Bones {c.MatchedBones}/{c.TotalBones}");
                    }

                    items.Add(new SemanticGraphUsageItem(
                        AssetUniqueId: c.ClipId,
                        Name: string.IsNullOrWhiteSpace(c.ClipName) ? $"AnimationClip ({c.PathId})" : c.ClipName,
                        AssetType: ClassIDType.AnimationClip,
                        TypeName: AssetItem.GetCachedTypeString(ClassIDType.AnimationClip),
                        Relation: relLabel,
                        Detail: string.Join(" • ", detailParts),
                        PathId: c.PathId,
                        SerializedFileName: c.SfName,
                        OriginalPath: c.OrigPath));
                }
            });

            var summary = items.Count == 0
                ? $"No compatible AnimationClips found for '{targetName}'."
                : truncated
                    ? $"Found {items.Count:N0}+ compatible AnimationClips for '{targetName}' (truncated at {limit:N0})."
                    : $"Found {items.Count:N0} compatible AnimationClip(s) for '{targetName}'.";

            return new SemanticGraphUsageResult
            {
                QueryKind = "AnimationRig",
                TargetAssetUniqueId = targetId,
                TargetName = targetName,
                TargetType = targetType,
                Summary = summary,
                IsTruncated = truncated,
                Items = items
            };
        }

        public SemanticGraphUsageResult GetAssetUsageSummary(
            string folderPath,
            string signature,
            string assetUniqueId,
            ClassIDType assetType,
            string? assetName = null,
            int maxResults = DefaultAnalysisGraphMaxResults)
        {
            return GetAssetUsageSummaryCore(folderPath, signature, assetUniqueId, assetType, assetName, maxResults, CancellationToken.None);
        }

        public SemanticGraphUsageResult GetAssetUsageSummary(
            string folderPath,
            string signature,
            string assetUniqueId,
            ClassIDType assetType,
            string? assetName,
            CancellationToken cancellationToken)
        {
            return GetAssetUsageSummaryCore(folderPath, signature, assetUniqueId, assetType, assetName, DefaultAnalysisGraphMaxResults, cancellationToken);
        }

        public SemanticGraphUsageResult GetAssetUsageSummary(
            string folderPath,
            string signature,
            string assetUniqueId,
            ClassIDType assetType,
            string? assetName,
            int maxResults,
            CancellationToken cancellationToken)
        {
            return GetAssetUsageSummaryCore(folderPath, signature, assetUniqueId, assetType, assetName, maxResults, cancellationToken);
        }

        private SemanticGraphUsageResult GetAssetUsageSummaryCore(
            string folderPath,
            string signature,
            string assetUniqueId,
            ClassIDType assetType,
            string? assetName,
            int maxResults,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || (string.IsNullOrWhiteSpace(assetUniqueId) && string.IsNullOrWhiteSpace(assetName)))
            {
                return SemanticGraphUsageResult.Empty;
            }

            var limit = ClampAnalysisLimit(maxResults);
            var effectiveId = assetUniqueId?.Trim() ?? string.Empty;
            var effectiveName = string.IsNullOrWhiteSpace(assetName) ? effectiveId : assetName.Trim();

            SemanticGraphUsageResult primaryResult;
            switch (assetType)
            {
                case ClassIDType.Shader:
                {
                    var key = !string.IsNullOrWhiteSpace(effectiveId) ? effectiveId : effectiveName;
                    primaryResult = FindMaterialsUsingShaderCore(folderPath, signature, key, limit, cancellationToken);
                    if (primaryResult.Items.Count == 0
                        && !string.IsNullOrWhiteSpace(assetName)
                        && !string.Equals(key, assetName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        primaryResult = FindMaterialsUsingShaderCore(folderPath, signature, assetName.Trim(), limit, cancellationToken);
                    }
                    break;
                }

                case ClassIDType.Texture2D:
                case ClassIDType.Sprite:
                case ClassIDType.Texture2DArray:
                case ClassIDType.Cubemap:
                    primaryResult = FindUsagesOfTextureCore(folderPath, signature, effectiveId, limit, cancellationToken);
                    break;

                case ClassIDType.Material:
                    primaryResult = FindModelsUsingMaterialCore(folderPath, signature, effectiveId, limit, cancellationToken);
                    break;

                case ClassIDType.Avatar:
                case ClassIDType.Animator:
                case ClassIDType.GameObject:
                    primaryResult = FindAnimationsForAvatarOrRigCore(folderPath, signature, effectiveId, limit, cancellationToken);
                    break;

                case ClassIDType.Mesh:
                {
                    var anims = FindAnimationsForAvatarOrRigCore(folderPath, signature, effectiveId, limit, cancellationToken);
                    var fallbackRefs = BuildFallbackUsageFromReferences(folderPath, signature, effectiveId, assetType, effectiveName, limit, cancellationToken);
                    primaryResult = MergeUsageResults("Mesh", effectiveId, effectiveName, assetType, fallbackRefs, anims, limit);
                    break;
                }

                default:
                    return BuildFallbackUsageFromReferences(folderPath, signature, effectiveId, assetType, effectiveName, limit, cancellationToken);
            }

            if (primaryResult.Items.Count > 0 || string.IsNullOrWhiteSpace(effectiveId))
            {
                return primaryResult;
            }

            var referencesFallback = BuildFallbackUsageFromReferences(folderPath, signature, effectiveId, assetType, effectiveName, limit, cancellationToken);
            return referencesFallback.Items.Count > 0 ? referencesFallback : primaryResult;
        }

        public BuildDiffSnapshotLoadResult LoadAssetDiffSnapshots(
            string folderPath,
            string? signature = null,
            CancellationToken cancellationToken = default)
        {
            var snapshots = new List<BuildDiffAssetSnapshot>();
            var ok = StreamAssetDiffSnapshots(
                folderPath,
                signature,
                snapshots.Add,
                out var source,
                out var resolvedSignature,
                out var diagnosticNote,
                out _,
                cancellationToken);

            if (!ok)
            {
                return BuildDiffSnapshotLoadResult.Unavailable(diagnosticNote);
            }

            return new BuildDiffSnapshotLoadResult
            {
                HasSnapshots = true,
                Source = source,
                Signature = resolvedSignature,
                DiagnosticNote = diagnosticNote,
                Snapshots = snapshots
            };
        }

        internal bool StreamAssetDiffSnapshots(
            string folderPath,
            string? signature,
            Action<BuildDiffAssetSnapshot> onSnapshot,
            out string source,
            out string resolvedSignature,
            out string diagnosticNote,
            out int snapshotCount,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(onSnapshot);
            source = "None";
            resolvedSignature = string.Empty;
            diagnosticNote = string.Empty;
            snapshotCount = 0;

            if (string.IsNullOrWhiteSpace(folderPath))
            {
                diagnosticNote = "Folder path is empty.";
                return false;
            }

            var dbPath = GetDbPath(folderPath);
            var idxPath = GetIdxPath(folderPath);

            // Never create an empty SQLite database on disk just to inspect an unindexed folder.
            if (!File.Exists(idxPath) && !File.Exists(dbPath))
            {
                diagnosticNote = $"Folder '{folderPath}' has no cached asset index yet (showing file-level diff only).";
                return false;
            }

            // If only a standalone .idx sidecar exists (no SQLite DB), read it directly when signature matches.
            if (!File.Exists(dbPath))
            {
                if (!string.IsNullOrWhiteSpace(signature)
                    && File.Exists(idxPath)
                    && TryReadSnapshotsFromSidecar(idxPath, signature, onSnapshot, cancellationToken, out var standaloneCount))
                {
                    source = "MmapSidecar";
                    resolvedSignature = signature;
                    snapshotCount = standaloneCount;
                    diagnosticNote = $"Loaded {standaloneCount:N0} asset snapshot(s) from .idx sidecar.";
                    return true;
                }

                diagnosticNote = $"Sidecar for '{folderPath}' did not match current signature and no SQLite index database exists.";
                return false;
            }

            // Verify ProjectIndexingState in SQLite before trusting the .idx sidecar (mirrors LoadIndexCacheIntoProjectIndexCore).
            try
            {
                using var lease = RentReadConnection(dbPath);
                var conn = lease.Connection;
                try
                {
                    long? projectId = null;
                    var resolvedSig = signature ?? string.Empty;
                    var usedLatestFallback = false;

                    if (!string.IsNullOrWhiteSpace(signature))
                    {
                        projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    }

                    if (projectId == null)
                    {
                        projectId = FindLatestProjectId(conn, null, folderPath, _caseSensitivePaths);
                        usedLatestFallback = projectId != null;
                    }

                    if (projectId == null)
                    {
                        diagnosticNote = $"No indexed project record found in cache for '{folderPath}'.";
                        return false;
                    }

                    var status = LoadProjectIndexingStatus(conn, projectId.Value);
                    if (IsIncompleteIndexCacheStatus(status))
                    {
                        diagnosticNote = $"Cached index for '{folderPath}' is incomplete (status: {status}); open the folder to finish indexing.";
                        return false;
                    }

                    if (usedLatestFallback || string.IsNullOrWhiteSpace(resolvedSig))
                    {
                        using var sigCmd = conn.CreateCommand();
                        sigCmd.CommandText = "SELECT SignatureHash FROM Projects WHERE Id = @id LIMIT 1;";
                        sigCmd.Parameters.AddWithValue("@id", projectId.Value);
                        resolvedSig = sigCmd.ExecuteScalar()?.ToString() ?? string.Empty;
                    }

                    // Fast path: verified completed project -> stream memory-mapped .idx sidecar first.
                    if (!string.IsNullOrWhiteSpace(resolvedSig)
                        && File.Exists(idxPath)
                        && TryReadSnapshotsFromSidecar(idxPath, resolvedSig, onSnapshot, cancellationToken, out var sidecarCount))
                    {
                        source = "MmapSidecar";
                        resolvedSignature = resolvedSig;
                        snapshotCount = sidecarCount;
                        diagnosticNote = usedLatestFallback && !string.IsNullOrWhiteSpace(signature)
                            ? $"Loaded {sidecarCount:N0} asset snapshot(s) from latest cached .idx sidecar (folder changed since last index)."
                            : $"Loaded {sidecarCount:N0} asset snapshot(s) from .idx sidecar.";
                        return true;
                    }

                    var sourceOrigins = LoadSourceFileOriginsForProject(conn, projectId.Value);
                    var count = 0;

                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT UniqueID, Name, Type, Container, SourceFileId, PathID, ByteStart, ByteSize
                        FROM Assets
                        WHERE ProjectId = @projectId";
                    cmd.Parameters.AddWithValue("@projectId", projectId.Value);

                    long lastSourceId = long.MinValue;
                    var lastOrigin = AssetHandleOrigin.Empty;

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if ((++count & 0xFFF) == 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var origin = AssetHandleOrigin.Empty;
                        if (!reader.IsDBNull(4))
                        {
                            var srcId = reader.GetInt64(4);
                            if (srcId != lastSourceId)
                            {
                                lastSourceId = srcId;
                                lastOrigin = sourceOrigins.TryGetValue(srcId, out var resolved)
                                    ? resolved
                                    : AssetHandleOrigin.Empty;
                            }

                            origin = lastOrigin;
                        }

                        onSnapshot(new BuildDiffAssetSnapshot(
                            AssetUniqueId: reader.GetString(0),
                            SerializedFileName: origin.SerializedFileName,
                            OriginalPath: origin.OriginalPath,
                            PathId: reader.GetInt64(5),
                            Name: reader.GetString(1),
                            Type: (ClassIDType)reader.GetInt32(2),
                            Container: reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                            ByteStart: reader.GetInt64(6),
                            ByteSize: reader.GetInt64(7)));
                    }

                    if (count == 0)
                    {
                        diagnosticNote = $"Cached SQLite index for '{folderPath}' contains 0 assets.";
                        return false;
                    }

                    source = "SQLiteCache";
                    resolvedSignature = resolvedSig;
                    snapshotCount = count;
                    diagnosticNote = usedLatestFallback && !string.IsNullOrWhiteSpace(signature)
                        ? $"Loaded {count:N0} asset snapshot(s) from latest cached SQLite snapshot (folder changed since last index)."
                        : $"Loaded {count:N0} asset snapshot(s) from SQLite cache.";
                    return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    lease.MarkUnhealthy();
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load asset diff snapshots for '{folderPath}': {ex.Message}");
                diagnosticNote = $"Unable to read cached index for '{folderPath}': {ex.Message}";
                return false;
            }
        }

        private static bool TryReadSnapshotsFromSidecar(
            string idxPath,
            string expectedSignature,
            Action<BuildDiffAssetSnapshot> onSnapshot,
            CancellationToken cancellationToken,
            out int snapshotCount)
        {
            snapshotCount = 0;
            if (!MmapProjectIndexSidecar.TryOpenSnapshot(idxPath, expectedSignature, SemanticSchemaVersion, out var sidecar)
                || sidecar == null)
            {
                return false;
            }

            try
            {
                using (sidecar)
                {
                    foreach (var rec in sidecar.EnumerateAssets(cancellationToken))
                    {
                        snapshotCount++;
                        onSnapshot(new BuildDiffAssetSnapshot(
                            AssetUniqueId: rec.UniqueId,
                            SerializedFileName: rec.SerializedFileName,
                            OriginalPath: rec.OriginalPath,
                            PathId: rec.PathId,
                            Name: rec.Name,
                            Type: (ClassIDType)rec.ClassId,
                            Container: rec.Container,
                            ByteStart: rec.ByteStart,
                            ByteSize: rec.ByteSize));
                    }

                    return snapshotCount > 0;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                snapshotCount = 0;
                return false;
            }
        }

        private static void CollectDownstreamMeshesAndModelsForMaterials(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            IReadOnlyList<string> materialIds,
            IReadOnlyDictionary<string, string> materialNamesById,
            List<SemanticGraphUsageItem> items,
            HashSet<string> seen,
            int limit,
            ref bool truncated,
            CancellationToken cancellationToken)
        {
            if (materialIds.Count == 0 || items.Count >= limit)
            {
                return;
            }

            var meshIds = new List<string>();
            var seenMeshIds = new HashSet<string>(StringComparer.Ordinal);
            const int chunkSize = 200;
            var fetchLimit = GetFetchLimit(limit);

            static void ForEachChunk(
                SqliteConnection c,
                SqliteTransaction tx,
                long projId,
                IReadOnlyList<string> source,
                string paramPrefix,
                Func<SqliteConnection, SqliteTransaction, long, string, int, bool, (SqliteCommand Cmd, SqliteParameter[] Params)> factory,
                bool singleChunkOrder,
                Action<SqliteCommand> consume,
                CancellationToken ct)
            {
                SqliteCommand? fullCmd = null;
                SqliteParameter[]? fullParams = null;
                try
                {
                    for (var offset = 0; offset < source.Count; offset += chunkSize)
                    {
                        ct.ThrowIfCancellationRequested();
                        var count = Math.Min(chunkSize, source.Count - offset);
                        if (count == chunkSize)
                        {
                            if (fullCmd == null)
                            {
                                (fullCmd, fullParams) = factory(c, tx, projId, paramPrefix, chunkSize, singleChunkOrder);
                                fullCmd.Prepare();
                            }

                            for (var i = 0; i < chunkSize; i++)
                            {
                                fullParams![i].Value = source[offset + i];
                            }

                            consume(fullCmd);
                        }
                        else
                        {
                            var (tailCmd, tailParams) = factory(c, tx, projId, paramPrefix, count, singleChunkOrder);
                            using (tailCmd)
                            {
                                for (var i = 0; i < count; i++)
                                {
                                    tailParams[i].Value = source[offset + i];
                                }

                                consume(tailCmd);
                            }
                        }
                    }
                }
                finally
                {
                    fullCmd?.Dispose();
                }
            }

            static (SqliteCommand Cmd, SqliteParameter[] Params) CreateChunkedCommand(
                SqliteConnection c,
                SqliteTransaction tx,
                long projId,
                string prefix,
                int count,
                Func<string, string> buildSql,
                int? sqlLimit)
            {
                var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projId;
                var parameters = new SqliteParameter[count];
                var placeholders = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var name = prefix + i.ToString(CultureInfo.InvariantCulture);
                    placeholders[i] = name;
                    parameters[i] = cmd.Parameters.Add(name, SqliteType.Text);
                }

                if (sqlLimit.HasValue)
                {
                    cmd.Parameters.Add("@limit", SqliteType.Integer).Value = sqlLimit.Value;
                }

                cmd.CommandText = buildSql(string.Join(",", placeholders));
                return (cmd, parameters);
            }

            // MeshMaterialResolvedCache (idx_mesh_mat_resolved_material)
            if (items.Count < limit)
            {
                var singleChunk = materialIds.Count <= chunkSize;
                List<(string MeshId, int SubMesh, string MatId, string RendererType, string Name, ClassIDType Type, long PathId, string SfName, string OrigPath)>? pending =
                    singleChunk ? null : new();

                void EmitResolvedMesh(string meshId, int subMesh, string matId, string rendererType, string name, ClassIDType type, long pathId, string sfName, string origPath, ref bool isTruncated)
                {
                    if (seenMeshIds.Add(meshId))
                    {
                        meshIds.Add(meshId);
                    }

                    if (!seen.Add($"MESH|{meshId}"))
                    {
                        return;
                    }

                    if (items.Count >= limit)
                    {
                        isTruncated = true;
                        return;
                    }

                    var viaMat = materialNamesById.TryGetValue(matId, out var mn) && !string.IsNullOrWhiteSpace(mn)
                        ? $" via {mn}"
                        : string.Empty;
                    var rendererLabel = string.IsNullOrWhiteSpace(rendererType) ? string.Empty : $" ({rendererType})";

                    items.Add(new SemanticGraphUsageItem(
                        AssetUniqueId: meshId,
                        Name: string.IsNullOrWhiteSpace(name) ? $"Mesh ({pathId})" : name,
                        AssetType: type,
                        TypeName: AssetItem.GetCachedTypeString(type),
                        Relation: $"Mesh (SubMesh {subMesh})",
                        Detail: $"Resolved material{viaMat}{rendererLabel}",
                        PathId: pathId,
                        SerializedFileName: sfName,
                        OriginalPath: origPath));
                }

                var localTruncated = truncated;
                ForEachChunk(
                    conn,
                    transaction,
                    projectId,
                    materialIds,
                    "@m",
                    (c, tx, pid, pfx, count, ordered) => CreateChunkedCommand(
                        c, tx, pid, pfx, count,
                        ph => $@"
                            SELECT
                                mrc.MeshAssetUniqueID,
                                mrc.SubMeshIndex,
                                mrc.MaterialAssetUniqueID,
                                mrc.RendererType,
                                COALESCE(a.Name, ''),
                                COALESCE(a.Type, 43),
                                COALESCE(a.PathID, 0),
                                COALESCE(sf.SerializedFileName, ''),
                                COALESCE(sf.OriginalPath, '')
                            FROM MeshMaterialResolvedCache mrc
                            LEFT JOIN Assets a
                              ON a.ProjectId = mrc.ProjectId
                             AND a.UniqueID = mrc.MeshAssetUniqueID
                            LEFT JOIN SourceFiles sf
                              ON sf.ProjectId = a.ProjectId
                             AND sf.Id = a.SourceFileId
                            WHERE mrc.ProjectId = @projectId
                              AND mrc.MaterialAssetUniqueID IN ({ph})
                              AND mrc.MeshAssetUniqueID <> ''{(ordered ? "\nORDER BY COALESCE(a.Name, '') ASC, mrc.MeshAssetUniqueID ASC, mrc.SubMeshIndex ASC\nLIMIT @limit" : string.Empty)}",
                        ordered ? fetchLimit : null),
                    singleChunk,
                    cmd =>
                    {
                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var meshId = reader.GetString(0);
                            if (string.IsNullOrWhiteSpace(meshId))
                            {
                                continue;
                            }

                            var subMesh = reader.GetInt32(1);
                            var matId = reader.GetString(2);
                            var rendererType = reader.GetString(3);
                            var name = reader.GetString(4);
                            var type = (ClassIDType)reader.GetInt32(5);
                            if (type == ClassIDType.UnknownType) type = ClassIDType.Mesh;
                            var pathId = reader.GetInt64(6);
                            var sfName = reader.GetString(7);
                            var origPath = reader.GetString(8);

                            if (pending != null)
                            {
                                pending.Add((meshId, subMesh, matId, rendererType, name, type, pathId, sfName, origPath));
                            }
                            else
                            {
                                EmitResolvedMesh(meshId, subMesh, matId, rendererType, name, type, pathId, sfName, origPath, ref localTruncated);
                                if (items.Count >= limit && localTruncated)
                                {
                                    break;
                                }
                            }
                        }
                    },
                    cancellationToken);

                if (pending != null)
                {
                    pending.Sort(static (a, b) =>
                    {
                        var cmp = string.CompareOrdinal(a.Name, b.Name);
                        if (cmp != 0) return cmp;
                        cmp = string.CompareOrdinal(a.MeshId, b.MeshId);
                        if (cmp != 0) return cmp;
                        return a.SubMesh.CompareTo(b.SubMesh);
                    });

                    for (var i = 0; i < pending.Count; i++)
                    {
                        var row = pending[i];
                        EmitResolvedMesh(row.MeshId, row.SubMesh, row.MatId, row.RendererType, row.Name, row.Type, row.PathId, row.SfName, row.OrigPath, ref localTruncated);
                        if (items.Count >= limit && localTruncated)
                        {
                            break;
                        }
                    }
                }

                truncated = localTruncated;
            }

            // MeshMaterials (catches secondary/non-winner renderers and meshes)
            if (items.Count < limit)
            {
                var singleChunk = materialIds.Count <= chunkSize;
                List<(int Score, string MeshId, int SubMesh, string MatId, string RendererType, string Name, ClassIDType Type, long PathId, string SfName, string OrigPath)>? pending =
                    singleChunk ? null : new();

                void EmitRendererMesh(string meshId, int subMesh, string matId, string rendererType, string name, ClassIDType type, long pathId, string sfName, string origPath, ref bool isTruncated)
                {
                    if (seenMeshIds.Add(meshId))
                    {
                        meshIds.Add(meshId);
                    }

                    if (!seen.Add($"MESH|{meshId}"))
                    {
                        return;
                    }

                    if (items.Count >= limit)
                    {
                        isTruncated = true;
                        return;
                    }

                    var viaMat = materialNamesById.TryGetValue(matId, out var mn) && !string.IsNullOrWhiteSpace(mn)
                        ? $" via {mn}"
                        : string.Empty;
                    var rendererLabel = string.IsNullOrWhiteSpace(rendererType) ? string.Empty : $" ({rendererType})";

                    items.Add(new SemanticGraphUsageItem(
                        AssetUniqueId: meshId,
                        Name: string.IsNullOrWhiteSpace(name) ? $"Mesh ({pathId})" : name,
                        AssetType: type,
                        TypeName: AssetItem.GetCachedTypeString(type),
                        Relation: $"Mesh (SubMesh {subMesh})",
                        Detail: $"Renderer material{viaMat}{rendererLabel}",
                        PathId: pathId,
                        SerializedFileName: sfName,
                        OriginalPath: origPath));
                }

                var localTruncated = truncated;
                ForEachChunk(
                    conn,
                    transaction,
                    projectId,
                    materialIds,
                    "@mm",
                    (c, tx, pid, pfx, count, ordered) => CreateChunkedCommand(
                        c, tx, pid, pfx, count,
                        ph => $@"
                            SELECT
                                mm.MeshAssetUniqueID,
                                mm.SubMeshIndex,
                                mm.MaterialAssetUniqueID,
                                mm.RendererType,
                                COALESCE(a.Name, ''),
                                COALESCE(a.Type, 43),
                                COALESCE(a.PathID, 0),
                                COALESCE(sf.SerializedFileName, ''),
                                COALESCE(sf.OriginalPath, ''),
                                mm.MaterialScore
                            FROM MeshMaterials mm
                            LEFT JOIN Assets a
                              ON a.ProjectId = mm.ProjectId
                             AND a.UniqueID = mm.MeshAssetUniqueID
                            LEFT JOIN SourceFiles sf
                              ON sf.ProjectId = a.ProjectId
                             AND sf.Id = a.SourceFileId
                            WHERE mm.ProjectId = @projectId
                              AND mm.MaterialAssetUniqueID IN ({ph})
                              AND mm.MeshAssetUniqueID <> ''{(ordered ? "\nORDER BY mm.MaterialScore DESC, COALESCE(a.Name, '') ASC, mm.MeshAssetUniqueID ASC\nLIMIT @limit" : string.Empty)}",
                        ordered ? fetchLimit : null),
                    singleChunk,
                    cmd =>
                    {
                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var meshId = reader.GetString(0);
                            if (string.IsNullOrWhiteSpace(meshId))
                            {
                                continue;
                            }

                            var subMesh = reader.GetInt32(1);
                            var matId = reader.GetString(2);
                            var rendererType = reader.GetString(3);
                            var name = reader.GetString(4);
                            var type = (ClassIDType)reader.GetInt32(5);
                            if (type == ClassIDType.UnknownType) type = ClassIDType.Mesh;
                            var pathId = reader.GetInt64(6);
                            var sfName = reader.GetString(7);
                            var origPath = reader.GetString(8);
                            var score = reader.GetInt32(9);

                            if (pending != null)
                            {
                                pending.Add((score, meshId, subMesh, matId, rendererType, name, type, pathId, sfName, origPath));
                            }
                            else
                            {
                                EmitRendererMesh(meshId, subMesh, matId, rendererType, name, type, pathId, sfName, origPath, ref localTruncated);
                                if (items.Count >= limit && localTruncated)
                                {
                                    break;
                                }
                            }
                        }
                    },
                    cancellationToken);

                if (pending != null)
                {
                    pending.Sort(static (a, b) =>
                    {
                        var cmp = b.Score.CompareTo(a.Score);
                        if (cmp != 0) return cmp;
                        cmp = string.CompareOrdinal(a.Name, b.Name);
                        if (cmp != 0) return cmp;
                        return string.CompareOrdinal(a.MeshId, b.MeshId);
                    });

                    for (var i = 0; i < pending.Count; i++)
                    {
                        var row = pending[i];
                        EmitRendererMesh(row.MeshId, row.SubMesh, row.MatId, row.RendererType, row.Name, row.Type, row.PathId, row.SfName, row.OrigPath, ref localTruncated);
                        if (items.Count >= limit && localTruncated)
                        {
                            break;
                        }
                    }
                }

                truncated = localTruncated;
            }

            // CompositeAssetParts -> CompositeAssets by PrimaryMaterialAssetUniqueID (idx_composite_parts_primary_material)
            if (items.Count < limit)
            {
                var singleChunk = materialIds.Count <= chunkSize;
                if (singleChunk)
                {
                    var localTruncated = truncated;
                    ForEachChunk(
                        conn,
                        transaction,
                        projectId,
                        materialIds,
                        "@cm",
                        (c, tx, pid, pfx, count, ordered) => CreateChunkedCommand(
                            c, tx, pid, pfx, count,
                            ph => $@"
                                SELECT DISTINCT
                                    ca.CompositeAssetUniqueID,
                                    ca.CompositeKind,
                                    ca.DisplayName,
                                    ca.RootGameObjectAssetUniqueID,
                                    ca.AnimatorAssetUniqueID,
                                    ca.AvatarAssetUniqueID,
                                    ca.SourceFileName,
                                    ca.MeshPartCount,
                                    COALESCE(ra.PathID, 0),
                                    COALESCE(sf.OriginalPath, '')
                                FROM CompositeAssetParts cap
                                INNER JOIN CompositeAssets ca
                                  ON ca.ProjectId = cap.ProjectId
                                 AND ca.CompositeAssetUniqueID = cap.CompositeAssetUniqueID
                                LEFT JOIN Assets ra
                                  ON ra.ProjectId = ca.ProjectId
                                 AND ra.UniqueID = COALESCE(NULLIF(ca.RootGameObjectAssetUniqueID, ''), NULLIF(ca.AnimatorAssetUniqueID, ''), NULLIF(ca.AvatarAssetUniqueID, ''), ca.CompositeAssetUniqueID)
                                LEFT JOIN SourceFiles sf
                                  ON sf.ProjectId = ra.ProjectId
                                 AND sf.Id = ra.SourceFileId
                                WHERE cap.ProjectId = @projectId
                                  AND cap.PrimaryMaterialAssetUniqueID <> ''
                                  AND cap.PrimaryMaterialAssetUniqueID IN ({ph})
                                ORDER BY ca.DisplayName ASC, ca.CompositeAssetUniqueID ASC
                                LIMIT @limit",
                            fetchLimit),
                        singleChunkOrder: true,
                        cmd => ReadCompositeModelRows(cmd, items, seen, limit, ref localTruncated, cancellationToken),
                        cancellationToken);
                    truncated = localTruncated;
                }
                else
                {
                    var compRows = new Dictionary<string, (string Kind, string DisplayName, string RootGoId, string AnimatorId, string AvatarId, string SfName, int PartCount, long PathId, string OrigPath)>(StringComparer.Ordinal);
                    ForEachChunk(
                        conn,
                        transaction,
                        projectId,
                        materialIds,
                        "@cm",
                        (c, tx, pid, pfx, count, _) => CreateChunkedCommand(
                            c, tx, pid, pfx, count,
                            ph => $@"
                                SELECT DISTINCT
                                    ca.CompositeAssetUniqueID,
                                    ca.CompositeKind,
                                    ca.DisplayName,
                                    ca.RootGameObjectAssetUniqueID,
                                    ca.AnimatorAssetUniqueID,
                                    ca.AvatarAssetUniqueID,
                                    ca.SourceFileName,
                                    ca.MeshPartCount,
                                    COALESCE(ra.PathID, 0),
                                    COALESCE(sf.OriginalPath, '')
                                FROM CompositeAssetParts cap
                                INNER JOIN CompositeAssets ca
                                  ON ca.ProjectId = cap.ProjectId
                                 AND ca.CompositeAssetUniqueID = cap.CompositeAssetUniqueID
                                LEFT JOIN Assets ra
                                  ON ra.ProjectId = ca.ProjectId
                                 AND ra.UniqueID = COALESCE(NULLIF(ca.RootGameObjectAssetUniqueID, ''), NULLIF(ca.AnimatorAssetUniqueID, ''), NULLIF(ca.AvatarAssetUniqueID, ''), ca.CompositeAssetUniqueID)
                                LEFT JOIN SourceFiles sf
                                  ON sf.ProjectId = ra.ProjectId
                                 AND sf.Id = ra.SourceFileId
                                WHERE cap.ProjectId = @projectId
                                  AND cap.PrimaryMaterialAssetUniqueID <> ''
                                  AND cap.PrimaryMaterialAssetUniqueID IN ({ph})",
                            null),
                        singleChunkOrder: false,
                        cmd => CollectCompositeModelRows(cmd, compRows, cancellationToken),
                        cancellationToken);
                    EmitOrderedCompositeModelRows(compRows, items, seen, limit, ref truncated);
                }
            }

            // CompositeAssetParts -> CompositeAssets by downstream MeshAssetUniqueID (idx_composite_parts_mesh)
            if (meshIds.Count > 0 && items.Count < limit)
            {
                var singleChunk = meshIds.Count <= chunkSize;
                if (singleChunk)
                {
                    var localTruncated = truncated;
                    ForEachChunk(
                        conn,
                        transaction,
                        projectId,
                        meshIds,
                        "@pm",
                        (c, tx, pid, pfx, count, ordered) => CreateChunkedCommand(
                            c, tx, pid, pfx, count,
                            ph => $@"
                                SELECT DISTINCT
                                    ca.CompositeAssetUniqueID,
                                    ca.CompositeKind,
                                    ca.DisplayName,
                                    ca.RootGameObjectAssetUniqueID,
                                    ca.AnimatorAssetUniqueID,
                                    ca.AvatarAssetUniqueID,
                                    ca.SourceFileName,
                                    ca.MeshPartCount,
                                    COALESCE(ra.PathID, 0),
                                    COALESCE(sf.OriginalPath, '')
                                FROM CompositeAssetParts cap
                                INNER JOIN CompositeAssets ca
                                  ON ca.ProjectId = cap.ProjectId
                                 AND ca.CompositeAssetUniqueID = cap.CompositeAssetUniqueID
                                LEFT JOIN Assets ra
                                  ON ra.ProjectId = ca.ProjectId
                                 AND ra.UniqueID = COALESCE(NULLIF(ca.RootGameObjectAssetUniqueID, ''), NULLIF(ca.AnimatorAssetUniqueID, ''), NULLIF(ca.AvatarAssetUniqueID, ''), ca.CompositeAssetUniqueID)
                                LEFT JOIN SourceFiles sf
                                  ON sf.ProjectId = ra.ProjectId
                                 AND sf.Id = ra.SourceFileId
                                WHERE cap.ProjectId = @projectId
                                  AND cap.MeshAssetUniqueID IN ({ph})
                                ORDER BY ca.DisplayName ASC, ca.CompositeAssetUniqueID ASC
                                LIMIT @limit",
                            fetchLimit),
                        singleChunkOrder: true,
                        cmd => ReadCompositeModelRows(cmd, items, seen, limit, ref localTruncated, cancellationToken),
                        cancellationToken);
                    truncated = localTruncated;
                }
                else
                {
                    var compRows = new Dictionary<string, (string Kind, string DisplayName, string RootGoId, string AnimatorId, string AvatarId, string SfName, int PartCount, long PathId, string OrigPath)>(StringComparer.Ordinal);
                    ForEachChunk(
                        conn,
                        transaction,
                        projectId,
                        meshIds,
                        "@pm",
                        (c, tx, pid, pfx, count, _) => CreateChunkedCommand(
                            c, tx, pid, pfx, count,
                            ph => $@"
                                SELECT DISTINCT
                                    ca.CompositeAssetUniqueID,
                                    ca.CompositeKind,
                                    ca.DisplayName,
                                    ca.RootGameObjectAssetUniqueID,
                                    ca.AnimatorAssetUniqueID,
                                    ca.AvatarAssetUniqueID,
                                    ca.SourceFileName,
                                    ca.MeshPartCount,
                                    COALESCE(ra.PathID, 0),
                                    COALESCE(sf.OriginalPath, '')
                                FROM CompositeAssetParts cap
                                INNER JOIN CompositeAssets ca
                                  ON ca.ProjectId = cap.ProjectId
                                 AND ca.CompositeAssetUniqueID = cap.CompositeAssetUniqueID
                                LEFT JOIN Assets ra
                                  ON ra.ProjectId = ca.ProjectId
                                 AND ra.UniqueID = COALESCE(NULLIF(ca.RootGameObjectAssetUniqueID, ''), NULLIF(ca.AnimatorAssetUniqueID, ''), NULLIF(ca.AvatarAssetUniqueID, ''), ca.CompositeAssetUniqueID)
                                LEFT JOIN SourceFiles sf
                                  ON sf.ProjectId = ra.ProjectId
                                 AND sf.Id = ra.SourceFileId
                                WHERE cap.ProjectId = @projectId
                                  AND cap.MeshAssetUniqueID IN ({ph})",
                            null),
                        singleChunkOrder: false,
                        cmd => CollectCompositeModelRows(cmd, compRows, cancellationToken),
                        cancellationToken);
                    EmitOrderedCompositeModelRows(compRows, items, seen, limit, ref truncated);
                }
            }

            // ModelGroupMeshes -> ModelGroups (idx_model_group_meshes_candidate)
            if (meshIds.Count > 0 && items.Count < limit)
            {
                var singleChunk = meshIds.Count <= chunkSize;
                var groupRows = singleChunk
                    ? null
                    : new Dictionary<string, (string Kind, string GroupName, string RootGoId, string AnimatorId, string AvatarId, string SfName, long PathId, string OrigPath)>(StringComparer.Ordinal);
                var localTruncated = truncated;

                void EmitGroupRow(string groupId, string kind, string groupName, string rootGoId, string animatorId, string avatarId, string sfName, long pathId, string origPath, ref bool isTruncated)
                {
                    var (navUid, navType) = ResolveModelNavigationTarget(rootGoId, animatorId, avatarId, groupId);
                    if (!seen.Add($"MODEL|{groupId}") || !seen.Add($"MODELNAV|{navUid}"))
                    {
                        return;
                    }

                    if (items.Count >= limit)
                    {
                        isTruncated = true;
                        return;
                    }

                    items.Add(new SemanticGraphUsageItem(
                        AssetUniqueId: navUid,
                        Name: string.IsNullOrWhiteSpace(groupName) ? $"ModelGroup ({groupId})" : groupName,
                        AssetType: navType,
                        TypeName: AssetItem.GetCachedTypeString(navType),
                        Relation: string.IsNullOrWhiteSpace(kind) ? "ModelGroup" : $"ModelGroup ({kind})",
                        Detail: $"Group: {groupId}",
                        PathId: pathId,
                        SerializedFileName: sfName,
                        OriginalPath: origPath));
                }

                ForEachChunk(
                    conn,
                    transaction,
                    projectId,
                    meshIds,
                    "@mgm",
                    (c, tx, pid, pfx, count, ordered) => CreateChunkedCommand(
                        c, tx, pid, pfx, count,
                        ph => $@"
                            SELECT DISTINCT
                                mg.GroupAssetUniqueID,
                                mg.GroupKind,
                                mg.GroupName,
                                mg.RootGameObjectAssetUniqueID,
                                mg.AnimatorAssetUniqueID,
                                mg.AvatarAssetUniqueID,
                                mg.SourceFileName,
                                COALESCE(ra.PathID, 0),
                                COALESCE(sf.OriginalPath, '')
                            FROM ModelGroupMeshes mgm
                            INNER JOIN ModelGroups mg
                              ON mg.ProjectId = mgm.ProjectId
                             AND mg.GroupAssetUniqueID = mgm.GroupAssetUniqueID
                            LEFT JOIN Assets ra
                              ON ra.ProjectId = mg.ProjectId
                             AND ra.UniqueID = COALESCE(NULLIF(mg.RootGameObjectAssetUniqueID, ''), NULLIF(mg.AnimatorAssetUniqueID, ''), NULLIF(mg.AvatarAssetUniqueID, ''), mg.GroupAssetUniqueID)
                            LEFT JOIN SourceFiles sf
                              ON sf.ProjectId = ra.ProjectId
                             AND sf.Id = ra.SourceFileId
                            WHERE mgm.ProjectId = @projectId
                              AND mgm.MeshAssetUniqueID IN ({ph}){(ordered ? "\nORDER BY mg.GroupName ASC, mg.GroupAssetUniqueID ASC\nLIMIT @limit" : string.Empty)}",
                        ordered ? fetchLimit : null),
                    singleChunk,
                    cmd =>
                    {
                        using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                        using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                        while (reader.Read())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var groupId = reader.GetString(0);
                            if (string.IsNullOrWhiteSpace(groupId))
                            {
                                continue;
                            }

                            var kind = reader.GetString(1);
                            var groupName = reader.GetString(2);
                            var rootGoId = reader.GetString(3);
                            var animatorId = reader.GetString(4);
                            var avatarId = reader.GetString(5);
                            var sfName = reader.GetString(6);
                            var pathId = reader.GetInt64(7);
                            var origPath = reader.GetString(8);

                            if (groupRows != null)
                            {
                                groupRows.TryAdd(groupId, (kind, groupName, rootGoId, animatorId, avatarId, sfName, pathId, origPath));
                            }
                            else
                            {
                                EmitGroupRow(groupId, kind, groupName, rootGoId, animatorId, avatarId, sfName, pathId, origPath, ref localTruncated);
                                if (items.Count >= limit && localTruncated)
                                {
                                    break;
                                }
                            }
                        }
                    },
                    cancellationToken);

                if (groupRows != null)
                {
                    var orderedGroups = new List<(string GroupName, string GroupId, string Kind, string RootGoId, string AnimatorId, string AvatarId, string SfName, long PathId, string OrigPath)>(groupRows.Count);
                    foreach (var kv in groupRows)
                    {
                        orderedGroups.Add((kv.Value.GroupName, kv.Key, kv.Value.Kind, kv.Value.RootGoId, kv.Value.AnimatorId, kv.Value.AvatarId, kv.Value.SfName, kv.Value.PathId, kv.Value.OrigPath));
                    }

                    orderedGroups.Sort(static (a, b) =>
                    {
                        var cmp = string.CompareOrdinal(a.GroupName, b.GroupName);
                        return cmp != 0 ? cmp : string.CompareOrdinal(a.GroupId, b.GroupId);
                    });

                    for (var i = 0; i < orderedGroups.Count; i++)
                    {
                        var g = orderedGroups[i];
                        EmitGroupRow(g.GroupId, g.Kind, g.GroupName, g.RootGoId, g.AnimatorId, g.AvatarId, g.SfName, g.PathId, g.OrigPath, ref localTruncated);
                        if (items.Count >= limit && localTruncated)
                        {
                            break;
                        }
                    }
                }

                truncated = localTruncated;
            }
        }

        private static void CollectCompositeModelRows(
            SqliteCommand cmd,
            Dictionary<string, (string Kind, string DisplayName, string RootGoId, string AnimatorId, string AvatarId, string SfName, int PartCount, long PathId, string OrigPath)> target,
            CancellationToken cancellationToken)
        {
            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var compId = reader.GetString(0);
                if (string.IsNullOrWhiteSpace(compId) || target.ContainsKey(compId))
                {
                    continue;
                }

                target[compId] = (
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetInt32(7),
                    reader.GetInt64(8),
                    reader.GetString(9));
            }
        }

        private static void EmitOrderedCompositeModelRows(
            Dictionary<string, (string Kind, string DisplayName, string RootGoId, string AnimatorId, string AvatarId, string SfName, int PartCount, long PathId, string OrigPath)> rows,
            List<SemanticGraphUsageItem> items,
            HashSet<string> seen,
            int limit,
            ref bool truncated)
        {
            var ordered = new List<(string DisplayName, string CompId, string Kind, string RootGoId, string AnimatorId, string AvatarId, string SfName, int PartCount, long PathId, string OrigPath)>(rows.Count);
            foreach (var kv in rows)
            {
                ordered.Add((kv.Value.DisplayName, kv.Key, kv.Value.Kind, kv.Value.RootGoId, kv.Value.AnimatorId, kv.Value.AvatarId, kv.Value.SfName, kv.Value.PartCount, kv.Value.PathId, kv.Value.OrigPath));
            }

            ordered.Sort(static (a, b) =>
            {
                var cmp = string.CompareOrdinal(a.DisplayName, b.DisplayName);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.CompId, b.CompId);
            });

            for (var i = 0; i < ordered.Count; i++)
            {
                var row = ordered[i];
                var (navUid, navType) = ResolveModelNavigationTarget(row.RootGoId, row.AnimatorId, row.AvatarId, row.CompId);
                if (!seen.Add($"MODEL|{row.CompId}") || !seen.Add($"MODELNAV|{navUid}"))
                {
                    continue;
                }

                if (items.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                items.Add(new SemanticGraphUsageItem(
                    AssetUniqueId: navUid,
                    Name: string.IsNullOrWhiteSpace(row.DisplayName) ? $"Model ({row.CompId})" : row.DisplayName,
                    AssetType: navType,
                    TypeName: AssetItem.GetCachedTypeString(navType),
                    Relation: string.IsNullOrWhiteSpace(row.Kind) ? "Model" : $"Model ({row.Kind})",
                    Detail: $"{row.PartCount:N0} mesh part(s)",
                    PathId: row.PathId,
                    SerializedFileName: row.SfName,
                    OriginalPath: row.OrigPath));
            }
        }

        private static void ReadCompositeModelRows(
            SqliteCommand cmd,
            List<SemanticGraphUsageItem> items,
            HashSet<string> seen,
            int limit,
            ref bool truncated,
            CancellationToken cancellationToken)
        {
            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var compId = reader.GetString(0);
                if (string.IsNullOrWhiteSpace(compId))
                {
                    continue;
                }

                var kind = reader.GetString(1);
                var displayName = reader.GetString(2);
                var rootGoId = reader.GetString(3);
                var animatorId = reader.GetString(4);
                var avatarId = reader.GetString(5);
                var sfName = reader.GetString(6);
                var partCount = reader.GetInt32(7);
                var pathId = reader.GetInt64(8);
                var origPath = reader.GetString(9);

                var (navUid, navType) = ResolveModelNavigationTarget(rootGoId, animatorId, avatarId, compId);
                if (!seen.Add($"MODEL|{compId}") || !seen.Add($"MODELNAV|{navUid}"))
                {
                    continue;
                }

                if (items.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                items.Add(new SemanticGraphUsageItem(
                    AssetUniqueId: navUid,
                    Name: string.IsNullOrWhiteSpace(displayName) ? $"Model ({compId})" : displayName,
                    AssetType: navType,
                    TypeName: AssetItem.GetCachedTypeString(navType),
                    Relation: string.IsNullOrWhiteSpace(kind) ? "Model" : $"Model ({kind})",
                    Detail: $"{partCount:N0} mesh part(s)",
                    PathId: pathId,
                    SerializedFileName: sfName,
                    OriginalPath: origPath));
            }
        }

        private SemanticGraphUsageResult BuildFallbackUsageFromReferences(
            string folderPath,
            string signature,
            string assetUniqueId,
            ClassIDType assetType,
            string targetName,
            int limit,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(assetUniqueId) || !File.Exists(GetDbPath(folderPath)))
            {
                return new SemanticGraphUsageResult
                {
                    QueryKind = "References",
                    TargetAssetUniqueId = assetUniqueId,
                    TargetName = targetName,
                    TargetType = assetType,
                    Summary = $"No semantic references found for '{targetName}'."
                };
            }

            var referencedBy = new List<AssetReferenceItem>();
            var references = new List<AssetReferenceItem>();
            ExecuteProjectReadQueryCancelable(folderPath, signature, "asset references", cancellationToken, (conn, transaction, projectId) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                LoadAssetReferencesFromSemanticCacheCore(
                    conn,
                    transaction,
                    projectId,
                    assetUniqueId,
                    referencedBy,
                    references,
                    limit,
                    knownAssetType: assetType,
                    cancellationToken: cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            });

            var items = new List<SemanticGraphUsageItem>(Math.Min(limit, referencedBy.Count + references.Count));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var truncated = false;

            void AppendReferenceList(List<AssetReferenceItem> source, string directionPrefix)
            {
                for (var i = 0; i < source.Count; i++)
                {
                    var r = source[i];
                    var key = $"{directionPrefix}|{r.AssetUniqueId}|{r.Relation}";
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    if (items.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    var typeName = !string.IsNullOrWhiteSpace(r.TypeName)
                        ? r.TypeName
                        : AssetItem.GetCachedTypeString(r.AssetType);
                    items.Add(new SemanticGraphUsageItem(
                        AssetUniqueId: r.AssetUniqueId,
                        Name: r.Name,
                        AssetType: r.AssetType,
                        TypeName: typeName,
                        Relation: $"{directionPrefix}: {r.Relation}",
                        Detail: r.SerializedFileName,
                        PathId: r.PathId,
                        SerializedFileName: r.SerializedFileName,
                        OriginalPath: string.Empty));
                }
            }

            AppendReferenceList(referencedBy, "Used By");
            AppendReferenceList(references, "Uses");

            var summary = items.Count == 0
                ? $"No semantic graph references found for '{targetName}'."
                : $"Found {items.Count:N0} semantic reference(s) for '{targetName}' ({referencedBy.Count:N0} incoming, {references.Count:N0} outgoing).";

            return new SemanticGraphUsageResult
            {
                QueryKind = "References",
                TargetAssetUniqueId = assetUniqueId,
                TargetName = targetName,
                TargetType = assetType,
                Summary = summary,
                IsTruncated = truncated,
                Items = items
            };
        }

        private static SemanticGraphUsageResult MergeUsageResults(
            string queryKind,
            string targetId,
            string targetName,
            ClassIDType targetType,
            SemanticGraphUsageResult first,
            SemanticGraphUsageResult second,
            int limit)
        {
            var merged = new List<SemanticGraphUsageItem>(Math.Min(limit, first.Items.Count + second.Items.Count));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var truncated = first.IsTruncated || second.IsTruncated;

            void Append(IReadOnlyList<SemanticGraphUsageItem> list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    var key = $"{item.AssetUniqueId}|{item.Relation}";
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    if (merged.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    merged.Add(item);
                }
            }

            Append(first.Items);
            Append(second.Items);

            var summary = merged.Count == 0
                ? $"No usages found for '{targetName}'."
                : $"Found {merged.Count:N0} usage/relation item(s) for '{targetName}'.";

            return new SemanticGraphUsageResult
            {
                QueryKind = queryKind,
                TargetAssetUniqueId = targetId,
                TargetName = targetName,
                TargetType = targetType,
                Summary = summary,
                IsTruncated = truncated,
                Items = merged
            };
        }

        private static void ResolveAssetHeader(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string assetUniqueId,
            ref string targetName,
            ref ClassIDType targetType,
            CancellationToken cancellationToken)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT Name, Type
                FROM Assets
                WHERE ProjectId = @projectId
                  AND UniqueID = @uid
                LIMIT 1";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@uid", assetUniqueId);
            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
            if (reader.Read())
            {
                var name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var type = (ClassIDType)reader.GetInt32(1);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    targetName = name;
                }
                if (type != ClassIDType.UnknownType)
                {
                    targetType = type;
                }
            }
        }

        private static (string AssetUniqueId, ClassIDType AssetType) ResolveModelNavigationTarget(
            string rootGoId,
            string animatorId,
            string avatarId,
            string fallbackGroupId)
        {
            if (!string.IsNullOrWhiteSpace(rootGoId))
            {
                return (rootGoId, ClassIDType.GameObject);
            }
            if (!string.IsNullOrWhiteSpace(animatorId))
            {
                return (animatorId, ClassIDType.Animator);
            }
            if (!string.IsNullOrWhiteSpace(avatarId))
            {
                return (avatarId, ClassIDType.Avatar);
            }

            return (fallbackGroupId, ClassIDType.GameObject);
        }

        private static string BuildTextureSlotDetail(string slotName, bool isMain, string shaderName)
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(slotName))
            {
                parts.Add(isMain ? $"Slot: {slotName} (Main)" : $"Slot: {slotName}");
            }
            else if (isMain)
            {
                parts.Add("Main Texture");
            }

            if (!string.IsNullOrWhiteSpace(shaderName))
            {
                parts.Add($"Shader: {shaderName}");
            }

            return string.Join(" • ", parts);
        }

        private static void AddNonEmpty(HashSet<string> set, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                set.Add(value);
            }
        }

        private static string EscapeLikePattern(string value)
        {
            return value
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
        }

        internal void ExecuteSidecarRead(
            string folderPath,
            string signature,
            CancellationToken cancellationToken,
            Action<SqliteConnection, SqliteTransaction, long> query)
        {
            ExecuteProjectReadQueryCancelable(folderPath, signature, "compact semantic graph sidecar", cancellationToken, query);
        }

        internal static bool IsProjectIndexCompleted(SqliteConnection conn, SqliteTransaction? transaction, long projectId)
        {
            var status = LoadProjectIndexingStatusFast(conn, transaction, projectId);
            return !IsIncompleteIndexCacheStatus(status);
        }

        internal bool TryPrepareRelationQueryContext(
            string folderPath,
            string signature,
            out bool hasCompletedIndex,
            out long completedAssetCount,
            out CompactSemanticGraphSidecar? sidecar,
            CancellationToken cancellationToken = default)
        {
            return CompactSemanticGraphSidecar.TryLoadOrBuildWithStatus(
                this,
                folderPath,
                signature,
                out hasCompletedIndex,
                out completedAssetCount,
                out sidecar,
                cancellationToken);
        }

        internal bool TryLoadOrBuildCompactSemanticGraphSidecar(
            string folderPath,
            string signature,
            out CompactSemanticGraphSidecar? sidecar,
            CancellationToken cancellationToken = default)
        {
            return CompactSemanticGraphSidecar.TryLoadOrBuild(this, folderPath, signature, out sidecar, cancellationToken);
        }

        internal HashSet<string> FindMaterialUniqueIdsByShaderName(
            string folderPath,
            string signature,
            string shaderTerm,
            CancellationToken cancellationToken = default)
        {
            var results = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(shaderTerm)
                || !File.Exists(GetDbPath(folderPath)))
            {
                return results;
            }

            string likePattern = $"%{EscapeLikePattern(shaderTerm.Trim())}%";
            ExecuteProjectReadQueryCancelable(folderPath, signature, "materials by shader term", cancellationToken, (conn, transaction, projectId) =>
            {
                CollectMaterialUniqueIdsByShaderName(conn, transaction, projectId, likePattern, results, cancellationToken);
            });
            return results;
        }

        private static void CollectMaterialUniqueIdsByShaderName(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string likePattern,
            HashSet<string> results,
            CancellationToken cancellationToken)
        {
            using var shaderCmd = conn.CreateCommand();
            shaderCmd.Transaction = transaction;
            shaderCmd.CommandText = @"
                SELECT MaterialAssetUniqueID
                FROM MaterialCache
                WHERE ProjectId = @projectId
                  AND MaterialAssetUniqueID <> ''
                  AND ShaderName <> ''
                  AND LOWER(ShaderName) LIKE LOWER(@likePattern) ESCAPE '\'";
            shaderCmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            shaderCmd.Parameters.Add("@likePattern", SqliteType.Text).Value = likePattern;
            using var cancelReg = RegisterCommandCancellation(shaderCmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(shaderCmd, cancellationToken);
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddNonEmpty(results, reader.GetString(0));
            }
        }

        private readonly record struct TermRelationColumnSpec(
            string TableName,
            string SelectColumn,
            string FilterColumn,
            string ExtraPredicate = "");

        private static readonly TermRelationColumnSpec[] UsingTermColumns =
        {
            new("AssetEdges", "SourceAssetUniqueID", "TargetAssetUniqueID"),
            new("MaterialTextures", "MaterialAssetUniqueID", "TextureAssetUniqueID"),
            new(
                "MaterialCache",
                "MaterialAssetUniqueID",
                "MainTextureAssetUniqueID",
                " AND NOT EXISTS (SELECT 1 FROM MaterialTextures mt WHERE mt.ProjectId = MaterialCache.ProjectId AND mt.MaterialAssetUniqueID = MaterialCache.MaterialAssetUniqueID AND mt.TextureAssetUniqueID = MaterialCache.MainTextureAssetUniqueID AND mt.IsMainTexture <> 0)"),
            new("MaterialCache", "MaterialAssetUniqueID", "ParentMaterialAssetUniqueID"),
            new("MeshMaterials", "MeshAssetUniqueID", "MaterialAssetUniqueID"),
            new(
                "MeshMaterialResolvedCache",
                "MeshAssetUniqueID",
                "MaterialAssetUniqueID",
                " AND NOT EXISTS (SELECT 1 FROM MeshMaterials mm WHERE mm.ProjectId = MeshMaterialResolvedCache.ProjectId AND mm.MeshAssetUniqueID = MeshMaterialResolvedCache.MeshAssetUniqueID AND mm.MaterialAssetUniqueID = MeshMaterialResolvedCache.MaterialAssetUniqueID AND mm.SubMeshIndex = MeshMaterialResolvedCache.SubMeshIndex)"),
            new("AnimationClipTargets", "ClipAssetUniqueID", "AvatarAssetUniqueID"),
            new("AnimationClipTargets", "ClipAssetUniqueID", "MeshAssetUniqueID"),
            new("AnimationClipTargets", "ClipAssetUniqueID", "AnimatorAssetUniqueID")
        };

        private static readonly TermRelationColumnSpec[] UsedByTermColumns =
        {
            new("AssetEdges", "TargetAssetUniqueID", "SourceAssetUniqueID"),
            new("MaterialTextures", "TextureAssetUniqueID", "MaterialAssetUniqueID"),
            new(
                "MaterialCache",
                "MainTextureAssetUniqueID",
                "MaterialAssetUniqueID",
                " AND NOT EXISTS (SELECT 1 FROM MaterialTextures mt WHERE mt.ProjectId = MaterialCache.ProjectId AND mt.MaterialAssetUniqueID = MaterialCache.MaterialAssetUniqueID AND mt.TextureAssetUniqueID = MaterialCache.MainTextureAssetUniqueID AND mt.IsMainTexture <> 0)"),
            new("MaterialCache", "ParentMaterialAssetUniqueID", "MaterialAssetUniqueID"),
            new("MeshMaterials", "MaterialAssetUniqueID", "MeshAssetUniqueID"),
            new(
                "MeshMaterialResolvedCache",
                "MaterialAssetUniqueID",
                "MeshAssetUniqueID",
                " AND NOT EXISTS (SELECT 1 FROM MeshMaterials mm WHERE mm.ProjectId = MeshMaterialResolvedCache.ProjectId AND mm.MeshAssetUniqueID = MeshMaterialResolvedCache.MeshAssetUniqueID AND mm.MaterialAssetUniqueID = MeshMaterialResolvedCache.MaterialAssetUniqueID AND mm.SubMeshIndex = MeshMaterialResolvedCache.SubMeshIndex)"),
            new("AnimationClipTargets", "AvatarAssetUniqueID", "ClipAssetUniqueID"),
            new("AnimationClipTargets", "MeshAssetUniqueID", "ClipAssetUniqueID"),
            new("AnimationClipTargets", "AnimatorAssetUniqueID", "ClipAssetUniqueID")
        };

        public HashSet<string> FindAssetUniqueIdsUsingTerm(
            string folderPath,
            string signature,
            string targetTerm,
            CancellationToken cancellationToken = default)
        {
            var all = CompactEdgeFilter.All;
            return FindAssetUniqueIdsUsingTermCore(folderPath, signature, targetTerm, preMatchedAssetIds: null, in all, cancellationToken);
        }

        internal HashSet<string> FindAssetUniqueIdsUsingTerm(
            string folderPath,
            string signature,
            string targetTerm,
            IReadOnlyCollection<string> preMatchedAssetIds,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(preMatchedAssetIds);
            var all = CompactEdgeFilter.All;
            return FindAssetUniqueIdsUsingTermCore(folderPath, signature, targetTerm, preMatchedAssetIds, in all, cancellationToken);
        }

        internal HashSet<string> FindAssetUniqueIdsUsingTerm(
            string folderPath,
            string signature,
            string targetTerm,
            IReadOnlyCollection<string>? preMatchedAssetIds,
            in CompactEdgeFilter edgeFilter,
            CancellationToken cancellationToken = default)
        {
            return FindAssetUniqueIdsUsingTermCore(folderPath, signature, targetTerm, preMatchedAssetIds, in edgeFilter, cancellationToken);
        }

        private HashSet<string> FindAssetUniqueIdsUsingTermCore(
            string folderPath,
            string signature,
            string targetTerm,
            IReadOnlyCollection<string>? preMatchedAssetIds,
            in CompactEdgeFilter edgeFilter,
            CancellationToken cancellationToken)
        {
            var results = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(targetTerm)
                || !File.Exists(GetDbPath(folderPath)))
            {
                return results;
            }

            string trimmed = targetTerm.Trim();
            string likePattern = $"%{EscapeLikePattern(trimmed)}%";
            bool hasPathId = long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedPathId);
            var filterCopy = edgeFilter;

            CompactSemanticGraphSidecar? sidecar = null;
            CompactSemanticGraphSidecar.TryLoadOrBuild(this, folderPath, signature, out sidecar, cancellationToken);

            List<string>? matchedTargets = preMatchedAssetIds != null
                ? BuildTargetListFromPreMatched(preMatchedAssetIds, trimmed)
                : null;

            if (sidecar != null && matchedTargets != null)
            {
                var generationMismatch = false;
                if (filterCopy.IncludeProven)
                {
                    ExecuteProjectReadQueryCancelable(folderPath, signature, "materials by shader term", cancellationToken, (conn, transaction, projectId) =>
                    {
                        var currentGen = ReadCommitGeneration(conn, transaction);
                        if (currentGen != sidecar.CommitGeneration)
                        {
                            generationMismatch = true;
                            CollectMaterialUniqueIdsByShaderName(conn, transaction, projectId, likePattern, results, cancellationToken);
                            if (matchedTargets.Count > 0)
                            {
                                CollectRelationMatches(conn, transaction, projectId, UsingTermColumns, matchedTargets, in filterCopy, results, cancellationToken);
                            }

                            return;
                        }

                        CollectMaterialUniqueIdsByShaderName(conn, transaction, projectId, likePattern, results, cancellationToken);
                    });
                }

                if (!generationMismatch && matchedTargets.Count > 0)
                {
                    var fromSidecar = sidecar.CollectIncomingUniqueIds(matchedTargets, in filterCopy, coreQueryPartitionOnly: true, cancellationToken);
                    results.UnionWith(fromSidecar);
                }

                return results;
            }

            ExecuteProjectReadQueryCancelable(folderPath, signature, "assets using term", cancellationToken, (conn, transaction, projectId) =>
            {
                var targets = matchedTargets
                    ?? new List<string>(ResolveMatchingAssetIds(conn, transaction, projectId, trimmed, likePattern, hasPathId, parsedPathId, cancellationToken));

                if (filterCopy.IncludeProven)
                {
                    CollectMaterialUniqueIdsByShaderName(conn, transaction, projectId, likePattern, results, cancellationToken);
                }

                if (targets.Count == 0)
                {
                    return;
                }

                if (sidecar != null && ReadCommitGeneration(conn, transaction) == sidecar.CommitGeneration)
                {
                    var fromSidecar = sidecar.CollectIncomingUniqueIds(targets, in filterCopy, coreQueryPartitionOnly: true, cancellationToken);
                    results.UnionWith(fromSidecar);
                    return;
                }

                CollectRelationMatches(conn, transaction, projectId, UsingTermColumns, targets, in filterCopy, results, cancellationToken);
            });

            return results;
        }

        public HashSet<string> FindAssetUniqueIdsUsedByTerm(
            string folderPath,
            string signature,
            string sourceTerm,
            CancellationToken cancellationToken = default)
        {
            var all = CompactEdgeFilter.All;
            return FindAssetUniqueIdsUsedByTermCore(folderPath, signature, sourceTerm, preMatchedAssetIds: null, in all, cancellationToken);
        }

        internal HashSet<string> FindAssetUniqueIdsUsedByTerm(
            string folderPath,
            string signature,
            string sourceTerm,
            IReadOnlyCollection<string> preMatchedAssetIds,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(preMatchedAssetIds);
            var all = CompactEdgeFilter.All;
            return FindAssetUniqueIdsUsedByTermCore(folderPath, signature, sourceTerm, preMatchedAssetIds, in all, cancellationToken);
        }

        internal HashSet<string> FindAssetUniqueIdsUsedByTerm(
            string folderPath,
            string signature,
            string sourceTerm,
            IReadOnlyCollection<string>? preMatchedAssetIds,
            in CompactEdgeFilter edgeFilter,
            CancellationToken cancellationToken = default)
        {
            return FindAssetUniqueIdsUsedByTermCore(folderPath, signature, sourceTerm, preMatchedAssetIds, in edgeFilter, cancellationToken);
        }

        private HashSet<string> FindAssetUniqueIdsUsedByTermCore(
            string folderPath,
            string signature,
            string sourceTerm,
            IReadOnlyCollection<string>? preMatchedAssetIds,
            in CompactEdgeFilter edgeFilter,
            CancellationToken cancellationToken)
        {
            var results = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sourceTerm)
                || !File.Exists(GetDbPath(folderPath)))
            {
                return results;
            }

            string trimmed = sourceTerm.Trim();
            string likePattern = $"%{EscapeLikePattern(trimmed)}%";
            bool hasPathId = long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedPathId);
            var filterCopy = edgeFilter;

            CompactSemanticGraphSidecar? sidecar = null;
            CompactSemanticGraphSidecar.TryLoadOrBuild(this, folderPath, signature, out sidecar, cancellationToken);

            List<string>? matchedSources = preMatchedAssetIds != null
                ? BuildTargetListFromPreMatched(preMatchedAssetIds, trimmed)
                : null;

            if (sidecar != null && matchedSources != null)
            {
                if (matchedSources.Count == 0)
                {
                    return results;
                }

                return sidecar.CollectOutgoingUniqueIds(matchedSources, in filterCopy, coreQueryPartitionOnly: true, cancellationToken);
            }

            ExecuteProjectReadQueryCancelable(folderPath, signature, "assets used by term", cancellationToken, (conn, transaction, projectId) =>
            {
                var sources = matchedSources
                    ?? new List<string>(ResolveMatchingAssetIds(conn, transaction, projectId, trimmed, likePattern, hasPathId, parsedPathId, cancellationToken));
                if (sources.Count == 0)
                {
                    return;
                }

                if (sidecar != null && ReadCommitGeneration(conn, transaction) == sidecar.CommitGeneration)
                {
                    var fromSidecar = sidecar.CollectOutgoingUniqueIds(sources, in filterCopy, coreQueryPartitionOnly: true, cancellationToken);
                    results.UnionWith(fromSidecar);
                    return;
                }

                CollectRelationMatches(conn, transaction, projectId, UsedByTermColumns, sources, in filterCopy, results, cancellationToken);
            });

            return results;
        }

        private static List<string> BuildTargetListFromPreMatched(IReadOnlyCollection<string> preMatchedAssetIds, string exactTerm)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>(preMatchedAssetIds.Count + 1);
            foreach (var id in preMatchedAssetIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                {
                    list.Add(id);
                }
            }

            if (!string.IsNullOrWhiteSpace(exactTerm) && seen.Add(exactTerm))
            {
                list.Add(exactTerm);
            }

            return list;
        }

        private static void CollectRelationMatches(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            TermRelationColumnSpec[] specs,
            List<string> filterValues,
            in CompactEdgeFilter edgeFilter,
            HashSet<string> results,
            CancellationToken cancellationToken)
        {
            const int chunkSize = 200;
            for (var s = 0; s < specs.Length; s++)
            {
                var spec = specs[s];
                var classificationPredicate = BuildTermClassificationPredicate(spec.TableName, in edgeFilter);
                if (classificationPredicate == null)
                {
                    continue;
                }

                SqliteCommand? fullChunkCmd = null;
                SqliteParameter[]? fullChunkParams = null;
                try
                {
                    for (var offset = 0; offset < filterValues.Count; offset += chunkSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var chunkCount = Math.Min(chunkSize, filterValues.Count - offset);
                        if (chunkCount == chunkSize)
                        {
                            if (fullChunkCmd == null)
                            {
                                fullChunkCmd = CreateColumnMatchCommand(conn, transaction, projectId, spec, classificationPredicate, chunkSize, out fullChunkParams);
                                fullChunkCmd.Prepare();
                            }

                            for (var i = 0; i < chunkSize; i++)
                            {
                                fullChunkParams![i].Value = filterValues[offset + i];
                            }

                            ReadColumnMatchRows(fullChunkCmd, results, cancellationToken);
                        }
                        else
                        {
                            using var tailCmd = CreateColumnMatchCommand(conn, transaction, projectId, spec, classificationPredicate, chunkCount, out var tailParams);
                            for (var i = 0; i < chunkCount; i++)
                            {
                                tailParams[i].Value = filterValues[offset + i];
                            }

                            ReadColumnMatchRows(tailCmd, results, cancellationToken);
                        }
                    }
                }
                finally
                {
                    fullChunkCmd?.Dispose();
                }
            }
        }

        private static string? BuildTermClassificationPredicate(string tableName, in CompactEdgeFilter edgeFilter)
        {
            if (edgeFilter == CompactEdgeFilter.All)
            {
                return string.Empty;
            }

            if (string.Equals(tableName, "AssetEdges", StringComparison.Ordinal)
                || string.Equals(tableName, "MaterialTextures", StringComparison.Ordinal))
            {
                if (edgeFilter.IncludeProven && edgeFilter.IncludeMissing)
                {
                    return string.Empty;
                }

                if (edgeFilter.IncludeProven)
                {
                    return " AND IsResolved <> 0";
                }

                if (edgeFilter.IncludeMissing)
                {
                    return " AND IsResolved = 0";
                }

                return null;
            }

            if (string.Equals(tableName, "AnimationClipTargets", StringComparison.Ordinal))
            {
                if (edgeFilter.IncludeProven && edgeFilter.IncludeHeuristic)
                {
                    return string.Empty;
                }

                if (edgeFilter.IncludeProven)
                {
                    return " AND RelationKind COLLATE NOCASE IN ('AnimatorController','AnimatorOverrideController','LegacyAnimation','Animation','Container')";
                }

                if (edgeFilter.IncludeHeuristic)
                {
                    return " AND RelationKind COLLATE NOCASE NOT IN ('AnimatorController','AnimatorOverrideController','LegacyAnimation','Animation','Container')";
                }

                return null;
            }

            return edgeFilter.IncludeProven ? string.Empty : null;
        }

        private static SqliteCommand CreateColumnMatchCommand(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            TermRelationColumnSpec spec,
            string classificationPredicate,
            int paramCount,
            out SqliteParameter[] valueParams)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
            valueParams = new SqliteParameter[paramCount];
            var placeholders = new string[paramCount];
            for (var i = 0; i < paramCount; i++)
            {
                var pName = "@v" + i.ToString(CultureInfo.InvariantCulture);
                placeholders[i] = pName;
                valueParams[i] = cmd.Parameters.Add(pName, SqliteType.Text);
            }

            cmd.CommandText = $@"
                SELECT {spec.SelectColumn}
                FROM {spec.TableName}
                WHERE ProjectId = @projectId
                  AND {spec.FilterColumn} IN ({string.Join(",", placeholders)})
                  AND {spec.SelectColumn} <> ''{spec.ExtraPredicate}{classificationPredicate}";
            return cmd;
        }

        private static void ReadColumnMatchRows(
            SqliteCommand cmd,
            HashSet<string> results,
            CancellationToken cancellationToken)
        {
            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddNonEmpty(results, reader.GetString(0));
            }
        }

        public IndexedAssetProvenanceRecord? LoadAssetProvenanceMetadata(
            string folderPath,
            string signature,
            string assetUniqueId,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(assetUniqueId)
                || !File.Exists(GetDbPath(folderPath)))
            {
                return null;
            }

            IndexedAssetProvenanceRecord? record = null;
            string uid = assetUniqueId.Trim();

            ExecuteProjectReadQueryCancelable(folderPath, signature, "asset provenance metadata", cancellationToken, (conn, transaction, projectId) =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                string unityVersion = string.Empty;
                using (var projCmd = conn.CreateCommand())
                {
                    projCmd.Transaction = transaction;
                    projCmd.CommandText = "SELECT COALESCE(UnityVersion, '') FROM Projects WHERE Id = @projectId LIMIT 1;";
                    projCmd.Parameters.AddWithValue("@projectId", projectId);
                    using var cancelReg = RegisterCommandCancellation(projCmd, cancellationToken);
                    unityVersion = ExecuteScalarCancelable(projCmd, cancellationToken)?.ToString() ?? string.Empty;
                }

                string foundUid;
                string name;
                ClassIDType assetType;
                string container;
                long pathId;
                long byteStart;
                long byteSize;
                string serializedFileName;
                string originalPath;
                string relativePath;

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = @"
                        SELECT
                            a.UniqueID,
                            COALESCE(a.Name, ''),
                            a.Type,
                            COALESCE(a.Container, ''),
                            a.PathID,
                            a.ByteStart,
                            a.ByteSize,
                            COALESCE(sf.SerializedFileName, ''),
                            COALESCE(sf.OriginalPath, ''),
                            COALESCE(sf.RelativePath, '')
                        FROM Assets a
                        LEFT JOIN SourceFiles sf
                          ON sf.ProjectId = a.ProjectId
                         AND sf.Id = a.SourceFileId
                        WHERE a.ProjectId = @projectId
                          AND a.UniqueID = @uid
                        LIMIT 1;";
                    cmd.Parameters.AddWithValue("@projectId", projectId);
                    cmd.Parameters.AddWithValue("@uid", uid);
                    using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                    using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
                    if (!reader.Read())
                    {
                        return;
                    }

                    foundUid = reader.GetString(0);
                    name = reader.GetString(1);
                    assetType = (ClassIDType)reader.GetInt32(2);
                    container = reader.GetString(3);
                    pathId = reader.GetInt64(4);
                    byteStart = reader.GetInt64(5);
                    byteSize = reader.GetInt64(6);
                    serializedFileName = reader.GetString(7);
                    originalPath = reader.GetString(8);
                    relativePath = reader.GetString(9);
                }

                var incoming = new List<AssetReferenceItem>();
                var outgoing = new List<AssetReferenceItem>();
                LoadAssetReferencesFromSemanticCacheCore(
                    conn,
                    transaction,
                    projectId,
                    uid,
                    incoming,
                    outgoing,
                    int.MaxValue,
                    knownAssetType: assetType,
                    cancellationToken: cancellationToken);

                record = new IndexedAssetProvenanceRecord
                {
                    AssetUniqueId = foundUid,
                    Name = name,
                    AssetType = assetType,
                    Container = container,
                    PathId = pathId,
                    ByteStart = byteStart,
                    ByteSize = byteSize,
                    SerializedFileName = serializedFileName,
                    OriginalPath = originalPath,
                    RelativePath = relativePath,
                    UnityVersion = unityVersion,
                    IncomingReferences = incoming,
                    OutgoingReferences = outgoing
                };
            });

            return record;
        }

        private static HashSet<string> ResolveMatchingAssetIds(
            SqliteConnection conn,
            SqliteTransaction transaction,
            long projectId,
            string exactTerm,
            string likePattern,
            bool hasPathId,
            long parsedPathId,
            CancellationToken cancellationToken)
        {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = hasPathId
                ? @"
                    SELECT UniqueID
                    FROM Assets
                    WHERE ProjectId = @projectId
                      AND (UniqueID = @exact
                           OR PathID = @pathId
                           OR LOWER(Name) LIKE LOWER(@likePattern) ESCAPE '\'
                           OR LOWER(Container) LIKE LOWER(@likePattern) ESCAPE '\')"
                : @"
                    SELECT UniqueID
                    FROM Assets
                    WHERE ProjectId = @projectId
                      AND (UniqueID = @exact
                           OR LOWER(Name) LIKE LOWER(@likePattern) ESCAPE '\'
                           OR LOWER(Container) LIKE LOWER(@likePattern) ESCAPE '\')";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@exact", exactTerm);
            cmd.Parameters.AddWithValue("@likePattern", likePattern);
            if (hasPathId)
            {
                cmd.Parameters.AddWithValue("@pathId", parsedPathId);
            }

            using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
            using var reader = ExecuteReaderCancelable(cmd, cancellationToken);
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddNonEmpty(matched, reader.GetString(0));
            }

            matched.Add(exactTerm);
            return matched;
        }

        private void ExecuteProjectReadQueryCancelable(
            string folderPath,
            string signature,
            string errorContext,
            CancellationToken cancellationToken,
            Action<SqliteConnection, SqliteTransaction, long> query)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                ExecuteProjectReadQuery(folderPath, signature, errorContext, query);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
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
                    catch (OperationCanceledException)
                    {
                        lease.MarkUnhealthy();
                        throw;
                    }
                    catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
                    {
                        lease.MarkUnhealthy();
                        throw new OperationCanceledException($"SQLite query '{errorContext}' was cancelled.", ex, cancellationToken);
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
                catch (OperationCanceledException)
                {
                    throw;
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

        private static CancellationTokenRegistration RegisterCommandCancellation(SqliteCommand cmd, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!cancellationToken.CanBeCanceled)
            {
                return default;
            }

            return cancellationToken.Register(static state =>
            {
                try
                {
                    ((SqliteCommand)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }, cmd);
        }

        internal long GetCompletedAssetCountForSignature(
            string folderPath,
            string signature,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || !File.Exists(GetDbPath(folderPath)))
            {
                return -1;
            }

            long count = -1;
            ExecuteProjectReadQueryCancelable(folderPath, signature, "completed asset count", cancellationToken, (conn, transaction, projectId) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT COUNT(1) FROM Assets WHERE ProjectId = @projectId;";
                cmd.Parameters.Add("@projectId", SqliteType.Integer).Value = projectId;
                using var cancelReg = RegisterCommandCancellation(cmd, cancellationToken);
                var scalar = ExecuteScalarCancelable(cmd, cancellationToken);
                if (scalar != null && scalar != DBNull.Value)
                {
                    count = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                }
            });

            return count;
        }

        private static SqliteDataReader ExecuteReaderCancelable(SqliteCommand cmd, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return cmd.ExecuteReader();
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("SQLite reader execution was cancelled.", ex, cancellationToken);
            }
        }

        private static object? ExecuteScalarCancelable(SqliteCommand cmd, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return cmd.ExecuteScalar();
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("SQLite scalar execution was cancelled.", ex, cancellationToken);
            }
        }

        private static int ClampAnalysisLimit(int maxResults)
        {
            if (maxResults <= 0)
            {
                return DefaultAnalysisGraphMaxResults;
            }

            return maxResults;
        }

        private static int GetFetchLimit(int limit)
        {
            return limit == int.MaxValue ? int.MaxValue : checked(limit + 1);
        }
    }
}
