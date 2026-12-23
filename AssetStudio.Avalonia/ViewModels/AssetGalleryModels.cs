#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;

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

public sealed class AssetGalleryCardViewModel : ViewModelBase, IDisposable
{
    private AssetItem _item;
    private string _displayName;
    private string _tooltipText;
    private byte[]? _thumbnailPngBytes;
    private object? _decodedBitmap;
    private IDisposable? _residencyLease;
    private ThumbnailCacheKey? _residencyKey;
    private Action<ThumbnailCacheKey>? _onReleaseLease;
    private Action<object?>? _bitmapDisposer;
    private string _subtitle;
    private string? _swatchHex;
    private double _cardWidth;
    private double _thumbHeight;
    private bool _isSelected;
    private bool _isHydrated;
    private bool _disposed;

    public AssetGalleryCardViewModel(
        AssetItem item,
        string uniqueKey,
        double cardWidth,
        double thumbHeight,
        bool isSelected,
        Action<object?>? bitmapDisposer = null)
    {
        _item = item ?? throw new ArgumentNullException(nameof(item));
        UniqueKey = uniqueKey;
        _displayName = FormatDisplayName(item);
        AssetType = item.Type;
        var (badge, accent) = AssetGalleryThumbnailCache.GetTypeVisualBadge(item.Type);
        TypeBadge = badge;
        TypeAccentHex = accent;
        _cardWidth = cardWidth;
        _thumbHeight = thumbHeight;
        _isSelected = isSelected;
        _bitmapDisposer = bitmapDisposer;
        _subtitle = FormatDefaultSubtitle(item);
        _tooltipText = FormatTooltipText(_displayName, item);
    }

    public AssetItem Item => _item;
    public string UniqueKey { get; }
    public string DisplayName
    {
        get => _displayName;
        private set => SetProperty(ref _displayName, value);
    }
    public ClassIDType AssetType { get; }
    public string TypeBadge { get; }
    public string TypeAccentHex { get; }
    public double CardWidth => _cardWidth;
    public double ThumbHeight => _thumbHeight;
    public string TooltipText
    {
        get => _tooltipText;
        private set => SetProperty(ref _tooltipText, value);
    }

    public byte[]? ThumbnailPngBytes => _thumbnailPngBytes;

    public object? DecodedBitmap => _decodedBitmap;

    public ThumbnailCacheKey? ResidencyKey => _residencyKey;

    public ThumbnailBitmapLease? ResidencyLease => _residencyLease as ThumbnailBitmapLease;

    public bool HasThumbnail => _decodedBitmap != null || _thumbnailPngBytes is { Length: > 0 };
    public bool HasSwatch => !string.IsNullOrWhiteSpace(_swatchHex) && !HasThumbnail;
    public bool ShowPlaceholderBadge => !HasThumbnail;
    public bool IsHydrated => _isHydrated || HasThumbnail || HasSwatch;

    public string? SwatchHex => _swatchHex;

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    internal void UpdateItem(AssetItem item)
    {
        _item = item ?? throw new ArgumentNullException(nameof(item));
        string nextDisplayName = FormatDisplayName(item);
        DisplayName = nextDisplayName;
        TooltipText = FormatTooltipText(nextDisplayName, item);
        if (!_isHydrated && !HasThumbnail)
        {
            Subtitle = FormatDefaultSubtitle(item);
        }
    }

    internal void UpdateDimensions(double cardWidth, double thumbHeight)
    {
        SetProperty(ref _cardWidth, cardWidth, nameof(CardWidth));
        SetProperty(ref _thumbHeight, thumbHeight, nameof(ThumbHeight));
    }

    public void SetBitmapDisposer(Action<object?>? disposer)
    {
        _bitmapDisposer = disposer;
    }

    public void MarkHydrated()
    {
        _isHydrated = true;
    }

