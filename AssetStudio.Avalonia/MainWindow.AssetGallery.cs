#nullable enable
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly AssetGalleryThumbnailCache _galleryThumbnailCache = new();
    private readonly AssetGalleryUiBitmapLru _galleryBitmapLru = new();
    private readonly SemaphoreSlim _galleryDecodeSemaphore = new(2, 2);
    private readonly ConcurrentDictionary<string, byte> _galleryInFlightKeys = new(StringComparer.Ordinal);
    private VirtualAssetGalleryRowList? _galleryRowList;
    private long _galleryDecodeGeneration;

    private void InitializeAssetGallery()
    {
        if (AssetGalleryListBox == null)
        {
            return;
        }

        _galleryRowList = new VirtualAssetGalleryRowList(
            visibleAssetItems,
            keySelector: BuildGalleryItemKey,
            isSelectedSelector: IsGalleryItemSelected,
            onCardCreated: OnGalleryCardCreated);

        AssetGalleryListBox.ItemsSource = _galleryRowList;
        AssetGalleryListBox.SizeChanged += AssetGalleryListBox_SizeChanged;
        AssetGalleryListBox.ContainerPrepared += AssetGalleryListBox_ContainerPrepared;
        ViewModel.AssetList.PropertyChanged += OnAssetListGalleryPropertyChanged;
        UpdateAssetGalleryLayout();
    }

    private void DisposeAssetGallery()
    {
        Interlocked.Increment(ref _galleryDecodeGeneration);
        ViewModel.AssetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;

        if (AssetGalleryListBox != null)
        {
            AssetGalleryListBox.SizeChanged -= AssetGalleryListBox_SizeChanged;
            AssetGalleryListBox.ContainerPrepared -= AssetGalleryListBox_ContainerPrepared;
            AssetGalleryListBox.ItemsSource = null;
        }

        _galleryRowList?.Detach();
        _galleryRowList = null;
        _galleryInFlightKeys.Clear();
        _galleryThumbnailCache.Clear();
        _galleryBitmapLru.Dispose();
    }

    private void ResetAssetGalleryThumbnails()
    {
        Interlocked.Increment(ref _galleryDecodeGeneration);
        _galleryInFlightKeys.Clear();
        _galleryThumbnailCache.Clear();
        _galleryBitmapLru.Clear();
        _galleryRowList?.ResetRows();
    }

    private void SyncAssetGallerySelection()
    {
        if (ViewModel.AssetList.IsGalleryViewMode)
        {
            _galleryRowList?.SyncSelectionStates();
        }
    }

    private void OnAssetListGalleryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (e.PropertyName is nameof(AssetListViewModel.ViewMode) or nameof(AssetListViewModel.GalleryTileSize))
        {
            UpdateAssetGalleryLayout();
            if (ViewModel.AssetList.IsGalleryViewMode)
            {
                _galleryRowList?.SyncSelectionStates();
            }
        }
    }

    private void AssetGalleryListBox_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (ViewModel.AssetList.IsGalleryViewMode)
        {
            UpdateAssetGalleryLayout();
        }
    }

    private void UpdateAssetGalleryLayout()
    {
        if (_galleryRowList == null || AssetGalleryListBox == null)
        {
            return;
        }

        double cardWidth = ViewModel.AssetList.GalleryCardWidth;
        double thumbHeight = ViewModel.AssetList.GalleryThumbHeight;
        double availableWidth = AssetGalleryListBox.Bounds.Width;
        if (availableWidth <= 10.0)
        {
            availableWidth = AssetListTabContent?.Bounds.Width ?? 420.0;
        }

        const double cardSpacing = 8.0;
        const double scrollbarMargin = 26.0;
        int columns = Math.Max(1, (int)Math.Floor((availableWidth - scrollbarMargin) / (cardWidth + cardSpacing)));
        _galleryRowList.UpdateLayout(columns, cardWidth, thumbHeight);
    }

    private void AssetGalleryListBox_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (!ViewModel.AssetList.IsGalleryViewMode || e.Container is not ListBoxItem { DataContext: AssetGalleryRowViewModel row })
        {
            return;
        }

        for (int i = 0; i < row.Cards.Count; i++)
        {
            HydrateOrQueueGalleryCard(row.Cards[i]);
        }
    }

    private void OnGalleryCardCreated(AssetGalleryCardViewModel card)
    {
        if (!ViewModel.AssetList.IsGalleryViewMode)
        {
            return;
        }

        HydrateOrQueueGalleryCard(card);
    }

    private void HydrateOrQueueGalleryCard(AssetGalleryCardViewModel card)
    {
        if (!AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
        {
            return;
        }

        // Fast O(1) synchronous hit on UI thread
        if (_galleryThumbnailCache.TryGet(card.UniqueKey, out var cached))
        {
            var bmp = _galleryBitmapLru.GetOrCreate(card.UniqueKey, cached.PngBytes);
            card.ApplyHydratedThumbnail(bmp, cached.Subtitle, cached.SwatchHex);
            return;
        }

        if (!_galleryInFlightKeys.TryAdd(card.UniqueKey, 0))
        {
            return;
        }

        var generation = Volatile.Read(ref _galleryDecodeGeneration);
        var assetItem = card.Item;
        var cardKey = card.UniqueKey;

        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                if (IsWindowClosingOrClosed || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                await _galleryDecodeSemaphore.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (IsWindowClosingOrClosed || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                // Memory-less guard: decode only from already-loaded objects or already-open files;
                // never trigger disk opens of closed bundles while rapidly scrolling the gallery.
                AssetStudio.Object? obj = assetItem.Asset;
                if (obj == null && assetItem.Handle != null)
                {
                    if (assetItem.Handle.RealObject != null)
                    {
                        obj = assetItem.Handle.RealObject;
                    }
                    else if (assetItem.Handle.SourceFile != null)
                    {
                        obj = assetsManager.ResolveHandle(assetItem.Handle);
                    }
                }

                if (obj == null)
                {
                    return;
                }

                var decoded = AssetGalleryThumbnailCache.DecodeForObject(obj, AssetGalleryThumbnailCache.DefaultThumbnailSide);
                _galleryThumbnailCache.Put(cardKey, decoded);

                if (IsWindowClosingOrClosed || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                    {
                        return;
                    }

                    var bmp = _galleryBitmapLru.GetOrCreate(cardKey, decoded.PngBytes);
                    card.ApplyHydratedThumbnail(bmp, decoded.Subtitle, decoded.SwatchHex);
                }, DispatcherPriority.Background);
            }
            catch
            {
                // Best-effort thumbnail decode; keep type placeholder card cleanly.
            }
            finally
            {
                if (acquired)
                {
                    _galleryDecodeSemaphore.Release();
                }

                _galleryInFlightKeys.TryRemove(cardKey, out _);
            }
        });
    }

    private void AssetGalleryCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AssetGalleryCardViewModel card })
        {
            return;
        }

        var point = e.GetCurrentPoint(this);
        bool isRightClick = point.Properties.IsRightButtonPressed;
        assetContextItem = card.Item;
        assetContextCellText = card.DisplayName;

        if (!isRightClick || !ReferenceEquals(AssetListDataGrid.SelectedItem, card.Item))
        {
            AssetListDataGrid.SelectedItem = card.Item;
        }

        _galleryRowList?.SyncSelectionStates();

        if (isRightClick && AssetListDataGrid.ContextMenu != null && sender is Control anchor)
        {
            AssetListDataGrid.ContextMenu.Open(anchor);
            e.Handled = true;
        }
    }

    private bool IsGalleryItemSelected(AssetItem item)
    {
        if (AssetListDataGrid.SelectedItem is AssetItem selected)
        {
            if (ReferenceEquals(selected, item))
            {
                return true;
            }

            if (selected.PathID == item.PathID
                && selected.Type == item.Type
                && string.Equals(BuildGalleryItemKey(selected), BuildGalleryItemKey(item), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildGalleryItemKey(AssetItem item)
    {
        if (item.Handle != null && !string.IsNullOrWhiteSpace(item.Handle.UniqueID))
        {
            return item.Handle.UniqueID;
        }

        if (!string.IsNullOrWhiteSpace(item.UniqueID))
        {
            return item.UniqueID;
        }

        if (item.SourceFile != null)
        {
            return AssetHandle.BuildUniqueID(item.SourceFile, item.PathID);
        }

        return $"{item.Type}:{item.PathID}:{item.Name}";
    }
}
