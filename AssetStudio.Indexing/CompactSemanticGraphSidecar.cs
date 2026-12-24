#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Indexing.Graph;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing;

public sealed class CompactSemanticGraphSidecar
{
    public const int CoreQueryPartitionId = 0;
    public const int StructuralPartitionId = 1;
    private const int SidecarLogicVersion = 1;
    private const uint SemanticSidecarFlag = 1u << 4;

    private sealed class CacheBucket
    {
        public readonly object WriteGate = new();
        public readonly Dictionary<string, CompactSemanticGraphSidecar> Entries = new(StringComparer.OrdinalIgnoreCase);
        public readonly AssetStudio.Caching.SingleFlightCoalescer<string, (bool IsCompleted, CompactSemanticGraphSidecar? Sidecar)> LoadCoalescer =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly ConditionalWeakTable<SQLiteProjectIndexCache, CacheBucket> s_memoryCache = new();

    private readonly CompactGraphSnapshot _snapshot;
    private readonly string _sidecarPath;
    private readonly string _sourceSignatureHex;
    private readonly long _commitGeneration;
    private readonly long _assetCount;
    private readonly (string ShaderName, string MaterialAssetUniqueId)[] _shaderMaterials;

    private CompactSemanticGraphSidecar(
        CompactGraphSnapshot snapshot,
        string sidecarPath,
        string sourceSignatureHex,
        long commitGeneration,
        long assetCount,
        (string ShaderName, string MaterialAssetUniqueId)[] shaderMaterials)
    {
        _snapshot = snapshot;
        _sidecarPath = sidecarPath;
        _sourceSignatureHex = sourceSignatureHex;
        _commitGeneration = commitGeneration;
        _assetCount = assetCount;
        _shaderMaterials = shaderMaterials;
    }

    public long CommitGeneration => _commitGeneration;

    public long AssetCount => _assetCount;

    internal bool HasShaderMaterials => _shaderMaterials.Length > 0;

    public CompactGraphSnapshot Snapshot => _snapshot;

    public CompactDirectedGraph Graph => _snapshot.Graph;

    public CompactStringTable UniqueIds => _snapshot.ExternalTable;

    public CompactStringTable Labels => _snapshot.LabelTable;

    public string SidecarPath => _sidecarPath;

    public string SourceSignatureHex => _sourceSignatureHex;

    public int NodeCount => _snapshot.Graph.NodeCount;

    public int EdgeCount => _snapshot.Graph.EdgeCount;

    public bool TryGetNodeId(string assetUniqueId, out int nodeId)
    {
        if (string.IsNullOrEmpty(assetUniqueId))
        {
            nodeId = -1;
            return false;
        }

        return _snapshot.ExternalTable.TryGetId(assetUniqueId, out nodeId);
    }

    public string GetUniqueId(int nodeId) => _snapshot.ExternalTable.GetString(nodeId);

    public string GetLabel(int labelId) => _snapshot.LabelTable.GetString(labelId);

    public void CollectOutgoingUniqueIds(
        int sourceNodeId,
        in CompactEdgeFilter filter,
        List<string> destination,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var graph = _snapshot.Graph;
        var edgeIds = graph.GetOutgoingEdgeIds(sourceNodeId);
        var ids = _snapshot.ExternalTable;
        for (var i = 0; i < edgeIds.Length; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var edgeId = edgeIds[i];
            if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
            {
                continue;
            }

            ref readonly var edge = ref graph.GetEdge(edgeId);
            if (edge.TargetNode >= 0 && edge.Matches(in filter))
            {
                destination.Add(ids.GetString(edge.TargetNode));
            }
        }
    }

    public void CollectIncomingUniqueIds(
        int targetNodeId,
        in CompactEdgeFilter filter,
        List<string> destination,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var graph = _snapshot.Graph;
        var edgeIds = graph.GetIncomingEdgeIds(targetNodeId);
        var ids = _snapshot.ExternalTable;
        for (var i = 0; i < edgeIds.Length; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var edgeId = edgeIds[i];
            if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
            {
                continue;
            }

            ref readonly var edge = ref graph.GetEdge(edgeId);
            if (edge.Matches(in filter))
            {
                destination.Add(ids.GetString(edge.SourceNode));
            }
        }
    }

    public HashSet<string> CollectOutgoingUniqueIds(
        IReadOnlyCollection<string> sourceUniqueIds,
        in CompactEdgeFilter filter,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceUniqueIds);
        var results = new HashSet<string>(StringComparer.Ordinal);
        if (sourceUniqueIds.Count == 0 || _snapshot.Graph.EdgeCount == 0)
        {
            return results;
        }

        var graph = _snapshot.Graph;
        var ids = _snapshot.ExternalTable;
        foreach (var uid in sourceUniqueIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetNodeId(uid, out var nodeId))
            {
                continue;
            }

