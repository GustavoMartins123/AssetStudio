using System;

namespace AssetStudio.Avalonia.Services;

/// <summary>Device-local dense resource handles with generation checks on slot reuse.</summary>
internal sealed class D3D11SlotTable<T>
{
    private const int SlotBits = 20;
    private const int SlotMask = (1 << SlotBits) - 1;
    private const int MaxGeneration = 0x7FF; // 11 bits -> positive signed int handle IDs

    private struct Entry
    {
        public T Value;
        public int Generation;
        public bool Occupied;
    }

    private Entry[] _entries;
    private int _highWater = 1; // slot 0 is reserved for invalid handle (Id == 0)
    private int[] _freeSlots;
    private int _freeCount;

    public D3D11SlotTable(int initialCapacity)
    {
        _entries = new Entry[Math.Max(4, initialCapacity + 1)];
        _freeSlots = new int[Math.Max(4, initialCapacity / 2)];
    }

    public int Add(T value)
    {
        int slot;
        if (_freeCount > 0)
        {
            slot = _freeSlots[--_freeCount];
        }
        else
        {
            slot = _highWater;
            if (slot > SlotMask)
            {
                throw new InvalidOperationException("Direct3D 11 resource slot table capacity exceeded.");
            }
            if (slot >= _entries.Length)
            {
                Array.Resize(ref _entries, Math.Min(SlotMask + 1, _entries.Length * 2));
            }
            _highWater++;
        }

        ref var entry = ref _entries[slot];
        entry.Value = value;
        entry.Occupied = true;
        return (entry.Generation << SlotBits) | slot;
    }

    public bool TryGet(int id, out T value)
    {
        if (id > 0)
        {
            int slot = id & SlotMask;
            if ((uint)slot < (uint)_highWater)
            {
                ref readonly var entry = ref _entries[slot];
                if (entry.Occupied && entry.Generation == (id >>> SlotBits))
                {
                    value = entry.Value;
                    return true;
                }
            }
        }
        value = default!;
        return false;
    }

    public bool Remove(int id, out T value)
    {
        if (id > 0)
        {
            int slot = id & SlotMask;
            if ((uint)slot < (uint)_highWater)
            {
                ref var entry = ref _entries[slot];
                if (entry.Occupied && entry.Generation == (id >>> SlotBits))
                {
                    value = entry.Value;
                    entry.Value = default!;
                    entry.Occupied = false;
                    int nextGen = entry.Generation + 1;
                    entry.Generation = nextGen > MaxGeneration ? 1 : nextGen;
                    if (_freeCount == _freeSlots.Length)
                    {
                        Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
                    }
                    _freeSlots[_freeCount++] = slot;
                    return true;
                }
            }
        }
        value = default!;
        return false;
    }

    public void Clear()
    {
        Array.Clear(_entries, 0, Math.Min(_highWater, _entries.Length));
        _highWater = 1;
        _freeCount = 0;
    }
}