    public void ApplyMetadata(ThumbnailMetadataEntry metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (_disposed)
        {
            return;
        }

        var prevHasSwatch = HasSwatch;
        var subtitleChanged = false;
        var swatchChanged = false;

        if (!string.IsNullOrWhiteSpace(metadata.Subtitle)
            && !string.Equals(_subtitle, metadata.Subtitle, StringComparison.Ordinal))
        {
            _subtitle = metadata.Subtitle;
            subtitleChanged = true;
        }

        if (!HasThumbnail
            && !string.IsNullOrWhiteSpace(metadata.SwatchHex)
            && !string.Equals(_swatchHex, metadata.SwatchHex, StringComparison.Ordinal))
        {
            _swatchHex = metadata.SwatchHex;
            swatchChanged = true;
        }

        if (subtitleChanged)
        {
            OnPropertyChanged(nameof(Subtitle));
        }

        if (swatchChanged)
        {
            OnPropertyChanged(nameof(SwatchHex));
        }

        if (HasSwatch != prevHasSwatch)
        {
            OnPropertyChanged(nameof(HasSwatch));
        }
    }

    public void ApplyResidentBitmap(object? bitmap, ThumbnailBitmapLease? lease) =>
        ApplyResidentBitmap(bitmap, subtitle: null, swatchHex: null, lease);

    public void ApplyResidentBitmap(
        object? bitmap,
        string? subtitle,
        string? swatchHex,
        ThumbnailBitmapLease? lease)
    {
        if (_disposed)
        {
            if (lease != null)
            {
                lease.Dispose();
            }
            else
            {
                DisposeBitmapObject(bitmap);
            }

            return;
        }

        var prevHasThumbnail = HasThumbnail;
        var prevHasSwatch = HasSwatch;
        var prevShowPlaceholder = ShowPlaceholderBadge;
        var oldBitmap = _decodedBitmap;
        var oldLease = _residencyLease;
        var oldResidencyKey = _residencyKey;
        var oldReleaseLease = _onReleaseLease;
        var bytesChanged = false;
        var bitmapChanged = !ReferenceEquals(oldBitmap, bitmap);
        var subtitleChanged = false;
        var swatchChanged = false;

        _decodedBitmap = bitmap;
        _residencyLease = lease;
        _residencyKey = lease?.Key;
        _onReleaseLease = null;

        if (bitmap != null && _thumbnailPngBytes != null)
        {
            _thumbnailPngBytes = null;
            bytesChanged = true;
        }

        var nextHasThumbnail = HasThumbnail;

        if (!string.IsNullOrWhiteSpace(subtitle) && !string.Equals(_subtitle, subtitle, StringComparison.Ordinal))
        {
            _subtitle = subtitle!;
            subtitleChanged = true;
        }

        if (!nextHasThumbnail && !string.IsNullOrWhiteSpace(swatchHex) && !string.Equals(_swatchHex, swatchHex, StringComparison.Ordinal))
        {
            _swatchHex = swatchHex;
            swatchChanged = true;
        }

        _isHydrated = true;

        if (bytesChanged)
        {
            OnPropertyChanged(nameof(ThumbnailPngBytes));
        }

        if (bitmapChanged)
        {
            OnPropertyChanged(nameof(DecodedBitmap));
        }

        if (subtitleChanged)
        {
            OnPropertyChanged(nameof(Subtitle));
        }

        if (swatchChanged)
        {
            OnPropertyChanged(nameof(SwatchHex));
        }

        if (nextHasThumbnail != prevHasThumbnail)
        {
            OnPropertyChanged(nameof(HasThumbnail));
        }

        if (HasSwatch != prevHasSwatch)
        {
            OnPropertyChanged(nameof(HasSwatch));
        }

        if (ShowPlaceholderBadge != prevShowPlaceholder)
        {
            OnPropertyChanged(nameof(ShowPlaceholderBadge));
        }

        if (oldLease != null)
        {
            if (!ReferenceEquals(oldLease, lease))
            {
                oldLease.Dispose();
            }
        }
        else if (oldResidencyKey.HasValue && oldReleaseLease != null)
        {
            oldReleaseLease(oldResidencyKey.Value);
        }
        else if (oldBitmap != null && !ReferenceEquals(oldBitmap, bitmap))
        {
            DisposeBitmapObject(oldBitmap);
        }
    }

