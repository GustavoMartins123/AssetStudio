using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly MainWindowUiVirtualizationState _uiVirtualizationState = new();

    private sealed class MainWindowUiVirtualizationState : IDisposable
    {
        public ScrollViewer? CachedAssetListScrollViewer;
        public bool AssetListScrollHooksAttached;
        public long AssetListScrollVersion;
        public long AssetListScrollRestoreVersion;
        public bool IsApplyingProgrammaticAssetListScroll;

        public ScrollViewer? CachedAssetClassesScrollViewer;
        public bool AssetClassesScrollHooksAttached;
        public long AssetClassesScrollVersion;
        public long AssetClassesScrollRestoreVersion;
        public bool IsApplyingProgrammaticAssetClassesScroll;
        public AssetClassSelectionKey? LastKnownSelectedAssetClassKey;

        public ScrollViewer? CachedGalleryScrollViewer;
        public bool GalleryScrollHooksAttached;
        public PropertyChangedEventHandler? ProjectSessionPropertyChangedHandler;
        public int GallerySelectionAnchorIndex = -1;
        public bool SuppressNextEmptyAssetListContextMenu;

        public bool LastSceneTreeRebuildWasIncremental;
        public ScrollViewer? SceneTreeScrollViewer;
        public bool LastContainerTreeRebuildWasIncremental;
        public ScrollViewer? ContainersTreeScrollViewer;

        public ScrollViewer? CachedDumpTextScrollViewer;
        public ScrollViewer? CachedTextPreviewScrollViewer;
        public ScrollViewer? CachedScriptCodeScrollViewer;
        public ScrollViewer? CachedReferencesListScrollViewer;
        public ScrollViewer? CachedReferencedByListScrollViewer;

        public global::Avalonia.Media.SolidColorBrush? MeshMaterialColorSwatchBrush;

        public int PendingExportLoadingProgress;
        public int ExportLoadingProgressDispatchPending;
        public int PendingExportProgressBarValue;
        public int ExportProgressBarDispatchPending;

        public CancellationTokenSource? StructuredLivePreviewCts;
        public long StructuredLivePreviewVersion;

        public void ClearWorkspaceTabScrollViewerCaches()
        {
            CachedDumpTextScrollViewer = null;
            CachedTextPreviewScrollViewer = null;
            CachedScriptCodeScrollViewer = null;
            CachedReferencesListScrollViewer = null;
            CachedReferencedByListScrollViewer = null;
        }

        public void ClearScrollViewerCaches()
        {
            CachedAssetListScrollViewer = null;
            CachedAssetClassesScrollViewer = null;
            CachedGalleryScrollViewer = null;
            SceneTreeScrollViewer = null;
            ContainersTreeScrollViewer = null;
            ClearWorkspaceTabScrollViewerCaches();
        }

        public void Dispose()
        {
            var cts = Interlocked.Exchange(ref StructuredLivePreviewCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }

            ClearScrollViewerCaches();
            GalleryScrollHooksAttached = false;
            ProjectSessionPropertyChangedHandler = null;
            MeshMaterialColorSwatchBrush = null;
            LastKnownSelectedAssetClassKey = null;
        }
    }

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
                ResolveLazyHandleSourcePath = ResolveLazyHandleSourcePath,
                CaptureExecutionContextToken = () => CaptureCurrentExecutionToken(),
                GetProjectSelectionState = () => _projectSessionScope?.Selection,
                GetMemoryBudgetTracker = () => CompositionRoot?.Scope.MemoryBudget,
                GetAdaptiveMemoryCoordinator = () => CompositionRoot?.Scope.AdaptiveMemory,
                DecodeThumbnailBitmap = PngBytesToBitmapConverter.DecodeBitmapOffThread,
                DisposeThumbnailBitmap = PngBytesToBitmapConverter.DisposeBitmapSafely,
                CreateBitmapFromBgra = static (bgra, w, h) => PngBytesToBitmapConverter.CreateBitmapFromBgraOffThread(bgra, w, h),
                DisposeBitmapsBatch = static bitmaps => PngBytesToBitmapConverter.DisposeBitmapsBatchSafely(bitmaps),
                GetGalleryRenderScaling = () => (VisualRoot as TopLevel)?.RenderScaling ?? RenderScaling,
                GetProjectCacheFolderPath = () => GetCurrentCacheFolderPath(),
                ShouldPauseBackgroundWork = () => ShouldPauseBackgroundWork(),
                EvaluateAdaptiveMemoryPressure = static () => AvaloniaAdaptiveMemoryBridge.TryEvaluateGalleryPressure(),
                RegisterThumbnailStore = CompositionRoot != null
                    ? (store, onDirectives) => CompositionRoot.Scope.AdaptiveMemoryBridge.RegisterThumbnailStore(store, onDirectives)
                    : null,
                GetGalleryVisibleRowCount = () => GetGalleryVisibleRowCount()
            },
            CompositionRoot?.UiDispatcher ?? AvaloniaUiDispatcher.Instance);
    }

    private ScrollViewer? GetCachedAssetListScrollViewer()
    {
        if (AssetListDataGrid == null)
        {
            DetachAssetListScrollViewer();
            return null;
        }

        if (!_uiVirtualizationState.AssetListScrollHooksAttached)
        {
            _uiVirtualizationState.AssetListScrollHooksAttached = true;
            AssetListDataGrid.DetachedFromVisualTree += AssetListDataGrid_DetachedFromVisualTree;
            AssetListDataGrid.Unloaded += AssetListDataGrid_Unloaded;
            AssetListDataGrid.SizeChanged += AssetListDataGrid_SizeChanged;
        }

        if (_uiVirtualizationState.CachedAssetListScrollViewer == null)
        {
            _uiVirtualizationState.CachedAssetListScrollViewer = FindVisualChild<ScrollViewer>(AssetListDataGrid);
            if (_uiVirtualizationState.CachedAssetListScrollViewer != null)
            {
                _uiVirtualizationState.CachedAssetListScrollViewer.ScrollChanged += AssetListScrollViewer_ScrollChanged;
                UpdateAssetListViewportCacheCapacity();
            }
        }

        return _uiVirtualizationState.CachedAssetListScrollViewer;
    }

    private void DetachAssetListScrollViewer()
    {
        if (_uiVirtualizationState.CachedAssetListScrollViewer != null)
        {
            _uiVirtualizationState.CachedAssetListScrollViewer.ScrollChanged -= AssetListScrollViewer_ScrollChanged;
            _uiVirtualizationState.CachedAssetListScrollViewer = null;
        }

        if (_uiVirtualizationState.AssetListScrollHooksAttached && AssetListDataGrid != null)
        {
            AssetListDataGrid.DetachedFromVisualTree -= AssetListDataGrid_DetachedFromVisualTree;
            AssetListDataGrid.Unloaded -= AssetListDataGrid_Unloaded;
            AssetListDataGrid.SizeChanged -= AssetListDataGrid_SizeChanged;
        }

        _uiVirtualizationState.AssetListScrollHooksAttached = false;
    }

    private void AssetListDataGrid_DetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
        => DetachAssetListScrollViewer();

    private void AssetListDataGrid_Unloaded(object? sender, RoutedEventArgs e)
        => DetachAssetListScrollViewer();

    private void AssetListDataGrid_SizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateAssetListViewportCacheCapacity();

    private void AssetListScrollViewer_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!_uiVirtualizationState.IsApplyingProgrammaticAssetListScroll)
        {
            Interlocked.Increment(ref _uiVirtualizationState.AssetListScrollVersion);
        }

        if (ViewModel.AssetList.IsArenaMode && _uiVirtualizationState.CachedAssetListScrollViewer != null && visibleAssetItems.Count > 0)
        {
            var sv = _uiVirtualizationState.CachedAssetListScrollViewer;
            double rowHeight = Math.Max(18.0, AssetListDataGrid?.RowHeight is > 0 ? AssetListDataGrid.RowHeight : 24.0);
            int visibleRows = Math.Max(1, (int)Math.Ceiling(sv.Viewport.Height / rowHeight));
            int overscan = Math.Max(8, visibleRows);
            int firstVisible = Math.Max(0, (int)Math.Floor(sv.Offset.Y / rowHeight));
            visibleAssetItems.PrefetchRange(Math.Max(0, firstVisible - overscan), visibleRows + (overscan * 2));
        }
    }

    private void UpdateAssetListViewportCacheCapacity()
    {
        var sv = _uiVirtualizationState.CachedAssetListScrollViewer;
        double viewportHeight = sv?.Viewport.Height ?? AssetListDataGrid?.Bounds.Height ?? 0.0;
        if (viewportHeight <= 10.0)
        {
            return;
        }

        double rowHeight = Math.Max(18.0, AssetListDataGrid?.RowHeight is > 0 ? AssetListDataGrid.RowHeight : 24.0);
        int visibleRows = Math.Max(1, (int)Math.Ceiling(viewportHeight / rowHeight));
        int targetCapacity = Math.Max(AssetListViewModel.ArenaViewportLruCapacity, visibleRows * 4);
        ViewModel.AssetList.ConfigureViewportLruCapacity(targetCapacity);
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

        _uiVirtualizationState.SuppressNextEmptyAssetListContextMenu = false;
        assetContextItem = item;
        assetContextCellText = AssetSelectionCoordinator.GetAssetCellText(item, e.Column?.SortMemberPath ?? e.Column?.Header?.ToString());

        var isRightButton = e.PointerPressedEventArgs?.GetCurrentPoint(AssetListDataGrid).Properties.IsRightButtonPressed == true;
        if (isRightButton && AssetListDataGrid.SelectedItems is { } selectedItems && !selectedItems.Contains(item))
        {
            AssetListDataGrid.SelectedItem = item;
        }
    }

    private void AssetListContextMenu_Opening(object? sender, CancelEventArgs e)
    {
        if (_uiVirtualizationState.SuppressNextEmptyAssetListContextMenu)
        {
            _uiVirtualizationState.SuppressNextEmptyAssetListContextMenu = false;
            e.Cancel = true;
            return;
        }

        var selected = GetSelectedAssets();
        if (selected.Count == 0 && assetContextItem == null)
        {
            e.Cancel = true;
            return;
        }

        UpdateAssetListContextMenuVisibility(selected);
    }

    private void AssetListContextMenu_Opened(object? sender, RoutedEventArgs e)
        => UpdateAssetListContextMenuVisibility(GetSelectedAssets());

    private void UpdateAssetListContextMenuVisibility(IReadOnlyList<AssetItem> selectedAssets)
    {
        var state = AssetSelectionCoordinator.ComputeContextMenuState(selectedAssets);
        goToSceneHierarchyMenuItem.IsVisible = state.ShowGoToSceneHierarchy;
        showOriginalFileMenuItem.IsVisible = state.ShowOriginalFile;
        copyAssetPathMenuItem.IsVisible = selectedAssets.Count > 0 || assetContextItem != null;
        editTextAssetCopyContextMenuItem.IsVisible = state.ShowEditTextAssetCopy;
        editTexture2DCopyContextMenuItem.IsVisible = state.ShowEditTexture2DCopy;
        editMonoBehaviourCopyContextMenuItem.IsVisible = state.ShowEditMonoBehaviourCopy;
        editMeshCopyContextMenuItem.IsVisible = state.ShowEditMeshCopy;
        exportAnimatorWithSelectedAnimationClipMenuItem.IsVisible = state.ShowExportAnimatorWithSelectedAnimationClip;
        exportModelGroupFbxMenuItem.IsVisible = state.ShowExportModelGroupFbx;
    }

    private Task CopyAssetCellTextCommandHandlerAsync()
        => SelectionCoordinator.CopyAssetCellTextAsync(assetContextCellText, AssetListDataGrid.SelectedItem as AssetItem);

    private Task CopyAssetPathCommandHandlerAsync()
        => SelectionCoordinator.CopyAssetPathAsync(assetContextItem, GetSelectedAssets(), AssetListDataGrid.SelectedItem as AssetItem);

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

        var vmSelected = ViewModel.AssetList.SelectedItems;
        var previousRefreshing = isRefreshingFilterList;
        isRefreshingFilterList = true;
        try
        {
            if (vmSelected.Count == 0)
            {
                if (selectedItems.Count > 0)
                {
                    selectedItems.Clear();
                }
                AssetListDataGrid.SelectedItem = null;
                return;
            }

            if (vmSelected.Count == 1)
            {
                if (selectedItems.Count != 1 || !ReferenceEquals(selectedItems[0], vmSelected[0]))
                {
                    if (selectedItems.Count > 1)
                    {
                        selectedItems.Clear();
                    }
                    AssetListDataGrid.SelectedItem = vmSelected[0];
                }
                return;
            }

            var targetSet = new HashSet<AssetItem>(vmSelected);
            for (var i = selectedItems.Count - 1; i >= 0; i--)
            {
                if (selectedItems[i] is not AssetItem existing || !targetSet.Contains(existing))
                {
                    selectedItems.RemoveAt(i);
                }
            }

            var currentSet = new HashSet<AssetItem>(selectedItems.OfType<AssetItem>());
            for (var i = 0; i < vmSelected.Count; i++)
            {
                var item = vmSelected[i];
                if (currentSet.Add(item))
                {
                    selectedItems.Add(item);
                }
            }
        }
        finally
        {
            isRefreshingFilterList = previousRefreshing;
        }
    }

    private async Task FilterAssetListAsync(CancellationToken token)
    {
        var capturedToken = CaptureCurrentExecutionToken();
        SyncFilterInputsToAssetListViewModel();
        var oldSelectedKey = CaptureDataGridSelectionToViewModel();
        var preFilterCount = ViewModel.AssetList.VisibleAssetCount;
        var scrollViewer = GetCachedAssetListScrollViewer();
        var scrollOffset = scrollViewer?.Offset ?? default;
        var scrollVersion = Volatile.Read(ref _uiVirtualizationState.AssetListScrollVersion);
        var restoreVersion = Interlocked.Increment(ref _uiVirtualizationState.AssetListScrollRestoreVersion);

        try
        {
            if (await TryApplyAdvancedInlineAssetListFilterAsync(ViewModel.AssetList.SearchText, token)) return;
            Workspace.CancelPendingAdvancedFilterQuery();
            if (!await ViewModel.AssetList.FilterAsync(token)) return;
            if (token.IsCancellationRequested || !IsExecutionTokenCurrentForActiveContext(capturedToken)) return;

            var postFilterCount = ViewModel.AssetList.VisibleAssetCount;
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
                var narrowed = postFilterCount < preFilterCount || postFilterCount == 0;
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested
                        || !IsExecutionTokenCurrentForActiveContext(capturedToken)
                        || restoreVersion != Volatile.Read(ref _uiVirtualizationState.AssetListScrollRestoreVersion)
                        || scrollVersion != Volatile.Read(ref _uiVirtualizationState.AssetListScrollVersion))
                    {
                        return;
                    }

                    var target = GetCachedAssetListScrollViewer();
                    if (target == null)
                    {
                        return;
                    }

                    _uiVirtualizationState.IsApplyingProgrammaticAssetListScroll = true;
                    try
                    {
                        if (narrowed)
                        {
                            target.Offset = new Vector(scrollOffset.X, 0.0);
                        }
                        else
                        {
                            var maxX = Math.Max(0.0, target.Extent.Width - target.Viewport.Width);
                            var maxY = Math.Max(0.0, target.Extent.Height - target.Viewport.Height);
                            target.Offset = new Vector(
                                Math.Clamp(scrollOffset.X, 0.0, maxX),
                                Math.Clamp(scrollOffset.Y, 0.0, maxY));
                        }
                    }
                    finally
                    {
                        _uiVirtualizationState.IsApplyingProgrammaticAssetListScroll = false;
                    }
                }, DispatcherPriority.Background);
            }

            var newSelectedItem = AssetListDataGrid.SelectedItem as AssetItem;
            if (newSelectedItem != null) UpdatePreloadWindow(newSelectedItem);
            else AssetStudio.Modding.ProjectLoadingService.CancelPreloadWindow(preloaderLock, ref preloaderCts);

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
