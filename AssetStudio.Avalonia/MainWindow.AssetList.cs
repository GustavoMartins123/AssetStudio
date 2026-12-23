using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private AssetSelectionCoordinator? _assetSelectionCoordinator;

    private AssetSelectionCoordinator SelectionCoordinator =>
        Volatile.Read(ref _assetSelectionCoordinator)
        ?? Interlocked.CompareExchange(ref _assetSelectionCoordinator, CreateAssetSelectionCoordinator(), null)
        ?? _assetSelectionCoordinator!;

    private CancellationTokenSource? listSearchDebounce
    {
        get => _assetSelectionCoordinator?.ListSearchDebounce;
        set { if (value != null || _assetSelectionCoordinator != null) SelectionCoordinator.ListSearchDebounce = value; }
    }

    private bool isRefreshingFilterList
    {
        get => ViewModel.AssetList.IsRefreshing;
        set => ViewModel.AssetList.IsRefreshing = value;
    }

    private bool _isArenaAssetListMode
    {
        get => ViewModel.AssetList.IsArenaMode;
        set => SelectionCoordinator.SetArenaMode(value);
    }

    private int ExportableAssetCount => ViewModel.AssetList.TotalAssetCount;
    private int VisibleAssetCount => ViewModel.AssetList.VisibleAssetCount;

    private AssetSelectionCoordinator CreateAssetSelectionCoordinator()
    {
        return new AssetSelectionCoordinator(
            new AssetSelectionHostContext
            {
                GetAssetsManager = () => assetsManager,
                GetAssetListViewModel = () => ViewModel.AssetList,
                IsClosingOrClosed = () => IsWindowClosingOrClosed,
                GetPrimarySelectedAsset = () => AssetListDataGrid?.SelectedItem as AssetItem,
                GetGalleryAvailableWidth = () => GetGalleryAvailableWidth(),
                PrioritizeUserInteraction = () => PrioritizeUserInteraction(),
                UpdateStatus = text => StatusStripUpdate(text),
                LogError = static (message, ex) => Logger.Error(message, ex),
                EnsureAssetListItemsSource = () => EnsureAssetListItemsSource(),
                SyncFilterInputsToViewModel = () => SyncFilterInputsToAssetListViewModel(),
                CaptureSelectionToViewModel = () => CaptureDataGridSelectionToViewModel(),
                RestoreSelectionFromViewModel = () => RestoreDataGridSelectionFromViewModel(),
                UpdateSortHeaderIndicators = () => UpdateAssetListSortHeaderIndicators(),
                CopyTextToClipboardAsync = text => ViewModel.DialogService.CopyTextToClipboardAsync(text),
                ShowOriginalFile = item => ShowOriginalFile(item),
                CaptureExecutionContextToken = () => CaptureCurrentExecutionToken(),
                GetProjectSelectionState = () => _projectSessionScope?.Selection,
                GetMemoryBudgetTracker = () => CompositionRoot?.Scope.MemoryBudget,
                GetAdaptiveMemoryCoordinator = () => CompositionRoot?.Scope.AdaptiveMemory
            },
            CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance);
    }

    private async void ListSearch_TextChanged(object? sender, TextChangedEventArgs e)
        => await AsyncTaskObserver.RunGuardedUiEventAsync(
            () => SelectionCoordinator.ScheduleAdaptiveSearchDebounceAsync(FilterAssetListAsync),
            "MainWindow.ListSearch_TextChanged");

    private async void AssetListDataGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        var sortMember = e.Column?.SortMemberPath ?? e.Column?.Header?.ToString();
        await AsyncTaskObserver.RunGuardedUiEventAsync(
            () => SelectionCoordinator.SortByColumnAsync(sortMember),
            "MainWindow.AssetListDataGrid_Sorting");
    }

    private void AssetListDataGrid_CellPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (e.Row?.DataContext is not AssetItem item)
        {
            assetContextItem = null;
            assetContextCellText = string.Empty;
            return;
        }

        assetContextItem = item;
        assetContextCellText = AssetSelectionCoordinator.GetAssetCellText(item, e.Column?.SortMemberPath ?? e.Column?.Header?.ToString());

        var isRightButton = e.PointerPressedEventArgs?.GetCurrentPoint(AssetListDataGrid).Properties.IsRightButtonPressed == true;
        if (isRightButton && AssetListDataGrid.SelectedItems is { } selectedItems && !selectedItems.Contains(item))
        {
            AssetListDataGrid.SelectedItem = item;
        }
    }

    private void AssetListContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        var state = AssetSelectionCoordinator.ComputeContextMenuState(GetSelectedAssets());
        goToSceneHierarchyMenuItem.IsVisible = state.ShowGoToSceneHierarchy;
        showOriginalFileMenuItem.IsVisible = state.ShowOriginalFile;
        editTextAssetCopyContextMenuItem.IsVisible = state.ShowEditTextAssetCopy;
        editTexture2DCopyContextMenuItem.IsVisible = state.ShowEditTexture2DCopy;
        editMonoBehaviourCopyContextMenuItem.IsVisible = state.ShowEditMonoBehaviourCopy;
        editMeshCopyContextMenuItem.IsVisible = state.ShowEditMeshCopy;
        exportAnimatorWithSelectedAnimationClipMenuItem.IsVisible = state.ShowExportAnimatorWithSelectedAnimationClip;
        exportModelGroupFbxMenuItem.IsVisible = state.ShowExportModelGroupFbx;
    }

    private Task CopyAssetCellTextCommandHandlerAsync()
        => SelectionCoordinator.CopyAssetCellTextAsync(assetContextCellText, AssetListDataGrid.SelectedItem as AssetItem);

    private Task ShowOriginalFileCommandHandlerAsync()
    {
        SelectionCoordinator.TryShowOriginalFile(assetContextItem, AssetListDataGrid.SelectedItem as AssetItem);
        return Task.CompletedTask;
    }

    private void SyncFilterInputsToAssetListViewModel()
    {
        var selectedTypes = GetFilterTypeItems()
            .Where(x => x.IsChecked == true && x.Tag is ClassIDType)
            .Select(x => (ClassIDType)x.Tag!);
        SelectionCoordinator.SyncFilterInputs(listSearch?.Text, filterTypeAll.IsChecked == true, selectedTypes);
    }

    private AssetSelectionKey CaptureDataGridSelectionToViewModel()
        => AssetSelectionCoordinator.CaptureSelectionToViewModel(
            ViewModel.AssetList,
            AssetListDataGrid.SelectedItems?.OfType<AssetItem>(),
            AssetListDataGrid.SelectedItem as AssetItem);

    private void RestoreDataGridSelectionFromViewModel()
    {
        var selectedItems = AssetListDataGrid.SelectedItems;
        if (selectedItems == null || !AssetSelectionCoordinator.ShouldRestoreSelection(
            ViewModel.AssetList, selectedItems.Count, selectedItems.OfType<AssetItem>(), _isArenaAssetListMode))
        {
            return;
        }

        selectedItems.Clear();
        var vmSelected = ViewModel.AssetList.SelectedItems;
        for (var i = 0; i < vmSelected.Count; i++) selectedItems.Add(vmSelected[i]);
    }

    private async Task FilterAssetListAsync(CancellationToken token)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        SyncFilterInputsToAssetListViewModel();
        var oldSelectedKey = CaptureDataGridSelectionToViewModel();
        var scrollViewer = FindVisualChild<ScrollViewer>(AssetListDataGrid);
        var scrollOffset = scrollViewer?.Offset ?? default;

        try
        {
            if (await TryApplyAdvancedInlineAssetListFilterAsync(ViewModel.AssetList.SearchText, token)) return;
            Workspace.CancelPendingAdvancedFilterQuery();
            if (!await ViewModel.AssetList.FilterAsync(token)) return;
            if (token.IsCancellationRequested || !IsExecutionTokenCurrentForActiveContext(capturedToken)) return;

            isRefreshingFilterList = true;
            try
            {
                EnsureAssetListItemsSource();
                RestoreDataGridSelectionFromViewModel();
                StatusStripUpdate(ViewModel.AssetList.StatusSummary);
            }
            finally { isRefreshingFilterList = false; }

            if (scrollViewer != null && scrollOffset != default)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested && IsExecutionTokenCurrentForActiveContext(capturedToken))
                    {
                        scrollViewer.Offset = scrollOffset;
                    }
                }, DispatcherPriority.Background);
            }

            var newSelectedItem = AssetListDataGrid.SelectedItem as AssetItem;
            if (newSelectedItem != null) UpdatePreloadWindow(newSelectedItem);
            else lock (preloaderLock) { preloaderCts?.Cancel(); }

            AssetListViewModel.TryGetAssetSelectionKey(newSelectedItem, out var newSelectedKey);
            if (newSelectedKey != oldSelectedKey)
            {
                SyncAssetGallerySelection();
                _currentlySelectedUniqueID = AssetListViewModel.GetAssetUniqueKey(newSelectedItem);
                if (newSelectedItem != null)
                {
                    if (RightTabControl.SelectedIndex == 1) _ = UpdateDumpForSelectedAsset();
                    else if (RightTabControl.SelectedIndex == 2) _ = UpdateReferencesForActiveSelectionAsync();
                    else if (RightTabControl.SelectedIndex == 3) _ = UpdateScriptForActiveSelectionAsync();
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
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Error("Error filtering asset list", ex);
            StatusStripUpdate("Error filtering asset list. See error log.");
        }
    }

    private void CancelPendingArenaCoalescedSort() => SelectionCoordinator.CancelPendingArenaCoalescedSort();
    private int[] SnapshotExportableArenaIndices() => SelectionCoordinator.SnapshotExportableArenaIndices();
    private int[] SnapshotVisibleArenaIndices() => SelectionCoordinator.SnapshotVisibleArenaIndices();
    private static bool IsIdentityArenaIndices(int[] indices, int count) => AssetSelectionCoordinator.IsIdentityArenaIndices(indices, count);
    private static bool IsStrictlyIncreasingIndices(int[] indices, int count) => AssetSelectionCoordinator.IsStrictlyIncreasingIndices(indices, count);

    private void ApplyVisibleArenaIndices(int[] indices, int count, bool isStrictlyIncreasing, bool isIdentity)
        => SelectionCoordinator.ApplyVisibleArenaIndices(indices, count, isStrictlyIncreasing, isIdentity);

    private void ReplaceVisibleAssetsOwned(List<AssetItem> ownedItems)
        => SelectionCoordinator.ReplaceVisibleAssetsOwned(ownedItems);

    private void ApplyExportableAssetIndexes(BuildAssetStructuresResult result)
        => SelectionCoordinator.ApplyExportableAssetIndexes(
            result.LazyAssetItemsByHandleId,
            result.ExportableAssetHandleIds,
            result.ExportableAssetTypes);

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
            column.Header = AssetSelectionCoordinator.FormatSortColumnHeader(
                sortMember, column.Header?.ToString(), assetListSortMember, assetListSortDescending);
        }
    }

    private void AppendFilteredAssetsToVisible(List<AssetItem> newItems)
        => SelectionCoordinator.AppendFilteredAssetsToVisible(newItems);
}
