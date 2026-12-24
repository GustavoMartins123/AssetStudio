#nullable enable

using System;
using System.Collections.Generic;

namespace AssetStudio.Indexing.Graph;

public sealed class CompactStringTable
{
    private readonly StringComparer _comparer;
    private readonly Dictionary<string, int> _stringToId;
    private readonly List<string> _idToString;

    public CompactStringTable(StringComparer? comparer = null, int initialCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);

        _comparer = comparer ?? StringComparer.Ordinal;
        _stringToId = new Dictionary<string, int>(initialCapacity, _comparer);
        _idToString = new List<string>(initialCapacity);
    }

    public StringComparer Comparer => _comparer;

    public int Count => _idToString.Count;

    public int GetOrAdd(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (_stringToId.TryGetValue(value, out int existingId))
        {
            return existingId;
        }

        int id = _idToString.Count;
        _stringToId.Add(value, id);
        _idToString.Add(value);
        return id;
    }

    public bool TryGetId(string value, out int id)
    {
        ArgumentNullException.ThrowIfNull(value);
        return _stringToId.TryGetValue(value, out id);
    }

    public string GetString(int id)
    {
        if ((uint)id >= (uint)_idToString.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, "String ID is outside the table bounds.");
        }

        return _idToString[id];
    }

    public string[] CopyToArray() => _idToString.Count == 0 ? Array.Empty<string>() : _idToString.ToArray();

    public void TrimExcess()
    {
        _stringToId.TrimExcess();
        _idToString.TrimExcess();
    }

    public static CompactStringTable FromArray(string[] values, StringComparer? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(values);

        CompactStringTable table = new(comparer, values.Length);
        for (int i = 0; i < values.Length; i++)
        {
            string? value = values[i];
            if (value is null)
            {
                throw new ArgumentException($"String entry at index {i} is null.", nameof(values));
            }

            if (!table._stringToId.TryAdd(value, i))
            {
                throw new ArgumentException($"Duplicate string entry '{value}' at index {i}.", nameof(values));
            }

            table._idToString.Add(value);
        }

        return table;
    }
}
