#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal readonly record struct SceneSortingLayerEntry(
    uint UniqueId,
    string Name,
    int Order,
    bool Locked);

/// <summary>
/// Maps Unity TagManager sorting layer IDs and legacy layer indices to deterministic draw order indices.
/// </summary>
internal sealed class SceneSortingLayerRegistry
{
    public static SceneSortingLayerRegistry Empty { get; } = new(
        [new SceneSortingLayerEntry(0u, "Default", 0, Locked: false)],
        defaultLayerOrder: 0);

    private readonly SceneSortingLayerEntry[] _entries;
    private readonly Dictionary<uint, SceneSortingLayerEntry> _byId;
    private readonly Dictionary<string, SceneSortingLayerEntry> _byName;

    public IReadOnlyList<SceneSortingLayerEntry> Entries => _entries;
    public int Count => _entries.Length;
    public int DefaultLayerOrder { get; }

    private SceneSortingLayerRegistry(SceneSortingLayerEntry[] entries, int defaultLayerOrder)
    {
        _entries = entries;
        DefaultLayerOrder = defaultLayerOrder;
        _byId = new Dictionary<uint, SceneSortingLayerEntry>(entries.Length);
        _byName = new Dictionary<string, SceneSortingLayerEntry>(entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            _byId.TryAdd(entry.UniqueId, entry);
            if (!string.IsNullOrEmpty(entry.Name))
            {
                _byName.TryAdd(entry.Name, entry);
            }
        }
    }

    public static SceneSortingLayerRegistry FromEntries(IReadOnlyList<SceneSortingLayerEntry> entries)
    {
        if (entries == null || entries.Count == 0)
        {
            return Empty;
        }

        var normalized = new SceneSortingLayerEntry[entries.Count];
        int defaultOrder = 0;
        bool foundDefault = false;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            normalized[i] = new SceneSortingLayerEntry(entry.UniqueId, entry.Name ?? string.Empty, i, entry.Locked);
            if (!foundDefault && entry.UniqueId == 0u)
            {
                defaultOrder = i;
                foundDefault = true;
            }
        }

