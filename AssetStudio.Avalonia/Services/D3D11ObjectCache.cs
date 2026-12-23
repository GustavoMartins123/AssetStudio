#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Device-local logical references to immutable shader and input-layout objects.
/// Each distinct creation owns one tracked COM reference. A driver can return the
/// same COM identity for distinct keys, so a key cannot be recovered from a pointer.
/// </summary>
internal sealed class D3D11ObjectCache<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, nint> _byKey = new();
    private readonly Dictionary<nint, Entry> _byPointer = new();
    private long _totalTrackedBytes;

    private struct Entry(TKey key, long byteSize)
    {
        internal TKey Key = key;
        internal long ByteSize = byteSize;
        internal int References = 1;
        internal List<TKey>? Aliases;
    }

    internal int Count => _byKey.Count;
    internal long TotalTrackedBytes => _totalTrackedBytes;

    internal bool TryAcquire(TKey key, out nint pointer)
    {
        if (!_byKey.TryGetValue(key, out pointer))
            return false;
        var entry = _byPointer[pointer];
        entry.References++;
        _byPointer[pointer] = entry;
        return true;
    }

    // A redundant COM creation must be released by the caller. Do not install
    // a second reverse mapping for an identity the device has already interned.
    internal bool Register(TKey key, nint pointer, long byteSize = 0)
    {
        long clampedSize = Math.Max(0L, byteSize);
        if (_byPointer.TryGetValue(pointer, out var entry))
        {
            // This rare path keeps all equivalent keys hot without acquiring a
            // second physical reference to the same driver object.
            var aliases = entry.Aliases ??= new List<TKey>(1);
            aliases.Add(key);
            try
            {
                _byKey.Add(key, pointer);
            }
            catch
            {
                aliases.RemoveAt(aliases.Count - 1);
                throw;
            }
            entry.References++;
            _byPointer[pointer] = entry;
            return false;
        }
        _byKey.Add(key, pointer);
        try
        {
            _byPointer.Add(pointer, new Entry(key, clampedSize));
        }
        catch
        {
            _byKey.Remove(key);
            throw;
        }
        _totalTrackedBytes += clampedSize;
        return true;
    }

    internal bool IsLastReference(nint pointer) =>
        pointer != 0 && _byPointer.TryGetValue(pointer, out var entry) && entry.References == 1;

    internal bool Release(nint pointer) => Release(pointer, out _);

    internal bool Release(nint pointer, out long releasedBytes)
    {
        releasedBytes = 0;
        if (pointer == 0 || !_byPointer.TryGetValue(pointer, out var entry))
            return false;
        if (--entry.References != 0)
        {
            _byPointer[pointer] = entry;
            return false;
        }
        releasedBytes = entry.ByteSize;
        _totalTrackedBytes = Math.Max(0L, _totalTrackedBytes - releasedBytes);
        _byKey.Remove(entry.Key);
        if (entry.Aliases != null)
            foreach (var alias in entry.Aliases)
                _byKey.Remove(alias);
        _byPointer.Remove(pointer);
        return true;
    }

    internal void Clear()
    {
        _byKey.Clear();
        _byPointer.Clear();
        _totalTrackedBytes = 0;
    }
}
