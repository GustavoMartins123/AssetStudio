#nullable enable
using System;
using System.Collections.Generic;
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
    private readonly object _gate = new();
    private bool _disposed;
    private bool _reading;
    private readonly Dictionary<ClassIDType, int> _typeCounts = new();
    private readonly int[] _totals = new int[2];

    internal AssetReferenceBrowser(string connectionString)
    {
        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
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
            _connection.CreateFunction("ref_type", (int type) => AssetItem.GetCachedTypeString((ClassIDType)type), isDeterministic: true);
            _connection.CreateFunction("ref_contains", (string text, string needle) =>
                text.Contains(needle, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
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
                var types = new List<string>();
                if (matchesType != null)
                {
                    foreach (var type in _typeCounts.Keys)
                        if (matchesType(type))
                            types.Add(((int)type).ToString(CultureInfo.InvariantCulture));
                }

                string predicate = matchesType == null ? "" :
                    types.Count == 0 ? " AND 0" : $" AND Kind IN ({string.Join(",", types)})";
                string search = filter?.Trim() ?? string.Empty;
                if (search.Length != 0)
                {
                    predicate += """
                         AND (ref_contains(Name, $filter) OR ref_contains(ref_type(Kind), $filter)
                           OR ref_contains(Relation, $filter) OR ref_contains(FileName, $filter)
                           OR ref_contains(CAST(PathId AS TEXT), $filter))
                        """;
                }
                return new AssetReferencePages(
                    ReadDirection(AssetReferenceDirection.ReferencedBy, incomingOffset, predicate, search, token),
                    ReadDirection(AssetReferenceDirection.References, outgoingOffset, predicate, search, token),
                    _typeCounts);
            }
            finally
            {
                lock (_gate)
                {
                    _reading = false;
                    if (_disposed) _connection.Dispose();
                }
            }
        }
    }

    private AssetReferencePage ReadDirection(AssetReferenceDirection direction, int offset,
        string predicate, string search, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var cmd = _connection.CreateCommand();
        cmd.Parameters.AddWithValue("$dir", (int)direction);
        if (search.Length > 0) cmd.Parameters.AddWithValue("$filter", search);
        var total = _totals[(int)direction];
        var count = total;
        string from = " FROM temp.Neighbors WHERE Direction = $dir" + predicate;
        if (predicate.Length > 0)
        {
            cmd.CommandText = "SELECT COUNT(*)" + from;
            count = checked((int)(long)cmd.ExecuteScalar()!);
        }
        token.ThrowIfCancellationRequested();
        if (offset > 0 && offset >= count)
            throw new ArgumentOutOfRangeException(nameof(offset), "Reference page is outside the filtered result.");
        cmd.CommandText = "SELECT Id, Name, Kind, PathId, FileName, Relation" + from +
            " ORDER BY Id COLLATE BINARY LIMIT $size OFFSET $offset";
        cmd.Parameters.AddWithValue("$size", PageSize);
        cmd.Parameters.AddWithValue("$offset", offset);
        using var reader = cmd.ExecuteReader();
        var items = new List<AssetReferenceItem>(PageSize);
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var type = (ClassIDType)reader.GetInt32(2);
            items.Add(new AssetReferenceItem
            {
                Direction = direction, AssetUniqueId = reader.GetString(0), Name = reader.GetString(1),
                AssetType = type, TypeName = AssetItem.GetCachedTypeString(type), PathId = reader.GetInt64(3),
                SerializedFileName = reader.GetString(4), Relation = reader.GetString(5)
            });
        }
        return new AssetReferencePage(items, offset, count, total);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_reading) _connection.Dispose();
        }
    }
}