    public void ApplyResidentBitmap(
        object? bitmap,
        string? subtitle,
        string? swatchHex,
        ThumbnailCacheKey? residencyKey,
        Action<ThumbnailCacheKey>? onReleaseLease)
    {
        if (_disposed)
        {
            if (residencyKey.HasValue && onReleaseLease != null)
            {
                onReleaseLease(residencyKey.Value);
            }
            else
            {
                DisposeBitmapObject(bitmap);
            }

            return;
        }

        var prevHasThumbnail = HasThumbnail;
        var prevHasSwatch = HasSwatch;
        var prevShowPlaceholder = ShowPlaceholderBadge;
        var oldBitmap = _decodedBitmap;
        var oldLease = _residencyLease;
        var oldResidencyKey = _residencyKey;
        var oldReleaseLease = _onReleaseLease;
        var bytesChanged = false;
        var bitmapChanged = !ReferenceEquals(oldBitmap, bitmap);
        var subtitleChanged = false;
        var swatchChanged = false;

        _decodedBitmap = bitmap;
        _residencyLease = null;
        _residencyKey = residencyKey;
        _onReleaseLease = onReleaseLease;

        if (bitmap != null && _thumbnailPngBytes != null)
        {
            _thumbnailPngBytes = null;
            bytesChanged = true;
        }

        var nextHasThumbnail = HasThumbnail;

        if (!string.IsNullOrWhiteSpace(subtitle) && !string.Equals(_subtitle, subtitle, StringComparison.Ordinal))
        {
            _subtitle = subtitle!;
            subtitleChanged = true;
        }

        if (!nextHasThumbnail && !string.IsNullOrWhiteSpace(swatchHex) && !string.Equals(_swatchHex, swatchHex, StringComparison.Ordinal))
        {
            _swatchHex = swatchHex;
            swatchChanged = true;
        }

        _isHydrated = true;

        if (bytesChanged)
        {
            OnPropertyChanged(nameof(ThumbnailPngBytes));
        }

        if (bitmapChanged)
        {
            OnPropertyChanged(nameof(DecodedBitmap));
        }

        if (subtitleChanged)
        {
            OnPropertyChanged(nameof(Subtitle));
        }

        if (swatchChanged)
        {
            OnPropertyChanged(nameof(SwatchHex));
        }

        if (nextHasThumbnail != prevHasThumbnail)
        {
            OnPropertyChanged(nameof(HasThumbnail));
        }

        if (HasSwatch != prevHasSwatch)
        {
            OnPropertyChanged(nameof(HasSwatch));
        }

        if (ShowPlaceholderBadge != prevShowPlaceholder)
        {
            OnPropertyChanged(nameof(ShowPlaceholderBadge));
        }

        if (oldLease != null)
        {
            oldLease.Dispose();
        }
        else if (oldResidencyKey.HasValue && oldReleaseLease != null)
        {
            oldReleaseLease(oldResidencyKey.Value);
        }
        else if (oldBitmap != null && !ReferenceEquals(oldBitmap, bitmap))
        {
            DisposeBitmapObject(oldBitmap);
        }
    }

    public void ApplyHydratedThumbnail(
        byte[]? pngBytes,
        string? subtitle,
        string? swatchHex)
        => ApplyHydratedThumbnail(pngBytes, subtitle, swatchHex, decodedBitmap: null);

    public void ApplyHydratedThumbnail(
        byte[]? pngBytes,
        string? subtitle,
        string? swatchHex,
        object? decodedBitmap)
    {
        if (_disposed)
        {
            DisposeBitmapObject(decodedBitmap);
            return;
        }

        var prevHasThumbnail = HasThumbnail;
        var prevHasSwatch = HasSwatch;
        var prevShowPlaceholder = ShowPlaceholderBadge;

        var bytesChanged = false;
        var bitmapChanged = false;
        var subtitleChanged = false;
        var swatchChanged = false;
        object? oldBitmapToDispose = null;
        IDisposable? oldLease = null;
        ThumbnailCacheKey? oldResidencyKey = null;
        Action<ThumbnailCacheKey>? oldReleaseLease = null;

        if (pngBytes is { Length: > 0 } && !ReferenceEquals(_thumbnailPngBytes, pngBytes))
        {
            _thumbnailPngBytes = pngBytes;
            bytesChanged = true;
        }