            var edgeIds = graph.GetOutgoingEdgeIds(nodeId);
            for (var i = 0; i < edgeIds.Length; i++)
            {
                var edgeId = edgeIds[i];
                if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
                {
                    continue;
                }

                ref readonly var edge = ref graph.GetEdge(edgeId);
                if (edge.TargetNode >= 0 && edge.Matches(in filter))
                {
                    results.Add(ids.GetString(edge.TargetNode));
                }
            }
        }

        return results;
    }

    public HashSet<string> CollectIncomingUniqueIds(
        IReadOnlyCollection<string> targetUniqueIds,
        in CompactEdgeFilter filter,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetUniqueIds);
        var results = new HashSet<string>(StringComparer.Ordinal);
        if (targetUniqueIds.Count == 0 || _snapshot.Graph.EdgeCount == 0)
        {
            return results;
        }

        var graph = _snapshot.Graph;
        var ids = _snapshot.ExternalTable;
        foreach (var uid in targetUniqueIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetNodeId(uid, out var nodeId))
            {
                continue;
            }

            var edgeIds = graph.GetIncomingEdgeIds(nodeId);
            for (var i = 0; i < edgeIds.Length; i++)
            {
                var edgeId = edgeIds[i];
                if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
                {
                    continue;
                }

                ref readonly var edge = ref graph.GetEdge(edgeId);
                if (edge.Matches(in filter))
                {
                    results.Add(ids.GetString(edge.SourceNode));
                }
            }
        }

        return results;
    }

    public void CollectOutgoingNodeCandidates(
        IReadOnlyCollection<string> sourceUniqueIds,
        in CompactEdgeFilter filter,
        CompactBitSet candidateNodes,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceUniqueIds);
        ArgumentNullException.ThrowIfNull(candidateNodes);
        var graph = _snapshot.Graph;
        if (sourceUniqueIds.Count == 0 || graph.EdgeCount == 0)
        {
            return;
        }

        candidateNodes.EnsureCapacity(graph.NodeCount);
        foreach (var uid in sourceUniqueIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetNodeId(uid, out var nodeId))
            {
                continue;
            }

            var edgeIds = graph.GetOutgoingEdgeIds(nodeId);
            for (var i = 0; i < edgeIds.Length; i++)
            {
                var edgeId = edgeIds[i];
                if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
                {
                    continue;
                }

                ref readonly var edge = ref graph.GetEdge(edgeId);
                if (edge.TargetNode >= 0 && edge.Matches(in filter))
                {
                    candidateNodes.TryAdd(edge.TargetNode);
                }
            }
        }
    }

    public void CollectIncomingNodeCandidates(
        IReadOnlyCollection<string> targetUniqueIds,
        in CompactEdgeFilter filter,
        CompactBitSet candidateNodes,
        bool coreQueryPartitionOnly = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetUniqueIds);
        ArgumentNullException.ThrowIfNull(candidateNodes);
        var graph = _snapshot.Graph;
        if (targetUniqueIds.Count == 0 || graph.EdgeCount == 0)
        {
            return;
        }

        candidateNodes.EnsureCapacity(graph.NodeCount);
        foreach (var uid in targetUniqueIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetNodeId(uid, out var nodeId))
            {
                continue;
            }

            var edgeIds = graph.GetIncomingEdgeIds(nodeId);
            for (var i = 0; i < edgeIds.Length; i++)
            {
                var edgeId = edgeIds[i];
                if (coreQueryPartitionOnly && graph.GetEdgePartition(edgeId) != CoreQueryPartitionId)
                {
                    continue;
                }

                ref readonly var edge = ref graph.GetEdge(edgeId);
                if (edge.Matches(in filter))
                {
                    candidateNodes.TryAdd(edge.SourceNode);
                }
            }
        }
    }

    internal void CollectMaterialUniqueIdsByShaderName(
        string shaderTerm,
        HashSet<string> destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (_shaderMaterials.Length == 0 || string.IsNullOrWhiteSpace(shaderTerm))
        {
            return;
        }

        string trimmed = shaderTerm.Trim();
        for (var i = 0; i < _shaderMaterials.Length; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (_shaderMaterials[i].ShaderName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                destination.Add(_shaderMaterials[i].MaterialAssetUniqueId);
            }
        }
    }

    public static string GetSidecarPath(string dbPath, long projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        return $"{dbPath}.p{projectId.ToString(CultureInfo.InvariantCulture)}.graph.ascg";
    }

    public static byte[] ComputeSourceSignature(
        string dbPath,
        long projectId,
        int schemaVersion,
        long commitGeneration,
        string projectSignature,
        bool caseSensitivePaths)
    {
        var normalizedDbPath = caseSensitivePaths
            ? Path.GetFullPath(dbPath)
            : Path.GetFullPath(dbPath).ToUpperInvariant();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> int32Buf = stackalloc byte[4];
        Span<byte> int64Buf = stackalloc byte[8];

        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(int32Buf, SidecarLogicVersion);
        hash.AppendData(int32Buf);
        hash.AppendData(Encoding.UTF8.GetBytes(normalizedDbPath));
        hash.AppendData(new byte[] { 0 });
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(int64Buf, projectId);
        hash.AppendData(int64Buf);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(int32Buf, schemaVersion);
        hash.AppendData(int32Buf);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(int64Buf, commitGeneration);
        hash.AppendData(int64Buf);
        hash.AppendData(Encoding.UTF8.GetBytes(projectSignature ?? string.Empty));
        return hash.GetHashAndReset();
    }

    public static bool TryLoadOrBuild(
        SQLiteProjectIndexCache cache,
        string folderPath,
        string signature,
        out CompactSemanticGraphSidecar? sidecar,
        CancellationToken cancellationToken = default)
    {
        return TryLoadOrBuildCore(
            cache,
            folderPath,
            signature,
            requireCompletedIndex: false,
            out _,
            out sidecar,
            cancellationToken);
    }

    internal static bool TryLoadOrBuildWithStatus(
        SQLiteProjectIndexCache cache,
        string folderPath,
        string signature,
        out bool hasCompletedIndex,
        out long completedAssetCount,
        out CompactSemanticGraphSidecar? sidecar,
        CancellationToken cancellationToken = default)
    {
        var ok = TryLoadOrBuildCore(
            cache,
            folderPath,
            signature,
            requireCompletedIndex: true,
            out hasCompletedIndex,
            out sidecar,
            cancellationToken);
        completedAssetCount = sidecar?._assetCount ?? -1;
        return ok;
    }

    private static bool TryLoadOrBuildCore(
        SQLiteProjectIndexCache cache,
        string folderPath,
        string signature,
        bool requireCompletedIndex,
        out bool hasCompletedIndex,
        out CompactSemanticGraphSidecar? sidecar,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cache);
        hasCompletedIndex = false;
        sidecar = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folderPath) || string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        var dbPath = cache.GetDbPath(folderPath);
        if (!File.Exists(dbPath))
        {
            return false;
        }

        var bucket = s_memoryCache.GetOrCreateValue(cache);
        string flightKey = $"{dbPath}|{signature}|{(requireCompletedIndex ? "1" : "0")}";
        var (completed, loadedSidecar) = bucket.LoadCoalescer.Execute(
            flightKey,
            _ => LoadOrBuildSingleFlight(cache, bucket, dbPath, folderPath, signature, requireCompletedIndex),
            cancellationToken);

        hasCompletedIndex = completed;
        sidecar = loadedSidecar;
        return sidecar != null;
    }

    private static (bool IsCompleted, CompactSemanticGraphSidecar? Sidecar) LoadOrBuildSingleFlight(
        SQLiteProjectIndexCache cache,
        CacheBucket bucket,
        string dbPath,
        string folderPath,
        string signature,
        bool requireCompletedIndex)
    {
        bool isCompleted = false;
        CompactSemanticGraphSidecar? loaded = null;
        cache.ExecuteSidecarRead(folderPath, signature, CancellationToken.None, (conn, tx, projectId) =>
        {
            if (requireCompletedIndex)
            {
                isCompleted = SQLiteProjectIndexCache.IsProjectIndexCompleted(conn, tx, projectId);
                if (!isCompleted)
                {
                    return;
                }
            }
            else
            {
                isCompleted = true;
            }

            var commitGeneration = SQLiteProjectIndexCache.ReadCommitGeneration(conn, tx);
            var sourceSigBytes = ComputeSourceSignature(
                dbPath,
                projectId,
                SQLiteProjectIndexCache.SemanticSchemaVersion,
                commitGeneration,
                signature,
                cache.CaseSensitivePaths);
            var sourceSigHex = Convert.ToHexString(sourceSigBytes);
            var sidecarPath = GetSidecarPath(dbPath, projectId);

            lock (bucket.WriteGate)
            {
                if (bucket.Entries.TryGetValue(sidecarPath, out var existing)
                    && string.Equals(existing._sourceSignatureHex, sourceSigHex, StringComparison.Ordinal))
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Sidecar, folderPath);
                    loaded = existing;
                    return;
                }
            }

            if (CompactGraphBinaryIndex.TryRead(
                sidecarPath,
                sourceSigBytes,
                out var diskSnapshot,
                StringComparer.Ordinal,
                StringComparer.Ordinal,
                StringComparer.Ordinal))
            {
                var diskTables = ReadExistingTables(conn, tx);
                var diskAssetCount = ReadAssetCount(conn, tx, projectId, diskTables, CancellationToken.None);
                var diskShaderMaterials = ReadShaderMaterials(conn, tx, projectId, diskTables, CancellationToken.None);
                var fromDisk = new CompactSemanticGraphSidecar(
                    diskSnapshot,
                    sidecarPath,
                    sourceSigHex,
                    commitGeneration,
                    diskAssetCount,
                    diskShaderMaterials);
                StoreInMemoryCache(bucket, sidecarPath, fromDisk);
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Sidecar, folderPath);
                loaded = fromDisk;
                return;
            }

            AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Sidecar, folderPath);
            var builtSnapshot = BuildSnapshotFromDatabase(
                conn,
                tx,
                projectId,
                out var builtAssetCount,
                out var builtShaderMaterials,
                CancellationToken.None);
            var built = new CompactSemanticGraphSidecar(
                builtSnapshot,
                sidecarPath,
                sourceSigHex,
                commitGeneration,
                builtAssetCount,
                builtShaderMaterials);
            lock (bucket.WriteGate)
            {
                if (bucket.Entries.TryGetValue(sidecarPath, out var existing)
                    && commitGeneration < existing._commitGeneration)
                {
                    loaded = built;
                    return;
                }

                try
                {
                    CompactGraphBinaryIndex.WriteAtomic(sidecarPath, sourceSigBytes, builtSnapshot);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warning($"Failed to persist compact semantic graph sidecar '{sidecarPath}': {ex.Message}");
                }

                bucket.Entries[sidecarPath] = built;
            }

            loaded = built;
        });

        return (isCompleted, loaded);
    }

    private static long ReadAssetCount(
        SqliteConnection conn,
        SqliteTransaction tx,
        long projectId,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (!tables.Contains("Assets"))
        {
            return 0;
        }

        ct.ThrowIfCancellationRequested();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(1) FROM Assets WHERE ProjectId = $project;";
        cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
        var scalar = cmd.ExecuteScalar();
        return scalar == null || scalar == DBNull.Value
            ? 0
            : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    private static (string ShaderName, string MaterialAssetUniqueId)[] ReadShaderMaterials(
        SqliteConnection conn,
        SqliteTransaction tx,
        long projectId,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (!tables.Contains("MaterialCache"))
        {
            return Array.Empty<(string, string)>();
        }

        List<(string ShaderName, string MaterialAssetUniqueId)>? list = null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ShaderName, MaterialAssetUniqueID
            FROM MaterialCache
            WHERE ProjectId = $project
              AND MaterialAssetUniqueID <> ''
              AND ShaderName <> '';
            """;
        cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            list ??= new List<(string, string)>();
            list.Add((reader.GetString(0), reader.GetString(1)));
        }

        return list == null ? Array.Empty<(string, string)>() : list.ToArray();
    }

    private static void StoreInMemoryCache(
        CacheBucket bucket,
        string sidecarPath,
        CompactSemanticGraphSidecar sidecar)
    {
        lock (bucket.WriteGate)
        {
            if (bucket.Entries.TryGetValue(sidecarPath, out var existing)
                && sidecar._commitGeneration < existing._commitGeneration)
            {
                return;
            }

            bucket.Entries[sidecarPath] = sidecar;
        }
    }

    private static CompactGraphSnapshot BuildSnapshotFromDatabase(
        SqliteConnection conn,
        SqliteTransaction tx,
        long projectId,
        out long assetCount,
        out (string ShaderName, string MaterialAssetUniqueId)[] shaderMaterials,
        CancellationToken ct)
    {
        var tables = ReadExistingTables(conn, tx);
        assetCount = ReadAssetCount(conn, tx, projectId, tables, ct);
        shaderMaterials = ReadShaderMaterials(conn, tx, projectId, tables, ct);
        var scopeTable = new CompactStringTable(StringComparer.Ordinal, 1);
        var labelTable = new CompactStringTable(StringComparer.Ordinal, 32);
        var uniqueIdTable = new CompactStringTable(StringComparer.Ordinal, 1024);
        var nodeTable = new CompactNodeIdTable(1024);
        var builder = new CompactDirectedGraphBuilder(initialEdgeCapacity: 0, trackPartitions: true);

        int GetOrAddNode(string uniqueId)
        {
            var id = uniqueIdTable.GetOrAdd(uniqueId);
            if (id >= nodeTable.Count)
            {
                nodeTable.GetOrAdd(0, id);
            }

            return id;
        }

        if (tables.Contains("Assets"))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT UniqueID FROM Assets WHERE ProjectId = $project AND UniqueID <> '';";
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                GetOrAddNode(reader.GetString(0));
            }
        }

        if (tables.Contains("AssetEdges"))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT SourceAssetUniqueID, TargetAssetUniqueID, EdgeKind, SlotName, SlotIndex, IsResolved
                FROM AssetEdges
                WHERE ProjectId = $project
                  AND SourceAssetUniqueID <> ''
                  AND TargetAssetUniqueID <> '';
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var src = GetOrAddNode(reader.GetString(0));
                var dst = GetOrAddNode(reader.GetString(1));
                var edgeKind = reader.GetString(2);
                var slotName = reader.GetString(3);
                var slotIndex = reader.GetInt32(4);
                var resolved = reader.GetInt32(5) != 0;
                var labelId = labelTable.GetOrAdd(FormatEdgeRelation(edgeKind, slotName, slotIndex));
                builder.AddEdge(new CompactEdgeRecord(
                    src,
                    dst,
                    labelId,
                    CompactEvidenceKind.SerializedPPtr,
                    resolved ? CompactResolutionStatus.Resolved : CompactResolutionStatus.Missing,
                    slotIndex,
                    auxIndex: -1,
                    flags: CompactEdgeFlags.None,
                    confidenceBasisPoints: resolved ? CompactEdgeRecord.DefaultConfidenceBasisPoints : (ushort)0),
                    CoreQueryPartitionId);
            }
        }

        var hasMaterialTextures = tables.Contains("MaterialTextures");
        if (hasMaterialTextures)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT MaterialAssetUniqueID, TextureAssetUniqueID, SlotName, SlotIndex, IsResolved, IsMainTexture
                FROM MaterialTextures
                WHERE ProjectId = $project
                  AND MaterialAssetUniqueID <> ''
                  AND TextureAssetUniqueID <> '';
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var src = GetOrAddNode(reader.GetString(0));
                var dst = GetOrAddNode(reader.GetString(1));
                var slotName = reader.GetString(2);
                var slotIndex = reader.GetInt32(3);
                var resolved = reader.GetInt32(4) != 0;
                var isMain = reader.GetInt32(5) != 0;
                var labelId = labelTable.GetOrAdd(FormatEdgeRelation(isMain ? "Main Texture" : "Texture", slotName, -1));
                builder.AddEdge(new CompactEdgeRecord(
                    src,
                    dst,
                    labelId,
                    CompactEvidenceKind.SerializedPPtr,
                    resolved ? CompactResolutionStatus.Resolved : CompactResolutionStatus.Missing,
                    slotIndex,
                    auxIndex: -1,
                    flags: isMain ? CompactEdgeFlags.IsMainSlot : CompactEdgeFlags.None,
                    confidenceBasisPoints: resolved ? CompactEdgeRecord.DefaultConfidenceBasisPoints : (ushort)0),
                    CoreQueryPartitionId);
            }
        }

        if (tables.Contains("MaterialCache"))
        {
            var mainTexPredicate = hasMaterialTextures
                ? " AND NOT EXISTS (SELECT 1 FROM MaterialTextures mt WHERE mt.ProjectId = e.ProjectId AND mt.MaterialAssetUniqueID = e.MaterialAssetUniqueID AND mt.TextureAssetUniqueID = e.MainTextureAssetUniqueID AND mt.IsMainTexture <> 0)"
                : string.Empty;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                SELECT e.MaterialAssetUniqueID, e.MainTextureAssetUniqueID, e.MainTextureSlotName
                FROM MaterialCache e
                WHERE e.ProjectId = $project
                  AND e.MaterialAssetUniqueID <> ''
                  AND e.MainTextureAssetUniqueID <> ''{mainTexPredicate};
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var src = GetOrAddNode(reader.GetString(0));
                    var dst = GetOrAddNode(reader.GetString(1));
                    var slotName = reader.GetString(2);
                    var labelId = labelTable.GetOrAdd(FormatEdgeRelation("Main Texture", slotName, -1));
                    builder.AddEdge(new CompactEdgeRecord(
                        src,
                        dst,
                        labelId,
                        CompactEvidenceKind.SerializedPPtr,
                        CompactResolutionStatus.Resolved,
                        flags: CompactEdgeFlags.IsMainSlot),
                        CoreQueryPartitionId);
                }
            }

            var parentLabelId = labelTable.GetOrAdd("Parent material");
            cmd.CommandText = """
                SELECT MaterialAssetUniqueID, ParentMaterialAssetUniqueID
                FROM MaterialCache
                WHERE ProjectId = $project
                  AND MaterialAssetUniqueID <> ''
                  AND ParentMaterialAssetUniqueID <> '';
                """;
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var src = GetOrAddNode(reader.GetString(0));
                    var dst = GetOrAddNode(reader.GetString(1));
                    builder.AddEdge(new CompactEdgeRecord(
                        src,
                        dst,
                        parentLabelId,
                        CompactEvidenceKind.SerializedPPtr,
                        CompactResolutionStatus.Resolved),
                        CoreQueryPartitionId);
                }
            }
        }

        var hasMeshMaterials = tables.Contains("MeshMaterials");
        if (hasMeshMaterials)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT MeshAssetUniqueID, MaterialAssetUniqueID, SubMeshIndex, RendererType
                FROM MeshMaterials
                WHERE ProjectId = $project
                  AND MeshAssetUniqueID <> ''
                  AND MaterialAssetUniqueID <> '';
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var src = GetOrAddNode(reader.GetString(0));
                var dst = GetOrAddNode(reader.GetString(1));
                var subMesh = reader.GetInt32(2);
                var rendererType = reader.GetString(3);
                var evidence = string.Equals(rendererType, "Container", StringComparison.OrdinalIgnoreCase)
                    ? CompactEvidenceKind.ContainerBinding
                    : CompactEvidenceKind.SerializedPPtr;
                var labelId = labelTable.GetOrAdd($"SubMesh {subMesh.ToString(CultureInfo.InvariantCulture)} Material");
                builder.AddEdge(new CompactEdgeRecord(
                    src,
                    dst,
                    labelId,
                    evidence,
                    CompactResolutionStatus.Resolved,
                    subMesh),
                    CoreQueryPartitionId);
            }
        }

        if (tables.Contains("MeshMaterialResolvedCache"))
        {
            var resolvedPredicate = hasMeshMaterials
                ? " AND NOT EXISTS (SELECT 1 FROM MeshMaterials mm WHERE mm.ProjectId = e.ProjectId AND mm.MeshAssetUniqueID = e.MeshAssetUniqueID AND mm.MaterialAssetUniqueID = e.MaterialAssetUniqueID AND mm.SubMeshIndex = e.SubMeshIndex)"
                : string.Empty;
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                SELECT e.MeshAssetUniqueID, e.MaterialAssetUniqueID, e.SubMeshIndex, e.RendererType
                FROM MeshMaterialResolvedCache e
                WHERE e.ProjectId = $project
                  AND e.MeshAssetUniqueID <> ''
                  AND e.MaterialAssetUniqueID <> ''{resolvedPredicate};
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var src = GetOrAddNode(reader.GetString(0));
                var dst = GetOrAddNode(reader.GetString(1));
                var subMesh = reader.GetInt32(2);
                var rendererType = reader.GetString(3);
                var evidence = string.Equals(rendererType, "Container", StringComparison.OrdinalIgnoreCase)
                    ? CompactEvidenceKind.ContainerBinding
                    : CompactEvidenceKind.SerializedPPtr;
                var labelId = labelTable.GetOrAdd($"SubMesh {subMesh.ToString(CultureInfo.InvariantCulture)} Material");
                builder.AddEdge(new CompactEdgeRecord(
                    src,
                    dst,
                    labelId,
                    evidence,
                    CompactResolutionStatus.Resolved,
                    subMesh),
                    CoreQueryPartitionId);
            }
        }

        if (tables.Contains("AnimationClipTargets"))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT ClipAssetUniqueID, AvatarAssetUniqueID, MeshAssetUniqueID, AnimatorAssetUniqueID, RelationKind, MatchScore
                FROM AnimationClipTargets
                WHERE ProjectId = $project
                  AND ClipAssetUniqueID <> '';
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var clipUid = reader.GetString(0);
                var avatarUid = reader.GetString(1);
                var meshUid = reader.GetString(2);
                var animatorUid = reader.GetString(3);
                var relationKind = reader.GetString(4);
                var matchScore = reader.GetInt32(5);
                var confidence = (ushort)Math.Clamp(matchScore, 0, CompactEdgeRecord.DefaultConfidenceBasisPoints);
                var evidence = ClassifyClipTargetEvidence(relationKind);
                var src = GetOrAddNode(clipUid);

                if (!string.IsNullOrEmpty(avatarUid))
                {
                    var labelId = labelTable.GetOrAdd(FormatEdgeRelation("Target Avatar", relationKind, matchScore));
                    builder.AddEdge(new CompactEdgeRecord(
                        src,
                        GetOrAddNode(avatarUid),
                        labelId,
                        evidence,
                        CompactResolutionStatus.Resolved,
                        confidenceBasisPoints: confidence),
                        CoreQueryPartitionId);
                }

                if (!string.IsNullOrEmpty(meshUid))
                {
                    var labelId = labelTable.GetOrAdd(FormatEdgeRelation("Target Mesh", relationKind, matchScore));
                    builder.AddEdge(new CompactEdgeRecord(
                        src,
                        GetOrAddNode(meshUid),
                        labelId,
                        evidence,
                        CompactResolutionStatus.Resolved,
                        confidenceBasisPoints: confidence),
                        CoreQueryPartitionId);
                }

                if (!string.IsNullOrEmpty(animatorUid))
                {
                    var labelId = labelTable.GetOrAdd(FormatEdgeRelation("Target Animator", relationKind, matchScore));
                    builder.AddEdge(new CompactEdgeRecord(
                        src,
                        GetOrAddNode(animatorUid),
                        labelId,
                        evidence,
                        CompactResolutionStatus.Resolved,
                        confidenceBasisPoints: confidence),
                        CoreQueryPartitionId);
                }
            }
        }

        if (tables.Contains("MeshRenderers"))
        {
            var meshRendererLabel = labelTable.GetOrAdd("Mesh Renderer");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT RendererAssetUniqueID, GameObjectAssetUniqueID, MeshAssetUniqueID, RendererType
                FROM MeshRenderers
                WHERE ProjectId = $project
                  AND MeshAssetUniqueID <> '';
                """;
            cmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var rendererUid = reader.GetString(0);
                var goUid = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var meshUid = reader.GetString(2);
                var rendererType = reader.GetString(3);
                var meshNode = GetOrAddNode(meshUid);

                if (!string.IsNullOrEmpty(rendererUid))
                {
                    builder.AddEdge(new CompactEdgeRecord(
                        GetOrAddNode(rendererUid),
                        meshNode,
                        meshRendererLabel,
                        CompactEvidenceKind.SerializedPPtr,
                        CompactResolutionStatus.Resolved),
                        StructuralPartitionId);
                }

                if (!string.IsNullOrEmpty(goUid))
                {
                    var viaLabel = labelTable.GetOrAdd($"via {rendererType}");
                    builder.AddEdge(new CompactEdgeRecord(
                        GetOrAddNode(goUid),
                        meshNode,
                        viaLabel,
                        CompactEvidenceKind.SerializedPPtr,
                        CompactResolutionStatus.Resolved),
                        StructuralPartitionId);
                }
            }
        }

        AddCompositeGroupEdges(conn, tx, projectId, tables, "CompositeAssets", "CompositeAssetParts",
            "CompositeAssetUniqueID", "CompositeKind", "DisplayName", labelTable, GetOrAddNode, builder, ct);
        AddCompositeGroupEdges(conn, tx, projectId, tables, "ModelGroups", "ModelGroupMeshes",
            "GroupAssetUniqueID", "GroupKind", "GroupName", labelTable, GetOrAddNode, builder, ct);

        uniqueIdTable.TrimExcess();
        labelTable.TrimExcess();
        nodeTable.TrimExcess();
        var graph = builder.Build(nodeTable.Count);
        return new CompactGraphSnapshot(nodeTable, scopeTable, labelTable, uniqueIdTable, graph, SemanticSidecarFlag);
    }

    private static void AddCompositeGroupEdges(
        SqliteConnection conn,
        SqliteTransaction tx,
        long projectId,
        HashSet<string> tables,
        string headerTable,
        string partsTable,
        string keyColumn,
        string kindColumn,
        string nameColumn,
        CompactStringTable labelTable,
        Func<string, int> getOrAddNode,
        CompactDirectedGraphBuilder builder,
        CancellationToken ct)
    {
        if (!tables.Contains(headerTable))
        {
            return;
        }

        var isComposite = string.Equals(headerTable, "CompositeAssets", StringComparison.Ordinal);
        if (isComposite)
        {
            using var headerCmd = conn.CreateCommand();
            headerCmd.Transaction = tx;
            headerCmd.CommandText = $"""
                SELECT AnimatorAssetUniqueID, RootGameObjectAssetUniqueID, AvatarAssetUniqueID, {kindColumn}, {nameColumn}, Confidence
                FROM {headerTable}
                WHERE ProjectId = $project
                  AND AvatarAssetUniqueID <> '';
                """;
            headerCmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
            using var reader = headerCmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var animatorUid = reader.GetString(0);
                var rootGoUid = reader.GetString(1);
                var avatarUid = reader.GetString(2);
                var kind = reader.GetString(3);
                var displayName = reader.GetString(4);
                var confidence = ScaleConfidenceBasisPoints(reader.GetInt32(5));
                var evidence = string.Equals(kind, "Container", StringComparison.OrdinalIgnoreCase)
                    ? CompactEvidenceKind.ContainerBinding
                    : CompactEvidenceKind.SerializedPPtr;
                var avatarNode = getOrAddNode(avatarUid);

                if (!string.IsNullOrEmpty(animatorUid))
                {
                    var labelId = labelTable.GetOrAdd($"Animator ({displayName})");
                    builder.AddEdge(new CompactEdgeRecord(
                        getOrAddNode(animatorUid), avatarNode, labelId, evidence, CompactResolutionStatus.Resolved, confidenceBasisPoints: confidence),
                        StructuralPartitionId);
                }

                if (!string.IsNullOrEmpty(rootGoUid))
                {
                    var labelId = labelTable.GetOrAdd($"ModelGroup Root ({displayName})");
                    builder.AddEdge(new CompactEdgeRecord(
                        getOrAddNode(rootGoUid), avatarNode, labelId, evidence, CompactResolutionStatus.Resolved, confidenceBasisPoints: confidence),
                        StructuralPartitionId);
                }
            }
        }

        if (!tables.Contains(partsTable))
        {
            return;
        }

        using var partCmd = conn.CreateCommand();
        partCmd.Transaction = tx;
        partCmd.CommandText = $"""
            SELECT e.AvatarAssetUniqueID, e.AnimatorAssetUniqueID, e.RootGameObjectAssetUniqueID, p.MeshAssetUniqueID, e.{kindColumn}, e.{nameColumn}, p.Confidence
            FROM {headerTable} e
            INNER JOIN {partsTable} p
              ON p.ProjectId = e.ProjectId
             AND p.{keyColumn} = e.{keyColumn}
            WHERE e.ProjectId = $project
              AND p.MeshAssetUniqueID <> '';
            """;
        partCmd.Parameters.Add("$project", SqliteType.Integer).Value = projectId;
        using var partReader = partCmd.ExecuteReader();
        while (partReader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var avatarUid = partReader.GetString(0);
            var animatorUid = partReader.GetString(1);
            var rootGoUid = partReader.GetString(2);
            var meshUid = partReader.GetString(3);
            var kind = partReader.GetString(4);
            var displayName = partReader.GetString(5);
            var confidence = ScaleConfidenceBasisPoints(partReader.GetInt32(6));
            var evidence = string.Equals(kind, "Container", StringComparison.OrdinalIgnoreCase)
                ? CompactEvidenceKind.ContainerBinding
                : CompactEvidenceKind.SerializedPPtr;
            var labelId = labelTable.GetOrAdd($"ModelGroup Part ({displayName})");
            var meshNode = getOrAddNode(meshUid);

            if (!string.IsNullOrEmpty(avatarUid))
            {
                builder.AddEdge(new CompactEdgeRecord(
                    getOrAddNode(avatarUid), meshNode, labelId, evidence, CompactResolutionStatus.Resolved, confidenceBasisPoints: confidence),
                    StructuralPartitionId);
            }

            if (!string.IsNullOrEmpty(animatorUid))
            {
                builder.AddEdge(new CompactEdgeRecord(
                    getOrAddNode(animatorUid), meshNode, labelId, evidence, CompactResolutionStatus.Resolved, confidenceBasisPoints: confidence),
                    StructuralPartitionId);
            }

            if (!string.IsNullOrEmpty(rootGoUid))
            {
                builder.AddEdge(new CompactEdgeRecord(
                    getOrAddNode(rootGoUid), meshNode, labelId, evidence, CompactResolutionStatus.Resolved, confidenceBasisPoints: confidence),
                    StructuralPartitionId);
            }
        }
    }

    private static HashSet<string> ReadExistingTables(SqliteConnection conn, SqliteTransaction tx)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static CompactEvidenceKind ClassifyClipTargetEvidence(string relationKind)
    {
        if (string.Equals(relationKind, "AnimatorController", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relationKind, "AnimatorOverrideController", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relationKind, "LegacyAnimation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relationKind, "Animation", StringComparison.OrdinalIgnoreCase))
        {
            return CompactEvidenceKind.SerializedPPtr;
        }

        if (string.Equals(relationKind, "Container", StringComparison.OrdinalIgnoreCase))
        {
            return CompactEvidenceKind.ContainerBinding;
        }

        return CompactEvidenceKind.HeuristicMatch;
    }

    private static ushort ScaleConfidenceBasisPoints(int rawConfidence)
    {
        if (rawConfidence <= 0)
        {
            return 0;
        }

        if (rawConfidence >= 100)
        {
            return CompactEdgeRecord.DefaultConfidenceBasisPoints;
        }

        return (ushort)(rawConfidence * 100);
    }

    private static string FormatEdgeRelation(string edgeKind, string slotName, int slotIndex)
    {
        var hasSlot = !string.IsNullOrWhiteSpace(slotName);
        if (hasSlot && slotIndex >= 0)
        {
            return $"{edgeKind} ({slotName}[{slotIndex.ToString(CultureInfo.InvariantCulture)}])";
        }

        if (hasSlot)
        {
            return string.Equals(edgeKind, slotName, StringComparison.OrdinalIgnoreCase)
                ? edgeKind
                : $"{edgeKind} ({slotName})";
        }

        if (slotIndex >= 0)
        {
            return $"{edgeKind} [{slotIndex.ToString(CultureInfo.InvariantCulture)}]";
        }

        return string.IsNullOrWhiteSpace(edgeKind) ? "Reference" : edgeKind;
    }
}
