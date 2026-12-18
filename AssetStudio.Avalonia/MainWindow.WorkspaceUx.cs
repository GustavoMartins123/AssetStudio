#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool _workspaceUxInitialized;
    private bool _suppressWorkspaceSplitCapture;
    private int _currentLandmarkIndex;

    private void InitializeWorkspaceUx()
    {
        if (_workspaceUxInitialized)
        {
            return;
        }

        _workspaceUxInitialized = true;

        ViewModel.KeyboardShortcuts.LoadFromSettings(appSettings);
        ViewModel.Localization.CurrentCultureName = string.IsNullOrWhiteSpace(appSettings.PreferredCulture)
            ? LocalizationService.DefaultCultureName
            : appSettings.PreferredCulture;

        var projectKey = GetCurrentProductivityProjectKey();
        ViewModel.WorkspaceLayout.LoadForProject(projectKey, raiseAppliedEvent: false);
        ApplyWorkspaceLayoutPresetToWindow(ViewModel.WorkspaceLayout.CreateCurrentPresetSnapshot(), applyTabs: false);

        ViewModel.WorkspaceLayout.LayoutApplied += OnWorkspaceLayoutAppliedToWindow;
        ViewModel.WorkspaceLayout.PropertyChanged += OnWorkspaceLayoutViewModelPropertyChanged;
        ViewModel.Options.PreferredCultureChanged += OnPreferredCultureOptionChanged;
        ViewModel.KeyboardShortcuts.ShortcutsChanged += OnKeyboardShortcutsRegistryChanged;
        ViewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = RestoreWorkspaceSessionFromPlanAsync;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged += OnWorkspaceUxLeftTabChanged;
        }

        if (RightTabControl != null)
        {
            RightTabControl.SelectionChanged += OnWorkspaceUxRightTabChanged;
        }

        if (MainWorkspaceGridSplitter != null)
        {
            MainWorkspaceGridSplitter.DragCompleted += OnWorkspaceSplitterDragCompleted;
        }

        if (AssetListDataGrid != null)
        {
            AssetListDataGrid.SelectionChanged += OnWorkspaceUxAssetSelectionChanged;
        }

        SyncWindowKeyBindingsFromRegistry();

        // Detect previous unexpected exit before starting the new session checkpoint.
        ViewModel.SessionRecovery.CheckForPendingRecovery();
        BeginActiveSessionRecoveryCheckpoint();
    }

    private void TeardownWorkspaceUx()
    {
        if (!_workspaceUxInitialized)
        {
            return;
        }

        _workspaceUxInitialized = false;

        ViewModel.WorkspaceLayout.LayoutApplied -= OnWorkspaceLayoutAppliedToWindow;
        ViewModel.WorkspaceLayout.PropertyChanged -= OnWorkspaceLayoutViewModelPropertyChanged;
        ViewModel.Options.PreferredCultureChanged -= OnPreferredCultureOptionChanged;
        ViewModel.KeyboardShortcuts.ShortcutsChanged -= OnKeyboardShortcutsRegistryChanged;
        ViewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = null;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectionChanged -= OnWorkspaceUxLeftTabChanged;
        }

        if (RightTabControl != null)
        {
            RightTabControl.SelectionChanged -= OnWorkspaceUxRightTabChanged;
        }

        if (MainWorkspaceGridSplitter != null)
        {
            MainWorkspaceGridSplitter.DragCompleted -= OnWorkspaceSplitterDragCompleted;
        }

        if (AssetListDataGrid != null)
        {
            AssetListDataGrid.SelectionChanged -= OnWorkspaceUxAssetSelectionChanged;
        }

        try
        {
            ViewModel.SessionRecoveryService.MarkCleanShutdown();
        }
        catch
        {
        }
    }

    private void BeginActiveSessionRecoveryCheckpoint()
    {
        var projectKey = GetCurrentProductivityProjectKey();
        var projectId = projectContext?.Project.Id ?? string.Empty;
        var projectName = projectContext?.Project.DisplayName ?? ViewModel.ProjectSession.ProjectDisplayName;
        var projectRoot = projectContext?.Project.ProjectRoot ?? ViewModel.ProjectSession.ProjectFolderPath;

        ViewModel.SessionRecoveryService.BeginSession(
            projectKey: projectKey,
            projectId: projectId,
            projectName: projectName,
            projectRootPath: projectRoot,
            activity: ViewModel.WorkspaceLayout.ActiveActivity,
            leftTab: ViewModel.WorkspaceLayout.SelectedLeftTab,
            rightTab: ViewModel.WorkspaceLayout.SelectedRightTab);
    }

    private void UpdateSessionRecoveryCheckpoint()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var selectedAsset = AssetListDataGrid?.SelectedItem as AssetItem;
        var openPaths = _lastLoadedPaths != null
            ? _lastLoadedPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList()
            : new List<string>();
        var projectRoot = projectContext?.Project.ProjectRoot ?? ViewModel.ProjectSession.ProjectFolderPath ?? string.Empty;

        ViewModel.SessionRecoveryService.UpdateCheckpoint(state =>
        {
            state.ProjectKey = GetCurrentProductivityProjectKey();
            state.ProjectId = projectContext?.Project.Id ?? string.Empty;
            state.ProjectName = projectContext?.Project.DisplayName ?? ViewModel.ProjectSession.ProjectDisplayName ?? string.Empty;
            state.ProjectRootPath = projectRoot;
            state.OpenLoadPaths = openPaths;
            state.IsLazyMode = assetsManager.LazyLoading;
            state.ActiveActivity = ViewModel.WorkspaceLayout.ActiveActivity;
            state.SelectedLeftTab = ViewModel.WorkspaceLayout.SelectedLeftTab;
            state.SelectedRightTab = ViewModel.WorkspaceLayout.SelectedRightTab;
            state.ActiveSearchQuery = ViewModel.AssetList.SearchText ?? string.Empty;
            if (selectedAsset != null)
            {
                state.SelectedAssetUniqueId = ResolveCanonicalAssetUniqueId(selectedAsset);
                state.SelectedAssetPathId = selectedAsset.PathID;
                state.SelectedAssetName = selectedAsset.Name ?? string.Empty;
            }
        });
    }

    private Task RestoreWorkspaceSessionFromPlanAsync(SessionRestorePlan plan)
    {
        if (IsWindowClosingOrClosed)
        {
            return Task.CompletedTask;
        }

        // Recovery restores workspace layout, tabs, and search context only; uncommitted edits are never re-applied.
        if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            ViewModel.WorkspaceLayout.LoadForProject(plan.ProjectKey, raiseAppliedEvent: false);
        }

        ViewModel.WorkspaceLayout.SwitchActivity(plan.ActiveActivity);
        ViewModel.WorkspaceLayout.SelectedLeftTab = plan.SelectedLeftTab;
        ViewModel.WorkspaceLayout.SelectedRightTab = plan.SelectedRightTab;

        if (LeftTabControl != null)
        {
            LeftTabControl.SelectedIndex = (int)plan.SelectedLeftTab;
        }

        if (RightTabControl != null)
        {
            RightTabControl.SelectedIndex = (int)plan.SelectedRightTab;
        }

        if (!string.IsNullOrWhiteSpace(plan.ActiveSearchQuery))
        {
            ViewModel.AssetList.SearchText = plan.ActiveSearchQuery;
            if (listSearch != null)
            {
                listSearch.Text = plan.ActiveSearchQuery;
            }
        }

        StatusStripUpdate(ViewModel.Localization.FormatString(
            "Recovery.RestoredStatus",
            string.IsNullOrWhiteSpace(plan.ProjectName) ? ViewModel.Localization.GetString("Recovery.UnnamedProject") : plan.ProjectName));
        return Task.CompletedTask;
    }

    private void OnWorkspaceLayoutAppliedToWindow(WorkspaceLayoutPreset preset)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ApplyWorkspaceLayoutPresetToWindow(preset, applyTabs: true);
        UpdateSessionRecoveryCheckpoint();
    }

    private void OnWorkspaceLayoutViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (e.PropertyName is nameof(WorkspaceLayoutViewModel.ShowLeftPane)
            or nameof(WorkspaceLayoutViewModel.LeftPaneWidthRatio))
        {
            ApplyWorkspaceSplitColumns(ViewModel.WorkspaceLayout.ShowLeftPane, ViewModel.WorkspaceLayout.LeftPaneWidthRatio);
        }
    }

    private void ApplyWorkspaceLayoutPresetToWindow(WorkspaceLayoutPreset preset, bool applyTabs)
    {
        ApplyWorkspaceSplitColumns(preset.ShowLeftPane, preset.LeftPaneWidthRatio);

        if (!applyTabs)
        {
            return;
        }

        if (LeftTabControl != null)
        {
            var leftIndex = (int)preset.LeftTab;
            if (LeftTabControl.SelectedIndex != leftIndex)
            {
                LeftTabControl.SelectedIndex = leftIndex;
            }
        }

        if (RightTabControl != null)
        {
            var rightIndex = (int)preset.RightTab;
            if (RightTabControl.SelectedIndex != rightIndex)
            {
                RightTabControl.SelectedIndex = rightIndex;
            }
        }
    }

    private void ApplyWorkspaceSplitColumns(bool showLeftPane, double leftPaneWidthRatio)
    {
        if (MainWorkspaceSplitGrid == null || MainWorkspaceSplitGrid.ColumnDefinitions.Count < 3)
        {
            return;
        }

        _suppressWorkspaceSplitCapture = true;
        try
        {
            if (!showLeftPane)
            {
                MainWorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(0, GridUnitType.Pixel);
                MainWorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(0, GridUnitType.Pixel);
                MainWorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                return;
            }

            var clamped = WorkspaceLayoutPreset.ClampRatio(leftPaneWidthRatio, 0.68);
            MainWorkspaceSplitGrid.ColumnDefinitions[0].Width = new GridLength(clamped * 100.0, GridUnitType.Star);
            MainWorkspaceSplitGrid.ColumnDefinitions[1].Width = new GridLength(5, GridUnitType.Pixel);
            MainWorkspaceSplitGrid.ColumnDefinitions[2].Width = new GridLength((1.0 - clamped) * 100.0, GridUnitType.Star);
        }
        finally
        {
            _suppressWorkspaceSplitCapture = false;
        }
    }

    private void OnWorkspaceSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_suppressWorkspaceSplitCapture
            || IsWindowClosingOrClosed
            || MainWorkspaceSplitGrid == null
            || LeftNavigationPane == null
            || RightWorkspacePane == null)
        {
            return;
        }

        var leftWidth = LeftNavigationPane.Bounds.Width;
        var rightWidth = RightWorkspacePane.Bounds.Width;
        var total = leftWidth + rightWidth;
        if (total > 10.0)
        {
            ViewModel.WorkspaceLayout.SyncFromExternalViewState(
                leftPaneWidthRatio: leftWidth / total,
                persist: true);
        }
    }

    private void OnWorkspaceUxLeftTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || LeftTabControl == null || LeftTabControl.SelectedIndex is < 0 or > 2)
        {
            return;
        }

        ViewModel.WorkspaceLayout.SyncFromExternalViewState(
            leftTab: (WorkspaceLeftTab)LeftTabControl.SelectedIndex,
            persist: true);
        UpdateSessionRecoveryCheckpoint();
    }

    private void OnWorkspaceUxRightTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || RightTabControl == null || RightTabControl.SelectedIndex is < 0 or > 3)
        {
            return;
        }

        ViewModel.WorkspaceLayout.SyncFromExternalViewState(
            rightTab: (WorkspaceRightTab)RightTabControl.SelectedIndex,
            persist: true);
        UpdateSessionRecoveryCheckpoint();
    }

    private void OnWorkspaceUxAssetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed || isRefreshingFilterList)
        {
            return;
        }

        UpdateSessionRecoveryCheckpoint();
    }

    private void OnPreferredCultureOptionChanged(string culture)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        appSettings.PreferredCulture = culture;
        SaveAppSettings();
    }

    private void OnKeyboardShortcutsRegistryChanged()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ViewModel.KeyboardShortcuts.ApplyToSettings(appSettings);
        SaveAppSettings();
        SyncWindowKeyBindingsFromRegistry();
    }

    private void SyncWindowKeyBindingsFromRegistry()
    {
        var bindings = new (string ActionId, System.Windows.Input.ICommand Command)[]
        {
            (KeyboardShortcutActions.OpenProjectManager, ViewModel.OpenProjectManagerCommand),
            (KeyboardShortcutActions.OpenModdingHub, ViewModel.OpenModdingHubCommand),
            (KeyboardShortcutActions.OpenCommandPalette, ViewModel.OpenCommandPaletteCommand),
            (KeyboardShortcutActions.OpenCommandPaletteAlt, ViewModel.OpenCommandPaletteCommand),
            (KeyboardShortcutActions.GlobalSearch, ViewModel.OpenGlobalSearchDialogCommand),
            (KeyboardShortcutActions.ToggleBookmark, ViewModel.ToggleSelectedAssetBookmarkCommand),
            (KeyboardShortcutActions.OpenStructuredInspector, ViewModel.OpenStructuredInspectorCommand),
            (KeyboardShortcutActions.OpenStructuredEditWorkbench, ViewModel.OpenStructuredEditWorkbenchCommand),
            (KeyboardShortcutActions.ToggleTaskCenter, ViewModel.ToggleTaskCenterCommand)
        };

        KeyBindings.Clear();
        for (var i = 0; i < bindings.Length; i++)
        {
            var gestureText = ViewModel.KeyboardShortcuts.GetGesture(bindings[i].ActionId);
            if (string.IsNullOrWhiteSpace(gestureText))
            {
                continue;
            }

            try
            {
                KeyBindings.Add(new KeyBinding
                {
                    Gesture = KeyGesture.Parse(gestureText),
                    Command = bindings[i].Command
                });
            }
            catch
            {
            }
        }
    }

    internal async Task OpenEnhancedCommandPaletteAsync(string initialQuery = "")
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var commands = new List<CommandPaletteCommandDescriptor>(BuildCommandPaletteCommands(projectKey));
        commands.AddRange(CommandPaletteViewModel.BuildWorkspaceCommands(
            ViewModel.WorkspaceLayout,
            ViewModel.TaskCenter,
            ViewModel.SessionRecovery,
            ViewModel.Localization,
            ViewModel.KeyboardShortcuts));

        var modifiedTargets = SnapshotModifiedAssetTargets();
        var assetSource = BuildCommandPaletteAssetSource(modifiedTargets);

        var vm = new CommandPaletteViewModel(
            commands: commands,
            assets: null,
            store: ProductivityStore,
            projectKey: projectKey,
            bookmarks: null,
            recentAssets: null,
            savedFilters: null,
            assetSource: assetSource,
            initialQuery: initialQuery,
            shortcutRegistry: ViewModel.KeyboardShortcuts,
            localization: ViewModel.LocalizationService);

        var window = new CommandPaletteWindow(vm);
        CommandPaletteSelectionResult? selection;
        if (IsVisible)
        {
            selection = await window.ShowDialog<CommandPaletteSelectionResult?>(this);
        }
        else
        {
            window.Show();
            return;
        }

        selection ??= vm.Result;
        if (selection == null || selection.Kind == CommandPaletteResultKind.Cancelled || IsWindowClosingOrClosed)
        {
            return;
        }

        await DispatchCommandPaletteSelectionAsync(selection, projectKey);
    }

    internal bool FocusActiveSearchBox()
    {
        if (!ViewModel.WorkspaceLayout.ShowLeftPane)
        {
            ViewModel.WorkspaceLayout.ShowLeftPane = true;
        }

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
            if (target is TextBox tb)
            {
                tb.SelectAll();
            }

            _currentLandmarkIndex = 0;
            return true;
        }

        return false;
    }

    internal bool FocusNavigationRegion()
    {
        if (!ViewModel.WorkspaceLayout.ShowLeftPane)
        {
            ViewModel.WorkspaceLayout.ShowLeftPane = true;
        }

        _currentLandmarkIndex = 0;
        if (LeftTabControl != null && LeftTabControl.IsEffectivelyVisible)
        {
            return LeftTabControl.Focus();
        }

        return false;
    }

    internal bool FocusPreviewRegion()
    {
        _currentLandmarkIndex = 1;
        if (PreviewContentHost != null && PreviewContentHost.IsEffectivelyVisible)
        {
            return PreviewContentHost.Focus();
        }

        if (RightTabControl != null && RightTabControl.IsEffectivelyVisible)
        {
            return RightTabControl.Focus();
        }

        return false;
    }

    internal bool FocusTaskCenterRegion()
    {
        _currentLandmarkIndex = 2;
        if (ViewModel.TaskCenter.IsPanelOpen && TaskCenterListBox != null && TaskCenterListBox.IsEffectivelyVisible)
        {
            return TaskCenterListBox.Focus();
        }

        if (TaskCenterStatusButton != null && TaskCenterStatusButton.IsEffectivelyVisible)
        {
            return TaskCenterStatusButton.Focus();
        }

        return false;
    }

    internal bool CycleLandmarkFocus(bool reverse)
    {
        const int landmarkCount = 3;
        _currentLandmarkIndex = reverse
            ? (_currentLandmarkIndex + landmarkCount - 1) % landmarkCount
            : (_currentLandmarkIndex + 1) % landmarkCount;

        return _currentLandmarkIndex switch
        {
            0 => FocusNavigationRegion(),
            1 => FocusPreviewRegion(),
            _ => FocusTaskCenterRegion()
        };
    }
}
