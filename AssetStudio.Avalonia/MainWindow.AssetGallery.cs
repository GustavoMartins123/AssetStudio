#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void InitializeAssetGallery()
    {
        if (AssetGalleryListBox == null)
        {
            return;
        }

        bool isAssetListTabActive = LeftTabControl?.SelectedIndex == 1 || AssetListTabContent?.IsVisible == true;
        AssetGalleryListBox.ItemsSource = SelectionCoordinator.InitializeGallery(isAssetListTabActive);
        AssetGalleryListBox.SizeChanged += AssetGalleryListBox_SizeChanged;
        AssetGalleryListBox.ContainerPrepared += AssetGalleryListBox_ContainerPrepared;
        AssetGalleryListBox.ContainerClearing += AssetGalleryListBox_ContainerClearing;
        AssetGalleryListBox.DetachedFromVisualTree += AssetGalleryListBox_DetachedFromVisualTree;
        AssetGalleryListBox.Unloaded += AssetGalleryListBox_Unloaded;
        AssetGalleryListBox.AddHandler(KeyDownEvent, AssetGalleryListBox_KeyDown, RoutingStrategies.Tunnel);
        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged += OnLeftTabControlSelectionChangedForGallery;
        }
    }

    private void DisposeAssetGallery()
    {
        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged -= OnLeftTabControlSelectionChangedForGallery;
        }

        if (AssetGalleryListBox != null)
        {
            AssetGalleryListBox.SizeChanged -= AssetGalleryListBox_SizeChanged;
            AssetGalleryListBox.ContainerPrepared -= AssetGalleryListBox_ContainerPrepared;
            AssetGalleryListBox.ContainerClearing -= AssetGalleryListBox_ContainerClearing;
            AssetGalleryListBox.DetachedFromVisualTree -= AssetGalleryListBox_DetachedFromVisualTree;
            AssetGalleryListBox.Unloaded -= AssetGalleryListBox_Unloaded;
            AssetGalleryListBox.RemoveHandler(KeyDownEvent, AssetGalleryListBox_KeyDown);
            AssetGalleryListBox.ItemsSource = null;
        }

        DetachGalleryScrollViewer();
        _uiVirtualizationState.GallerySelectionAnchorIndex = -1;
        _assetSelectionCoordinator?.Dispose();
    }

    private void ResetAssetGalleryThumbnails()
        => _assetSelectionCoordinator?.ResetGalleryThumbnails();

    private void SyncAssetGallerySelection()
        => _assetSelectionCoordinator?.SyncGallerySelection();

    private ScrollViewer? GetCachedGalleryScrollViewer()
    {
        if (AssetGalleryListBox == null)
        {
            DetachGalleryScrollViewer();
            return null;
        }

        if (_uiVirtualizationState.CachedGalleryScrollViewer == null)
        {
            _uiVirtualizationState.CachedGalleryScrollViewer = FindVisualChild<ScrollViewer>(AssetGalleryListBox);
            if (_uiVirtualizationState.CachedGalleryScrollViewer != null && !_uiVirtualizationState.GalleryScrollHooksAttached)
            {
                _uiVirtualizationState.CachedGalleryScrollViewer.ScrollChanged += GalleryScrollViewer_ScrollChanged;
                _uiVirtualizationState.GalleryScrollHooksAttached = true;
            }
        }

        return _uiVirtualizationState.CachedGalleryScrollViewer;
    }

    private void DetachGalleryScrollViewer()
    {
        if (_uiVirtualizationState.CachedGalleryScrollViewer != null)
        {
            if (_uiVirtualizationState.GalleryScrollHooksAttached)
            {
                _uiVirtualizationState.CachedGalleryScrollViewer.ScrollChanged -= GalleryScrollViewer_ScrollChanged;
            }

            _uiVirtualizationState.CachedGalleryScrollViewer = null;
        }

        _uiVirtualizationState.GalleryScrollHooksAttached = false;
    }

    private double EstimateGalleryRowHeight(int approxFirstRow)
    {
        const double itemBottomMargin = 6.0;
        double fallbackRowHeight = Math.Max(64.0, ViewModel.AssetList.GalleryThumbHeight + 56.0);
        if (AssetGalleryListBox == null)
        {
            return fallbackRowHeight;
        }

        var container = AssetGalleryListBox.ContainerFromIndex(approxFirstRow);
        if (container is Control { Bounds.Height: > 10.0 } realized)
        {
            return realized.Bounds.Height + itemBottomMargin;
        }

        return fallbackRowHeight;
    }

    private void GalleryScrollViewer_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || !ViewModel.AssetList.IsGalleryViewMode || sender is not ScrollViewer sv)
        {
            return;
        }

        var rowList = _assetSelectionCoordinator?.GalleryRowList;
        if (rowList == null || rowList.Count == 0)
        {
            return;
        }

        double verticalOffset = Math.Max(0.0, sv.Offset.Y);
        double viewportHeight = Math.Max(0.0, sv.Viewport.Height);
        double fallbackRowHeight = Math.Max(64.0, ViewModel.AssetList.GalleryThumbHeight + 56.0);
        int approxFirst = Math.Clamp((int)Math.Floor(verticalOffset / fallbackRowHeight), 0, rowList.Count - 1);
        double rowHeight = EstimateGalleryRowHeight(approxFirst);
        int firstVisibleRow = Math.Clamp((int)Math.Floor(verticalOffset / rowHeight), 0, rowList.Count - 1);
        int lastVisibleRow = Math.Clamp(
            (int)Math.Floor((verticalOffset + Math.Max(rowHeight, viewportHeight) - 1.0) / rowHeight),
            firstVisibleRow,
            rowList.Count - 1);

        _assetSelectionCoordinator?.HandleGalleryScrollChanged(
            firstVisibleRow,
            lastVisibleRow,
            verticalOffset,
            viewportHeight,
            rowHeight);
    }

    private int GetGalleryVisibleRowCount()
    {
        var sv = GetCachedGalleryScrollViewer();
        double viewportHeight = sv?.Viewport.Height ?? AssetGalleryListBox?.Bounds.Height ?? 0.0;
        if (viewportHeight <= 10.0)
        {
            viewportHeight = AssetListTabContent?.Bounds.Height ?? 480.0;
        }

        double estimatedRowHeight = Math.Max(64.0, ViewModel.AssetList.GalleryThumbHeight + 48.0);
        return Math.Max(2, (int)Math.Ceiling(viewportHeight / estimatedRowHeight));
    }

    internal void ScrollGalleryItemIntoView(AssetItem item)
    {
        if (AssetGalleryListBox == null || item == null)
        {
            return;
        }

        var rowList = SelectionCoordinator.GalleryRowList;
        if (rowList == null || rowList.Count == 0)
        {
            return;
        }

        int itemIndex = visibleAssetItems.IndexOf(item);
        if (itemIndex < 0)
        {
            return;
        }

        int cols = Math.Max(1, rowList.ColumnsPerRow);
        int rowIndex = itemIndex / cols;
        if ((uint)rowIndex < (uint)rowList.Count)
        {
            AssetGalleryListBox.ScrollIntoView(rowList[rowIndex]);
        }
    }

    private double GetGalleryAvailableWidth()
    {
        double availableWidth = AssetGalleryListBox?.Bounds.Width ?? 0.0;
        if (availableWidth <= 10.0)
        {
            availableWidth = AssetListTabContent?.Bounds.Width ?? AssetSelectionCoordinator.DefaultGalleryAvailableWidth;
        }

        return availableWidth;
    }

    private void OnLeftTabControlSelectionChangedForGallery(object? sender, SelectionChangedEventArgs e)
        => SelectionCoordinator.HandleAssetListTabActiveChanged(LeftTabControl?.SelectedIndex == 1);

    private void AssetGalleryListBox_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        _ = GetCachedGalleryScrollViewer();
        SelectionCoordinator.HandleGalleryViewportResized();
    }

    private void AssetGalleryListBox_DetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        => DetachGalleryScrollViewer();

    private void AssetGalleryListBox_Unloaded(object? sender, RoutedEventArgs e)
        => DetachGalleryScrollViewer();

    private void AssetGalleryListBox_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        _ = GetCachedGalleryScrollViewer();
        if (e.Container is ListBoxItem { DataContext: AssetGalleryRowViewModel row })
        {
            SelectionCoordinator.HandleGalleryRowPrepared(row);
        }
    }

    private void AssetGalleryListBox_ContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is ListBoxItem { DataContext: AssetGalleryRowViewModel row })
        {
            SelectionCoordinator.HandleGalleryRowCleared(row);
        }
    }

    private void AssetGalleryListBox_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(AssetGalleryListBox).Properties.IsRightButtonPressed)
        {
            assetContextItem = null;
            assetContextCellText = string.Empty;
            _uiVirtualizationState.SuppressNextEmptyAssetListContextMenu = true;
        }
    }

    private void AssetGalleryCard_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AssetGalleryCardViewModel card })
        {
            return;
        }

        bool isRightClick = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
        var modifiers = e.KeyModifiers;
        bool isCtrl = modifiers.HasFlag(KeyModifiers.Control);
        bool isShift = modifiers.HasFlag(KeyModifiers.Shift);

        assetContextItem = card.Item;
        assetContextCellText = card.DisplayName;

        int clickedIndex = visibleAssetItems.IndexOf(card.Item);

        if (isRightClick)
        {
            _uiVirtualizationState.SuppressNextEmptyAssetListContextMenu = false;
            var selectedItems = AssetListDataGrid.SelectedItems;
            if (selectedItems == null || !selectedItems.Contains(card.Item))
            {
                ApplyGallerySelection(new[] { card.Item }, card.Item, triggerSelectionChanged: false);
                _uiVirtualizationState.GallerySelectionAnchorIndex = clickedIndex;
            }
            else
            {
                SyncAssetGallerySelection();
            }

            AssetGalleryListBox?.Focus();
            e.Handled = true;
            return;
        }

        if (isShift && _uiVirtualizationState.GallerySelectionAnchorIndex >= 0 && clickedIndex >= 0)
        {
            int start = Math.Min(_uiVirtualizationState.GallerySelectionAnchorIndex, clickedIndex);
            int end = Math.Max(_uiVirtualizationState.GallerySelectionAnchorIndex, clickedIndex);
            var range = new List<AssetItem>(end - start + 1);
            for (int i = start; i <= end && i < visibleAssetItems.Count; i++)
            {
                range.Add(visibleAssetItems[i]);
            }

            ApplyGallerySelection(range, card.Item, triggerSelectionChanged: true);
        }
        else if (isCtrl)
        {
            var current = new List<AssetItem>();
            if (AssetListDataGrid.SelectedItems != null)
            {
                foreach (var entry in AssetListDataGrid.SelectedItems)
                {
                    if (entry is AssetItem existing)
                    {
                        current.Add(existing);
                    }
                }
            }

            int existingIdx = -1;
            for (int i = 0; i < current.Count; i++)
            {
                if (ReferenceEquals(current[i], card.Item))
                {
                    existingIdx = i;
                    break;
                }
            }

            AssetItem? nextPrimary;
            if (existingIdx >= 0)
            {
                current.RemoveAt(existingIdx);
                nextPrimary = current.Count > 0 ? current[^1] : null;
            }
            else
            {
                current.Add(card.Item);
                nextPrimary = card.Item;
            }

            ApplyGallerySelection(current, nextPrimary, triggerSelectionChanged: true);
            _uiVirtualizationState.GallerySelectionAnchorIndex = clickedIndex;
        }
        else
        {
            ApplyGallerySelection(new[] { card.Item }, card.Item, triggerSelectionChanged: true);
            _uiVirtualizationState.GallerySelectionAnchorIndex = clickedIndex;
        }

        AssetGalleryListBox?.Focus();
    }

    private void AssetGalleryListBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (!ViewModel.AssetList.IsGalleryViewMode || visibleAssetItems.Count == 0)
        {
            return;
        }

        var rowList = SelectionCoordinator.GalleryRowList;
        int cols = Math.Max(1, rowList?.ColumnsPerRow ?? 1);
        int totalCount = visibleAssetItems.Count;

        AssetItem? currentItem = AssetListDataGrid.SelectedItem as AssetItem ?? ViewModel.AssetList.PrimarySelectedItem;
        int currentIndex = currentItem != null ? visibleAssetItems.IndexOf(currentItem) : -1;
        if (currentIndex < 0 && _uiVirtualizationState.GallerySelectionAnchorIndex >= 0 && _uiVirtualizationState.GallerySelectionAnchorIndex < totalCount)
        {
            currentIndex = _uiVirtualizationState.GallerySelectionAnchorIndex;
        }

        if (e.Key == Key.Enter)
        {
            if (currentIndex >= 0 && currentIndex < totalCount)
            {
                var target = visibleAssetItems[currentIndex];
                QueuePreviewAsset(target, immediate: true);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Space)
        {
            if (currentIndex >= 0 && currentIndex < totalCount)
            {
                var target = visibleAssetItems[currentIndex];
                if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    var current = new List<AssetItem>();
                    if (AssetListDataGrid.SelectedItems != null)
                    {
                        foreach (var entry in AssetListDataGrid.SelectedItems)
                        {
                            if (entry is AssetItem existing)
                            {
                                current.Add(existing);
                            }
                        }
                    }

                    bool removed = current.RemoveAll(x => ReferenceEquals(x, target)) > 0;
                    if (!removed)
                    {
                        current.Add(target);
                    }

                    ApplyGallerySelection(current, current.Count > 0 ? current[^1] : null, triggerSelectionChanged: true);
                }
                else
                {
                    ApplyGallerySelection(new[] { target }, target, triggerSelectionChanged: true);
                }

                e.Handled = true;
            }
            return;
        }

        int nextIndex = e.Key switch
        {
            Key.Left => currentIndex < 0 ? 0 : Math.Max(0, currentIndex - 1),
            Key.Right => currentIndex < 0 ? 0 : Math.Min(totalCount - 1, currentIndex + 1),
            Key.Up => currentIndex < 0 ? 0 : Math.Max(0, currentIndex - cols),
            Key.Down => currentIndex < 0 ? 0 : Math.Min(totalCount - 1, currentIndex + cols),
            Key.Home => 0,
            Key.End => totalCount - 1,
            _ => -1
        };

        if (nextIndex < 0 || nextIndex >= totalCount)
        {
            return;
        }

        var nextItem = visibleAssetItems[nextIndex];
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _uiVirtualizationState.GallerySelectionAnchorIndex >= 0)
        {
            int start = Math.Min(_uiVirtualizationState.GallerySelectionAnchorIndex, nextIndex);
            int end = Math.Max(_uiVirtualizationState.GallerySelectionAnchorIndex, nextIndex);
            var range = new List<AssetItem>(end - start + 1);
            for (int i = start; i <= end && i < totalCount; i++)
            {
                range.Add(visibleAssetItems[i]);
            }

            ApplyGallerySelection(range, nextItem, triggerSelectionChanged: true);
        }
        else
        {
            _uiVirtualizationState.GallerySelectionAnchorIndex = nextIndex;
            ApplyGallerySelection(new[] { nextItem }, nextItem, triggerSelectionChanged: true);
        }

        ScrollGalleryItemIntoView(nextItem);
        e.Handled = true;
    }

    private void ApplyGallerySelection(IReadOnlyList<AssetItem> items, AssetItem? primaryItem, bool triggerSelectionChanged)
    {
        var selectedItems = AssetListDataGrid.SelectedItems;
        var previousRefreshing = isRefreshingFilterList;
        isRefreshingFilterList = true;
        try
        {
            if (selectedItems != null)
            {
                if (items.Count == 0)
                {
                    if (selectedItems.Count > 0)
                    {
                        selectedItems.Clear();
                    }
                    AssetListDataGrid.SelectedItem = null;
                }
                else if (items.Count == 1)
                {
                    if (selectedItems.Count > 1)
                    {
                        selectedItems.Clear();
                    }
                    AssetListDataGrid.SelectedItem = items[0];
                }
                else
                {
                    selectedItems.Clear();
                    for (int i = 0; i < items.Count; i++)
                    {
                        selectedItems.Add(items[i]);
                    }
                }
            }
            else
            {
                AssetListDataGrid.SelectedItem = primaryItem;
            }
        }
        finally
        {
            isRefreshingFilterList = previousRefreshing;
        }

        AssetSelectionCoordinator.CaptureSelectionToViewModel(ViewModel.AssetList, items, primaryItem);
        SyncAssetGallerySelection();

        if (triggerSelectionChanged)
        {
            AssetListDataGrid_SelectionChanged(AssetListDataGrid, null!);
        }
    }
}
