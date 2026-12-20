#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool _workspaceTabsInitialized;
    private int _workspaceTabUiSyncDepth;
    private long _workspaceTabActivationVersion;
    private Func<SessionRestorePlan, Task>? _baseSessionRestoreHandler;
    private WorkspaceTabScene3DState? _activeScene3DTabState;
    private bool _hasPendingPersistedWorkspaceTabRestore;
    private bool _userInteractedDuringProjectLoad;
    private bool _isAutoRestoringPersistedProjectTab;
    private bool _workspaceTabsSavedForTeardown;

    private bool IsSuppressingWorkspaceTabFeedback => Volatile.Read(ref _workspaceTabUiSyncDepth) > 0;

    private void InitializeWorkspaceTabs()
    {
        if (_workspaceTabsInitialized)
        {
            return;
        }

        _workspaceTabsInitialized = true;
        _workspaceTabsSavedForTeardown = false;

        var projectKey = GetCurrentProductivityProjectKey();
        ViewModel.WorkspaceTabs.LoadForProject(projectKey, raiseActivatedEvent: false);
        _userInteractedDuringProjectLoad = false;
        _hasPendingPersistedWorkspaceTabRestore = ViewModel.WorkspaceTabs.ActiveTab?.HasContent == true;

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

    private void SnapshotAndSaveWorkspaceTabsIfReady()
    {
        if (!_workspaceTabsInitialized || _workspaceTabsSavedForTeardown || _hasPendingPersistedWorkspaceTabRestore)
        {
            ViewModel.WorkspaceTabs.FlushPendingSave();
            return;
        }

        var activeTab = ViewModel.WorkspaceTabs.ActiveTab;
        if (activeTab != null)
        {
            SnapshotLightweightContextToTab(activeTab);
        }

        if (ViewModel.WorkspaceTabs.TabCount > 1
            || ViewModel.WorkspaceTabs.PinnedTabCount > 0
            || activeTab?.HasContent == true)
        {
            ViewModel.WorkspaceTabs.SaveToStore();
        }
        else
        {
            ViewModel.WorkspaceTabs.FlushPendingSave();
        }
    }

    private void TeardownWorkspaceTabs()
    {
        if (!_workspaceTabsInitialized)
        {
            ViewModel.WorkspaceTabs.FlushPendingSave();
            return;
        }

        SnapshotAndSaveWorkspaceTabsIfReady();
        ViewModel.WorkspaceTabs.FlushPendingSave();
        ViewModel.SessionRecoveryService.FlushPendingCheckpoint();
        _workspaceTabsSavedForTeardown = true;
        _workspaceTabsInitialized = false;
        _hasPendingPersistedWorkspaceTabRestore = false;
        _activeScene3DTabState = null;
        Interlocked.Increment(ref _workspaceTabActivationVersion);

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

    private void ResetFormPreservingWorkspaceTabs()
    {
        SnapshotAndSaveWorkspaceTabsIfReady();
        Interlocked.Increment(ref _workspaceTabActivationVersion);
        Interlocked.Increment(ref _workspaceTabUiSyncDepth);
        try
        {
            ResetForm();
        }
        finally
        {
            Interlocked.Decrement(ref _workspaceTabUiSyncDepth);
        }
    }

    private void PrepareWorkspaceTabsForLoadedProject()
    {
        if (!_workspaceTabsInitialized || IsWindowClosingOrClosed)
        {
            return;
        }

        Interlocked.Increment(ref _workspaceTabActivationVersion);
        _activeScene3DTabState = null;

        var projectKey = GetCurrentProductivityProjectKey();
        Interlocked.Increment(ref _workspaceTabUiSyncDepth);
        try
        {
            ViewModel.WorkspaceTabs.LoadForProject(projectKey, raiseActivatedEvent: false);
            _userInteractedDuringProjectLoad = false;

            var activeTab = ViewModel.WorkspaceTabs.ActiveTab;
            _hasPendingPersistedWorkspaceTabRestore = activeTab?.HasContent == true;

            if (activeTab != null && activeTab.HasContent)
            {
                if (LeftTabControl != null)
                {
                    var desiredLeft = activeTab.HasScene3D || activeTab.HasSceneHierarchyNode
                        ? (int)WorkspaceLeftTab.SceneHierarchy
                        : (int)activeTab.ActiveLeftTab;
                    if (desiredLeft is >= 0 and <= 2 && LeftTabControl.SelectedIndex != desiredLeft)
                    {
                        LeftTabControl.SelectedIndex = desiredLeft;
                    }
                }

                if (RightTabControl != null)
                {
                    var desiredRight = activeTab.HasScene3D
                        ? (int)WorkspaceRightTab.Preview
                        : (int)activeTab.ActiveRightTab;
                    if (desiredRight is >= 0 and <= 3 && RightTabControl.SelectedIndex != desiredRight)
                    {
                        RightTabControl.SelectedIndex = desiredRight;
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _workspaceTabUiSyncDepth);
        }

        SyncWorkspaceTabsCheckpoint();
    }

    private void ScheduleRestorePersistedActiveWorkspaceTabAfterProjectLoad()
    {
        if (!_workspaceTabsInitialized
            || IsWindowClosingOrClosed
            || _isReturningToProjectManager
            || !_hasPendingPersistedWorkspaceTabRestore
            || _userInteractedDuringProjectLoad)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () => _ = RestorePersistedActiveWorkspaceTabAfterProjectLoadAsync(),
            DispatcherPriority.Background);
    }

    private async Task RestorePersistedActiveWorkspaceTabAfterProjectLoadAsync()
    {
        if (!_workspaceTabsInitialized
            || IsWindowClosingOrClosed
            || _isReturningToProjectManager
            || !_hasPendingPersistedWorkspaceTabRestore
            || _userInteractedDuringProjectLoad)
        {
            return;
        }

        var activeTab = ViewModel.WorkspaceTabs.ActiveTab;
        if (activeTab == null || !activeTab.HasContent)
        {
            _hasPendingPersistedWorkspaceTabRestore = false;
            return;
        }

        if (activeTab.HasAsset
            && assetsManager.ProjectIndex.Count == 0
            && _eagerExportableAssets.Count == 0)
        {
            return;
        }

        if ((activeTab.HasScene3D || activeTab.HasSceneHierarchyNode)
            && assetsManager.ProjectIndex.Count == 0
            && assetsManager.assetsFileList.Count == 0
            && SceneHierarchy.Nodes.Count == 0
            && sceneTreeNodes.Count == 0)
        {
            return;
        }

        _hasPendingPersistedWorkspaceTabRestore = false;
        var activationVersion = Interlocked.Increment(ref _workspaceTabActivationVersion);
        _isAutoRestoringPersistedProjectTab = true;
        try
        {
            await ApplyWorkspaceTabContextAsync(activeTab, activationVersion);
        }
        finally
        {
            _isAutoRestoringPersistedProjectTab = false;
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
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!IsSuppressingWorkspaceTabFeedback)
        {
            // Memory-less invariant: capture only lightweight strings/IDs/camera pose, never decoded bitmaps, meshes, or GPU handles.
            SnapshotLightweightContextToTab(outgoingTab);
            ViewModel.WorkspaceTabs.ScheduleSaveToStore();
        }

        CancelPendingPreview();
        CancelPendingScene3DPreview();
        _dumpRequestCoordinator.CancelCurrent();
        _referencesRequestCoordinator.CancelCurrent();
        _scriptRequestCoordinator.CancelCurrent();
        SuspendPreviewForHiddenTab();
    }

    private void OnMainWindowWorkspaceTabActivated(WorkspaceTabSwitchEventArgs e)
    {
        if (IsWindowClosingOrClosed || e.CurrentTab == null || IsSuppressingWorkspaceTabFeedback)
        {
            return;
        }

        if (!_isAutoRestoringPersistedProjectTab)
        {
            _userInteractedDuringProjectLoad = true;
            _hasPendingPersistedWorkspaceTabRestore = false;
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
        if (IsWindowClosingOrClosed || IsSuppressingWorkspaceTabFeedback || LeftTabControl == null)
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
        if (IsWindowClosingOrClosed || IsSuppressingWorkspaceTabFeedback || RightTabControl == null)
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
        if (IsWindowClosingOrClosed || IsSuppressingWorkspaceTabFeedback || _isNavigatingHistory || assetItem == null)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedWorkspaceTabRestore = false;

        var entry = CreateHistoryEntryFromAssetItem(assetItem);
        if (entry == null)
        {
            return;
        }

        ViewModel.WorkspaceTabs.RecordNavigationOnActiveTab(entry);
        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
    }

    private void OnWorkspaceTabsScene3DOpened(WorkspaceTabScene3DState sceneState, string title)
    {
        if (IsWindowClosingOrClosed || IsSuppressingWorkspaceTabFeedback || sceneState == null)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedWorkspaceTabRestore = false;

        var subtitle = sceneState.EntireScene ? "Scene 3D" : "Subtree 3D";
        ViewModel.WorkspaceTabs.ApplyScene3DContext(sceneState, title, subtitle, persist: true);
        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
    }

    private void OnWorkspaceTabsSceneHierarchyNodeSelected(GameObjectNode node)
    {
        if (IsWindowClosingOrClosed || IsSuppressingWorkspaceTabFeedback || node == null || node.IsPlaceholder)
        {
            return;
        }

        _userInteractedDuringProjectLoad = true;
        _hasPendingPersistedWorkspaceTabRestore = false;

        var info = ExtractSceneHierarchyNodeDescriptor(node);
        ViewModel.WorkspaceTabs.ApplySceneHierarchyNodeContext(
            info.NodeName,
            info.PathId,
            info.SerializedFileName,
            info.SceneName,
            info.ViewMode,
            persist: true);
        ViewModel.SyncPreviewSessionNavigationFromActiveTab();
    }

    private void OpenSelectedAssetInNewTabCommandHandler()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (assetContextItem == null && LeftTabControl?.SelectedIndex == 0)
        {
            if (SceneHierarchy.IsScenesMode
                && SceneTreeView?.SelectedItem is GameObjectNode selectedNode
                && !selectedNode.IsPlaceholder)
            {
                var openIn3D = selectedNode.IsLazySceneRoot || (selectedNode.Parent == null && selectedNode.GameObject == null);
                OpenSelectedSceneInNewTab(selectedNode, openIn3D);
                return;
            }

            if (SceneHierarchy.IsContainersMode
                && ContainersTreeView?.SelectedItem is ContainerTreeNode { IsAssetLeaf: true } containerNode)
            {
                var containerItem = TryLocateExistingAssetItemForContainerNode(containerNode)
                    ?? MaterializeAssetItemForContainerNode(containerNode);
                if (containerItem != null)
                {
                    var containerContext = BuildLightweightTabContext(containerItem);
                    var containerTab = ViewModel.WorkspaceTabs.OpenNewTab(containerContext);
                    StatusStripUpdate(ViewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", containerTab.DisplayTitle));
                    return;
                }
            }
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

    internal void OpenSelectedSceneInNewTab(GameObjectNode? node = null, bool openIn3D = true)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var targetNode = node
            ?? SceneTreeView?.SelectedItem as GameObjectNode
            ?? SceneHierarchy.SelectedNode;
        while (targetNode != null && targetNode.IsPlaceholder)
        {
            targetNode = targetNode.Parent;
        }

        if (targetNode == null)
        {
            var created = ViewModel.WorkspaceTabs.OpenNewTab();
            StatusStripUpdate(ViewModel.Localization.FormatString("WorkspaceTabs.OpenedStatus", created.DisplayTitle));
            return;
        }

        WorkspaceTabContext context;
        if (openIn3D)
        {
            var entireScene = targetNode.IsLazySceneRoot || targetNode.Parent == null;
            context = BuildLightweightScene3DTabContext(targetNode, entireScene);
        }
        else
        {
            context = BuildLightweightSceneHierarchyTabContext(targetNode);
        }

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

        WorkspaceTabScene3DState? pendingScene3DToRestore = null;
        GameObjectNode? resolvedScene3DNode = null;

        Interlocked.Increment(ref _workspaceTabUiSyncDepth);
        try
        {
            if (LeftTabControl != null)
            {
                var leftIndex = tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode
                    ? (int)WorkspaceLeftTab.SceneHierarchy
                    : (int)tab.ActiveLeftTab;
                if (leftIndex is >= 0 and <= 2 && LeftTabControl.SelectedIndex != leftIndex)
                {
                    LeftTabControl.SelectedIndex = leftIndex;
                }
            }

            if (RightTabControl != null)
            {
                var rightIndex = tab.ContentKind == WorkspaceTabContentKind.Scene3D
                    ? (int)WorkspaceRightTab.Preview
                    : (int)tab.ActiveRightTab;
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

            if (tab.ContentKind == WorkspaceTabContentKind.Scene3D && tab.Scene3DState is { HasIdentity: true } scene3DState)
            {
                resolvedScene3DNode = await ResolveGameObjectNodeForScene3DStateAsync(scene3DState, activationVersion);
                if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
                {
                    return;
                }

                if (resolvedScene3DNode != null && SceneTreeView != null && SceneHierarchy.VisibleNodes.Contains(resolvedScene3DNode))
                {
                    _suppressSceneTreeSelectionChanged = true;
                    try
                    {
                        SceneTreeView.SelectedItem = resolvedScene3DNode;
                        SceneHierarchy.SelectedNode = resolvedScene3DNode;
                    }
                    finally
                    {
                        _suppressSceneTreeSelectionChanged = false;
                    }
                }

                if (resolvedScene3DNode == null
                    && assetsManager.assetsFileList.Count == 0
                    && string.IsNullOrWhiteSpace(scene3DState.SceneCacheKey))
                {
                    ClearPreview($"Scene '{tab.DisplayTitle}' is not currently loaded.");
                    return;
                }

                pendingScene3DToRestore = scene3DState.Clone();
            }
            else if (tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode && tab.HasSceneHierarchyNode)
            {
                if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
                {
                    ClearScene3DAndLive2DPreviewState();
                }

                if (!string.IsNullOrWhiteSpace(tab.HierarchyViewMode)
                    && Enum.TryParse<SceneHierarchyViewMode>(tab.HierarchyViewMode, ignoreCase: true, out var parsedMode))
                {
                    SceneHierarchy.SetActiveMode(parsedMode);
                }
                else
                {
                    SceneHierarchy.SetActiveMode(SceneHierarchyViewMode.Scenes);
                }

                var resolvedHierarchyNode = await ResolveGameObjectNodeForHierarchyTabAsync(tab, activationVersion);
                if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
                {
                    return;
                }

                if (resolvedHierarchyNode == null)
                {
                    ClearPreview();
                    return;
                }

                resolvedHierarchyNode.ExpandAncestors();
                if (SceneTreeView != null)
                {
                    _suppressSceneTreeSelectionChanged = true;
                    try
                    {
                        SceneTreeView.SelectedItem = resolvedHierarchyNode;
                        SceneHierarchy.SelectedNode = resolvedHierarchyNode;
                        SceneTreeView.ScrollIntoView(resolvedHierarchyNode);
                    }
                    finally
                    {
                        _suppressSceneTreeSelectionChanged = false;
                    }
                }

                if (ViewModel.Options.EnablePreview)
                {
                    InspectSceneHierarchyNode(resolvedHierarchyNode, updateWorkspaceTab: false);
                }
                else
                {
                    ClearPreview("Preview disabled");
                }

                return;
            }
            else if (tab.HasAsset)
            {
                if (ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
                {
                    ClearScene3DAndLive2DPreviewState();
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
                        GLPreviewControl?.ResumeAfterHiddenTab();
                        QueuePreviewAsset(resolvedItem, immediate: true);
                        break;
                }

                return;
            }
            else
            {
                if (AssetListDataGrid != null)
                {
                    AssetListDataGrid.SelectedItem = null;
                }

                if (SceneTreeView != null)
                {
                    _suppressSceneTreeSelectionChanged = true;
                    try
                    {
                        SceneTreeView.SelectedItem = null;
                        SceneHierarchy.SelectedNode = null;
                    }
                    finally
                    {
                        _suppressSceneTreeSelectionChanged = false;
                    }
                }

                ClearPreview();
                return;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _workspaceTabUiSyncDepth);
        }

        if (pendingScene3DToRestore != null
            && !IsWindowClosingOrClosed
            && activationVersion == Volatile.Read(ref _workspaceTabActivationVersion))
        {
            await PreviewSceneHierarchyNodeIn3DAsync(
                selectedNode: resolvedScene3DNode,
                entireScene: pendingScene3DToRestore.EntireScene,
                restoreSceneState: pendingScene3DToRestore,
                skipWorkspaceTabUpdate: true);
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

        if ((ViewModel.Scene3DPreview.IsSceneModeActive || ViewModel.Scene3DPreview.IsLoading)
            && _activeScene3DTabState != null)
        {
            var captured = CaptureCurrentScene3DState(_activeScene3DTabState);
            var title = !string.IsNullOrWhiteSpace(captured.SceneTitle)
                ? captured.SceneTitle
                : (!string.IsNullOrWhiteSpace(ViewModel.Scene3DPreview.SceneTitle)
                    ? ViewModel.Scene3DPreview.SceneTitle
                    : tab.Title);
            var subtitle = captured.EntireScene ? "Scene 3D" : "Subtree 3D";
            tab.ApplyScene3DContext(captured, title, subtitle);
            return;
        }

        if (tab.HasScene3D && _hasPendingPersistedWorkspaceTabRestore)
        {
            return;
        }

        if (LeftTabControl?.SelectedIndex == 0
            && SceneTreeView?.SelectedItem is GameObjectNode selectedNode
            && !selectedNode.IsPlaceholder
            && (PreviewSession.IsGameObjectInspectorVisible
                || tab.ContentKind == WorkspaceTabContentKind.SceneHierarchyNode
                || AssetListDataGrid?.SelectedItem == null))
        {
            var info = ExtractSceneHierarchyNodeDescriptor(selectedNode);
            tab.ApplySceneHierarchyNodeContext(
                info.NodeName,
                info.PathId,
                info.SerializedFileName,
                info.SceneName,
                info.ViewMode);
            return;
        }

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

    private WorkspaceTabScene3DState BuildActiveScene3DTabState(
        string title,
        LazySceneDescriptor? descriptor,
        GameObjectNode? previewTargetNode,
        string? sceneCacheKey,
        bool entireScene,
        IReadOnlyList<SerializedFile> loadedFilesSnapshot,
        WorkspaceTabScene3DState? restoreSceneState)
    {
        var state = restoreSceneState != null
            ? restoreSceneState.Clone()
            : new WorkspaceTabScene3DState();

        state.SceneTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (descriptor?.Name ?? state.SceneTitle);

        var serializedFileName = descriptor?.SerializedFileName
            ?? previewTargetNode?.CachedSerializedFileName
            ?? previewTargetNode?.GameObject?.assetsFile?.fileName
            ?? (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].fileName : null);
        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            state.SceneSerializedFileName = serializedFileName;
        }

        var sourcePath = !string.IsNullOrWhiteSpace(descriptor?.OriginalPath)
            ? descriptor!.OriginalPath
            : (!string.IsNullOrWhiteSpace(descriptor?.ScenePath)
                ? descriptor!.ScenePath
                : (loadedFilesSnapshot.Count == 1 ? loadedFilesSnapshot[0].originalPath : null));
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            state.SceneSourcePath = sourcePath;
        }

        if (!string.IsNullOrWhiteSpace(sceneCacheKey))
        {
            state.SceneCacheKey = sceneCacheKey;
        }

        if (previewTargetNode != null)
        {
            state.TargetNodeName = previewTargetNode.Name ?? string.Empty;
            if (!entireScene)
            {
                var pathId = previewTargetNode.GameObject?.m_PathID ?? previewTargetNode.CachedGameObjectPathId;
                if (pathId != 0)
                {
                    state.TargetNodePathId = pathId;
                }
            }
            else
            {
                state.TargetNodePathId = 0;
            }
        }

        state.EntireScene = entireScene;

        if (restoreSceneState == null)
        {
            ViewModel.CaptureScene3DViewSettingsToState(state);
        }

        return state.Normalize();
    }

    private WorkspaceTabScene3DState CaptureCurrentScene3DState(WorkspaceTabScene3DState baseState)
    {
        var captured = baseState.Clone();

        if (GLPreviewControl != null
            && ViewModel.Scene3DPreview.IsSceneModeActive
            && !ViewModel.Scene3DPreview.IsLoading
            && GLPreviewControl.TryCaptureScene3DCameraPose(out var pos, out var yaw, out var pitch))
        {
            captured.HasCameraPose = true;
            captured.CameraPosX = pos.X;
            captured.CameraPosY = pos.Y;
            captured.CameraPosZ = pos.Z;
            captured.CameraYaw = yaw;
            captured.CameraPitch = pitch;
        }

        if (ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            ViewModel.CaptureScene3DViewSettingsToState(captured);
        }

        return captured.Normalize();
    }

    private void ApplyRestoredScene3DCameraPoseAndWalkMode(WorkspaceTabScene3DState restoreSceneState)
    {
        ViewModel.Scene3DPreview.CameraMoveSpeed = restoreSceneState.CameraMoveSpeed;

        if (restoreSceneState.HasCameraPose && GLPreviewControl != null)
        {
            var pose = new System.Numerics.Vector3(
                restoreSceneState.CameraPosX,
                restoreSceneState.CameraPosY,
                restoreSceneState.CameraPosZ);
            GLPreviewControl.TryRestoreScene3DCameraPose(
                pose,
                restoreSceneState.CameraYaw,
                restoreSceneState.CameraPitch);
        }

        ViewModel.Scene3DPreview.IsThirdPersonWalkCamera = restoreSceneState.IsThirdPersonWalkCamera;
        ViewModel.Scene3DPreview.IsWalkModeEnabled = restoreSceneState.IsWalkModeEnabled;

        if (restoreSceneState.IsWalkModeEnabled && restoreSceneState.HasCameraPose && GLPreviewControl != null)
        {
            var pose = new System.Numerics.Vector3(
                restoreSceneState.CameraPosX,
                restoreSceneState.CameraPosY,
                restoreSceneState.CameraPosZ);
            GLPreviewControl.TryRestoreScene3DCameraPose(
                pose,
                restoreSceneState.CameraYaw,
                restoreSceneState.CameraPitch);
        }

        GLPreviewControl?.SyncScene3DSettingsFromViewModel();
    }

    private void SyncActiveScene3DTabStateAfterLoad(WorkspaceTabScene3DState baseState, string title, bool persist)
    {
        var captured = CaptureCurrentScene3DState(baseState);
        _activeScene3DTabState = captured;

        if (ViewModel.WorkspaceTabs.ActiveTab is { } activeTab && activeTab.HasScene3D)
        {
            activeTab.ApplyScene3DContext(captured, title, captured.EntireScene ? "Scene 3D" : "Subtree 3D");
            if (persist)
            {
                ViewModel.WorkspaceTabs.ScheduleSaveToStore();
                SyncWorkspaceTabsCheckpoint();
            }
        }
    }

    private async Task<GameObjectNode?> ResolveGameObjectNodeForScene3DStateAsync(
        WorkspaceTabScene3DState state,
        long activationVersion)
    {
        var sceneRoot = FindMatchingSceneRootNode(
            state.SceneCacheKey,
            state.SceneSerializedFileName,
            state.SceneSourcePath,
            state.SceneTitle);

        if (sceneRoot == null && assetsManager.LazyLoading)
        {
            var cacheFolder = GetCurrentCacheFolderPath();
            var scanResultSnapshot = currentScanResult;
            var projectRoot = !string.IsNullOrWhiteSpace(cacheFolder) ? cacheFolder : assetsManager.ProjectRoot;

            var matchedDescriptor = await Task.Run(() =>
            {
                List<IndexedSceneRecord>? sqliteScenes = null;
                if (scanResultSnapshot != null && !string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
                {
                    var signature = _sqliteCache.GetFolderSignature(scanResultSnapshot);
                    sqliteScenes = _sqliteCache.GetIndexedScenes(cacheFolder, signature);
                }

                if (sqliteScenes is { Count: > 0 })
                {
                    var quickDescriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                        discoveredScenes: null,
                        sqliteIndexedScenes: sqliteScenes);
                    var quickMatch = FindMatchingLazySceneDescriptor(quickDescriptors, state);
                    if (quickMatch != null)
                    {
                        return quickMatch;
                    }
                }

                if (assetsManager.ProjectIndex.Count > 0 || assetsManager.assetsFileList.Count > 0)
                {
                    var discovered = ProjectLoadingService.DiscoverScenesAndExternals(assetsManager, projectRoot);
                    var fullDescriptors = SceneHierarchyBuilderService.BuildLazySceneDescriptors(
                        discovered.Scenes,
                        sqliteScenes,
                        discovered.SceneFileStats,
                        discovered.CompanionStageFilesBySceneSf);
                    return FindMatchingLazySceneDescriptor(fullDescriptors, state);
                }

                return null;
            });

            if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
            {
                return null;
            }

            if (matchedDescriptor != null)
            {
                sceneRoot = FindMatchingSceneRootNode(
                    SQLiteProjectIndexCache.BuildSceneCacheKey(matchedDescriptor),
                    matchedDescriptor.SerializedFileName,
                    matchedDescriptor.OriginalPath,
                    matchedDescriptor.Name);

                sceneRoot ??= new GameObjectNode
                {
                    Name = !string.IsNullOrWhiteSpace(matchedDescriptor.Name)
                        ? matchedDescriptor.Name
                        : matchedDescriptor.SerializedFileName,
                    LazyScene = matchedDescriptor,
                    IsLazySceneRoot = true
                };
            }
            else if (!string.IsNullOrWhiteSpace(state.SceneSerializedFileName)
                || !string.IsNullOrWhiteSpace(state.SceneSourcePath))
            {
                var syntheticDescriptor = new LazySceneDescriptor
                {
                    Name = !string.IsNullOrWhiteSpace(state.SceneTitle)
                        ? state.SceneTitle
                        : state.SceneSerializedFileName,
                    SerializedFileName = state.SceneSerializedFileName,
                    OriginalPath = state.SceneSourcePath,
                    ScenePath = state.SceneSourcePath
                };
                sceneRoot = new GameObjectNode
                {
                    Name = syntheticDescriptor.Name,
                    LazyScene = syntheticDescriptor,
                    IsLazySceneRoot = true
                };
            }
        }

        if (sceneRoot == null)
        {
            if (!state.EntireScene && (state.TargetNodePathId != 0 || !string.IsNullOrWhiteSpace(state.TargetNodeName)))
            {
                return FindDescendantGameObjectNode(GetAllSceneRootNodesSnapshot(), state.TargetNodePathId, state.TargetNodeName);
            }

            return null;
        }

        if (state.EntireScene || (state.TargetNodePathId == 0 && string.IsNullOrWhiteSpace(state.TargetNodeName)))
        {
            return sceneRoot;
        }

        if (sceneRoot.IsLazySceneRoot && !sceneRoot.IsSceneLoaded)
        {
            await ExpandLazySceneNodeAsync(sceneRoot);
            if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
            {
                return null;
            }
        }

        var targetDescendant = FindDescendantGameObjectNode(new[] { sceneRoot }, state.TargetNodePathId, state.TargetNodeName);
        return targetDescendant ?? sceneRoot;
    }

    private async Task<GameObjectNode?> ResolveGameObjectNodeForHierarchyTabAsync(
        WorkspaceTabItemViewModel tab,
        long activationVersion)
    {
        if (assetsManager.LazyLoading && SceneHierarchy.Nodes.Count == 0)
        {
            RefreshLazySceneHierarchyNowAsync(lazyIndexingSessionId, forceFullScan: false);
            for (var attempt = 0; attempt < 20 && SceneHierarchy.Nodes.Count == 0; attempt++)
            {
                await Task.Delay(25);
                if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
                {
                    return null;
                }
            }
        }

        var roots = GetAllSceneRootNodesSnapshot();
        if (roots.Count == 0)
        {
            return null;
        }

        var matchingSceneRoot = FindMatchingSceneRootNode(
            sceneCacheKey: null,
            serializedFileName: tab.HierarchySceneFileName,
            sourcePath: null,
            sceneTitle: tab.HierarchyNodeName);

        if (matchingSceneRoot != null)
        {
            if (tab.HierarchyNodePathId == 0
                && string.Equals(matchingSceneRoot.Name, tab.HierarchyNodeName, StringComparison.OrdinalIgnoreCase))
            {
                return matchingSceneRoot;
            }

            if (matchingSceneRoot.IsLazySceneRoot && !matchingSceneRoot.IsSceneLoaded && tab.HierarchyNodePathId != 0)
            {
                await ExpandLazySceneNodeAsync(matchingSceneRoot);
                if (IsWindowClosingOrClosed || activationVersion != Volatile.Read(ref _workspaceTabActivationVersion))
                {
                    return null;
                }
            }

            var exactInScene = FindDescendantGameObjectNode(
                new[] { matchingSceneRoot },
                tab.HierarchyNodePathId,
                tab.HierarchyNodeName);
            if (exactInScene != null)
            {
                return exactInScene;
            }

            if (tab.HierarchyNodePathId == 0)
            {
                return matchingSceneRoot;
            }
        }

        return FindDescendantGameObjectNode(roots, tab.HierarchyNodePathId, tab.HierarchyNodeName);
    }

    private List<GameObjectNode> GetAllSceneRootNodesSnapshot()
    {
        if (SceneHierarchy.Nodes.Count > 0)
        {
            var list = new List<GameObjectNode>(SceneHierarchy.Nodes.Count);
            for (var i = 0; i < SceneHierarchy.Nodes.Count; i++)
            {
                list.Add(SceneHierarchy.Nodes[i]);
            }

            return list;
        }

        return sceneTreeNodes.Count > 0 ? new List<GameObjectNode>(sceneTreeNodes) : new List<GameObjectNode>();
    }

    private GameObjectNode? FindMatchingSceneRootNode(
        string? sceneCacheKey,
        string? serializedFileName,
        string? sourcePath,
        string? sceneTitle)
    {
        var roots = GetAllSceneRootNodesSnapshot();
        if (roots.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(sceneCacheKey))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (node.LazyScene != null
                    && string.Equals(
                        SQLiteProjectIndexCache.BuildSceneCacheKey(node.LazyScene),
                        sceneCacheKey,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(serializedFileName))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.SerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.CachedSerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.GameObject?.assetsFile?.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.OriginalPath, sourcePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.LazyScene?.ScenePath, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sceneTitle))
        {
            for (var i = 0; i < roots.Count; i++)
            {
                var node = roots[i];
                if (string.Equals(node.LazyScene?.Name, sceneTitle, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(node.Name, sceneTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
        }

        return null;
    }

    private static LazySceneDescriptor? FindMatchingLazySceneDescriptor(
        IReadOnlyList<LazySceneDescriptor> descriptors,
        WorkspaceTabScene3DState state)
    {
        if (descriptors == null || descriptors.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(state.SceneCacheKey))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(
                    SQLiteProjectIndexCache.BuildSceneCacheKey(descriptors[i]),
                    state.SceneCacheKey,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneSerializedFileName))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].SerializedFileName, state.SceneSerializedFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneSourcePath))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].OriginalPath, state.SceneSourcePath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(descriptors[i].ScenePath, state.SceneSourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(state.SceneTitle))
        {
            for (var i = 0; i < descriptors.Count; i++)
            {
                if (string.Equals(descriptors[i].Name, state.SceneTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return descriptors[i];
                }
            }
        }

        return null;
    }

    private static GameObjectNode? FindDescendantGameObjectNode(
        IReadOnlyList<GameObjectNode> roots,
        long targetPathId,
        string? targetName)
    {
        if (roots == null || roots.Count == 0)
        {
            return null;
        }

        GameObjectNode? nameFallback = null;
        var stack = new Stack<GameObjectNode>();
        for (var i = roots.Count - 1; i >= 0; i--)
        {
            stack.Push(roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.IsPlaceholder)
            {
                continue;
            }

            if (targetPathId != 0)
            {
                var nodePathId = current.GameObject?.m_PathID ?? current.CachedGameObjectPathId;
                if (nodePathId == targetPathId)
                {
                    return current;
                }
            }

            if (nameFallback == null
                && !string.IsNullOrWhiteSpace(targetName)
                && string.Equals(current.Name, targetName, StringComparison.OrdinalIgnoreCase))
            {
                nameFallback = current;
                if (targetPathId == 0)
                {
                    return current;
                }
            }

            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }

        return nameFallback;
    }

    private (string NodeName, long PathId, string SerializedFileName, string SceneName, string ViewMode) ExtractSceneHierarchyNodeDescriptor(GameObjectNode node)
    {
        var sceneRoot = SceneGlbExportService.FindSceneRootNode(node);
        var pathId = node.GameObject?.m_PathID ?? node.CachedGameObjectPathId;
        var serializedFileName = node.GameObject?.assetsFile?.fileName
            ?? node.CachedSerializedFileName
            ?? sceneRoot.LazyScene?.SerializedFileName
            ?? sceneRoot.CachedSerializedFileName
            ?? string.Empty;
        var sceneName = sceneRoot.LazyScene?.Name ?? sceneRoot.Name ?? string.Empty;
        var nodeName = !string.IsNullOrWhiteSpace(node.Name) ? node.Name : sceneName;
        return (nodeName, pathId, serializedFileName, sceneName, SceneHierarchy.ActiveMode.ToString());
    }

    private WorkspaceTabContext BuildLightweightScene3DTabContext(GameObjectNode targetNode, bool entireScene)
    {
        var sceneRoot = SceneGlbExportService.FindSceneRootNode(targetNode);
        var previewTarget = entireScene ? sceneRoot : targetNode;
        var descriptor = sceneRoot.LazyScene;
        var title = !string.IsNullOrWhiteSpace(previewTarget.Name)
            ? previewTarget.Name
            : (descriptor?.Name ?? string.Empty);
        var sceneCacheKey = descriptor != null ? SQLiteProjectIndexCache.BuildSceneCacheKey(descriptor) : string.Empty;
        var state = new WorkspaceTabScene3DState
        {
            SceneTitle = title,
            SceneSerializedFileName = descriptor?.SerializedFileName
                ?? previewTarget.CachedSerializedFileName
                ?? previewTarget.GameObject?.assetsFile?.fileName
                ?? string.Empty,
            SceneSourcePath = !string.IsNullOrWhiteSpace(descriptor?.OriginalPath)
                ? descriptor!.OriginalPath
                : (descriptor?.ScenePath ?? string.Empty),
            SceneCacheKey = sceneCacheKey,
            TargetNodeName = previewTarget.Name ?? string.Empty,
            TargetNodePathId = !entireScene ? (previewTarget.GameObject?.m_PathID ?? previewTarget.CachedGameObjectPathId) : 0L,
            EntireScene = entireScene
        };
        ViewModel.CaptureScene3DViewSettingsToState(state);

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.Scene3D,
            Title = title,
            Subtitle = entireScene ? "Scene 3D" : "Subtree 3D",
            Scene3DState = state,
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty
        };
    }

    private WorkspaceTabContext BuildLightweightSceneHierarchyTabContext(GameObjectNode targetNode)
    {
        var info = ExtractSceneHierarchyNodeDescriptor(targetNode);
        var subtitle = !string.IsNullOrWhiteSpace(info.SceneName)
            && !string.Equals(info.SceneName, info.NodeName, StringComparison.OrdinalIgnoreCase)
            ? $"Scene Hierarchy • {info.SceneName}"
            : (!string.IsNullOrWhiteSpace(info.SerializedFileName)
                ? $"Scene Hierarchy • {info.SerializedFileName}"
                : "Scene Hierarchy");

        return new WorkspaceTabContext
        {
            ContentKind = WorkspaceTabContentKind.SceneHierarchyNode,
            Title = info.NodeName,
            Subtitle = subtitle,
            HierarchyNodeName = info.NodeName,
            HierarchyNodePathId = info.PathId,
            HierarchySceneFileName = info.SerializedFileName,
            HierarchyViewMode = info.ViewMode,
            ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
            ActiveRightTab = WorkspaceRightTab.Preview,
            SearchQuery = listSearch?.Text ?? ViewModel.AssetList.SearchText ?? string.Empty
        };
    }

    private void SyncWorkspaceTabsCheckpoint()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ViewModel.ScheduleSyncWorkspaceTabsToSessionRecovery();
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
            ContentKind = WorkspaceTabContentKind.Asset,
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