        if (decodedBitmap != null && !ReferenceEquals(_decodedBitmap, decodedBitmap))
        {
            oldBitmapToDispose = _decodedBitmap;
            oldLease = _residencyLease;
            oldResidencyKey = _residencyKey;
            oldReleaseLease = _onReleaseLease;
            _decodedBitmap = decodedBitmap;
            _residencyLease = null;
            _residencyKey = null;
            _onReleaseLease = null;
            bitmapChanged = true;
        }

        var nextHasThumbnail = HasThumbnail;

        if (!string.IsNullOrWhiteSpace(subtitle) && !string.Equals(_subtitle, subtitle, StringComparison.Ordinal))
        {
            _subtitle = subtitle!;
            subtitleChanged = true;
        }

        if (!nextHasThumbnail && !string.IsNullOrWhiteSpace(swatchHex) && !string.Equals(_swatchHex, swatchHex, StringComparison.Ordinal))
        {
            _swatchHex = swatchHex;
            swatchChanged = true;
        }

        _isHydrated = true;

        if (bytesChanged)
        {
            OnPropertyChanged(nameof(ThumbnailPngBytes));
        }

        if (bitmapChanged)
        {
            OnPropertyChanged(nameof(DecodedBitmap));
        }

        if (subtitleChanged)
        {
            OnPropertyChanged(nameof(Subtitle));
        }

        if (swatchChanged)
        {
            OnPropertyChanged(nameof(SwatchHex));
        }

        if (nextHasThumbnail != prevHasThumbnail)
        {
            OnPropertyChanged(nameof(HasThumbnail));
        }

        if (HasSwatch != prevHasSwatch)
        {
            OnPropertyChanged(nameof(HasSwatch));
        }

        if (ShowPlaceholderBadge != prevShowPlaceholder)
        {
            OnPropertyChanged(nameof(ShowPlaceholderBadge));
        }

        if (oldLease != null)
        {
            oldLease.Dispose();
        }
        else if (oldResidencyKey.HasValue && oldReleaseLease != null)
        {
            oldReleaseLease(oldResidencyKey.Value);
        }
        else if (oldBitmapToDispose != null)
        {
            DisposeBitmapObject(oldBitmapToDispose);
        }
    }

