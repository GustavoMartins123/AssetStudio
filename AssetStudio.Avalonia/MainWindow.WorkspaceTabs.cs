#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool _workspaceTabsInitialized;
    private bool _isRestoringWorkspaceTabContext;
    private long _workspaceTabActivationVersion;
    private Func<SessionRestorePlan, Task>? _baseSessionRestoreHandler;

    private void InitializeWorkspaceTabs()
    {
        if (_workspaceTabsInitialized)
        {
            return;
        }

        _workspaceTabsInitialized = true;

        var projectKey = GetCurrentProductivityProjectKey();
        ViewModel.WorkspaceTabs.LoadForProject(projectKey, raiseActivatedEvent: false);

        ViewModel.WorkspaceTabs.BeforeActiveTabDeactivating += OnMainWindowBeforeWorkspaceTabDeactivating;
        ViewModel.WorkspaceTabs.ActiveTabChanged += OnMainWindowWorkspaceTabActivated;
        ViewModel.WorkspaceTabs.TabsStateChanged += OnMainWindowWorkspaceTabsStateChanged;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged += OnWorkspaceTabsLeftTabChanged;
        }

        if (RightTabControl != null)
        {
            RightTabControl.SelectionChanged += OnWorkspaceTabsRightTabChanged;
        }

        AddHandler(KeyDownEvent, OnWorkspaceTabsTunnelKeyDown, RoutingStrategies.Tunnel);

        // Wrap session recovery restore so open workspace tabs restore alongside layout/activity without re-applying drafts.
        _baseSessionRestoreHandler = ViewModel.SessionRecovery.RestoreWorkspaceHandlerAsync;
        ViewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = RestoreWorkspaceSessionAndTabsAsync;

        SyncWorkspaceTabsCheckpoint();
    }

    private void TeardownWorkspaceTabs()
    {
        if (!_workspaceTabsInitialized)
        {
            return;
        }

        _workspaceTabsInitialized = false;
        Interlocked.Increment(ref _workspaceTabActivationVersion);

        var activeTab = ViewModel.WorkspaceTabs.ActiveTab;
        if (activeTab != null)
        {
            SnapshotLightweightContextToTab(activeTab);
        }

        if (ViewModel.WorkspaceTabs.TabCount > 1
            || ViewModel.WorkspaceTabs.PinnedTabCount > 0
            || activeTab?.HasAsset == true)
        {
            ViewModel.WorkspaceTabs.SaveToStore();
        }

        RemoveHandler(KeyDownEvent, OnWorkspaceTabsTunnelKeyDown);

        ViewModel.WorkspaceTabs.BeforeActiveTabDeactivating -= OnMainWindowBeforeWorkspaceTabDeactivating;
        ViewModel.WorkspaceTabs.ActiveTabChanged -= OnMainWindowWorkspaceTabActivated;
        ViewModel.WorkspaceTabs.TabsStateChanged -= OnMainWindowWorkspaceTabsStateChanged;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged -= OnWorkspaceTabsLeftTabChanged;
        }

        if (RightTabControl != null)
        {
            RightTabControl.SelectionChanged -= OnWorkspaceTabsRightTabChanged;
        }

        if (_baseSessionRestoreHandler != null)
        {
            ViewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = _baseSessionRestoreHandler;
            _baseSessionRestoreHandler = null;
        }
    }

    private void OnWorkspaceTabsTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.Handled || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        var gesture = FormatKeyEventGesture(e.Key, e.KeyModifiers);
        var action = ViewModel.KeyboardShortcuts.ResolvePrimaryActionForGesture(gesture);
        if (string.Equals(action, KeyboardShortcutActions.NextWorkspaceTab, StringComparison.OrdinalIgnoreCase)
            && ViewModel.ActivateNextWorkspaceTabCommand.CanExecute())
        {
            ViewModel.ActivateNextWorkspaceTabCommand.Execute();
            e.Handled = true;
        }
        else if (string.Equals(action, KeyboardShortcutActions.PreviousWorkspaceTab, StringComparison.OrdinalIgnoreCase)
            && ViewModel.ActivatePreviousWorkspaceTabCommand.CanExecute())
        {
            ViewModel.ActivatePreviousWorkspaceTabCommand.Execute();
            e.Handled = true;
        }
    }

    private void OnMainWindowBeforeWorkspaceTabDeactivating(WorkspaceTabItemViewModel outgoingTab)
    {
        if (IsWindowClosingOrClosed || _isRestoringWorkspaceTabContext)
        {
            return;
        }

        // Memory-less invariant: capture only lightweight strings/IDs/tab state, never decoded bitmaps, meshes, or GPU handles.
        SnapshotLightweightContextToTab(outgoingTab);

        CancelPendingPreview();
        _dumpRequestCoordinator.CancelCurrent();
        _referencesRequestCoordinator.CancelCurrent();
        _scriptRequestCoordinator.CancelCurrent();
        SuspendPreviewMediaAndTimersForHiddenTab();
    }

    private void OnMainWindowWorkspaceTabActivated(WorkspaceTabSwitchEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.CurrentTab == null)
        {
            return;
        }

        var activationVersion = Interlocked.Increment(ref _workspaceTabActivationVersion);
        _ = ApplyWorkspaceTabContextAsync(e.CurrentTab, activationVersion);
    }

    private void OnMainWindowWorkspaceTabsStateChanged()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        SyncWorkspaceTabsCheckpoint();
    }

    private void OnWorkspaceTabsLeftTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || _isRestoringWorkspaceTabContext || LeftTabControl == null)
        {
            return;
        }

        if (LeftTabControl.SelectedIndex is >= 0 and <= 2 && ViewModel.WorkspaceTabs.ActiveTab is { } activeTab)
        {
            activeTab.ActiveLeftTab = (WorkspaceLeftTab)LeftTabControl.SelectedIndex;
        }
    }

    private void OnWorkspaceTabsRightTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || _isRestoringWorkspaceTabContext || RightTabControl == null)
        {
            return;
        }

        if (RightTabControl.SelectedIndex is >= 0 and <= 3 && ViewModel.WorkspaceTabs.ActiveTab is { } activeTab)
        {
            activeTab.ActiveRightTab = (WorkspaceRightTab)RightTabControl.SelectedIndex;
        }
    }

    private void OnWorkspaceTabsAssetSelected(AssetItem assetItem)
    {
        if (IsWindowClosingOrClosed || _isRestoringWorkspaceTabContext || _isNavigatingHistory || assetItem == null)
        {
            return;
        }

        var entry = CreateHistoryEntryFromAssetItem(assetItem);
        if (entry == null)
        {
            return;
        }

        ViewModel.WorkspaceTabs.RecordNavigationOnActiveTab(entry);
        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
    }

    private void OpenSelectedAssetInNewTabCommandHandler()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var targetItem = assetContextItem ?? AssetListDataGrid?.SelectedItem as AssetItem;
        if (targetItem == null)
        {
            var created = ViewModel.WorkspaceTabs.OpenNewTab();
            StatusStripUpdate(ViewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", created.DisplayTitle));
            return;
        }

        var context = BuildLightweightTabContext(targetItem);
        var tab = ViewModel.WorkspaceTabs.OpenNewTab(context);
        StatusStripUpdate(ViewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", tab.DisplayTitle));
    }

    private async Task NavigateBackForActiveWorkspaceTabAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!ViewModel.WorkspaceTabs.TryNavigateBackOnActiveTab(out var tabEntry) || tabEntry == null)
        {
            await NavigateBackCommandHandlerAsync();
            return;
        }

        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
        var navEntry = MainWindowViewModel.ToAssetNavigationEntry(tabEntry);
        if (navEntry == null)
        {
            return;
        }

        _isNavigatingHistory = true;
        try
        {
            await NavigateToReferencedAssetCoreAsync(navEntry.ToReferenceItem(), recordHistory: false);
        }
        finally
        {
            _isNavigatingHistory = false;
        }
    }

    private async Task NavigateForwardForActiveWorkspaceTabAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!ViewModel.WorkspaceTabs.TryNavigateForwardOnActiveTab(out var tabEntry) || tabEntry == null)
        {
            await NavigateForwardCommandHandlerAsync();
            return;
        }

        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
        var navEntry = MainWindowViewModel.ToAssetNavigationEntry(tabEntry);
        if (navEntry == null)
        {
            return;
        }

        _isNavigatingHistory = true;
        try
        {
            await NavigateToReferencedAssetCoreAsync(navEntry.ToReferenceItem(), recordHistory: false);
        }
        finally
        {
            _isNavigatingHistory = false;
        }
    }

    private async Task RestoreWorkspaceSessionAndTabsAsync(SessionRestorePlan plan)
    {
        var pendingSnapshot = ViewModel.SessionRecovery.PendingState?.Clone();
        if (_baseSessionRestoreHandler != null)
        {
            await _baseSessionRestoreHandler(plan);
        }

        if (IsWindowClosingOrClosed || pendingSnapshot == null)
        {
            return;
        }

        if (pendingSnapshot.OpenTabs is { Count: > 0 })
        {
            ViewModel.RestoreWorkspaceTabsFromRecoveryState(pendingSnapshot, persist: true);
        }
        else if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            ViewModel.WorkspaceTabs.LoadForProject(plan.ProjectKey, raiseActivatedEvent: true);
        }
    }

    private async Task ApplyWorkspaceTabContextAsync(WorkspaceTabItemViewModel tab, long activationVersion)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        _isRestoringWorkspaceTabContext = true;
        try
        {
            if (LeftTabControl != null)
            {
                var leftIndex = (int)tab.ActiveLeftTab;
                if (leftIndex is >= 0 and <= 2 && LeftTabControl.SelectedIndex != leftIndex)
                {
                    LeftTabControl.SelectedIndex = leftIndex;
                }
            }

            if (RightTabControl != null)
            {
                var rightIndex = (int)tab.ActiveRightTab;
                if (rightIndex is >= 0 and <= 3 && RightTabControl.SelectedIndex != rightIndex)
                {
                    RightTabControl.SelectedIndex = rightIndex;
                }
            }

            var desiredSearch = tab.SearchQuery ?? string.Empty;
            var currentSearch = listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty;
            if (!string.Equals(currentSearch, desiredSearch, StringComparison.Ordinal))
            {
                listSearchDebounce?.Cancel();
                ViewModel.AssetList.SearchText = desiredSearch;
                if (listSearch != null)
                {
                    listSearch.Text = desiredSearch;
                }

                await FilterAssetListAsync(CancellationToken.None);
            }

            if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
            {
                return;
            }

            ViewModel.SyncPreviewSessionNavigationFromActiveTab();

            if (!tab.HasAsset)
            {
                if (AssetListDataGrid != null)
                {
                    AssetListDataGrid.SelectedItem = null;
                }

                ClearPreview();
                return;
            }

            var targetRef = BuildReferenceItemFromTab(tab);
            if (targetRef == null || !targetRef.IsNavigable)
            {
                ClearPreview();
                return;
            }

            // Lazy re-resolution: resolve the asset on demand only when this tab becomes active.
            var resolvedItem = await LocateAssetItemInAssetListAsync(targetRef);
            if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
            {
                return;
            }

            if (resolvedItem == null)
            {
                ClearPreview();
                return;
            }

            if (AssetListDataGrid != null)
            {
                AssetListDataGrid.SelectedItem = resolvedItem;
                AssetListDataGrid.ScrollIntoView(resolvedItem, null);
            }

            var rightTabIndex = RightTabControl?.SelectedIndex ?? (int)tab.ActiveRightTab;
            switch (rightTabIndex)
            {
                case 1:
                    await UpdateDumpForSelectedAsset();
                    break;
                case 2:
                    await UpdateReferencesForActiveSelectionAsync();
                    break;
                case 3:
                    await UpdateScriptForActiveSelectionAsync();
                    break;
                default:
                    QueuePreviewAsset(resolvedItem, immediate: true);
                    break;
            }
        }
        finally
        {
            _isRestoringWorkspaceTabContext = false;
        }
    }

    private void SnapshotLightweightContextToTab(WorkspaceTabItemViewModel tab)
    {
        if (LeftTabControl != null && LeftTabControl.SelectedIndex is >= 0 and <= 2)
        {
            tab.ActiveLeftTab = (WorkspaceLeftTab)LeftTabControl.SelectedIndex;
        }

        if (RightTabControl != null && RightTabControl.SelectedIndex is >= 0 and <= 3)
        {
            tab.ActiveRightTab = (WorkspaceRightTab)RightTabControl.SelectedIndex;
        }

        tab.SearchQuery = listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty;

        if (AssetListDataGrid?.SelectedItem is AssetItem selectedAsset)
        {
            var uniqueId = ResolveCanonicalAssetUniqueId(selectedAsset);
            var sourceFile = ResolveAssetSourceFileName(selectedAsset);
            var typeName = !string.IsNullOrWhiteSpace(selectedAsset.DisplayType)
                ? selectedAsset.DisplayType
                : AssetItem.GetCachedTypeString(selectedAsset.Type);

            tab.ApplyAssetIdentity(
                assetUniqueId: uniqueId,
                pathId: selectedAsset.PathID,
                title: selectedAsset.Name ?? string.Empty,
                assetType: typeName,
                assetTypeId: (int)selectedAsset.Type,
                serializedFileName: sourceFile);
        }
    }

    private void SyncWorkspaceTabsCheckpoint()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ViewModel.SyncWorkspaceTabsToSessionRecovery();
    }

    private WorkspaceTabContext BuildLightweightTabContext(AssetItem item)
    {
        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        var sourceFile = ResolveAssetSourceFileName(item);
        var typeName = !string.IsNullOrWhiteSpace(item.DisplayType)
            ? item.DisplayType
            : AssetItem.GetCachedTypeString(item.Type);

        var leftTab = LeftTabControl != null && LeftTabControl.SelectedIndex is >= 0 and <= 2
            ? (WorkspaceLeftTab)LeftTabControl.SelectedIndex
            : ViewModel.WorkspaceLayout.SelectedLeftTab;
        var rightTab = RightTabControl != null && RightTabControl.SelectedIndex is >= 0 and <= 3
            ? (WorkspaceRightTab)RightTabControl.SelectedIndex
            : WorkspaceRightTab.Preview;

        return new WorkspaceTabContext
        {
            Title = item.Name ?? string.Empty,
            Subtitle = WorkspaceTabItemViewModel.BuildSubtitle(typeName, sourceFile),
            AssetUniqueId = uniqueId,
            PathId = item.PathID,
            AssetType = typeName,
            AssetTypeId = (int)item.Type,
            SerializedFileName = sourceFile,
            ActiveLeftTab = leftTab,
            ActiveRightTab = rightTab,
            SearchQuery = listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty
        };
    }

    private static WorkspaceTabHistoryEntry? CreateHistoryEntryFromAssetItem(AssetItem item)
    {
        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId) && item.PathID == 0)
        {
            return null;
        }

        var sourceFile = ResolveAssetSourceFileName(item);
        var typeName = !string.IsNullOrWhiteSpace(item.DisplayType)
            ? item.DisplayType
            : AssetItem.GetCachedTypeString(item.Type);

        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = uniqueId,
            Name = item.Name ?? string.Empty,
            TypeName = typeName,
            AssetTypeId = (int)item.Type,
            PathId = item.PathID,
            SerializedFileName = sourceFile
        };
    }

    private static AssetReferenceItem? BuildReferenceItemFromTab(WorkspaceTabItemViewModel tab)
    {
        if (!tab.HasAsset)
        {
            return null;
        }

        var assetType = Enum.IsDefined(typeof(ClassIDType), tab.AssetTypeId)
            ? (ClassIDType)tab.AssetTypeId
            : ClassIDType.UnknownType;
        var typeName = !string.IsNullOrWhiteSpace(tab.AssetType)
            ? tab.AssetType
            : AssetItem.GetCachedTypeString(assetType);

        return new AssetReferenceItem
        {
            AssetUniqueId = tab.AssetUniqueId,
            Name = tab.Title,
            AssetType = assetType,
            TypeName = typeName,
            Relation = "WorkspaceTab",
            PathId = tab.PathId,
            SerializedFileName = tab.SerializedFileName,
            Direction = AssetReferenceDirection.References
        };
    }
}
