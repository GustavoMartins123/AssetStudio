#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using AssetStudio.Avalonia.Services;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace AssetStudio.Avalonia.ViewModels;

public enum AssetListViewMode
{
    Table = 0,
    Gallery = 1
}

public enum AssetGalleryTileSize
{
    Small = 104,
    Medium = 132,
    Large = 164
}

/// <summary>
/// Bounded UI-thread Avalonia Bitmap LRU cache for the Asset List gallery so scrolling through hundreds of
/// thousands of assets keeps GPU/native bitmap RAM strictly bounded and disposes evicted bitmaps cleanly.
/// </summary>
public sealed class AssetGalleryUiBitmapLru : IDisposable
{
    public const int DefaultMaxBitmaps = 128;

    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<(string Key, global::Avalonia.Media.Imaging.Bitmap Bitmap)>> _map;
    private readonly LinkedList<(string Key, global::Avalonia.Media.Imaging.Bitmap Bitmap)> _lru = new();

    public AssetGalleryUiBitmapLru(int capacity = DefaultMaxBitmaps)
    {
        _capacity = Math.Max(8, capacity);
        _map = new Dictionary<string, LinkedListNode<(string, global::Avalonia.Media.Imaging.Bitmap)>>(_capacity, StringComparer.Ordinal);
    }

    public int Count => _map.Count;

    public global::Avalonia.Media.Imaging.Bitmap? GetOrCreate(string key, byte[]? pngBytes)
    {
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        if (_map.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            _lru.AddFirst(existing);
            return existing.Value.Bitmap;
        }

        if (pngBytes == null || pngBytes.Length == 0)
        {
            return null;
        }

        global::Avalonia.Media.Imaging.Bitmap? created = null;
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            created = new global::Avalonia.Media.Imaging.Bitmap(ms);
        }
        catch
        {
            created?.Dispose();
            return null;
        }

        if (_map.Count >= _capacity && _lru.Last != null)
        {
            var victim = _lru.Last;
            _lru.RemoveLast();
            _map.Remove(victim.Value.Key);
            victim.Value.Bitmap.Dispose();
        }

        var node = new LinkedListNode<(string, global::Avalonia.Media.Imaging.Bitmap)>((key, created));
        _lru.AddFirst(node);
        _map[key] = node;
        return created;
    }

    public bool TryGet(string key, out global::Avalonia.Media.Imaging.Bitmap? bitmap)
    {
        if (!string.IsNullOrEmpty(key) && _map.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }

        bitmap = null;
        return false;
    }

    public void Clear()
    {
        foreach (var entry in _lru)
        {
            entry.Bitmap.Dispose();
        }

        _lru.Clear();
        _map.Clear();
    }

    public void Dispose()
    {
        Clear();
    }
}