    public void ReleaseDecodedBitmap()
    {
        var oldBitmap = _decodedBitmap;
        var oldLease = _residencyLease;
        var oldResidencyKey = _residencyKey;
        var oldReleaseLease = _onReleaseLease;
        if (oldBitmap == null && oldLease == null && !oldResidencyKey.HasValue)
        {
            return;
        }

        var prevHasThumbnail = HasThumbnail;
        var prevHasSwatch = HasSwatch;
        var prevShowPlaceholder = ShowPlaceholderBadge;
        _decodedBitmap = null;
        _residencyLease = null;
        _residencyKey = null;
        _onReleaseLease = null;

        OnPropertyChanged(nameof(DecodedBitmap));
        if (HasThumbnail != prevHasThumbnail)
        {
            OnPropertyChanged(nameof(HasThumbnail));
        }

        if (HasSwatch != prevHasSwatch)
        {
            OnPropertyChanged(nameof(HasSwatch));
        }

        if (ShowPlaceholderBadge != prevShowPlaceholder)
        {
            OnPropertyChanged(nameof(ShowPlaceholderBadge));
        }

        if (oldLease != null)
        {
            oldLease.Dispose();
        }
        else if (oldResidencyKey.HasValue && oldReleaseLease != null)
        {
            oldReleaseLease(oldResidencyKey.Value);
        }
        else if (oldBitmap != null)
        {
            DisposeBitmapObject(oldBitmap);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        ReleaseDecodedBitmap();
        _disposed = true;
    }

    private void DisposeBitmapObject(object? bitmap)
    {
        if (bitmap == null)
        {
            return;
        }

        if (_bitmapDisposer != null)
        {
            _bitmapDisposer(bitmap);
        }
        else if (bitmap is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static string FormatDisplayName(AssetItem item) =>
        !string.IsNullOrWhiteSpace(item.Name) ? item.Name : $"{item.DisplayType} #{item.PathID}";

    private static string FormatTooltipText(string displayName, AssetItem item) =>
        $"{displayName}\nType: {item.DisplayType}\nPathID: {item.PathID}\nSize: {FormatSize(item.FullSize)}";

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
/// Only materializes the rows currently requested by the virtualizing list host, keeping a bounded
/// adaptive row cache and reusing card view models across column-count reflows.
/// </summary>
public sealed class VirtualAssetGalleryRowList : IList, IReadOnlyList<AssetGalleryRowViewModel>, INotifyCollectionChanged, INotifyPropertyChanged, IDisposable
{
    private const int DefaultMaxCachedRows = 48;
    private const int MinCachedRows = 4;

    private static readonly PropertyChangedEventArgs CountChangedArgs = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChangedArgs = new("Item[]");
    private static readonly NotifyCollectionChangedEventArgs ResetChangedArgs = new(NotifyCollectionChangedAction.Reset);

    private readonly VirtualAssetList _source;
    private readonly Func<AssetItem, string> _keySelector;
    private readonly Func<AssetItem, bool> _isSelectedSelector;
    private readonly Action<AssetGalleryCardViewModel>? _onCardCreated;
    private readonly Action<AssetGalleryCardViewModel>? _onCardEvicted;
    private readonly Action<object?>? _bitmapDisposer;

    private int _maxCachedRows = DefaultMaxCachedRows;
    private int _columnsPerRow = 3;
    private double _cardWidth = (double)AssetGalleryTileSize.Medium;
    private double _thumbHeight = 82.0;

    private readonly Dictionary<int, LinkedListNode<(int RowIndex, AssetGalleryRowViewModel Row)>> _rowCache = new(DefaultMaxCachedRows);
    private readonly LinkedList<(int RowIndex, AssetGalleryRowViewModel Row)> _rowLru = new();
    private readonly Dictionary<string, AssetGalleryCardViewModel> _cardReusePool = new(StringComparer.Ordinal);
    private bool _disposed;

    public VirtualAssetGalleryRowList(
        VirtualAssetList source,
        Func<AssetItem, string> keySelector,
        Func<AssetItem, bool> isSelectedSelector,
        Action<AssetGalleryCardViewModel>? onCardCreated = null,
        Action<AssetGalleryCardViewModel>? onCardEvicted = null,
        Action<object?>? bitmapDisposer = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _keySelector = keySelector ?? throw new ArgumentNullException(nameof(keySelector));
        _isSelectedSelector = isSelectedSelector ?? throw new ArgumentNullException(nameof(isSelectedSelector));
        _onCardCreated = onCardCreated;
        _onCardEvicted = onCardEvicted;
        _bitmapDisposer = bitmapDisposer;
        _source.CollectionChanged += OnSourceCollectionChanged;
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public int ColumnsPerRow => _columnsPerRow;
    public double CardWidth => _cardWidth;
    public double ThumbHeight => _thumbHeight;
    public int MaxCachedRows => _maxCachedRows;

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
                AssetGalleryCardViewModel card;
                if (_cardReusePool.Remove(key, out var reused))
                {
                    reused.UpdateItem(item);
                    reused.UpdateDimensions(_cardWidth, _thumbHeight);
                    reused.IsSelected = _isSelectedSelector(item);
                    card = reused;
                }
                else
                {
                    card = new AssetGalleryCardViewModel(
                        item,
                        key,
                        _cardWidth,
                        _thumbHeight,
                        _isSelectedSelector(item),
                        _bitmapDisposer);
                    _onCardCreated?.Invoke(card);
                }

                cards.Add(card);
            }

            var row = new AssetGalleryRowViewModel(rowIndex, cards);
            while (_rowCache.Count >= _maxCachedRows && _rowLru.Last != null)
            {
                EvictLastRow();
            }

            var node = new LinkedListNode<(int, AssetGalleryRowViewModel)>((rowIndex, row));
            _rowLru.AddFirst(node);
            _rowCache[rowIndex] = node;
            return row;
        }
    }

    public void ConfigureCacheCapacity(int maxCachedRows)
    {
        _maxCachedRows = Math.Max(MinCachedRows, maxCachedRows);
        while (_rowCache.Count > _maxCachedRows && _rowLru.Last != null)
        {
            EvictLastRow();
        }
    }

    public void UpdateLayout(int columnsPerRow, double cardWidth, double thumbHeight)
    {
        int clampedCols = Math.Max(1, columnsPerRow);
        if (_columnsPerRow == clampedCols
            && Math.Abs(_cardWidth - cardWidth) < 0.5
            && Math.Abs(_thumbHeight - thumbHeight) < 0.5)
        {
            return;
        }

        _columnsPerRow = clampedCols;
        _cardWidth = cardWidth;
        _thumbHeight = thumbHeight;
        ResetRows(preserveCardsForReflow: true);
    }

    public void TrimReusePool()
    {
        if (_cardReusePool.Count == 0)
        {
            return;
        }

        foreach (var card in _cardReusePool.Values)
        {
            EvictCard(card);
        }

        _cardReusePool.Clear();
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

    public void ForEachMaterializedCard(Action<AssetGalleryCardViewModel> visitor)
    {
        ArgumentNullException.ThrowIfNull(visitor);
        foreach (var entry in _rowLru)
        {
            var cards = entry.Row.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                visitor(cards[i]);
            }
        }
    }

    public void ResetRows() => ResetRows(preserveCardsForReflow: false);

    public void ResetRows(bool preserveCardsForReflow)
    {
        List<AssetGalleryCardViewModel>? cardsToEvict = null;
        if (preserveCardsForReflow)
        {
            foreach (var entry in _rowLru)
            {
                var cards = entry.Row.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var card = cards[i];
                    if (!_cardReusePool.TryAdd(card.UniqueKey, card))
                    {
                        cardsToEvict ??= new List<AssetGalleryCardViewModel>();
                        cardsToEvict.Add(card);
                    }
                }
            }
        }
        else
        {
            cardsToEvict = CollectAllCachedCards();
        }

        _rowCache.Clear();
        _rowLru.Clear();
        PropertyChanged?.Invoke(this, CountChangedArgs);
        PropertyChanged?.Invoke(this, IndexerChangedArgs);
        CollectionChanged?.Invoke(this, ResetChangedArgs);

        if (cardsToEvict != null)
        {
            for (int i = 0; i < cardsToEvict.Count; i++)
            {
                EvictCard(cardsToEvict[i]);
            }
        }
    }

    public void Detach()
    {
        _source.CollectionChanged -= OnSourceCollectionChanged;
        var cardsToEvict = CollectAllCachedCards();
        _rowCache.Clear();
        _rowLru.Clear();
        if (cardsToEvict != null)
        {
            for (int i = 0; i < cardsToEvict.Count; i++)
            {
                EvictCard(cardsToEvict[i]);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Detach();
    }

    private void EvictLastRow()
    {
        var victim = _rowLru.Last;
        if (victim == null)
        {
            return;
        }

        _rowLru.RemoveLast();
        _rowCache.Remove(victim.Value.RowIndex);
        var cards = victim.Value.Row.Cards;
        for (int i = 0; i < cards.Count; i++)
        {
            EvictCard(cards[i]);
        }
    }

    private List<AssetGalleryCardViewModel>? CollectAllCachedCards()
    {
        List<AssetGalleryCardViewModel>? collected = null;
        foreach (var entry in _rowLru)
        {
            var cards = entry.Row.Cards;
            if (cards.Count > 0)
            {
                collected ??= new List<AssetGalleryCardViewModel>();
                for (int i = 0; i < cards.Count; i++)
                {
                    collected.Add(cards[i]);
                }
            }
        }

        if (_cardReusePool.Count > 0)
        {
            collected ??= new List<AssetGalleryCardViewModel>(_cardReusePool.Count);
            foreach (var card in _cardReusePool.Values)
            {
                collected.Add(card);
            }

            _cardReusePool.Clear();
        }

        return collected;
    }

    private void EvictCard(AssetGalleryCardViewModel card)
    {
        _onCardEvicted?.Invoke(card);
        card.Dispose();
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ResetRows(preserveCardsForReflow: false);
    }

    // IList explicit implementation for virtualizing panel compatibility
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
