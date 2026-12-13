#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    private readonly SemaphoreSlim _galleryDecodeSemaphore = new(2, 2);
    private readonly ConcurrentDictionary<string, long> _galleryInFlightKeys = new(StringComparer.Ordinal);
    private VirtualAssetGalleryRowList? _galleryRowList;
    private long _galleryDecodeGeneration;
    private volatile bool _isAssetListTabActive;

    private bool IsGalleryActivelyVisible =>
        !IsWindowClosingOrClosed
        && _isAssetListTabActive
        && ViewModel.AssetList.IsGalleryViewMode;

    private void InitializeAssetGallery()
    {
        if (AssetGalleryListBox == null)
        {
            return;
        }

        _isAssetListTabActive = LeftTabControl?.SelectedIndex == 1 || AssetListTabContent?.IsVisible == true;

        _galleryRowList = new VirtualAssetGalleryRowList(
            visibleAssetItems,
            keySelector: BuildGalleryItemKey,
            isSelectedSelector: IsGalleryItemSelected,
            onCardCreated: OnGalleryCardCreated);

        AssetGalleryListBox.ItemsSource = _galleryRowList;
        AssetGalleryListBox.SizeChanged += AssetGalleryListBox_SizeChanged;
        AssetGalleryListBox.ContainerPrepared += AssetGalleryListBox_ContainerPrepared;
        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged += OnLeftTabControlSelectionChangedForGallery;
        }

        ViewModel.AssetList.PropertyChanged += OnAssetListGalleryPropertyChanged;
        UpdateAssetGalleryLayout();
    }

    private void DisposeAssetGallery()
    {
        _isAssetListTabActive = false;
        CancelPendingGalleryDecodes();
        ViewModel.AssetList.PropertyChanged -= OnAssetListGalleryPropertyChanged;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged -= OnLeftTabControlSelectionChangedForGallery;
        }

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
    }

    private void ResetAssetGalleryThumbnails()
    {
        CancelPendingGalleryDecodes();
        _galleryThumbnailCache.Clear();

        if (Dispatcher.UIThread.CheckAccess())
        {
            _galleryRowList?.ResetRows();
        }
        else if (!IsWindowClosingOrClosed)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsWindowClosingOrClosed)
                {
                    _galleryRowList?.ResetRows();
                }
            }, DispatcherPriority.Normal);
        }
    }

    private void CancelPendingGalleryDecodes()
    {
        Interlocked.Increment(ref _galleryDecodeGeneration);
        _galleryInFlightKeys.Clear();
    }

    private void SyncAssetGallerySelection()
    {
        if (ViewModel.AssetList.IsGalleryViewMode)
        {
            _galleryRowList?.SyncSelectionStates();
        }
    }

    private void OnLeftTabControlSelectionChangedForGallery(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        bool isAssetListActive = LeftTabControl?.SelectedIndex == 1;
        bool wasActive = _isAssetListTabActive;
        _isAssetListTabActive = isAssetListActive;

        if (!isAssetListActive)
        {
            CancelPendingGalleryDecodes();
            return;
        }

        if (!wasActive && ViewModel.AssetList.IsGalleryViewMode)
        {
            UpdateAssetGalleryLayout();
            _galleryRowList?.SyncSelectionStates();
            HydrateMaterializedGalleryCards();
        }
    }

    private void OnAssetListGalleryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (e.PropertyName == nameof(AssetListViewModel.ViewMode))
        {
            if (!ViewModel.AssetList.IsGalleryViewMode)
            {
                CancelPendingGalleryDecodes();
            }
            else
            {
                UpdateAssetGalleryLayout();
                _galleryRowList?.SyncSelectionStates();
                HydrateMaterializedGalleryCards();
            }
        }
        else if (e.PropertyName == nameof(AssetListViewModel.GalleryTileSize))
        {
            CancelPendingGalleryDecodes();
            UpdateAssetGalleryLayout();
            if (ViewModel.AssetList.IsGalleryViewMode)
            {
                _galleryRowList?.SyncSelectionStates();
                HydrateMaterializedGalleryCards();
            }
        }
    }

    private void HydrateMaterializedGalleryCards()
    {
        if (!IsGalleryActivelyVisible || _galleryRowList == null)
        {
            return;
        }

        _galleryRowList.ForEachMaterializedCard(card =>
        {
            if (!card.HasThumbnail && !card.HasSwatch)
            {
                HydrateOrQueueGalleryCard(card);
            }
        });
    }

    private void AssetGalleryListBox_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (IsGalleryActivelyVisible)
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
        if (!IsGalleryActivelyVisible || e.Container is not ListBoxItem { DataContext: AssetGalleryRowViewModel row })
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
        if (!IsGalleryActivelyVisible)
        {
            return;
        }

        HydrateOrQueueGalleryCard(card);
    }

    private void HydrateOrQueueGalleryCard(AssetGalleryCardViewModel card)
    {
        if (!IsGalleryActivelyVisible || !AssetGalleryThumbnailCache.SupportsVisualThumbnail(card.AssetType))
        {
            return;
        }

        // Fast O(1) synchronous hit on UI thread
        if (_galleryThumbnailCache.TryGet(card.UniqueKey, out var cached))
        {
            card.ApplyHydratedThumbnail(cached.PngBytes, cached.Subtitle, cached.SwatchHex);
            return;
        }

        var generation = Volatile.Read(ref _galleryDecodeGeneration);
        if (!_galleryInFlightKeys.TryAdd(card.UniqueKey, generation))
        {
            return;
        }

        var assetItem = card.Item;
        var cardKey = card.UniqueKey;

        _ = Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                if (!IsGalleryActivelyVisible || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                await _galleryDecodeSemaphore.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (!IsGalleryActivelyVisible || Volatile.Read(ref _galleryDecodeGeneration) != generation)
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

                if (obj == null || !IsGalleryActivelyVisible || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                var decoded = AssetGalleryThumbnailCache.DecodeForObject(obj, AssetGalleryThumbnailCache.DefaultThumbnailSide);

                if (Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                _galleryThumbnailCache.Put(cardKey, decoded);

                if (!IsGalleryActivelyVisible || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsGalleryActivelyVisible || Volatile.Read(ref _galleryDecodeGeneration) != generation)
                    {
                        return;
                    }

                    card.ApplyHydratedThumbnail(decoded.PngBytes, decoded.Subtitle, decoded.SwatchHex);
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

                _galleryInFlightKeys.TryRemove(new KeyValuePair<string, long>(cardKey, generation));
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
