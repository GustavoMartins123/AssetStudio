#nullable enable
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing;

public sealed record AssetReferencePage(
    IReadOnlyList<AssetReferenceItem> Items, int Offset, int MatchCount, int TotalCount)
{
    public bool HasPrevious => Offset > 0;
    public bool HasNext => Offset + Items.Count < MatchCount;
}

public sealed record AssetReferencePages(
    AssetReferencePage Incoming,
    AssetReferencePage Outgoing,
    IReadOnlyDictionary<ClassIDType, int> TypeCounts);

/// <summary>
/// A single asset's adjacency lists. SQLite owns the working set on disk. A selection
/// has its own connection, so pages remain consistent even if the project is reindexed.
/// </summary>
public sealed class AssetReferenceBrowser : IDisposable
{
    public const int PageSize = 100;
    private readonly SqliteConnection _connection;
    private SQLiteProjectIndexCache.PooledReadConnectionLease _readLease;
    private bool _hasReadLease;
    private readonly object _gate = new();
    private bool _disposed;
    private bool _reading;
    private readonly Dictionary<ClassIDType, int> _typeCounts = new();
    private readonly int[] _totals = new int[2];
    private const int MaxCachedFilterCursors = 32;
    private readonly Dictionary<FilterKey, (LinkedListNode<FilterKey> Node, DirectionCursorState[] States)> _filterStates = new(FilterKeyComparer.Instance);
    private readonly LinkedList<FilterKey> _filterOrder = new();

    private readonly record struct FilterKey(string Search, string TypeKey);

    private sealed class FilterKeyComparer : IEqualityComparer<FilterKey>
    {
        public static readonly FilterKeyComparer Instance = new();

        public bool Equals(FilterKey x, FilterKey y)
        {
            return StringComparer.Ordinal.Equals(x.TypeKey, y.TypeKey)
                && StringComparer.OrdinalIgnoreCase.Equals(x.Search, y.Search);
        }