        return new SceneSortingLayerRegistry(normalized, defaultOrder);
    }

    public int ResolveOrderById(uint sortingLayerId) =>
        _byId.TryGetValue(sortingLayerId, out var entry) ? entry.Order : DefaultLayerOrder;

    public int ResolveOrderByIndex(int sortingLayerIndex) =>
        (uint)sortingLayerIndex < (uint)_entries.Length ? _entries[sortingLayerIndex].Order : DefaultLayerOrder;

    public int ResolveLayerOrder(uint sortingLayerId, int legacySortingLayerIndex = 0)
    {
        if (sortingLayerId != 0u)
        {
            if (_byId.TryGetValue(sortingLayerId, out var entry))
            {
                return entry.Order;
            }
            return legacySortingLayerIndex != 0 && (uint)legacySortingLayerIndex < (uint)_entries.Length
                ? _entries[legacySortingLayerIndex].Order
                : DefaultLayerOrder;
        }

        if (legacySortingLayerIndex != 0 && (uint)legacySortingLayerIndex < (uint)_entries.Length)
        {
            return _entries[legacySortingLayerIndex].Order;
        }

        return DefaultLayerOrder;
    }

    public bool TryGetLayer(uint sortingLayerId, out SceneSortingLayerEntry entry) =>
        _byId.TryGetValue(sortingLayerId, out entry);

    public bool TryGetLayerByName(string name, out SceneSortingLayerEntry entry)
    {
        if (string.IsNullOrEmpty(name))
        {
            entry = default;
            return false;
        }
        return _byName.TryGetValue(name, out entry);
    }

    public static SceneSortingLayerRegistry LoadFromSerializedFiles(IEnumerable<SerializedFile> files)
    {
        if (files == null)
        {
            return Empty;
        }

        SceneSortingLayerRegistry? fallback = null;
        foreach (var file in files)
        {
            if (file?.m_Objects == null || file.reader == null)
            {
                continue;
            }

            var objects = file.m_Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                var info = objects[i];
                if (info == null || info.classID != (int)ClassIDType.TagManager)
                {
                    continue;
                }

                try
                {
                    using var clone = file.reader.Clone();
                    var reader = new ObjectReader(clone, file, info);
                    if (TryParse(reader, out var parsed))
                    {
                        bool hasCustomLayer = parsed.Count > 1
                            || (parsed.Count == 1
                                && (parsed.Entries[0].UniqueId != 0u
                                    || !string.Equals(parsed.Entries[0].Name, "Default", StringComparison.OrdinalIgnoreCase)));
                        if (hasCustomLayer)
                        {
                            return parsed;
                        }
                        fallback ??= parsed;
                    }
                }
                catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException)
                {
                }
            }
        }

        return fallback ?? Empty;
    }

    public static SceneSortingLayerRegistry Parse(SerializedFile file, ObjectInfo info)
    {
        if (file?.reader == null || info == null)
        {
            return Empty;
        }

        using var clone = file.reader.Clone();
        var reader = new ObjectReader(clone, file, info);
        return TryParse(reader, out var registry) ? registry : Empty;
    }

    public static bool TryParse(ObjectReader reader, out SceneSortingLayerRegistry registry)
    {
        registry = Empty;
        if (reader == null)
        {
            return false;
        }

        if (reader.serializedType?.m_Type != null && TryParseTypeTree(reader, out registry))
        {
            return true;
        }

        return TryParseBinary(reader, out registry);
    }

    private static bool TryParseTypeTree(ObjectReader reader, out SceneSortingLayerRegistry registry)
    {
        registry = Empty;
        try
        {
            reader.Reset();
            var dict = TypeTreeHelper.ReadType(reader.serializedType!.m_Type!, reader);
            if (dict == null || !dict.Contains("m_SortingLayers") || dict["m_SortingLayers"] is not IList rawLayers)
            {
                return false;
            }

            if (rawLayers.Count == 0)
            {
                return true;
            }

            var entries = new List<SceneSortingLayerEntry>(rawLayers.Count);
            for (int i = 0; i < rawLayers.Count; i++)
            {
                if (rawLayers[i] is not IDictionary item)
                {
                    continue;
                }

                string name = item.Contains("name") ? item["name"] as string ?? string.Empty : string.Empty;
                uint uniqueId = 0u;
                if (item.Contains("uniqueID") && TryConvertToUInt32(item["uniqueID"], out uint parsedUnique))
                {
                    uniqueId = parsedUnique;
                }
                else if (item.Contains("userID") && TryConvertToUInt32(item["userID"], out uint parsedUser))
                {
                    uniqueId = parsedUser;
                }

                bool locked = item.Contains("locked") && item["locked"] switch
                {
                    bool b => b,
                    byte bt => bt != 0,
                    sbyte sb => sb != 0,
                    int n => n != 0,
                    uint u => u != 0u,
                    _ => false
                };

                entries.Add(new SceneSortingLayerEntry(uniqueId, name, entries.Count, locked));
            }

            if (entries.Count == 0)
            {
                return false;
            }

            registry = FromEntries(entries);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or InvalidCastException)
        {
            return false;
        }
    }

    private static bool TryParseBinary(ObjectReader reader, out SceneSortingLayerRegistry registry)
    {
        registry = Empty;
        try
        {
            reader.Reset();
            if (reader.platform == BuildTarget.NoTarget)
            {
                if (reader.RemainingBytes < 4)
                {
                    return false;
                }
                _ = reader.ReadUInt32();
            }

            // Skip tags array.
            if (!TrySkipStringArray(reader))
            {
                return false;
            }

            int major = reader.version.Length > 0 ? reader.version[0] : 0;
            int minor = reader.version.Length > 1 ? reader.version[1] : 0;

            if (major >= 5)
            {
                if (!TrySkipStringArray(reader))
                {
                    return false;
                }
            }
            else
            {
                // Unity 4.x serializes 32 fixed layer name fields before m_SortingLayers.
                for (int i = 0; i < 32; i++)
                {
                    if (!TrySkipAlignedString(reader))
                    {
                        return false;
                    }
                }

                if (major < 4 || (major == 4 && minor < 3))
                {
                    return true;
                }
            }

            if (reader.RemainingBytes < 4)
            {
                return false;
            }

            int count = reader.ReadInt32();
            if (count < 0 || (long)count * 8L > reader.RemainingBytes)
            {
                return false;
            }

            if (count == 0)
            {
                return true;
            }

            var entries = new SceneSortingLayerEntry[count];
            for (int i = 0; i < count; i++)
            {
                if (!TryReadAlignedString(reader, out string name))
                {
                    return false;
                }

                uint uniqueId;
                if (major < 5)
                {
                    if (reader.RemainingBytes < 8)
                    {
                        return false;
                    }
                    _ = reader.ReadUInt32(); // legacy userID
                    uniqueId = reader.ReadUInt32();
                }
                else
                {
                    if (reader.RemainingBytes < 4)
                    {
                        return false;
                    }
                    uniqueId = reader.ReadUInt32();
                }

                bool locked = false;
                if (reader.RemainingBytes >= 1)
                {
                    locked = reader.ReadBoolean();
                    reader.AlignStream(4);
                }

                entries[i] = new SceneSortingLayerEntry(uniqueId, name, i, locked);
            }

            registry = FromEntries(entries);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException)
        {
            return false;
        }
    }

    private static bool TrySkipStringArray(ObjectReader reader)
    {
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int count = reader.ReadInt32();
        if (count < 0 || (long)count * 4L > reader.RemainingBytes)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (!TrySkipAlignedString(reader))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TrySkipAlignedString(ObjectReader reader)
    {
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int length = reader.ReadInt32();
        if (length < 0 || length > reader.RemainingBytes)
        {
            return false;
        }

        long padded = ((long)length + 3L) & ~3L;
        if (padded > reader.RemainingBytes)
        {
            if (reader.BaseStream.CanSeek)
            {
                reader.Position += length;
                reader.AlignStream(4);
                return true;
            }
            return false;
        }

        reader.Position += padded;
        return true;
    }

    private static bool TryReadAlignedString(ObjectReader reader, out string value)
    {
        value = string.Empty;
        if (reader.RemainingBytes < 4)
        {
            return false;
        }

        int length = reader.ReadInt32();
        if (length < 0 || length > reader.RemainingBytes)
        {
            return false;
        }

        if (length > 0)
        {
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
            {
                return false;
            }
            value = Encoding.UTF8.GetString(bytes);
        }

        reader.AlignStream(4);
        return true;
    }

    private static bool TryConvertToUInt32(object? raw, out uint value)
    {
        switch (raw)
        {
            case uint u:
                value = u;
                return true;
            case int i:
                value = unchecked((uint)i);
                return true;
            case long l:
                value = unchecked((uint)l);
                return true;
            case ulong ul:
                value = unchecked((uint)ul);
                return true;
            case short s:
                value = unchecked((uint)s);
                return true;
            case ushort us:
                value = us;
                return true;
            default:
                value = 0u;
                return false;
        }
    }
}