public sealed class AssetGalleryCardViewModel : ViewModelBase
{
    private static readonly Dictionary<string, IBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IBrush DefaultCardBorderBrush = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse("#3A404B"));
    private static readonly IBrush SelectedCardBorderBrush = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse("#4DA3FF"));

    private global::Avalonia.Media.Imaging.Bitmap? _thumbnail;
    private string _subtitle;
    private string? _swatchHex;
    private IBrush? _swatchBrush;
    private bool _isSelected;

    public AssetGalleryCardViewModel(
        AssetItem item,
        string uniqueKey,
        double cardWidth,
        double thumbHeight,
        bool isSelected)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
        UniqueKey = uniqueKey;
        DisplayName = !string.IsNullOrWhiteSpace(item.Name) ? item.Name : $"{item.DisplayType} #{item.PathID}";
        AssetType = item.Type;
        var (badge, accent) = AssetGalleryThumbnailCache.GetTypeVisualBadge(item.Type);
        TypeBadge = badge;
        TypeAccentHex = accent;
        TypeAccentBrush = GetCachedBrush(accent);
        CardWidth = cardWidth;
        ThumbHeight = thumbHeight;
        _isSelected = isSelected;
        _subtitle = FormatDefaultSubtitle(item);
        TooltipText = $"{DisplayName}\nType: {item.DisplayType}\nPathID: {item.PathID}\nSize: {FormatSize(item.FullSize)}";
    }

    public AssetItem Item { get; }
    public string UniqueKey { get; }
    public string DisplayName { get; }
    public ClassIDType AssetType { get; }
    public string TypeBadge { get; }
    public string TypeAccentHex { get; }
    public IBrush TypeAccentBrush { get; }
    public double CardWidth { get; }
    public double ThumbHeight { get; }
    public string TooltipText { get; }

    public global::Avalonia.Media.Imaging.Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
                OnPropertyChanged(nameof(HasSwatch));
                OnPropertyChanged(nameof(ShowPlaceholderBadge));
            }
        }
    }

    public bool HasThumbnail => _thumbnail != null;
    public bool HasSwatch => _swatchBrush != null && !HasThumbnail;
    public bool ShowPlaceholderBadge => !HasThumbnail;

    public string? SwatchHex
    {
        get => _swatchHex;
        private set
        {
            if (SetProperty(ref _swatchHex, value))
            {
                _swatchBrush = !string.IsNullOrEmpty(value) ? GetCachedBrush(value!) : null;
                OnPropertyChanged(nameof(SwatchBrush));
                OnPropertyChanged(nameof(HasSwatch));
            }
        }
    }

    public IBrush? SwatchBrush => _swatchBrush;

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(CardBorderThickness));
                OnPropertyChanged(nameof(CardBorderBrush));
            }
        }
    }

    public global::Avalonia.Thickness CardBorderThickness => _isSelected
        ? new global::Avalonia.Thickness(2)
        : new global::Avalonia.Thickness(1);

    public IBrush CardBorderBrush => _isSelected ? SelectedCardBorderBrush : DefaultCardBorderBrush;

    private static IBrush GetCachedBrush(string hex)
    {
        lock (BrushCache)
        {
            if (BrushCache.TryGetValue(hex, out var brush))
            {
                return brush;
            }

            IBrush created;
            try
            {
                created = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse(hex));
            }
            catch
            {
                created = DefaultCardBorderBrush;
            }

            if (BrushCache.Count < 256)
            {
                BrushCache[hex] = created;
            }

            return created;
        }
    }

    public void ApplyHydratedThumbnail(
        global::Avalonia.Media.Imaging.Bitmap? bitmap,
        string? subtitle,
        string? swatchHex)
    {
        if (bitmap != null)
        {
            Thumbnail = bitmap;
        }

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            Subtitle = subtitle!;
        }

        if (!string.IsNullOrWhiteSpace(swatchHex))
        {
            SwatchHex = swatchHex;
        }
    }

    private static string FormatDefaultSubtitle(AssetItem item)
    {
        if (item.FullSize > 0)
        {
            return $"{item.DisplayType} • {FormatSize(item.FullSize)}";
        }

        return item.DisplayType;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MB");
    }
}

public sealed class AssetGalleryRowViewModel
{
    public AssetGalleryRowViewModel(int rowIndex, IReadOnlyList<AssetGalleryCardViewModel> cards)
    {
        RowIndex = rowIndex;
        Cards = cards;
    }

    public int RowIndex { get; }
    public IReadOnlyList<AssetGalleryCardViewModel> Cards { get; }
}

/// <summary>
/// Row-virtualized <see cref="IList"/> adapter over <see cref="VirtualAssetList"/> for the Asset List visual gallery.
/// Only materializes the rows currently requested by Avalonia's <c>VirtualizingStackPanel</c>, keeping a tiny bounded
/// row cache so projects with hundreds of thousands of assets scroll smoothly with minimal RAM.
/// </summary>
public sealed class VirtualAssetGalleryRowList : IList, IReadOnlyList<AssetGalleryRowViewModel>, INotifyCollectionChanged, INotifyPropertyChanged
{
    private const int MaxCachedRows = 48;

    private readonly VirtualAssetList _source;
    private readonly Func<AssetItem, string> _keySelector;
    private readonly Func<AssetItem, bool> _isSelectedSelector;
    private readonly Action<AssetGalleryCardViewModel>? _onCardCreated;

    private int _columnsPerRow = 3;
    private double _cardWidth = (double)AssetGalleryTileSize.Medium;
    private double _thumbHeight = 82.0;

    private readonly Dictionary<int, LinkedListNode<(int RowIndex, AssetGalleryRowViewModel Row)>> _rowCache = new(MaxCachedRows);
    private readonly LinkedList<(int RowIndex, AssetGalleryRowViewModel Row)> _rowLru = new();

