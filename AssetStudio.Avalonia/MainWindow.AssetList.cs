using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private CancellationTokenSource? listSearchDebounce;
    private bool isSorting;

    private bool isRefreshingFilterList
    {
        get => ViewModel.AssetList.IsRefreshing;
        set => ViewModel.AssetList.IsRefreshing = value;
    }

    private bool _isArenaAssetListMode
    {
        get => ViewModel.AssetList.IsArenaMode;
        set
        {
            if (value)
            {
                ViewModel.AssetList.BeginArenaMode(assetsManager.ProjectIndex);
            }
            else
            {
                ViewModel.AssetList.ResetArenaState();
            }
        }
    }

    private int ExportableAssetCount => ViewModel.AssetList.TotalAssetCount;
    private int VisibleAssetCount => ViewModel.AssetList.VisibleAssetCount;

    private async void ListSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        PrioritizeUserInteraction();
        listSearchDebounce?.Cancel();
        var debounce = new CancellationTokenSource();
        listSearchDebounce = debounce;

        try
        {
            await Task.Delay(800, debounce.Token);
            if (!debounce.IsCancellationRequested)
            {
                PrioritizeUserInteraction();
                await FilterAssetListAsync(debounce.Token);
            }
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void AssetListDataGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (isSorting) return;
        PrioritizeUserInteraction();
        isSorting = true;
        try
        {
            var column = e.Column;
            if (column == null) return;

            var sortMember = column.SortMemberPath ?? column.Header?.ToString();
            if (string.IsNullOrEmpty(sortMember)) return;

            if (assetListSortMember == sortMember)
            {
                assetListSortDescending = !assetListSortDescending;
            }
            else
            {
                assetListSortMember = sortMember;
                assetListSortDescending = false;
            }

            await ApplyAssetListSortAsync();
            UpdateAssetListSortHeaderIndicators();
        }
        catch (Exception ex)
        {
            Logger.Error("Error sorting asset list", ex);
            StatusStripUpdate("Error sorting asset list. See error log.");
        }
        finally
        {
            isSorting = false;
        }
    }

    private void AssetListDataGrid_CellPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        var row = e.Row;
        if (row?.DataContext is not AssetItem item)
        {
            assetContextItem = null;
            assetContextCellText = string.Empty;
            return;
        }

        assetContextItem = item;
        var column = e.Column;
        assetContextCellText = GetAssetCellText(item, column?.SortMemberPath ?? column?.Header?.ToString());

        var isRightButton = e.PointerPressedEventArgs?
            .GetCurrentPoint(AssetListDataGrid)
            .Properties
            .IsRightButtonPressed == true;
        var selectedItems = AssetListDataGrid.SelectedItems;
        if (isRightButton && selectedItems != null && !selectedItems.Contains(item))
        {
            AssetListDataGrid.SelectedItem = item;
        }
    }

    private void AssetListContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        var selectedAssets = GetSelectedAssets();
        var singleSelected = selectedAssets.Count == 1;
        var hasModelWithClips = Services.BatchAnimationExportHelper.CanExportSelectionWithAnimationClips(selectedAssets);
        var hasModelGroupTarget = selectedAssets.Any(x => x.Type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar);

        goToSceneHierarchyMenuItem.IsVisible = singleSelected && selectedAssets[0].TreeNode != null;
        showOriginalFileMenuItem.IsVisible = singleSelected;
        editTextAssetCopyContextMenuItem.IsVisible = singleSelected && selectedAssets[0].Type == ClassIDType.TextAsset;
        editTexture2DCopyContextMenuItem.IsVisible = singleSelected && selectedAssets[0].Type == ClassIDType.Texture2D;
        editMonoBehaviourCopyContextMenuItem.IsVisible = singleSelected && selectedAssets[0].Type == ClassIDType.MonoBehaviour;
        editMeshCopyContextMenuItem.IsVisible = singleSelected && selectedAssets[0].Type == ClassIDType.Mesh;
        exportAnimatorWithSelectedAnimationClipMenuItem.IsVisible = hasModelWithClips;
        exportModelGroupFbxMenuItem.IsVisible = hasModelGroupTarget;
    }

    private async Task CopyAssetCellTextCommandHandlerAsync()
    {
        var text = assetContextCellText;
        if (string.IsNullOrEmpty(text) && AssetListDataGrid.SelectedItem is AssetItem item)
        {
            text = item.Name;
        }

        if (await ViewModel.DialogService.CopyTextToClipboardAsync(text))
        {
            StatusStripUpdate("Copied asset cell text.");
        }
    }

    private Task ShowOriginalFileCommandHandlerAsync()
    {
        var item = assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem;
        if (item == null) return Task.CompletedTask;
        ShowOriginalFile(item);
        return Task.CompletedTask;
    }

    private void SyncFilterInputsToAssetListViewModel()
    {
        ViewModel.AssetList.SearchText = listSearch?.Text?.Trim() ?? string.Empty;
        if (filterTypeAll.IsChecked == true)
        {
            ViewModel.AssetList.SelectAllClassTypes();
        }
        else
        {
            var selectedTypes = GetFilterTypeItems()
                .Where(x => x.IsChecked == true && x.Tag is ClassIDType)
                .Select(x => (ClassIDType)x.Tag!);
            ViewModel.AssetList.SetSelectedClassTypes(selectedTypes);
        }
    }

    private AssetSelectionKey CaptureDataGridSelectionToViewModel()
    {
        AssetSelectionKey oldSelectedKey = default;
        if (AssetListDataGrid.SelectedItems != null)
        {
            var primary = AssetListDataGrid.SelectedItem as AssetItem;
            AssetListViewModel.TryGetAssetSelectionKey(primary, out oldSelectedKey);
            ViewModel.AssetList.SetSelection(AssetListDataGrid.SelectedItems.OfType<AssetItem>(), primary);
        }
        else
        {
            ViewModel.AssetList.ClearSelection();
        }

        return oldSelectedKey;
    }

    private void RestoreDataGridSelectionFromViewModel()
    {
        var selectedItems = AssetListDataGrid.SelectedItems;
        if (selectedItems == null)
        {
            return;
        }

        var vmSelected = ViewModel.AssetList.SelectedItems;
        var vmKeys = ViewModel.AssetList.SelectedKeys;
        if (vmKeys.Count == 0)
        {
            return;
        }

        if (selectedItems.Count > 0 && !_isArenaAssetListMode)
        {
            var preservedCount = 0;
            foreach (var item in selectedItems.OfType<AssetItem>())
            {
                if (AssetListViewModel.TryGetAssetSelectionKey(item, out var key) && vmKeys.Contains(key))
                {
                    preservedCount++;
                }
            }

            if (preservedCount == vmKeys.Count || preservedCount == selectedItems.Count)
            {
                return;
            }
        }

        if (vmSelected.Count == 0 && selectedItems.Count == 0)
        {
            return;
        }

        selectedItems.Clear();
        for (var i = 0; i < vmSelected.Count; i++)
        {
            selectedItems.Add(vmSelected[i]);
        }
    }

    private async Task FilterAssetListAsync(CancellationToken token)
    {
        SyncFilterInputsToAssetListViewModel();
        var oldSelectedKey = CaptureDataGridSelectionToViewModel();

        // Find scroll viewer and save scroll offset
        var scrollViewer = FindVisualChild<ScrollViewer>(AssetListDataGrid);
        var scrollOffset = scrollViewer?.Offset ?? default;

        try
        {
            if (await TryApplyAdvancedInlineAssetListFilterAsync(ViewModel.AssetList.SearchText, token))
            {
                return;
            }

            var applied = await ViewModel.AssetList.FilterAsync(token);
            if (!applied)
            {
                return;
            }

            isRefreshingFilterList = true;
            try
            {
                EnsureAssetListItemsSource();
                RestoreDataGridSelectionFromViewModel();
                StatusStripUpdate(ViewModel.AssetList.StatusSummary);
            }
            finally
            {
                isRefreshingFilterList = false;
            }

            // Restore scroll position
            if (scrollViewer != null && scrollOffset != default)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    scrollViewer.Offset = scrollOffset;
                }, DispatcherPriority.Background);
            }

            // Trigger selection changed logic if the selected item actually changed
            var newSelectedItem = AssetListDataGrid.SelectedItem as AssetItem;
            if (newSelectedItem != null)
            {
                UpdatePreloadWindow(newSelectedItem);
            }
            else
            {
                lock (preloaderLock)
                {
                    preloaderCts?.Cancel();
                }
            }
            AssetListViewModel.TryGetAssetSelectionKey(newSelectedItem, out var newSelectedKey);
            if (newSelectedKey != oldSelectedKey)
            {
                SyncAssetGallerySelection();
                _currentlySelectedUniqueID = AssetListViewModel.GetAssetUniqueKey(newSelectedItem);
                if (newSelectedItem != null)
                {
                    if (RightTabControl.SelectedIndex == 1)
                    {
                        _ = UpdateDumpForSelectedAsset();
                    }
                    else if (RightTabControl.SelectedIndex == 2)
                    {
                        _ = UpdateReferencesForActiveSelectionAsync();
                    }
                    else if (RightTabControl.SelectedIndex == 3)
                    {
                        _ = UpdateScriptForActiveSelectionAsync();
                    }
                    QueuePreviewAsset(newSelectedItem);
                }
                else
                {
                    _dumpRequestCoordinator.CancelCurrent();
                    _referencesRequestCoordinator.CancelCurrent();
                    _scriptRequestCoordinator.CancelCurrent();
                    PreviewSession.DumpTextContent = string.Empty;
                    PreviewSession.ClearReferences();
                    PreviewSession.ClearScript();
                    CancelPendingPreview();
                    if (!ViewModel.Scene3DPreview.IsSceneModeActive
                        && !ViewModel.Scene3DPreview.IsLoading
                        && !ViewModel.Live2DPreview.IsActive
                        && !IsUiOrParticlePreviewActive)
                    {
                        ClearPreview("Preview Panel");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Task canceled, ignore
        }
        catch (Exception ex)
        {
            Logger.Error("Error filtering asset list", ex);
            StatusStripUpdate("Error filtering asset list. See error log.");
        }
    }

    private async Task ApplyAssetListSortAsync()
    {
        CaptureDataGridSelectionToViewModel();

        try
        {
            var applied = await ViewModel.AssetList.ApplySortAsync();
            if (!applied)
            {
                return;
            }

            isRefreshingFilterList = true;
            try
            {
                EnsureAssetListItemsSource();
                RestoreDataGridSelectionFromViewModel();
                StatusStripUpdate(ViewModel.AssetList.StatusSummary);
            }
            finally
            {
                isRefreshingFilterList = false;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error sorting asset list", ex);
            StatusStripUpdate("Error sorting asset list. See error log.");
        }
    }

    private bool TryMarkExportableArenaIndex(int arenaIndex) => ViewModel.AssetList.TryMarkExportableArenaIndex(arenaIndex);

    private void ResetArenaAssetListState() => ViewModel.AssetList.ResetArenaState();

    private void CancelPendingArenaCoalescedSort() => ViewModel.AssetList.CancelPendingArenaCoalescedSort();

    private int[] SnapshotExportableArenaIndices() => ViewModel.AssetList.SnapshotExportableArenaIndices();

    private int[] SnapshotVisibleArenaIndices() => ViewModel.AssetList.SnapshotVisibleArenaIndices();

    private AssetItem MaterializeArenaAssetItem(int arenaIndex) => ViewModel.AssetList.MaterializeArenaAssetItem(arenaIndex);

    private List<AssetItem> MaterializeArenaAssetItems(IReadOnlyList<int> indices) => ViewModel.AssetList.MaterializeArenaAssetItems(indices);

    private static bool IsIdentityArenaIndices(int[] indices, int count) => AssetListViewModel.IsIdentityArenaIndices(indices, count);

    private static bool IsStrictlyIncreasingIndices(int[] indices, int count) => AssetListViewModel.IsStrictlyIncreasingIndices(indices, count);

    private void ApplyVisibleArenaIndices(int[] indices, int count, bool isStrictlyIncreasing, bool isIdentity)
    {
        EnsureAssetListItemsSource();
        ViewModel.AssetList.ApplyVisibleArenaIndices(indices, count, isStrictlyIncreasing, isIdentity);
    }

    private static bool AssetMatchesClassFilter(AssetItem item, AssetClassItem classFilter)
    {
        return AssetListQuery.MatchesClassFilter(item, classFilter);
    }

    private static List<AssetItem> SortAssetList(IEnumerable<AssetItem>? assets, string? sortMember, bool descending)
    {
        return AssetListQuery.Sort(assets, sortMember, descending);
    }

    private static int CompareAssetItems(AssetItem? left, AssetItem? right, string sortMember, bool descending)
    {
        return AssetListQuery.Compare(left, right, AssetListQuery.ResolveSortKey(sortMember), descending);
    }

    private static string GetAssetCellText(AssetItem item, string? member)
    {
        return member switch
        {
            "Container" => item.Container ?? string.Empty,
            "DisplayType" or "Type" => item.DisplayType ?? string.Empty,
            "PathID" => item.PathIDString ?? string.Empty,
            "FullSize" or "Size" => item.FullSize.ToString(CultureInfo.InvariantCulture),
            _ => item.Name ?? string.Empty
        };
    }

    private void ReplaceVisibleAssets(IReadOnlyList<AssetItem>? items)
    {
        EnsureAssetListItemsSource();
        ViewModel.AssetList.ReplaceVisibleEagerAssets(items);
    }

    private void ReplaceVisibleAssetsOwned(List<AssetItem> ownedItems)
    {
        EnsureAssetListItemsSource();
        ViewModel.AssetList.ReplaceVisibleEagerAssetsOwned(ownedItems);
    }

    private void SyncExportableAssetHandleIds()
    {
        ViewModel.AssetList.SyncExportableAssetHandleIds();
    }

    private void ApplyExportableAssetIndexes(BuildAssetStructuresResult result)
    {
        lazyAssetItemsByHandleId = result.LazyAssetItemsByHandleId ?? new Dictionary<AssetHandleKey, AssetItem>();
        exportableAssetHandleIds = result.ExportableAssetHandleIds ?? new HashSet<AssetHandleKey>();
        exportableAssetTypes = result.ExportableAssetTypes ?? new HashSet<ClassIDType>();
    }

    private void EnsureAssetListItemsSource()
    {
        if (!ReferenceEquals(AssetListDataGrid.ItemsSource, visibleAssetItems))
        {
            AssetListDataGrid.ItemsSource = visibleAssetItems;
        }
    }

    private void UpdateAssetListSortHeaderIndicators()
    {
        foreach (var column in AssetListDataGrid.Columns)
        {
            var sortMember = column.SortMemberPath ?? column.Header?.ToString();
            var baseHeader = sortMember switch
            {
                "Name" => "Name",
                "Container" => "Container",
                "DisplayType" or "Type" => "Type",
                "PathID" => "PathID",
                "FullSize" or "Size" => "Size",
                _ => column.Header?.ToString() ?? string.Empty
            };

            column.Header = sortMember == assetListSortMember
                ? $"{baseHeader} {(assetListSortDescending ? "(desc)" : "(asc)")}"
                : baseHeader;
        }
    }

    private void AppendFilteredAssetsToVisible(List<AssetItem> newItems)
    {
        if (newItems == null || newItems.Count == 0) return;

        EnsureAssetListItemsSource();
        SyncFilterInputsToAssetListViewModel();
        ViewModel.AssetList.AppendFilteredEagerAssetsToVisible(newItems);
        StatusStripUpdate(ViewModel.AssetList.StatusSummary);
    }

    private void AppendFilteredArenaIndicesToVisible(List<int> newArenaIndices)
    {
        if (newArenaIndices == null || newArenaIndices.Count == 0)
        {
            return;
        }

        EnsureAssetListItemsSource();
        SyncFilterInputsToAssetListViewModel();
        ViewModel.AssetList.AppendFilteredArenaIndicesToVisible(newArenaIndices);
        StatusStripUpdate(ViewModel.AssetList.StatusSummary);
    }
}
