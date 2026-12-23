using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Collections;

namespace AssetStudio.Avalonia;

/// <summary>
/// Persistent, zero-copy, Avalonia DataGrid-compatible collection supporting O(1) backing swaps
/// (<see cref="List{T}"/> / <see cref="T:AssetStudio.Models.AssetItem[]"/>) and bounded-LRU
/// virtualized row materialization (<see cref="ReplaceWithProvider(int, Func{int, AssetItem}, int)"/>).
/// Implements <see cref="IDataGridCollectionView"/> directly so <c>DataGrid</c> binds to this instance
/// without wrapping or copying rows into an internal array on <c>Reset</c>.
/// </summary>
public sealed class VirtualAssetList :
    IList<AssetItem>,
    IList,
    IReadOnlyList<AssetItem>,
    INotifyCollectionChanged,
    INotifyPropertyChanged,
    IDataGridCollectionView
{
    private enum BackingMode : byte
    {
        List = 0,
        Array = 1,
        Provider = 2,
    }

    private struct LruEntry
    {
        public int Key;
        public AssetItem Value;
        public int Prev;
        public int Next;
    }

    private sealed class DeferHelper : IDisposable
    {
        private VirtualAssetList? _owner;

        public DeferHelper(VirtualAssetList owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            var owner = _owner;
            if (owner != null)
            {
                _owner = null;
                owner.EndDeferRefresh();
            }
        }
    }

    private sealed class ReferenceItemEqualityComparer : IEqualityComparer<AssetItem>
    {
        public static readonly ReferenceItemEqualityComparer Instance = new();

        public bool Equals(AssetItem? x, AssetItem? y) => ReferenceEquals(x, y);

        public int GetHashCode(AssetItem obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    private const int IndexCacheActivationThreshold = 4;
    private const int IndexCacheMinCount = 256;

    private static readonly PropertyChangedEventArgs CountChangedArgs = new("Count");
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly PropertyChangedEventArgs CurrentItemChangedArgs = new(nameof(CurrentItem));
    private static readonly PropertyChangedEventArgs CurrentPositionChangedArgs = new(nameof(CurrentPosition));
    private static readonly PropertyChangedEventArgs IsCurrentBeforeFirstChangedArgs = new(nameof(IsCurrentBeforeFirst));
    private static readonly PropertyChangedEventArgs IsCurrentAfterLastChangedArgs = new(nameof(IsCurrentAfterLast));
    private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new(NotifyCollectionChangedAction.Reset);
    private static readonly AvaloniaList<object> EmptyGroups = new();

    private BackingMode _mode;
    private List<AssetItem>? _list;
    private AssetItem[]? _array;
    private Func<int, AssetItem>? _provider;
    private Func<AssetItem, int>? _indexLocator;
    private int _count;

    private int _generation;
    private int _updateDepth;
    private bool _pendingReset;
    private int _lastNotifiedCount;

    private Dictionary<AssetItem, int>? _indexCache;
    private int _indexLookupCount;

    // Intrusive array-backed LRU cache for Provider mode (zero per-scroll LinkedListNode allocations).
    private int _lruCapacity;
    private LruEntry[]? _lruSlots;
    private Dictionary<int, int>? _lruIndexToSlot;
    private Dictionary<AssetItem, int>? _lruItemToIndex;
    private int _lruCount;
    private int _lruHead = -1;
    private int _lruTail = -1;

    // Pinned rows retained outside LRU eviction to preserve selection identity across scrolling.
    private Dictionary<int, AssetItem>? _pinnedRows;
    private Dictionary<AssetItem, int>? _pinnedItemToIndex;
    private HashSet<int>? _pinnedPendingIndices;

    private CultureInfo _culture = CultureInfo.InvariantCulture;
    private Func<object, bool>? _filter;
    private DataGridSortDescriptionCollection? _sortDescriptions;
    private object? _currentItem;
    private int _currentPosition = -1;
    private bool _isCurrentBeforeFirst = true;
    private bool _isCurrentAfterLast;

    public VirtualAssetList()
    {
        _mode = BackingMode.List;
        _list = new List<AssetItem>();
        _count = 0;
        _lastNotifiedCount = 0;
    }

    public VirtualAssetList(List<AssetItem> initialItems)
    {
        ArgumentNullException.ThrowIfNull(initialItems);
        _mode = BackingMode.List;
        _list = initialItems;
        _count = initialItems.Count;
        _lastNotifiedCount = initialItems.Count;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<DataGridCurrentChangingEventArgs>? CurrentChanging;
    public event EventHandler? CurrentChanged;

    public int Count => _mode == BackingMode.List ? _list!.Count : _count;

    public int CachedItemCount => _mode == BackingMode.Provider ? _lruCount : 0;

    public int PinnedItemCount => _mode == BackingMode.Provider ? (_pinnedRows?.Count ?? 0) : 0;

    public int CacheCapacity => _lruCapacity;

    public bool IsReadOnly => _mode != BackingMode.List;

    public bool IsFixedSize => _mode != BackingMode.List;

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;

    public AssetItem this[int index]
    {
        get
        {
            return _mode switch
            {
                BackingMode.List => _list![index],
                BackingMode.Array => GetArrayItem(index),
                BackingMode.Provider => GetProviderItem(index),
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_mode != BackingMode.List)
            {
                throw new NotSupportedException("Cannot modify items when VirtualAssetList is in fixed array or virtual provider mode.");
            }

            _list![index] = value;
            _generation++;
            InvalidateIndexCache();
            NotifyResetOrDefer();
        }
    }

    object? IList.this[int index]
    {
        get => this[index];
        set
        {
            if (value is not AssetItem assetItem)
            {
                throw new ArgumentException("Value must be a non-null AssetItem.", nameof(value));
            }

            this[index] = assetItem;
        }
    }

    public CultureInfo Culture
    {
        get => _culture;
        set => _culture = value ?? CultureInfo.InvariantCulture;
    }

    public IEnumerable SourceCollection => this;

    public Func<object, bool> Filter
    {
        get => _filter!;
        set => _filter = value;
    }

    public bool CanFilter => false;

    public DataGridSortDescriptionCollection SortDescriptions => _sortDescriptions ??= new DataGridSortDescriptionCollection();

    public bool CanSort => false;

    public bool CanGroup => false;

    public bool IsGrouping => false;

    public int GroupingDepth => 0;

    public IAvaloniaReadOnlyList<object> Groups => EmptyGroups;

    public bool IsEmpty => Count == 0;

    public object? CurrentItem => _currentItem;

    object IDataGridCollectionView.CurrentItem => _currentItem!;

    public int CurrentPosition => _currentPosition;

    public bool IsCurrentAfterLast => _isCurrentAfterLast;

    public bool IsCurrentBeforeFirst => _isCurrentBeforeFirst;

    internal bool IsBackedBy(List<AssetItem> list) => _mode == BackingMode.List && ReferenceEquals(_list, list);

    /// <summary>
    /// Pins <paramref name="index"/> outside LRU eviction so its materialized <see cref="AssetItem"/>
    /// instance preserves reference identity across viewport scrolling.
    /// </summary>
    public void PinRow(int index)
    {
        if (_mode != BackingMode.Provider)
        {
            return;
        }

        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        PinRowCore(index);
    }

    /// <summary>
    /// Removes <paramref name="index"/> from the pinned dictionary so it may be collected or cached by LRU.
    /// </summary>
    public void UnpinRow(int index)
    {
        if (_mode != BackingMode.Provider)
        {
            return;
        }

        _pinnedPendingIndices?.Remove(index);
        if (_pinnedRows != null && _pinnedRows.Remove(index, out var item))
        {
            if (item != null && _pinnedItemToIndex != null && _pinnedItemToIndex.TryGetValue(item, out var mapped) && mapped == index)
            {
                _pinnedItemToIndex.Remove(item);
            }
        }
    }

    /// <summary>
    /// Replaces the pinned row set with <paramref name="indices"/>, retaining existing pinned instances
    /// for indices that remain pinned and releasing indices that are no longer pinned.
    /// </summary>
    public void SetPinnedRows(IEnumerable<int>? indices)
    {
        if (_mode != BackingMode.Provider)
        {
            return;
        }

        if (indices == null)
        {
            ClearPinnedRows();
            return;
        }

        var nextSet = new HashSet<int>();
        foreach (var index in indices)
        {
            if ((uint)index < (uint)_count)
            {
                nextSet.Add(index);
            }
        }

        if (nextSet.Count == 0)
        {
            ClearPinnedRows();
            return;
        }

        if (_pinnedPendingIndices != null)
        {
            _pinnedPendingIndices.IntersectWith(nextSet);
        }

        if (_pinnedRows != null && _pinnedRows.Count > 0)
        {
            List<int>? toRemove = null;
            foreach (var key in _pinnedRows.Keys)
            {
                if (!nextSet.Contains(key))
                {
                    toRemove ??= new List<int>();
                    toRemove.Add(key);
                }
            }

            if (toRemove != null)
            {
                for (var i = 0; i < toRemove.Count; i++)
                {
                    UnpinRow(toRemove[i]);
                }
            }
        }

        foreach (var index in nextSet)
        {
            PinRowCore(index);
        }
    }

    /// <summary>
    /// Releases all pinned row references without affecting LRU entries.
    /// </summary>
    public void ClearPinnedRows()
    {
        _pinnedRows?.Clear();
        _pinnedItemToIndex?.Clear();
        _pinnedPendingIndices?.Clear();
    }

    /// <summary>
    /// Adaptively resizes the LRU cache capacity in virtual provider mode, evicting least-recently-used
    /// unpinned entries when shrinking without disturbing pinned rows.
    /// </summary>
    public void ConfigureCacheCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _lruCapacity = capacity;
        if (_mode != BackingMode.Provider)
        {
            return;
        }

        while (_lruCount > _lruCapacity && _lruTail != -1)
        {
            RemoveSlotFromLru(_lruTail);
        }
    }

    /// <summary>
    /// Materializes missing entries within the requested viewport/overscan window without exceeding
    /// the configured cache capacity or thrashing already-cached entries.
    /// </summary>
    public void PrefetchRange(int startIndex, int count)
    {
        if (_mode != BackingMode.Provider || _count == 0 || count <= 0 || _lruCapacity <= 0 || _provider == null)
        {
            return;
        }

        var clampedStart = Math.Clamp(startIndex, 0, _count - 1);
        var maxSpan = Math.Min(count, _lruCapacity);
        var end = clampedStart + Math.Min(maxSpan, _count - clampedStart);

        for (var i = clampedStart; i < end; i++)
        {
            if (_pinnedRows != null && _pinnedRows.ContainsKey(i))
            {
                continue;
            }

            if (_lruIndexToSlot != null && _lruIndexToSlot.TryGetValue(i, out var existingSlot))
            {
                MoveSlotToHead(existingSlot);
            }
        }

        for (var i = clampedStart; i < end; i++)
        {
            if (_pinnedRows != null && _pinnedRows.ContainsKey(i))
            {
                continue;
            }

            if (_lruIndexToSlot != null && _lruIndexToSlot.ContainsKey(i))
            {
                continue;
            }

            var created = _provider(i);
            if (_pinnedPendingIndices != null && _pinnedPendingIndices.Remove(i))
            {
                StorePinnedItem(i, created);
            }
            else
            {
                InsertIntoLru(i, created);
            }
        }
    }

    /// <summary>
    /// Swaps the backing store to <paramref name="items"/> in O(1) with zero element copies
    /// and emits a single <see cref="NotifyCollectionChangedAction.Reset"/>.
    /// </summary>
    public void ReplaceBacking(List<AssetItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        ClearProviderState();
        _mode = BackingMode.List;
        _list = items;
        _array = null;
        _count = items.Count;
        _generation++;
        InvalidateIndexCache();
        UpdateCurrencyAfterReset();
        NotifyResetOrDefer();
    }

    /// <summary>
    /// Swaps the backing store to the first <paramref name="count"/> elements of <paramref name="items"/>
    /// in O(1) with zero element copies and emits a single <see cref="NotifyCollectionChangedAction.Reset"/>.
    /// </summary>
    public void ReplaceBacking(AssetItem[] items, int count)
    {
        ArgumentNullException.ThrowIfNull(items);
        if ((uint)count > (uint)items.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Count must be between 0 and items.Length.");
        }

        ClearProviderState();
        _mode = BackingMode.Array;
        _list = null;
        _array = items;
        _count = count;
        _generation++;
        InvalidateIndexCache();
        UpdateCurrencyAfterReset();
        NotifyResetOrDefer();
    }

    /// <summary>
    /// Binds directly to an <see cref="AssetIndexArena"/> in virtual flyweight mode, materializing
    /// <see cref="AssetItem"/> rows on demand within a bounded LRU viewport cache and resolving
    /// row indices in O(1) via <see cref="AssetHandle.ArenaIndex"/>.
    /// </summary>
    public void ReplaceWithArena(AssetIndexArena arena, int lruCapacity = 512)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var arenaCount = arena.Count;
        ReplaceWithProvider(
            arenaCount,
            index => new AssetItem(arena.MaterializeHandle(index), index),
            lruCapacity,
            item =>
            {
                var handle = item?.Handle;
                if (handle == null)
                {
                    return -1;
                }

                var arenaIdx = handle.ArenaIndex;
                return (uint)arenaIdx < (uint)arenaCount ? arenaIdx : -1;
            });
    }

    /// <summary>
    /// Switches to virtual index-backed flyweight mode over <paramref name="count"/> logical rows,
    /// retaining at most <paramref name="lruCapacity"/> materialized <see cref="AssetItem"/> instances.
    /// </summary>
    public void ReplaceWithProvider(int count, Func<int, AssetItem> materializer, int lruCapacity = 512)
    {
        ReplaceWithProvider(count, materializer, lruCapacity, indexLocator: null);
    }

    /// <summary>
    /// Switches to virtual index-backed flyweight mode over <paramref name="count"/> logical rows,
    /// retaining at most <paramref name="lruCapacity"/> materialized <see cref="AssetItem"/> instances
    /// and optionally resolving evicted item indices via <paramref name="indexLocator"/>.
    /// </summary>
    public void ReplaceWithProvider(
        int count,
        Func<int, AssetItem> materializer,
        int lruCapacity,
        Func<AssetItem, int>? indexLocator)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentNullException.ThrowIfNull(materializer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lruCapacity);

        ClearProviderState();
        _mode = BackingMode.Provider;
        _list = null;
        _array = null;
        _provider = materializer;
        _indexLocator = indexLocator;
        _count = count;
        _lruCapacity = lruCapacity;
        _lruIndexToSlot ??= new Dictionary<int, int>();
        _lruItemToIndex ??= new Dictionary<AssetItem, int>(ReferenceItemEqualityComparer.Instance);
        _generation++;
        InvalidateIndexCache();
        UpdateCurrencyAfterReset();
        NotifyResetOrDefer();
    }

    public void BeginUpdate()
    {
        _updateDepth++;
    }

    public void EndUpdate()
    {
        if (_updateDepth == 0)
        {
            return;
        }

        _updateDepth--;
        if (_updateDepth == 0)
        {
            _pendingReset = false;
            EmitReset();
        }
    }

    public void Refresh()
    {
        UpdateCurrencyAfterReset();
        NotifyResetOrDefer();
    }

    public IDisposable DeferRefresh()
    {
        BeginUpdate();
        return new DeferHelper(this);
    }

    private void EndDeferRefresh()
    {
        if (_updateDepth == 0)
        {
            return;
        }

        _updateDepth--;
        if (_updateDepth == 0 && _pendingReset)
        {
            _pendingReset = false;
            EmitReset();
        }
        else if (_updateDepth == 0)
        {
            Refresh();
        }
    }

    public void Add(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureMutableListMode();

        var index = _list!.Count;
        _list.Add(item);
        _generation++;
        InvalidateIndexCache();

        if (_updateDepth > 0)
        {
            _pendingReset = true;
            return;
        }

        _lastNotifiedCount = _list.Count;
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, index));
    }

    int IList.Add(object? value)
    {
        if (value is not AssetItem assetItem)
        {
            throw new ArgumentException("Value must be a non-null AssetItem.", nameof(value));
        }

        Add(assetItem);
        return Count - 1;
    }

    public void Insert(int index, AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        EnsureMutableListMode();

        _list!.Insert(index, item);
        _generation++;
        InvalidateIndexCache();

        if (_updateDepth > 0)
        {
            _pendingReset = true;
            return;
        }

        _lastNotifiedCount = _list.Count;
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, index));
    }

    void IList.Insert(int index, object? value)
    {
        if (value is not AssetItem assetItem)
        {
            throw new ArgumentException("Value must be a non-null AssetItem.", nameof(value));
        }

        Insert(index, assetItem);
    }

    public bool Remove(AssetItem item)
    {
        EnsureMutableListMode();
        if (item == null)
        {
            return false;
        }

        var index = IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        RemoveAt(index);
        return true;
    }

    void IList.Remove(object? value)
    {
        if (value is AssetItem assetItem)
        {
            Remove(assetItem);
        }
    }

    public void RemoveAt(int index)
    {
        EnsureMutableListMode();

        var removed = _list![index];
        _list.RemoveAt(index);
        _generation++;
        InvalidateIndexCache();
        if (ReferenceEquals(_currentItem, removed))
        {
            UpdateCurrencyAfterReset();
        }

        if (_updateDepth > 0)
        {
            _pendingReset = true;
            return;
        }

        _lastNotifiedCount = _list.Count;
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, index));
    }

    public void Clear()
    {
        if (_mode == BackingMode.List)
        {
            _list?.Clear();
        }
        else
        {
            ClearProviderState(releaseBackingStorage: true);
            _mode = BackingMode.List;
            _list = new List<AssetItem>();
            _array = null;
        }

        _count = 0;
        _generation++;
        InvalidateIndexCache();
        SetCurrentValues(null, -1, 0);
        NotifyResetOrDefer();
    }

    public int IndexOf(AssetItem item)
    {
        if (item == null)
        {
            return -1;
        }

        var count = Count;
        if (count == 0)
        {
            return -1;
        }

        return _mode switch
        {
            BackingMode.List => IndexOfInList(item),
            BackingMode.Array => IndexOfInArray(item),
            BackingMode.Provider => IndexOfInProvider(item),
            _ => -1,
        };
    }

    int IList.IndexOf(object? value)
    {
        return value is AssetItem assetItem ? IndexOf(assetItem) : -1;
    }

    public bool Contains(AssetItem item) => IndexOf(item) >= 0;

    bool IList.Contains(object? value) => value is AssetItem assetItem && IndexOf(assetItem) >= 0;

    bool IDataGridCollectionView.Contains(object item) => item is AssetItem assetItem && IndexOf(assetItem) >= 0;

    public void CopyTo(AssetItem[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);

        var count = Count;
        if (array.Length - arrayIndex < count)
        {
            throw new ArgumentException("Destination array is not large enough.", nameof(array));
        }

        if (count == 0)
        {
            return;
        }

        switch (_mode)
        {
            case BackingMode.List:
                _list!.CopyTo(array, arrayIndex);
                break;
            case BackingMode.Array:
                Array.Copy(_array!, 0, array, arrayIndex, count);
                break;
            case BackingMode.Provider:
                for (var i = 0; i < count; i++)
                {
                    array[arrayIndex + i] = GetProviderItemForCopy(i);
                }
                break;
        }
    }

    void ICollection.CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (array.Rank != 1)
        {
            throw new ArgumentException("Only single-dimensional arrays are supported.", nameof(array));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var count = Count;
        if (array.Length - index < count)
        {
            throw new ArgumentException("Destination array is not large enough.", nameof(array));
        }

        if (array is AssetItem[] typed)
        {
            CopyTo(typed, index);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            var value = _mode == BackingMode.Provider
                ? GetProviderItemForCopy(i)
                : this[i];
            array.SetValue(value, index + i);
        }
    }

    public IEnumerator<AssetItem> GetEnumerator()
    {
        if (_mode == BackingMode.List)
        {
            return _list!.GetEnumerator();
        }

        return EnumerateNonListMode();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public string GetGroupingPropertyNameAtDepth(int level) => string.Empty;

    public bool MoveCurrentToFirst() => MoveCurrentToPosition(Count > 0 ? 0 : -1);

    public bool MoveCurrentToLast() => MoveCurrentToPosition(Count - 1);

    public bool MoveCurrentToNext()
    {
        var next = _currentPosition + 1;
        return next <= Count && MoveCurrentToPosition(next);
    }

    public bool MoveCurrentToPrevious()
    {
        var prev = _currentPosition - 1;
        return prev >= -1 && MoveCurrentToPosition(prev);
    }

    public bool MoveCurrentTo(object? item)
    {
        if (Equals(_currentItem, item) && (item != null || IsCurrentInView(Count)))
        {
            return IsCurrentInView(Count);
        }

        return MoveCurrentToPosition(item is AssetItem assetItem ? IndexOf(assetItem) : -1);
    }

    public bool MoveCurrentToPosition(int position)
    {
        var count = Count;
        if (position < -1 || position > count)
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        var targetItem = (uint)position < (uint)count ? this[position] : null;
        if (position == _currentPosition && ReferenceEquals(targetItem, _currentItem) && (targetItem != null || IsCurrentInView(count)))
        {
            return IsCurrentInView(count);
        }

        var args = new DataGridCurrentChangingEventArgs();
        CurrentChanging?.Invoke(this, args);
        if (args.Cancel)
        {
            return IsCurrentInView(count);
        }

        var oldAfterLast = _isCurrentAfterLast;
        var oldBeforeFirst = _isCurrentBeforeFirst;
        SetCurrentValues(targetItem, position, count);
        CurrentChanged?.Invoke(this, EventArgs.Empty);

        if (_isCurrentAfterLast != oldAfterLast)
        {
            PropertyChanged?.Invoke(this, IsCurrentAfterLastChangedArgs);
        }
        if (_isCurrentBeforeFirst != oldBeforeFirst)
        {
            PropertyChanged?.Invoke(this, IsCurrentBeforeFirstChangedArgs);
        }
        PropertyChanged?.Invoke(this, CurrentPositionChangedArgs);
        PropertyChanged?.Invoke(this, CurrentItemChangedArgs);

        return IsCurrentInView(count);
    }

    private IEnumerator<AssetItem> EnumerateNonListMode()
    {
        var generation = _generation;
        var count = _count;
        var isProvider = _mode == BackingMode.Provider;
        for (var i = 0; i < count; i++)
        {
            if (generation != _generation)
            {
                throw new InvalidOperationException("Collection was modified during enumeration.");
            }

            yield return isProvider
                ? GetProviderItemForCopy(i)
                : this[i];
        }
    }

    private AssetItem GetArrayItem(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return _array![index];
    }

    private AssetItem GetProviderItemForCopy(int index)
    {
        if (_pinnedRows != null && _pinnedRows.TryGetValue(index, out var pinned))
        {
            return pinned;
        }

        if (_lruIndexToSlot != null && _lruIndexToSlot.TryGetValue(index, out var slot))
        {
            return _lruSlots![slot].Value;
        }

        var created = _provider!(index);
        if (_pinnedPendingIndices != null && _pinnedPendingIndices.Remove(index))
        {
            StorePinnedItem(index, created);
        }

        return created;
    }

    private AssetItem GetProviderItem(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (_pinnedRows != null && _pinnedRows.TryGetValue(index, out var pinned))
        {
            return pinned;
        }

        if (_lruIndexToSlot!.TryGetValue(index, out var slot))
        {
            MoveSlotToHead(slot);
            return _lruSlots![slot].Value;
        }

        var created = _provider!(index);
        if (_pinnedPendingIndices != null && _pinnedPendingIndices.Remove(index))
        {
            StorePinnedItem(index, created);
            return created;
        }

        InsertIntoLru(index, created);
        return created;
    }

    private void PinRowCore(int index)
    {
        if (_pinnedRows != null && _pinnedRows.ContainsKey(index))
        {
            return;
        }

        if (_lruIndexToSlot != null && _lruIndexToSlot.TryGetValue(index, out var slot))
        {
            var existing = _lruSlots![slot].Value;
            RemoveSlotFromLru(slot);
            StorePinnedItem(index, existing);
            return;
        }

        _pinnedPendingIndices ??= new HashSet<int>();
        _pinnedPendingIndices.Add(index);
    }

    private void StorePinnedItem(int index, AssetItem item)
    {
        _pinnedRows ??= new Dictionary<int, AssetItem>();
        _pinnedItemToIndex ??= new Dictionary<AssetItem, int>(ReferenceItemEqualityComparer.Instance);
        _pinnedRows[index] = item;
        if (item != null)
        {
            _pinnedItemToIndex[item] = index;
        }
    }

    private void RemoveSlotFromLru(int slot)
    {
        var lastSlot = _lruCount - 1;
        if ((uint)slot >= (uint)_lruCount || _lruSlots == null)
        {
            return;
        }

        ref var removed = ref _lruSlots[slot];
        var oldKey = removed.Key;
        var oldItem = removed.Value;
        var prev = removed.Prev;
        var next = removed.Next;

        if (prev != -1)
        {
            _lruSlots[prev].Next = next;
        }
        else
        {
            _lruHead = next;
        }

        if (next != -1)
        {
            _lruSlots[next].Prev = prev;
        }
        else
        {
            _lruTail = prev;
        }

        _lruIndexToSlot?.Remove(oldKey);
        if (oldItem != null && _lruItemToIndex != null && _lruItemToIndex.TryGetValue(oldItem, out var mappedIdx) && mappedIdx == oldKey)
        {
            _lruItemToIndex.Remove(oldItem);
        }

        if (slot != lastSlot)
        {
            var moved = _lruSlots[lastSlot];
            _lruSlots[slot] = moved;
            if (moved.Prev != -1)
            {
                _lruSlots[moved.Prev].Next = slot;
            }
            else
            {
                _lruHead = slot;
            }

            if (moved.Next != -1)
            {
                _lruSlots[moved.Next].Prev = slot;
            }
            else
            {
                _lruTail = slot;
            }

            _lruIndexToSlot![moved.Key] = slot;
        }

        _lruSlots[lastSlot] = default;
        _lruCount--;
    }

    private void InsertIntoLru(int index, AssetItem item)
    {
        if (_lruCount < _lruCapacity)
        {
            EnsureLruCapacityForSlot(_lruCount);
            var slot = _lruCount++;
            _lruSlots![slot] = new LruEntry
            {
                Key = index,
                Value = item,
                Prev = -1,
                Next = _lruHead,
            };
            if (_lruHead != -1)
            {
                _lruSlots[_lruHead].Prev = slot;
            }
            _lruHead = slot;
            if (_lruTail == -1)
            {
                _lruTail = slot;
            }

            _lruIndexToSlot![index] = slot;
            if (item != null)
            {
                _lruItemToIndex![item] = index;
            }
            return;
        }

        var evictSlot = _lruTail;
        ref var entry = ref _lruSlots![evictSlot];
        var oldKey = entry.Key;
        var oldItem = entry.Value;

        _lruIndexToSlot!.Remove(oldKey);
        if (oldItem != null && _lruItemToIndex!.TryGetValue(oldItem, out var mappedIdx) && mappedIdx == oldKey)
        {
            _lruItemToIndex.Remove(oldItem);
        }

        entry.Key = index;
        entry.Value = item;
        _lruIndexToSlot[index] = evictSlot;
        if (item != null)
        {
            _lruItemToIndex![item] = index;
        }

        MoveSlotToHead(evictSlot);
    }

    private void EnsureLruCapacityForSlot(int requiredSlot)
    {
        if (_lruSlots == null)
        {
            var initialLen = Math.Min(_lruCapacity, 64);
            if (initialLen <= requiredSlot)
            {
                initialLen = Math.Min(_lruCapacity, requiredSlot + 1);
            }
            _lruSlots = new LruEntry[initialLen];
            return;
        }

        if (requiredSlot >= _lruSlots.Length)
        {
            var newLen = Math.Min(_lruCapacity, _lruSlots.Length * 2);
            if (newLen <= requiredSlot)
            {
                newLen = _lruCapacity;
            }
            Array.Resize(ref _lruSlots, newLen);
        }
    }

    private void MoveSlotToHead(int slot)
    {
        if (slot == _lruHead)
        {
            return;
        }

        ref var entry = ref _lruSlots![slot];
        var prev = entry.Prev;
        var next = entry.Next;

        if (prev != -1)
        {
            _lruSlots[prev].Next = next;
        }
        if (next != -1)
        {
            _lruSlots[next].Prev = prev;
        }
        if (slot == _lruTail)
        {
            _lruTail = prev;
        }

        entry.Prev = -1;
        entry.Next = _lruHead;
        if (_lruHead != -1)
        {
            _lruSlots[_lruHead].Prev = slot;
        }
        _lruHead = slot;
        if (_lruTail == -1)
        {
            _lruTail = slot;
        }
    }

    private void ClearProviderState(bool releaseBackingStorage = false)
    {
        if (_lruSlots != null && _lruCount > 0)
        {
            Array.Clear(_lruSlots, 0, _lruCount);
        }

        _lruIndexToSlot?.Clear();
        _lruItemToIndex?.Clear();
        _pinnedRows?.Clear();
        _pinnedItemToIndex?.Clear();
        _pinnedPendingIndices?.Clear();
        if (releaseBackingStorage)
        {
            _lruSlots = null;
            _lruIndexToSlot = null;
            _lruItemToIndex = null;
            _pinnedRows = null;
            _pinnedItemToIndex = null;
            _pinnedPendingIndices = null;
        }

        _lruCount = 0;
        _lruHead = -1;
        _lruTail = -1;
        _provider = null;
        _indexLocator = null;
    }

    private int IndexOfInList(AssetItem item)
    {
        var list = _list!;
        if (_indexCache != null)
        {
            return _indexCache.TryGetValue(item, out var idx) ? idx : -1;
        }

        if (++_indexLookupCount >= IndexCacheActivationThreshold && list.Count >= IndexCacheMinCount)
        {
            var cache = new Dictionary<AssetItem, int>(list.Count, ReferenceItemEqualityComparer.Instance);
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry != null)
                {
                    cache.TryAdd(entry, i);
                }
            }

            _indexCache = cache;
            return cache.TryGetValue(item, out var idx) ? idx : -1;
        }

        return list.IndexOf(item);
    }

    private int IndexOfInArray(AssetItem item)
    {
        var array = _array!;
        var count = _count;
        if (_indexCache != null)
        {
            return _indexCache.TryGetValue(item, out var idx) ? idx : -1;
        }

        if (++_indexLookupCount >= IndexCacheActivationThreshold && count >= IndexCacheMinCount)
        {
            var cache = new Dictionary<AssetItem, int>(count, ReferenceItemEqualityComparer.Instance);
            for (var i = 0; i < count; i++)
            {
                var entry = array[i];
                if (entry != null)
                {
                    cache.TryAdd(entry, i);
                }
            }

            _indexCache = cache;
            return cache.TryGetValue(item, out var idx) ? idx : -1;
        }

        return Array.IndexOf(array, item, 0, count);
    }

    private int IndexOfInProvider(AssetItem item)
    {
        if (_pinnedItemToIndex != null && _pinnedItemToIndex.TryGetValue(item, out var pinnedIdx))
        {
            return pinnedIdx;
        }

        if (_lruItemToIndex != null && _lruItemToIndex.TryGetValue(item, out var idx))
        {
            return idx;
        }

        return _indexLocator != null ? _indexLocator(item) : -1;
    }

    private void EnsureMutableListMode()
    {
        if (_mode != BackingMode.List || _list == null)
        {
            throw new NotSupportedException("Collection is read-only in array slice or virtual provider mode.");
        }
    }

    private void InvalidateIndexCache()
    {
        _indexCache = null;
        _indexLookupCount = 0;
    }

    private void NotifyResetOrDefer()
    {
        if (_updateDepth > 0)
        {
            _pendingReset = true;
            return;
        }

        EmitReset();
    }

    private void EmitReset()
    {
        var currentCount = Count;
        if (_lastNotifiedCount == 0 && currentCount == 0)
        {
            return;
        }

        _lastNotifiedCount = currentCount;
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, ResetChangedArgs);
    }

    private void UpdateCurrencyAfterReset()
    {
        var count = Count;
        if (count == 0 || _currentItem is not AssetItem currentAsset)
        {
            SetCurrentValues(null, -1, count);
            return;
        }

        if ((uint)_currentPosition < (uint)count && ReferenceEquals(TryPeekExistingItem(_currentPosition), currentAsset))
        {
            SetCurrentValues(currentAsset, _currentPosition, count);
            return;
        }

        var newIndex = IndexOf(currentAsset);
        if (newIndex >= 0)
        {
            SetCurrentValues(currentAsset, newIndex, count);
        }
        else
        {
            SetCurrentValues(null, -1, count);
        }
    }

    private AssetItem? TryPeekExistingItem(int index)
    {
        return _mode switch
        {
            BackingMode.List => _list![index],
            BackingMode.Array => _array![index],
            BackingMode.Provider => _pinnedRows != null && _pinnedRows.TryGetValue(index, out var pinned)
                ? pinned
                : (_lruIndexToSlot != null && _lruIndexToSlot.TryGetValue(index, out var slot)
                    ? _lruSlots![slot].Value
                    : null),
            _ => null,
        };
    }

    private bool IsCurrentInView(int count) => _currentPosition >= 0 && _currentPosition < count;

    private void SetCurrentValues(object? item, int position, int count)
    {
        _currentItem = item;
        _currentPosition = position;
        _isCurrentBeforeFirst = position < 0;
        _isCurrentAfterLast = count == 0 ? position > -1 : position >= count;
    }
}
