#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using AssetStudio;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IWorkspaceHost
{
    private WorkspaceCoordinator? _workspaceCoordinator;
    private bool _workspaceUxUiEventsAttached;
    private bool _suppressWorkspaceSplitCapture;

    private WorkspaceCoordinator Workspace => _workspaceCoordinator ??= new WorkspaceCoordinator(this);

    private void InitializeWorkspaceUx()
    {
        if (Workspace.IsInitialized)
        {
            return;
        }

        Workspace.Initialize();
        if (!_workspaceUxUiEventsAttached)
        {
            _workspaceUxUiEventsAttached = true;
            if (LeftTabControl != null) LeftTabControl.SelectionChanged += OnWorkspaceUxLeftTabChanged;
            if (RightTabControl != null) RightTabControl.SelectionChanged += OnWorkspaceUxRightTabChanged;
            if (MainWorkspaceGridSplitter != null) MainWorkspaceGridSplitter.DragCompleted += OnWorkspaceSplitterDragCompleted;
            if (AssetListDataGrid != null) AssetListDataGrid.SelectionChanged += OnWorkspaceUxAssetSelectionChanged;
        }
    }

    private void TeardownWorkspaceUx()
    {
        if (!Workspace.IsInitialized && !_workspaceUxUiEventsAttached)
        {
            return;
        }

        if (_workspaceUxUiEventsAttached)
        {
            _workspaceUxUiEventsAttached = false;
            if (LeftTabControl != null) LeftTabControl.SelectionChanged -= OnWorkspaceUxLeftTabChanged;
            if (RightTabControl != null) RightTabControl.SelectionChanged -= OnWorkspaceUxRightTabChanged;
            if (MainWorkspaceGridSplitter != null) MainWorkspaceGridSplitter.DragCompleted -= OnWorkspaceSplitterDragCompleted;
            if (AssetListDataGrid != null) AssetListDataGrid.SelectionChanged -= OnWorkspaceUxAssetSelectionChanged;
        }

        var coordinator = System.Threading.Interlocked.Exchange(ref _workspaceCoordinator, null);
        coordinator?.Dispose();
    }

    internal Task OpenEnhancedCommandPaletteAsync(string initialQuery = "")
        => ShowCommandPaletteDialogAsync(initialQuery, includeWorkspaceCommands: true);

    internal bool FocusActiveSearchBox() => Workspace.FocusActiveSearchBox();
    internal bool FocusNavigationRegion() => Workspace.FocusNavigationRegion();
    internal bool FocusPreviewRegion() => Workspace.FocusPreviewRegion();
    internal bool FocusTaskCenterRegion() => Workspace.FocusTaskCenterRegion();
    internal bool CycleLandmarkFocus(bool reverse) => Workspace.CycleLandmarkFocus(reverse);

    private async Task ShowCommandPaletteDialogAsync(string initialQuery, bool includeWorkspaceCommands)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var vm = Workspace.CreateCommandPaletteViewModel(initialQuery, includeWorkspaceCommands, out var projectKey);
        var window = new CommandPaletteWindow(vm);
        CommandPaletteSelectionResult? selection;
        if (IsVisible)
        {
            using (vm)
            {
                selection = await window.ShowDialog<CommandPaletteSelectionResult?>(this);
                selection ??= vm.Result;
            }
        }
        else
        {
            window.Closed += (_, _) => vm.Dispose();
            window.Show();
            return;
        }

        if (selection == null || selection.Kind == CommandPaletteResultKind.Cancelled || IsWindowClosingOrClosed)
        {
            return;
        }

        await Workspace.DispatchCommandPaletteSelectionAsync(selection, projectKey);
    }

    private void ApplyWorkspaceSplitColumns(WorkspaceSplitLayoutUpdate layout)
    {
        if (MainWorkspaceSplitGrid == null || MainWorkspaceSplitGrid.ColumnDefinitions.Count < 3)
        {
            return;
        }

        _suppressWorkspaceSplitCapture = true;
        try
        {
            if (!layout.ShowLeftPane)
            {
                MainWorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(0, GridUnitType.Pixel);
                MainWorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
                MainWorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                return;
            }

            MainWorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(layout.LeftStarWeight, GridUnitType.Star);
            MainWorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(layout.SplitterPixels, GridUnitType.Pixel);
            MainWorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(layout.RightStarWeight, GridUnitType.Star);
        }
        finally
        {
            _suppressWorkspaceSplitCapture = false;
        }
    }

    private void OnWorkspaceSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_suppressWorkspaceSplitCapture || MainWorkspaceSplitGrid == null || LeftNavigationPane == null || RightWorkspacePane == null)
        {
            return;
        }

        Workspace.HandleSplitterDragCompleted(LeftNavigationPane.Bounds.Width, RightWorkspacePane.Bounds.Width);
    }

    private void OnWorkspaceUxLeftTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (LeftTabControl != null) Workspace.HandleLeftTabSelectionChanged(LeftTabControl.SelectedIndex);
    }

    private void OnWorkspaceUxRightTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (RightTabControl != null) Workspace.HandleRightTabSelectionChanged(RightTabControl.SelectedIndex);
    }

    private void OnWorkspaceUxAssetSelectionChanged(object? sender, SelectionChangedEventArgs e)
        => Workspace.HandleAssetSelectionChanged(isRefreshingFilterList);

    bool IWorkspaceHost.IsClosingOrClosed => IsWindowClosingOrClosed;
    MainWindowViewModel IWorkspaceHost.ViewModel => ViewModel;
    AssetsManager IWorkspaceHost.AssetsManager => assetsManager;
    AppSettings IWorkspaceHost.AppSettings => appSettings;
    ProjectLaunchContext? IWorkspaceHost.ProjectContext => projectContext;
    WorkspaceProductivityStore IWorkspaceHost.ProductivityStore => ProductivityStore;
    bool IWorkspaceHost.IsArenaAssetListMode => _isArenaAssetListMode;
    IReadOnlyList<AssetItem> IWorkspaceHost.EagerExportableAssets => _eagerExportableAssets;

    string? IWorkspaceHost.GetCurrentCacheFolderPath() => GetCurrentCacheFolderPath();
    IReadOnlyList<string>? IWorkspaceHost.GetLastLoadedPaths() => _lastLoadedPaths;
    AssetItem? IWorkspaceHost.GetSelectedAssetItem() => AssetListDataGrid?.SelectedItem as AssetItem;
    AssetItem? IWorkspaceHost.GetBookmarkTargetAssetItem() => AssetListDataGrid?.SelectedItem as AssetItem ?? assetContextItem;
    string IWorkspaceHost.GetCurrentSearchBoxText() => listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty;

    IReadOnlyList<ClassIDType> IWorkspaceHost.GetSelectedFilterTypes()
    {
        if (filterTypeAll == null || filterTypeAll.IsChecked == true)
        {
            return Array.Empty<ClassIDType>();
        }

        return GetFilterTypeItems()
            .Where(static x => x.IsChecked == true && x.Tag is ClassIDType)
            .Select(static x => (ClassIDType)x.Tag!)
            .ToArray();
    }

    void IWorkspaceHost.ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) => ApplyTypeFilterSelectionToUi(selectedTypes);

    void IWorkspaceHost.ApplyLayoutPresetToView(WorkspaceLayoutPreset preset, bool applyTabs)
    {
        ApplyWorkspaceSplitColumns(WorkspaceCoordinator.ComputeSplitLayout(preset.ShowLeftPane, preset.LeftPaneWidthRatio));
        if (applyTabs)
        {
            ((IWorkspaceHost)this).ApplyTabIndicesToView((int)preset.LeftTab, (int)preset.RightTab);
        }
    }

    void IWorkspaceHost.ApplySplitColumnsToView(WorkspaceSplitLayoutUpdate layout) => ApplyWorkspaceSplitColumns(layout);

    void IWorkspaceHost.ApplyTabIndicesToView(int? leftTabIndex, int? rightTabIndex)
    {
        if (leftTabIndex.HasValue && LeftTabControl != null && LeftTabControl.SelectedIndex != leftTabIndex.Value)
            LeftTabControl.SelectedIndex = leftTabIndex.Value;
        if (rightTabIndex.HasValue && RightTabControl != null && RightTabControl.SelectedIndex != rightTabIndex.Value)
            RightTabControl.SelectedIndex = rightTabIndex.Value;
    }

    void IWorkspaceHost.ApplySearchBoxTextToView(string text, bool cancelDebounce)
    {
        if (cancelDebounce) _assetSelectionCoordinator?.CancelSearchDebounce();
        if (listSearch != null && !string.Equals(listSearch.Text ?? string.Empty, text, StringComparison.Ordinal))
        {
            listSearch.Text = text;
            if (cancelDebounce) _assetSelectionCoordinator?.CancelSearchDebounce();
        }
    }

    void IWorkspaceHost.SyncKeyBindingsToView(IReadOnlyList<WorkspaceCommandBindingEntry> bindings)
    {
        KeyBindings.Clear();
        for (var i = 0; i < bindings.Count; i++)
        {
            try
            {
                KeyBindings.Add(new KeyBinding
                {
                    Gesture = KeyGesture.Parse(bindings[i].GestureText),
                    Command = bindings[i].Command
                });
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to bind keyboard shortcut '{bindings[i].GestureText}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    void IWorkspaceHost.SaveAppSettings() => SaveAppSettings();
    void IWorkspaceHost.ReportStatus(string message) => StatusStripUpdate(message);
    void IWorkspaceHost.LogError(string message) => logger.Log(LoggerEvent.Error, message);
    void IWorkspaceHost.PrioritizeUserInteraction() => PrioritizeUserInteraction();
    Task IWorkspaceHost.FilterAssetListAsync(CancellationToken token) => FilterAssetListAsync(token);
    int[] IWorkspaceHost.SnapshotExportableArenaIndices() => SnapshotExportableArenaIndices();

    void IWorkspaceHost.ApplyFilteredArenaIndices(int[] matchedIndices)
    {
        isRefreshingFilterList = true;
        try
        {
            var isStrictlyIncreasing = IsStrictlyIncreasingIndices(matchedIndices, matchedIndices.Length);
            var isIdentity = IsIdentityArenaIndices(matchedIndices, matchedIndices.Length);
            ApplyVisibleArenaIndices(matchedIndices, matchedIndices.Length, isStrictlyIncreasing, isIdentity);
        }
        finally
        {
            isRefreshingFilterList = false;
        }
    }

    void IWorkspaceHost.ApplyFilteredEagerAssets(List<AssetItem> matchedItems)
    {
        isRefreshingFilterList = true;
        try
        {
            ReplaceVisibleAssetsOwned(matchedItems);
        }
        finally
        {
            isRefreshingFilterList = false;
        }
    }

    Task IWorkspaceHost.NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => NavigateToReferencedAssetCoreAsync(target, recordHistory);
    Task IWorkspaceHost.NavigateBackHistoryAsync() => NavigateBackCommandHandlerAsync();
    Task IWorkspaceHost.NavigateForwardHistoryAsync() => NavigateForwardCommandHandlerAsync();
    Task IWorkspaceHost.ClearAssetListFiltersForNavigationAsync() => ClearAssetListFiltersForNavigationAsync();
    Task IWorkspaceHost.ExportSelectedAssetsAsync() => ExportAssets(GetSelectedAssets(), ExportMode.Convert);

    bool IWorkspaceHost.FocusSearchBox()
    {
        var leftIndex = LeftTabControl?.SelectedIndex ?? 1;
        Control? target = leftIndex switch
        {
            0 => treeSearch,
            2 => classSearch,
            _ => listSearch
        };

        if (target != null && target.IsEffectivelyVisible)
        {
            target.Focus();
            if (target is TextBox tb) tb.SelectAll();
            return true;
        }

        return false;
    }

    bool IWorkspaceHost.FocusNavigationRegion() => LeftTabControl != null && LeftTabControl.IsEffectivelyVisible && LeftTabControl.Focus();

    bool IWorkspaceHost.FocusPreviewRegion()
    {
        if (PreviewContentHost != null && PreviewContentHost.IsEffectivelyVisible) return PreviewContentHost.Focus();
        return RightTabControl != null && RightTabControl.IsEffectivelyVisible && RightTabControl.Focus();
    }

    bool IWorkspaceHost.FocusTaskCenterRegion()
    {
        if (ViewModel.TaskCenter.IsPanelOpen && TaskCenterListBox != null && TaskCenterListBox.IsEffectivelyVisible)
            return TaskCenterListBox.Focus();
        return TaskCenterStatusButton != null && TaskCenterStatusButton.IsEffectivelyVisible && TaskCenterStatusButton.Focus();
    }
}