    public VirtualAssetGalleryRowList(
        VirtualAssetList source,
        Func<AssetItem, string> keySelector,
        Func<AssetItem, bool> isSelectedSelector,
        Action<AssetGalleryCardViewModel>? onCardCreated = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _keySelector = keySelector ?? throw new ArgumentNullException(nameof(keySelector));
        _isSelectedSelector = isSelectedSelector ?? throw new ArgumentNullException(nameof(isSelectedSelector));
        _onCardCreated = onCardCreated;
        _source.CollectionChanged += OnSourceCollectionChanged;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public int ColumnsPerRow => _columnsPerRow;
    public double CardWidth => _cardWidth;
    public double ThumbHeight => _thumbHeight;

    public int Count
    {
        get
        {
            int total = _source.Count;
            if (total <= 0)
            {
                return 0;
            }

            return (total + _columnsPerRow - 1) / _columnsPerRow;
        }
    }

    public AssetGalleryRowViewModel this[int rowIndex]
    {
        get
        {
            if ((uint)rowIndex >= (uint)Count)
            {
                throw new ArgumentOutOfRangeException(nameof(rowIndex));
            }

            if (_rowCache.TryGetValue(rowIndex, out var cached))
            {
                _rowLru.Remove(cached);
                _rowLru.AddFirst(cached);
                return cached.Value.Row;
            }

            int start = rowIndex * _columnsPerRow;
            int end = Math.Min(_source.Count, start + _columnsPerRow);
            var cards = new List<AssetGalleryCardViewModel>(end - start);
            for (int i = start; i < end; i++)
            {
                var item = _source[i];
                var key = _keySelector(item);
                var card = new AssetGalleryCardViewModel(
                    item,
                    key,
                    _cardWidth,
                    _thumbHeight,
                    _isSelectedSelector(item));
                _onCardCreated?.Invoke(card);
                cards.Add(card);
            }

            var row = new AssetGalleryRowViewModel(rowIndex, cards);
            if (_rowCache.Count >= MaxCachedRows && _rowLru.Last != null)
            {
                var victim = _rowLru.Last;
                _rowLru.RemoveLast();
                _rowCache.Remove(victim.Value.RowIndex);
            }

            var node = new LinkedListNode<(int, AssetGalleryRowViewModel)>((rowIndex, row));
            _rowLru.AddFirst(node);
            _rowCache[rowIndex] = node;
            return row;
        }
    }

    public void UpdateLayout(int columnsPerRow, double cardWidth, double thumbHeight)
    {
        int clampedCols = Math.Clamp(columnsPerRow, 1, 16);
        if (_columnsPerRow == clampedCols
            && Math.Abs(_cardWidth - cardWidth) < 0.5
            && Math.Abs(_thumbHeight - thumbHeight) < 0.5)
        {
            return;
        }

        _columnsPerRow = clampedCols;
        _cardWidth = cardWidth;
        _thumbHeight = thumbHeight;
        ResetRows();
    }

    public void SyncSelectionStates()
    {
        foreach (var entry in _rowLru)
        {
            var cards = entry.Row.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                cards[i].IsSelected = _isSelectedSelector(cards[i].Item);
            }
        }
    }

    public void ResetRows()
    {
        _rowCache.Clear();
        _rowLru.Clear();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void Detach()
    {
        _source.CollectionChanged -= OnSourceCollectionChanged;
        _rowCache.Clear();
        _rowLru.Clear();
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ResetRows();
    }

    // IList explicit implementation for Avalonia VirtualizingStackPanel compatibility
    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    bool IList.IsFixedSize => false;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    int ICollection.Count => Count;

    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    bool IList.Contains(object? value) => value is AssetGalleryRowViewModel r && (uint)r.RowIndex < (uint)Count;
    int IList.IndexOf(object? value) => value is AssetGalleryRowViewModel r && (uint)r.RowIndex < (uint)Count ? r.RowIndex : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();

    void ICollection.CopyTo(Array array, int index)
    {
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            array.SetValue(this[i], index + i);
        }
    }

    public IEnumerator<AssetGalleryRowViewModel> GetEnumerator()
    {
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