        public int GetHashCode(FilterKey obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Search),
                StringComparer.Ordinal.GetHashCode(obj.TypeKey));
        }
    }

    private sealed class DirectionCursorState
    {
        public int MatchCount = -1;
        public int LastOffset = -1;
        public int LastItemCount;
        public string? LastFirstId;
        public string? LastLastId;
    }

    internal AssetReferenceBrowser(string connectionString)
    {
        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            InitializeTempWorkingSet(_connection, isPooledReadConnection: false);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    internal AssetReferenceBrowser(SQLiteProjectIndexCache.PooledReadConnectionLease readLease)
    {
        _readLease = readLease;
        _hasReadLease = true;
        _connection = _readLease.Connection;
        try
        {
            InitializeTempWorkingSet(_connection, isPooledReadConnection: true);
        }
        catch
        {
            _readLease.MarkUnhealthy();
            _hasReadLease = false;
            _readLease.Dispose();
            throw;
        }
    }

    private static void InitializeTempWorkingSet(SqliteConnection connection, bool isPooledReadConnection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = isPooledReadConnection
            ? """
                PRAGMA query_only = OFF;
                PRAGMA temp_store = FILE;
                PRAGMA temp.cache_size = -2048;
                DROP TABLE IF EXISTS temp.Links;
                DROP TABLE IF EXISTS temp.Neighbors;
                CREATE TEMP TABLE Links (
                    Direction INTEGER NOT NULL, Id TEXT NOT NULL, Relation TEXT NOT NULL,
                    PRIMARY KEY (Direction, Id, Relation)
                ) WITHOUT ROWID;
                CREATE TEMP TABLE Neighbors (
                    Direction INTEGER NOT NULL, Id TEXT NOT NULL, Name TEXT NOT NULL,
                    Kind INTEGER NOT NULL, PathId INTEGER NOT NULL, FileName TEXT NOT NULL,
                    Relation TEXT NOT NULL, PRIMARY KEY (Direction, Id)
                ) WITHOUT ROWID;
                """
            : """
                PRAGMA temp_store = FILE;
                PRAGMA temp.cache_size = -2048;
                CREATE TEMP TABLE Links (
                    Direction INTEGER NOT NULL, Id TEXT NOT NULL, Relation TEXT NOT NULL,
                    PRIMARY KEY (Direction, Id, Relation)
                ) WITHOUT ROWID;
                CREATE TEMP TABLE Neighbors (
                    Direction INTEGER NOT NULL, Id TEXT NOT NULL, Name TEXT NOT NULL,
                    Kind INTEGER NOT NULL, PathId INTEGER NOT NULL, FileName TEXT NOT NULL,
                    Relation TEXT NOT NULL, PRIMARY KEY (Direction, Id)
                ) WITHOUT ROWID;
                """;
        cmd.ExecuteNonQuery();
        connection.CreateFunction("ref_type", static (int type) => AssetItem.GetCachedTypeString((ClassIDType)type), isDeterministic: true);
        connection.CreateFunction("ref_contains", static (string text, string needle) =>
            text.Contains(needle, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
    }

    internal SqliteConnection Connection => _connection;

    /// <summary>Unindexed files are ingested one relation at a time, without a project-sized list.</summary>
    public static AssetReferenceBrowser FromLoadedAssets(
        Action<Action<AssetReferenceItem>> visit, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(visit);
        var browser = new AssetReferenceBrowser("Data Source=:memory:;Pooling=False");
        try
        {
            using var tx = browser.Connection.BeginTransaction();
            using var cmd = browser.Connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO temp.Links VALUES ($dir,$id,$relation);
                INSERT OR IGNORE INTO temp.Neighbors VALUES ($dir,$id,$name,$kind,$path,$file,'');
                """;
            var dir = cmd.Parameters.Add("$dir", SqliteType.Integer);
            var id = cmd.Parameters.Add("$id", SqliteType.Text);
            var rel = cmd.Parameters.Add("$relation", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var kind = cmd.Parameters.Add("$kind", SqliteType.Integer);
            var path = cmd.Parameters.Add("$path", SqliteType.Integer);
            var file = cmd.Parameters.Add("$file", SqliteType.Text);
            cmd.Prepare();
            visit(item =>
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(item.AssetUniqueId))
                    throw new InvalidOperationException("Cannot index a reference without its asset ID.");
                dir.Value = (int)item.Direction;
                id.Value = item.AssetUniqueId;
                rel.Value = item.Relation;
                name.Value = item.Name;
                kind.Value = (int)item.AssetType;
                path.Value = item.PathId;
                file.Value = item.SerializedFileName;
                cmd.ExecuteNonQuery();
            });
            using var merge = browser.Connection.CreateCommand();
            merge.Transaction = tx;
            merge.CommandText = """
                UPDATE temp.Neighbors AS n SET Relation = (
                    SELECT group_concat(Relation, ', ') FROM temp.Links
                    WHERE Direction = n.Direction AND Id = n.Id);
                """;
            merge.ExecuteNonQuery();
            browser.Finish(tx, token);
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    internal void Finish(SqliteTransaction tx, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DROP TABLE temp.Links;";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT Direction, Kind, COUNT(*) FROM temp.Neighbors GROUP BY Direction, Kind;";
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var type = (ClassIDType)reader.GetInt32(1);
                int count = reader.GetInt32(2);
                _totals[reader.GetInt32(0)] += count;
                _typeCounts[type] = _typeCounts.GetValueOrDefault(type) + count;
            }
        }
        tx.Commit();
        if (_hasReadLease)
        {
            cmd.Transaction = null;
            cmd.CommandText = "PRAGMA query_only = ON;";
            cmd.ExecuteNonQuery();
        }
    }

    public AssetReferencePages ReadPages(int incomingOffset = 0, int outgoingOffset = 0,
        string? filter = null, Func<ClassIDType, bool>? matchesType = null, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(incomingOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(outgoingOffset);
        token.ThrowIfCancellationRequested();
        // Serialize overlapping searches. Dispose never waits on the UI thread.
        lock (_connection)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _reading = true;
            }
            try
            {
                token.ThrowIfCancellationRequested();
                string typeKey;
                string predicate;
                bool impossibleTypeFilter = false;
                if (matchesType == null)
                {
                    typeKey = "*";
                    predicate = string.Empty;
                }
                else
                {
                    var typeIds = new List<int>();
                    foreach (var type in _typeCounts.Keys)
                    {
                        if (matchesType(type))
                        {
                            typeIds.Add((int)type);
                        }
                    }

                    if (typeIds.Count == 0)
                    {
                        typeKey = "!";
                        predicate = " AND 0";
                        impossibleTypeFilter = true;
                    }
                    else
                    {
                        typeIds.Sort();
                        var formatted = new string[typeIds.Count];
                        for (int i = 0; i < typeIds.Count; i++)
                        {
                            formatted[i] = typeIds[i].ToString(CultureInfo.InvariantCulture);
                        }

                        var joined = string.Join(",", formatted);
                        typeKey = joined;
                        predicate = $" AND Kind IN ({joined})";
                    }
                }

                string search = filter?.Trim() ?? string.Empty;
                if (!impossibleTypeFilter && search.Length != 0)
                {
                    predicate += """
                         AND (ref_contains(Name, $filter) OR ref_contains(ref_type(Kind), $filter)
                           OR ref_contains(Relation, $filter) OR ref_contains(FileName, $filter)
                           OR ref_contains(CAST(PathId AS TEXT), $filter))
                        """;
                }

                var key = new FilterKey(search, typeKey);
                DirectionCursorState[] states;
                if (_filterStates.TryGetValue(key, out var cached))
                {
                    if (!ReferenceEquals(cached.Node, _filterOrder.First))
                    {
                        _filterOrder.Remove(cached.Node);
                        _filterOrder.AddFirst(cached.Node);
                    }

                    states = cached.States;
                }
                else
                {
                    EvictStaleFilterStates();
                    states = new[] { new DirectionCursorState(), new DirectionCursorState() };
                    var node = _filterOrder.AddFirst(key);
                    _filterStates[key] = (node, states);
                }

                return new AssetReferencePages(
                    ReadDirection(AssetReferenceDirection.ReferencedBy, incomingOffset, predicate, search, impossibleTypeFilter, states[0], token),
                    ReadDirection(AssetReferenceDirection.References, outgoingOffset, predicate, search, impossibleTypeFilter, states[1], token),
                    _typeCounts);
            }
            finally
            {
                lock (_gate)
                {
                    _reading = false;
                    if (_disposed) ReleaseConnection();
                }
            }
        }
    }

    private AssetReferencePage ReadDirection(
        AssetReferenceDirection direction,
        int offset,
        string predicate,
        string search,
        bool impossibleTypeFilter,
        DirectionCursorState state,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dirIndex = (int)direction;
        var total = _totals[dirIndex];

        if (impossibleTypeFilter)
        {
            state.MatchCount = 0;
            if (offset > 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), "Reference page is outside the filtered result.");
            }

            return new AssetReferencePage(Array.Empty<AssetReferenceItem>(), offset, 0, total);
        }

        using var cmd = _connection.CreateCommand();
        cmd.Parameters.Add("$dir", SqliteType.Integer).Value = dirIndex;
        if (search.Length > 0)
        {
            cmd.Parameters.Add("$filter", SqliteType.Text).Value = search;
        }

        string from = " FROM temp.Neighbors WHERE Direction = $dir" + predicate;
        int count = state.MatchCount;
        if (count < 0)
        {
            if (predicate.Length == 0)
            {
                count = total;
            }
            else
            {
                cmd.CommandText = "SELECT COUNT(*)" + from;
                count = checked((int)(long)cmd.ExecuteScalar()!);
            }

            state.MatchCount = count;
        }

        token.ThrowIfCancellationRequested();
        if (offset > 0 && offset >= count)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Reference page is outside the filtered result.");
        }

        if (count == 0)
        {
            return new AssetReferencePage(Array.Empty<AssetReferenceItem>(), offset, 0, total);
        }

        cmd.Parameters.Add("$size", SqliteType.Integer).Value = PageSize;
        bool reverseOrder = false;

        if (offset == 0)
        {
            cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
                " ORDER BY Id COLLATE BINARY ASC LIMIT $size";
        }
        else if (state.LastOffset >= 0
                 && state.LastItemCount == PageSize
                 && state.LastLastId != null
                 && offset == state.LastOffset + PageSize)
        {
            cmd.Parameters.Add("$cursorId", SqliteType.Text).Value = state.LastLastId;
            cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
                " AND Id > $cursorId ORDER BY Id COLLATE BINARY ASC LIMIT $size";
        }
        else if (state.LastOffset >= PageSize
                 && state.LastFirstId != null
                 && offset == state.LastOffset - PageSize)
        {
            reverseOrder = true;
            cmd.Parameters.Add("$cursorId", SqliteType.Text).Value = state.LastFirstId;
            cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
                " AND Id < $cursorId ORDER BY Id COLLATE BINARY DESC LIMIT $size";
        }
        else if (state.LastOffset == offset
                 && state.LastFirstId != null
                 && state.LastItemCount > 0)
        {
            cmd.Parameters.Add("$cursorId", SqliteType.Text).Value = state.LastFirstId;
            cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
                " AND Id >= $cursorId ORDER BY Id COLLATE BINARY ASC LIMIT $size";
        }
        else
        {
            cmd.Parameters.Add("$offset", SqliteType.Integer).Value = offset;
            cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
                " ORDER BY Id COLLATE BINARY ASC LIMIT $size OFFSET $offset";
        }

        using var reader = cmd.ExecuteReader();
        var items = new List<AssetReferenceItem>(PageSize);
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var type = (ClassIDType)reader.GetInt32(2);
            items.Add(new AssetReferenceItem
            {
                Direction = direction,
                AssetUniqueId = reader.GetString(0),
                Name = reader.GetString(1),
                AssetType = type,
                TypeName = AssetItem.GetCachedTypeString(type),
                PathId = reader.GetInt64(3),
                SerializedFileName = reader.GetString(4),
                Relation = reader.GetString(5)
            });
        }

        if (reverseOrder)
        {
            items.Reverse();
        }

        state.LastOffset = offset;
        state.LastItemCount = items.Count;
        if (items.Count > 0)
        {
            state.LastFirstId = items[0].AssetUniqueId;
            state.LastLastId = items[items.Count - 1].AssetUniqueId;
        }
        else
        {
            state.LastFirstId = null;
            state.LastLastId = null;
        }

        return new AssetReferencePage(items, offset, count, total);
    }

    private void EvictStaleFilterStates()
    {
        // Keep the most recently used filter cursors hot; evicted entries recompute seamlessly on demand.
        while (_filterStates.Count >= MaxCachedFilterCursors && _filterOrder.Last is { } oldest)
        {
            var victim = oldest;
            for (var cursor = _filterOrder.Last; cursor != null; cursor = cursor.Previous)
            {
                var candidate = _filterStates[cursor.Value].States;
                if (candidate[0].LastOffset <= 0 && candidate[1].LastOffset <= 0)
                {
                    victim = cursor;
                    break;
                }
            }

            _filterOrder.Remove(victim);
            _filterStates.Remove(victim.Value);
        }
    }

    private void ReleaseConnection()
    {
        _filterStates.Clear();
        _filterOrder.Clear();
        if (_hasReadLease)
        {
            _hasReadLease = false;
            try
            {
                if (_connection.State != ConnectionState.Open)
                {
                    _readLease.MarkUnhealthy();
                }
                else
                {
                    using var cleanupCmd = _connection.CreateCommand();
                    cleanupCmd.CommandText = $"""
                        PRAGMA query_only = OFF;
                        DROP TABLE IF EXISTS temp.Links;
                        DROP TABLE IF EXISTS temp.Neighbors;
                        PRAGMA temp_store = MEMORY;
                        PRAGMA temp.cache_size = {SQLiteProjectIndexCache.ConnectionCacheSizeKiB.ToString(CultureInfo.InvariantCulture)};
                        PRAGMA query_only = ON;
                        """;
                    cleanupCmd.ExecuteNonQuery();
                }
            }
            catch
            {
                _readLease.MarkUnhealthy();
            }
            finally
            {
                _readLease.Dispose();
            }

            return;
        }

        _connection.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_reading) ReleaseConnection();
        }
    }
}
