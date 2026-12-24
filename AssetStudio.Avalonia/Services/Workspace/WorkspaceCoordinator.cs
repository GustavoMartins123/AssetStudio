#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Workspace;

public readonly record struct WorkspaceCommandBindingEntry(
    string ActionId,
    string GestureText,
    ICommand Command);

public readonly record struct WorkspaceSplitLayoutUpdate(
    bool ShowLeftPane,
    double LeftStarWeight,
    double SplitterPixels,
    double RightStarWeight);

public interface IWorkspaceHost
{
    bool IsClosingOrClosed { get; }
    MainWindowViewModel ViewModel { get; }
    AssetsManager AssetsManager { get; }
    AppSettings AppSettings { get; }
    ProjectLaunchContext? ProjectContext { get; }
    WorkspaceProductivityStore ProductivityStore { get; }
    bool IsArenaAssetListMode { get; }
    IReadOnlyList<AssetItem> EagerExportableAssets { get; }

    string? GetCurrentCacheFolderPath();
    IReadOnlyList<string>? GetLastLoadedPaths();
    AssetItem? GetSelectedAssetItem();
    AssetItem? GetBookmarkTargetAssetItem();
    string GetCurrentSearchBoxText();
    IReadOnlyList<ClassIDType> GetSelectedFilterTypes();

    void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes);
    void ApplyLayoutPresetToView(WorkspaceLayoutPreset preset, bool applyTabs);
    void ApplySplitColumnsToView(WorkspaceSplitLayoutUpdate layout);
    void ApplyTabIndicesToView(int? leftTabIndex, int? rightTabIndex);
    void ApplySearchBoxTextToView(string text, bool cancelDebounce);
    void SyncKeyBindingsToView(IReadOnlyList<WorkspaceCommandBindingEntry> bindings);
    void SaveAppSettings();
    void ReportStatus(string message);
    void LogError(string message);
    void PrioritizeUserInteraction();

    Task FilterAssetListAsync(CancellationToken token);
    int[] SnapshotExportableArenaIndices();
    void ApplyFilteredArenaIndices(int[] matchedIndices);
    void ApplyFilteredEagerAssets(List<AssetItem> matchedItems);
    Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory);
    Task NavigateBackHistoryAsync();
    Task NavigateForwardHistoryAsync();
    Task ClearAssetListFiltersForNavigationAsync();
    Task ExportSelectedAssetsAsync();

    bool FocusSearchBox();
    bool FocusNavigationRegion();
    bool FocusPreviewRegion();
    bool FocusTaskCenterRegion();

    ExecutionContextToken CaptureExecutionContextToken() => ExecutionContextToken.Empty;
    CancellationToken SessionCancellationToken => CancellationToken.None;
    CancellationToken ActiveTabCancellationToken => CancellationToken.None;
    ModBatchQueueService? SessionModBatchQueue => null;
}

public sealed class WorkspaceCoordinator : IDisposable
{
    private const int LandmarkCount = 3;

    private readonly IWorkspaceHost _host;
    private readonly Func<SessionRestorePlan, Task> _restoreWorkspaceHandler;
    private readonly ScopedAsyncGate _advancedFilterGate = new("advanced-filter");
    private readonly CancellationTokenSource _lifetimeCts = new();
    private Task? _initRecoveryTask;
    private volatile bool _initialized;
    private volatile bool _disposed;
    private int _currentLandmarkIndex;

    public WorkspaceCoordinator(IWorkspaceHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _restoreWorkspaceHandler = RestoreWorkspaceSessionFromPlanAsync;
    }

    public bool IsInitialized => _initialized;

    public int CurrentLandmarkIndex => _currentLandmarkIndex;

    public void CancelPendingAdvancedFilterQuery() => _advancedFilterGate.CancelCurrent();

    public void Initialize()
    {
        if (_initialized || _disposed)
        {
            return;
        }

        _initialized = true;

        var viewModel = _host.ViewModel;
        var settings = _host.AppSettings;

        viewModel.KeyboardShortcuts.LoadFromSettings(settings);
        viewModel.Localization.CurrentCultureName = string.IsNullOrWhiteSpace(settings.PreferredCulture)
            ? LocalizationService.DefaultCultureName
            : settings.PreferredCulture;

        var projectKey = GetCurrentProductivityProjectKey();
        viewModel.WorkspaceLayout.LoadForProject(projectKey, raiseAppliedEvent: false);
        _host.ApplyLayoutPresetToView(viewModel.WorkspaceLayout.CreateCurrentPresetSnapshot(), applyTabs: false);

        viewModel.WorkspaceLayout.LayoutApplied += OnWorkspaceLayoutApplied;
        viewModel.WorkspaceLayout.PropertyChanged += OnWorkspaceLayoutPropertyChanged;
        viewModel.Options.PreferredCultureChanged += OnPreferredCultureOptionChanged;
        viewModel.KeyboardShortcuts.ShortcutsChanged += OnKeyboardShortcutsRegistryChanged;
        viewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = _restoreWorkspaceHandler;

        SyncWindowKeyBindings();

        var projectId = _host.ProjectContext?.Project?.Id ?? string.Empty;
        var projectName = _host.ProjectContext?.Project?.DisplayName ?? viewModel.ProjectSession.ProjectDisplayName ?? string.Empty;
        var projectRoot = _host.ProjectContext?.Project?.ProjectRoot ?? viewModel.ProjectSession.ProjectFolderPath ?? string.Empty;
        var activeActivity = viewModel.WorkspaceLayout.ActiveActivity;
        var selectedLeftTab = viewModel.WorkspaceLayout.SelectedLeftTab;
        var selectedRightTab = viewModel.WorkspaceLayout.SelectedRightTab;
        var uiContext = SynchronizationContext.Current;
        var ct = _lifetimeCts.Token;

        var initTask = Task.Run(
            () => InitializeRecoveryAsync(
                projectKey,
                projectId,
                projectName,
                projectRoot,
                activeActivity,
                selectedLeftTab,
                selectedRightTab,
                uiContext,
                ct),
            ct);
        _initRecoveryTask = initTask;
        AsyncTaskObserver.Observe(initTask, "WorkspaceCoordinator.InitializeRecovery");
    }

    private async Task InitializeRecoveryAsync(
        string projectKey,
        string projectId,
        string projectName,
        string projectRoot,
        WorkspaceActivityKind activity,
        WorkspaceLeftTab leftTab,
        WorkspaceRightTab rightTab,
        SynchronizationContext? uiContext,
        CancellationToken cancellationToken)
    {
        if (!_initialized || _disposed || _host.IsClosingOrClosed || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        var recoveryService = viewModel.SessionRecoveryService;
        var pending = recoveryService.DetectPendingRecovery();
        if (pending != null && !cancellationToken.IsCancellationRequested && !_host.IsClosingOrClosed)
        {
            if (uiContext != null)
            {
                var appliedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                uiContext.Post(_ =>
                {
                    try
                    {
                        if (_initialized && !_disposed && !_host.IsClosingOrClosed && !cancellationToken.IsCancellationRequested)
                        {
                            viewModel.SessionRecovery.CheckForPendingRecovery();
                        }
                    }
                    finally
                    {
                        appliedTcs.TrySetResult();
                    }
                }, null);
                CancellationTokenRegistration reg = default;
                try
                {
                    reg = cancellationToken.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), appliedTcs);
                    await appliedTcs.Task.ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                finally
                {
                    reg.Dispose();
                }
            }
            else
            {
                viewModel.SessionRecovery.CheckForPendingRecovery();
            }
        }

        if (!_initialized || _disposed || _host.IsClosingOrClosed || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await recoveryService.BeginSessionAsync(
                projectKey: projectKey,
                projectId: projectId,
                projectName: projectName,
                projectRootPath: projectRoot,
                activity: activity,
                leftTab: leftTab,
                rightTab: rightTab,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public void Teardown()
    {
        if (!_initialized)
        {
            return;
        }

        _initialized = false;
        _advancedFilterGate.CancelCurrent();
        try
        {
            _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var viewModel = _host.ViewModel;
        viewModel.WorkspaceLayout.LayoutApplied -= OnWorkspaceLayoutApplied;
        viewModel.WorkspaceLayout.PropertyChanged -= OnWorkspaceLayoutPropertyChanged;
        viewModel.Options.PreferredCultureChanged -= OnPreferredCultureOptionChanged;
        viewModel.KeyboardShortcuts.ShortcutsChanged -= OnKeyboardShortcutsRegistryChanged;
        viewModel.SessionRecovery.RestoreWorkspaceHandlerAsync = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Teardown();
        _advancedFilterGate.Dispose();
        var initTask = Interlocked.Exchange(ref _initRecoveryTask, null);
        if (initTask == null || initTask.IsCompleted)
        {
            _lifetimeCts.Dispose();
        }
        else
        {
            _ = initTask.ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                },
                _lifetimeCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public void BeginActiveSessionRecoveryCheckpoint()
    {
        var viewModel = _host.ViewModel;
        var projectContext = _host.ProjectContext;
        var projectKey = GetCurrentProductivityProjectKey();
        var projectId = projectContext?.Project?.Id ?? string.Empty;
        var projectName = projectContext?.Project?.DisplayName ?? viewModel.ProjectSession.ProjectDisplayName;
        var projectRoot = projectContext?.Project?.ProjectRoot ?? viewModel.ProjectSession.ProjectFolderPath;

        viewModel.SessionRecoveryService.BeginSession(
            projectKey: projectKey,
            projectId: projectId,
            projectName: projectName,
            projectRootPath: projectRoot,
            activity: viewModel.WorkspaceLayout.ActiveActivity,
            leftTab: viewModel.WorkspaceLayout.SelectedLeftTab,
            rightTab: viewModel.WorkspaceLayout.SelectedRightTab);
    }

    public void UpdateSessionRecoveryCheckpoint()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var viewModel = _host.ViewModel;
        var projectContext = _host.ProjectContext;
        var selectedAsset = _host.GetSelectedAssetItem();
        var lastLoadedPaths = _host.GetLastLoadedPaths();
        var openPaths = lastLoadedPaths != null
            ? lastLoadedPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList()
            : new List<string>();
        var projectRoot = projectContext?.Project?.ProjectRoot ?? viewModel.ProjectSession.ProjectFolderPath ?? string.Empty;

        viewModel.SessionRecoveryService.UpdateCheckpoint(state =>
        {
            state.ProjectKey = GetCurrentProductivityProjectKey();
            state.ProjectId = projectContext?.Project?.Id ?? string.Empty;
            state.ProjectName = projectContext?.Project?.DisplayName ?? viewModel.ProjectSession.ProjectDisplayName ?? string.Empty;
            state.ProjectRootPath = projectRoot;
            state.OpenLoadPaths = openPaths;
            state.IsLazyMode = _host.AssetsManager.LazyLoading;
            state.ActiveActivity = viewModel.WorkspaceLayout.ActiveActivity;
            state.SelectedLeftTab = viewModel.WorkspaceLayout.SelectedLeftTab;
            state.SelectedRightTab = viewModel.WorkspaceLayout.SelectedRightTab;
            state.ActiveSearchQuery = viewModel.AssetList.SearchText ?? string.Empty;
            if (selectedAsset != null)
            {
                state.SelectedAssetUniqueId = ResolveCanonicalAssetUniqueId(selectedAsset);
                state.SelectedAssetPathId = selectedAsset.PathID;
                state.SelectedAssetName = selectedAsset.Name ?? string.Empty;
            }
        });
    }

    public Task RestoreWorkspaceSessionFromPlanAsync(SessionRestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_host.IsClosingOrClosed)
        {
            return Task.CompletedTask;
        }

        var viewModel = _host.ViewModel;

        if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            viewModel.WorkspaceLayout.LoadForProject(plan.ProjectKey, raiseAppliedEvent: false);
        }

        viewModel.WorkspaceLayout.SwitchActivity(plan.ActiveActivity);
        viewModel.WorkspaceLayout.SelectedLeftTab = plan.SelectedLeftTab;
        viewModel.WorkspaceLayout.SelectedRightTab = plan.SelectedRightTab;

        _host.ApplyTabIndicesToView((int)plan.SelectedLeftTab, (int)plan.SelectedRightTab);

        if (!string.IsNullOrWhiteSpace(plan.ActiveSearchQuery))
        {
            viewModel.AssetList.SearchText = plan.ActiveSearchQuery;
            _host.ApplySearchBoxTextToView(plan.ActiveSearchQuery, cancelDebounce: false);
        }

        _host.ReportStatus(viewModel.Localization.FormatString(
            "Recovery.RestoredStatus",
            string.IsNullOrWhiteSpace(plan.ProjectName)
                ? viewModel.Localization.GetString("Recovery.UnnamedProject")
                : plan.ProjectName));
        return Task.CompletedTask;
    }

    public static WorkspaceSplitLayoutUpdate ComputeSplitLayout(bool showLeftPane, double leftPaneWidthRatio)
    {
        if (!showLeftPane)
        {
            return new WorkspaceSplitLayoutUpdate(
                ShowLeftPane: false,
                LeftStarWeight: 0.0,
                SplitterPixels: 0.0,
                RightStarWeight: 1.0);
        }

        var clamped = WorkspaceLayoutPreset.ClampRatio(leftPaneWidthRatio, 0.68);
        return new WorkspaceSplitLayoutUpdate(
            ShowLeftPane: true,
            LeftStarWeight: clamped * 100.0,
            SplitterPixels: 5.0,
            RightStarWeight: (1.0 - clamped) * 100.0);
    }

    public void HandleSplitterDragCompleted(double leftWidth, double rightWidth)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var total = leftWidth + rightWidth;
        if (total > 10.0)
        {
            _host.ViewModel.WorkspaceLayout.SyncFromExternalViewState(
                leftPaneWidthRatio: leftWidth / total,
                persist: true);
        }
    }

    public void HandleLeftTabSelectionChanged(int selectedIndex)
    {
        if (_host.IsClosingOrClosed || selectedIndex is < 0 or > 2)
        {
            return;
        }

        _host.ViewModel.WorkspaceLayout.SyncFromExternalViewState(
            leftTab: (WorkspaceLeftTab)selectedIndex,
            persist: true);
        UpdateSessionRecoveryCheckpoint();
    }

    public void HandleRightTabSelectionChanged(int selectedIndex)
    {
        if (_host.IsClosingOrClosed || selectedIndex is < 0 or > 3)
        {
            return;
        }

        _host.ViewModel.WorkspaceLayout.SyncFromExternalViewState(
            rightTab: (WorkspaceRightTab)selectedIndex,
            persist: true);
        UpdateSessionRecoveryCheckpoint();
    }

    public void HandleAssetSelectionChanged(bool isRefreshingFilterList)
    {
        if (_host.IsClosingOrClosed || isRefreshingFilterList)
        {
            return;
        }

        UpdateSessionRecoveryCheckpoint();
    }

    public IReadOnlyList<WorkspaceCommandBindingEntry> BuildWindowKeyBindings()
    {
        var viewModel = _host.ViewModel;
        var pairs = new (string ActionId, ICommand Command)[]
        {
            (KeyboardShortcutActions.OpenProjectManager, viewModel.OpenProjectManagerCommand),
            (KeyboardShortcutActions.OpenModdingHub, viewModel.OpenModdingHubCommand),
            (KeyboardShortcutActions.OpenCommandPalette, viewModel.OpenCommandPaletteCommand),
            (KeyboardShortcutActions.OpenCommandPaletteAlt, viewModel.OpenCommandPaletteCommand),
            (KeyboardShortcutActions.GlobalSearch, viewModel.OpenGlobalSearchDialogCommand),
            (KeyboardShortcutActions.ToggleBookmark, viewModel.ToggleSelectedAssetBookmarkCommand),
            (KeyboardShortcutActions.OpenStructuredInspector, viewModel.OpenStructuredInspectorCommand),
            (KeyboardShortcutActions.OpenStructuredEditWorkbench, viewModel.OpenStructuredEditWorkbenchCommand),
            (KeyboardShortcutActions.ToggleTaskCenter, viewModel.ToggleTaskCenterCommand)
        };

        var result = new List<WorkspaceCommandBindingEntry>(pairs.Length);
        for (var i = 0; i < pairs.Length; i++)
        {
            var gestureText = viewModel.KeyboardShortcuts.GetGesture(pairs[i].ActionId);
            if (!string.IsNullOrWhiteSpace(gestureText))
            {
                result.Add(new WorkspaceCommandBindingEntry(pairs[i].ActionId, gestureText, pairs[i].Command));
            }
        }

        return result;
    }

    public void SyncWindowKeyBindings()
    {
        _host.SyncKeyBindingsToView(BuildWindowKeyBindings());
    }

    public string GetCurrentProductivityProjectKey()
    {
        var candidate = _host.ViewModel.ProjectSession.ProjectFolderPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = _host.ProjectContext?.Project?.ProjectRoot;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = _host.GetCurrentCacheFolderPath();
        }

        if (string.IsNullOrWhiteSpace(candidate) && _host.AssetsManager.assetsFileList.Count > 0)
        {
            candidate = _host.AssetsManager.assetsFileList[0]?.originalPath;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return "default-workspace";
        }

        var trimmed = candidate.Trim();
        try
        {
            var fullPath = Path.GetFullPath(trimmed);
            return WorkspaceProductivityStore.NormalizeProjectKey(fullPath);
        }
        catch
        {
            return WorkspaceProductivityStore.NormalizeProjectKey(trimmed);
        }
    }

    public bool IsAssetBookmarked(string? uniqueId)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        return _host.ProductivityStore.IsBookmarked(GetCurrentProductivityProjectKey(), uniqueId);
    }

    public void ToggleSelectedAssetBookmark()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        var item = _host.GetBookmarkTargetAssetItem();
        if (item == null)
        {
            _host.ReportStatus("Select an asset in the Asset List to toggle bookmark.");
            return;
        }

        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            _host.ReportStatus("Selected asset does not have a stable UniqueID to bookmark.");
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var sourceFile = ResolveAssetSourceFileName(item);
        var added = _host.ProductivityStore.ToggleBookmark(
            projectKey,
            uniqueId,
            item.Name,
            item.DisplayType,
            sourceFile,
            item.PathID,
            item.Container);

        _host.ReportStatus(added
            ? $"Bookmarked {item.DisplayType}: {item.Name}"
            : $"Removed bookmark: {item.Name}");
    }

    public void RecordRecentAssetSelection(AssetItem? item)
    {
        if (item == null || _host.IsClosingOrClosed)
        {
            return;
        }

        var uniqueId = ResolveCanonicalAssetUniqueId(item);
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return;
        }

        var projectKey = GetCurrentProductivityProjectKey();
        var sourceFile = ResolveAssetSourceFileName(item);
        _host.ProductivityStore.RecordRecentAsset(
            projectKey,
            uniqueId,
            item.Name,
            item.DisplayType,
            sourceFile,
            item.PathID,
            item.Container);
    }

    public SavedFilterQueryEntry SaveCurrentAssetListFilterQuery(string? name = null, bool globalScope = false)
    {
        var projectKey = globalScope ? string.Empty : GetCurrentProductivityProjectKey();
        var queryText = _host.GetCurrentSearchBoxText().Trim();
        var typeFilter = FormatActiveTypeFilterString(_host.GetSelectedFilterTypes());

        var resolvedName = string.IsNullOrWhiteSpace(name)
            ? BuildDefaultSavedFilterName(queryText, typeFilter)
            : name.Trim();

        var saved = _host.ProductivityStore.SaveFilterQuery(new SavedFilterQueryEntry
        {
            Name = resolvedName,
            ProjectKey = projectKey,
            QueryText = queryText,
            TypeFilter = typeFilter
        });

        _host.ReportStatus($"Saved filter query: {saved.Name}");
        return saved;
    }

    public CommandPaletteViewModel CreateCommandPaletteViewModel(
        string initialQuery,
        bool includeWorkspaceCommands,
        out string projectKey)
    {
        projectKey = GetCurrentProductivityProjectKey();
        var viewModel = _host.ViewModel;
        var commands = new List<CommandPaletteCommandDescriptor>(BuildCommandPaletteCommands(projectKey));
        if (includeWorkspaceCommands)
        {
            commands.AddRange(CommandPaletteViewModel.BuildWorkspaceCommands(
                viewModel.WorkspaceLayout,
                viewModel.TaskCenter,
                viewModel.SessionRecovery,
                viewModel.Localization,
                viewModel.KeyboardShortcuts));
        }

        var batchQueue = _host.SessionModBatchQueue;
        var lazyModifiedTargets = new Lazy<HashSet<(string FileKey, long PathId)>>(
            () => SnapshotModifiedAssetTargets(batchQueue),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var assetSource = BuildCommandPaletteAssetSourceLazy(lazyModifiedTargets);

        return includeWorkspaceCommands
            ? new CommandPaletteViewModel(
                commands: commands,
                assets: null,
                store: _host.ProductivityStore,
                projectKey: projectKey,
                bookmarks: null,
                recentAssets: null,
                savedFilters: null,
                assetSource: assetSource,
                initialQuery: initialQuery,
                shortcutRegistry: viewModel.KeyboardShortcuts,
                localization: viewModel.LocalizationService)
            : new CommandPaletteViewModel(
                commands: commands,
                assets: null,
                store: _host.ProductivityStore,
                projectKey: projectKey,
                bookmarks: null,
                recentAssets: null,
                savedFilters: null,
                assetSource: assetSource,
                initialQuery: initialQuery);
    }

    public async Task DispatchCommandPaletteSelectionAsync(CommandPaletteSelectionResult selection, string projectKey)
    {
        ArgumentNullException.ThrowIfNull(selection);

        switch (selection.Kind)
        {
            case CommandPaletteResultKind.ExecutedCommand when selection.Command?.ExecuteAsync != null:
                try
                {
                    await selection.Command.ExecuteAsync();
                }
                catch (Exception ex)
                {
                    _host.LogError($"Command '{selection.Command.Title}' failed: {ex.Message}");
                    _host.ReportStatus($"Command failed: {selection.Command.Title}");
                }
                break;

            case CommandPaletteResultKind.NavigateToAsset when selection.Asset != null:
            {
                var asset = selection.Asset;
                var referenceItem = new AssetReferenceItem
                {
                    AssetUniqueId = asset.UniqueId,
                    Name = asset.Name,
                    AssetType = asset.AssetType,
                    TypeName = asset.TypeName,
                    Relation = "Quick Search",
                    PathId = asset.PathId,
                    SerializedFileName = asset.SourceFile,
                    Direction = AssetReferenceDirection.ReferencedBy
                };

                await _host.NavigateToReferencedAssetAsync(referenceItem, recordHistory: true);

                if (!string.IsNullOrWhiteSpace(asset.UniqueId))
                {
                    _host.ProductivityStore.RecordRecentAsset(
                        projectKey,
                        asset.UniqueId,
                        asset.Name,
                        asset.TypeName,
                        asset.SourceFile,
                        asset.PathId,
                        asset.Container);
                }
                break;
            }

            case CommandPaletteResultKind.ApplySavedFilter when selection.SavedFilter != null:
                ApplySavedFilterQueryToAssetList(selection.SavedFilter);
                break;
        }
    }

    public void ApplySavedFilterQueryToAssetList(SavedFilterQueryEntry? query)
    {
        if (query == null || _host.IsClosingOrClosed)
        {
            return;
        }

        _host.PrioritizeUserInteraction();
        _host.ApplyTabIndicesToView(leftTabIndex: 1, rightTabIndex: null);

        var viewModel = _host.ViewModel;
        viewModel.AssetList.ClearClassFilterOverride();

        var parsedTypes = ParseSavedTypeFilter(query.TypeFilter);
        _host.ApplyTypeFilterSelection(parsedTypes);

        var searchText = query.QueryText?.Trim() ?? string.Empty;
        viewModel.AssetList.SearchText = searchText;
        _host.ApplySearchBoxTextToView(searchText, cancelDebounce: true);

        var spec = AssetAdvancedFilterEngine.FromSavedQuery(query);
        var parsedQuery = spec.GetParsed();
        var needsAdvancedEngine = query.FavoritesOnly
            || query.ModifiedOnly
            || query.UseRegex
            || query.MinByteSize.HasValue
            || query.MaxByteSize.HasValue
            || !string.IsNullOrWhiteSpace(query.ContainerFilter)
            || parsedQuery.HasStructuredTokens;

        if (!needsAdvancedEngine)
        {
            _advancedFilterGate.CancelCurrent();
            AsyncTaskObserver.Observe(
                _host.FilterAssetListAsync(_host.ActiveTabCancellationToken.CanBeCanceled ? _host.ActiveTabCancellationToken : _host.SessionCancellationToken),
                "workspace-saved-filter-list");
            _host.ReportStatus($"Applied saved filter: {query.Name}");
            return;
        }

        if (parsedQuery.HasError)
        {
            _host.ReportStatus($"Saved filter '{query.Name}' error: {parsedQuery.DiagnosticError}");
            return;
        }

        var filterToken = _host.ActiveTabCancellationToken.CanBeCanceled
            ? _host.ActiveTabCancellationToken
            : _host.SessionCancellationToken;
        AsyncTaskObserver.Observe(
            ApplyAdvancedSavedFilterQueryAsync(query, spec, filterToken),
            "workspace-saved-filter-advanced");
    }

    public async Task<bool> TryApplyAdvancedInlineAssetListFilterAsync(string? rawSearchText, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(rawSearchText))
        {
            return false;
        }

        var trimmed = rawSearchText.Trim();
        var spec = new AssetAdvancedFilterSpec { QueryText = trimmed };
        var parsed = spec.GetParsed();
        if (!parsed.HasStructuredTokens)
        {
            return false;
        }

        if (parsed.HasError)
        {
            _host.ReportStatus($"Filter syntax error: {parsed.DiagnosticError}");
            return true;
        }

        var selectedTypes = _host.GetSelectedFilterTypes();
        HashSet<ClassIDType>? activeTypeSet = selectedTypes != null && selectedTypes.Count > 0
            ? new HashSet<ClassIDType>(selectedTypes)
            : null;
        var activeTypeNames = FormatActiveTypeFilterString(selectedTypes ?? Array.Empty<ClassIDType>());
        var inlineQuery = new SavedFilterQueryEntry
        {
            Name = trimmed,
            QueryText = trimmed,
            TypeFilter = activeTypeNames
        };
        var assetList = _host.ViewModel.AssetList;
        token.ThrowIfCancellationRequested();
        await ApplyAdvancedSavedFilterQueryCoreAsync(
            inlineQuery,
            spec,
            activeTypeSet,
            assetList.ClassFilterOverride,
            assetList.SortColumn,
            assetList.SortDescending,
            token);
        return true;
    }

    public Task ApplyAdvancedSavedFilterQueryAsync(SavedFilterQueryEntry query, AssetAdvancedFilterSpec spec) =>
        ApplyAdvancedSavedFilterQueryAsync(query, spec, CancellationToken.None);

    public Task ApplyAdvancedSavedFilterQueryAsync(
        SavedFilterQueryEntry query,
        AssetAdvancedFilterSpec spec,
        CancellationToken externalCancellationToken)
    {
        var assetList = _host.ViewModel.AssetList;
        return ApplyAdvancedSavedFilterQueryCoreAsync(
            query,
            spec,
            activeTypeSet: null,
            classFilterOverride: assetList.ClassFilterOverride,
            sortColumn: assetList.SortColumn,
            sortDescending: assetList.SortDescending,
            externalCancellationToken);
    }

    private async Task ApplyAdvancedSavedFilterQueryCoreAsync(
        SavedFilterQueryEntry query,
        AssetAdvancedFilterSpec spec,
        HashSet<ClassIDType>? activeTypeSet,
        AssetClassItem? classFilterOverride,
        string? sortColumn,
        bool sortDescending,
        CancellationToken externalCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(spec);

        if (_disposed || _host.IsClosingOrClosed || externalCancellationToken.IsCancellationRequested)
        {
            return;
        }

        var assetList = _host.ViewModel.AssetList;
        assetList.CancelPendingOperations();
        var listQueryVersion = assetList.CurrentQueryVersion;

        var baseToken = _host.CaptureExecutionContextToken();
        var (opToken, ct) = _advancedFilterGate.BeginNext(
            sessionId: baseToken.SessionId,
            sessionGeneration: baseToken.SessionGeneration,
            tabId: baseToken.TabId,
            tabGeneration: baseToken.TabGeneration,
            operationId: null,
            sessionCancellationToken: _host.SessionCancellationToken,
            tabCancellationToken: _host.ActiveTabCancellationToken,
            externalCancellationToken: externalCancellationToken);

        bool IsQueryCurrent()
        {
            if (_disposed
                || _host.IsClosingOrClosed
                || ct.IsCancellationRequested
                || !_advancedFilterGate.IsCurrent(opToken, ct)
                || !assetList.IsQueryVersionCurrent(listQueryVersion))
            {
                return false;
            }

            if (!baseToken.IsEmpty)
            {
                var current = _host.CaptureExecutionContextToken();
                if (baseToken.HasTab)
                {
                    if (!ExecutionContextValidator.IsTabCurrent(baseToken, current, ct))
                    {
                        return false;
                    }
                }
                else if (!ExecutionContextValidator.IsSessionCurrent(baseToken, current, ct))
                {
                    return false;
                }
            }

            return true;
        }

        try
        {
            var projectKey = GetCurrentProductivityProjectKey();
            var bookmarkedIds = _host.ProductivityStore.GetBookmarkedUniqueIds(projectKey);
            var modifiedTargets = SnapshotModifiedAssetTargets(_host.SessionModBatchQueue);
            var parsed = spec.GetParsed();

            if (_host.IsArenaAssetListMode)
            {
                var arena = _host.AssetsManager.ProjectIndex.Arena;
                var exportableIndices = _host.SnapshotExportableArenaIndices();

                var matchedIndices = await Task.Run(() =>
                {
                    if (parsed.HasError)
                    {
                        return Array.Empty<int>();
                    }

                    bool needsFavorites = spec.FavoritesOnly || parsed.FavoritesFilter.HasValue;
                    Func<int, bool>? favoritePredicate = null;
                    if (needsFavorites)
                    {
                        if (bookmarkedIds.Count == 0)
                        {
                            favoritePredicate = static _ => false;
                        }
                        else
                        {
                            var bookmarkedArenaIndices = new HashSet<int>(bookmarkedIds.Count);
                            var hasUnresolved = false;
                            foreach (var uid in bookmarkedIds)
                            {
                                if (arena.TryGetIndexByUniqueId(uid, out var resolvedIdx))
                                {
                                    bookmarkedArenaIndices.Add(resolvedIdx);
                                }
                                else
                                {
                                    hasUnresolved = true;
                                }
                            }

                            favoritePredicate = hasUnresolved
                                ? idx => bookmarkedArenaIndices.Contains(idx) || bookmarkedIds.Contains(arena.GetUniqueId(idx))
                                : idx => bookmarkedArenaIndices.Contains(idx);
                        }
                    }

                    bool needsModified = spec.ModifiedOnly || parsed.ModifiedFilter.HasValue;
                    Func<int, bool>? modifiedPredicate = null;
                    if (needsModified)
                    {
                        if (modifiedTargets.Count == 0)
                        {
                            modifiedPredicate = static _ => false;
                        }
                        else
                        {
                            var modifiedPathIds = new HashSet<long>(modifiedTargets.Count);
                            foreach (var target in modifiedTargets)
                            {
                                modifiedPathIds.Add(target.PathId);
                            }

                            modifiedPredicate = idx =>
                            {
                                var pathId = arena.GetPathId(idx);
                                if (!modifiedPathIds.Contains(pathId))
                                {
                                    return false;
                                }

                                var origin = arena.GetOrigin(idx);
                                return IsAssetModified(modifiedTargets, origin.SerializedFileName, pathId);
                            };
                        }
                    }

                    var matches = AssetAdvancedFilterEngine.FilterArena(
                        arena,
                        exportableIndices,
                        spec,
                        favoritePredicate,
                        modifiedPredicate,
                        ct);
                    ct.ThrowIfCancellationRequested();

                    if (matches.Length > 0 && (classFilterOverride != null || activeTypeSet != null))
                    {
                        matches = AssetListQuery.FilterArena(
                            arena,
                            matches.AsSpan(),
                            classFilterOverride,
                            activeTypeSet,
                            filterText: null,
                            ct);
                        ct.ThrowIfCancellationRequested();
                    }

                    if (matches.Length > 1 && !string.IsNullOrEmpty(sortColumn))
                    {
                        AssetListQuery.SortArenaInPlace(arena, matches, matches.Length, sortColumn, sortDescending);
                        ct.ThrowIfCancellationRequested();
                    }

                    return matches;
                }, ct);

                if (!IsQueryCurrent())
                {
                    return;
                }

                _host.ApplyFilteredArenaIndices(matchedIndices);
                _host.ReportStatus($"Applied saved filter '{query.Name}': {matchedIndices.Length:N0} matching asset(s).");
                return;
            }

            var eagerSnapshot = _host.EagerExportableAssets.ToList();
            var filteredEager = await Task.Run(() =>
            {
                var matched = new List<AssetItem>(Math.Min(eagerSnapshot.Count, 1024));
                for (var i = 0; i < eagerSnapshot.Count; i++)
                {
                    if ((i & 255) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                    }

                    var item = eagerSnapshot[i];
                    if (classFilterOverride != null)
                    {
                        if (!AssetListQuery.MatchesClassFilter(item, classFilterOverride))
                        {
                            continue;
                        }
                    }
                    else if (activeTypeSet != null && !activeTypeSet.Contains(item.Type))
                    {
                        continue;
                    }

                    var uniqueId = ResolveCanonicalAssetUniqueId(item);
                    var sourceFile = ResolveAssetSourceFileName(item);
                    var target = new AssetFilterTarget(
                        UniqueId: uniqueId,
                        Name: item.Name,
                        TypeName: item.TypeString,
                        SourceFile: sourceFile,
                        Container: item.Container,
                        PathId: item.PathID,
                        ByteSize: item.FullSize > 0 ? item.FullSize : item.Size,
                        IsBookmarked: bookmarkedIds.Contains(uniqueId),
                        IsModified: IsAssetModified(modifiedTargets, sourceFile, item.PathID));

                    if (AssetAdvancedFilterEngine.Matches(spec, target))
                    {
                        matched.Add(item);
                    }
                }

                if (matched.Count > 1 && !string.IsNullOrEmpty(sortColumn))
                {
                    matched = AssetListQuery.SortInPlace(matched, sortColumn, sortDescending);
                }

                return matched;
            }, ct);

            if (!IsQueryCurrent())
            {
                return;
            }

            _host.ApplyFilteredEagerAssets(filteredEager);
            _host.ReportStatus($"Applied saved filter '{query.Name}': {filteredEager.Count:N0} matching asset(s).");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsQueryCurrent())
            {
                _host.LogError($"Failed to apply saved filter '{query.Name}': {ex.Message}");
                _host.ReportStatus($"Failed to apply saved filter '{query.Name}'.");
            }
        }
    }

    public ICommandPaletteAssetSource BuildCommandPaletteAssetSource(HashSet<(string FileKey, long PathId)> modifiedTargets)
    {
        ArgumentNullException.ThrowIfNull(modifiedTargets);
        return BuildCommandPaletteAssetSourceLazy(new Lazy<HashSet<(string FileKey, long PathId)>>(modifiedTargets));
    }

    internal ICommandPaletteAssetSource BuildCommandPaletteAssetSourceLazy(Lazy<HashSet<(string FileKey, long PathId)>> lazyModifiedTargets)
    {
        ArgumentNullException.ThrowIfNull(lazyModifiedTargets);

        var projectIndex = _host.AssetsManager.ProjectIndex;
        if (_host.IsArenaAssetListMode && projectIndex.Count > 0)
        {
            var arena = projectIndex.Arena;
            if (_host.ViewModel.AssetList.TryGetExportableArenaIndicesForPalette(arena, out var subsetSnapshot, out var isFullArenaIdentity))
            {
                return new ArenaCommandPaletteAssetSource(arena, isFullArenaIdentity ? null : subsetSnapshot, lazyModifiedTargets);
            }

            var exportableIndices = _host.SnapshotExportableArenaIndices();
            return new ArenaCommandPaletteAssetSource(arena, exportableIndices, lazyModifiedTargets);
        }

        var eager = _host.EagerExportableAssets;
        if (eager.Count == 0 && projectIndex.Count > 0)
        {
            return new ArenaCommandPaletteAssetSource(projectIndex.Arena, exportableIndices: null, lazyModifiedTargets);
        }

        var eagerSnapshot = eager is AssetItem[] arr ? arr : eager.ToArray();
        return new LazyEagerCommandPaletteAssetSource(eagerSnapshot, lazyModifiedTargets);
    }

    public IReadOnlyList<CommandPaletteCommandDescriptor> BuildCommandPaletteCommands(string projectKey)
    {
        var viewModel = _host.ViewModel;
        var handlers = viewModel.CommandHandlers;

        return new List<CommandPaletteCommandDescriptor>
        {
            new()
            {
                Id = "search.global",
                Title = "Global Project Search",
                Category = "Search",
                Description = "Search across indexed assets, GUIDs, PathIDs, and TextAsset contents",
                ShortcutHint = "Ctrl+Shift+F",
                Keywords = "find query textasset guid pathid",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenGlobalSearchDialogAsync)
            },
            new()
            {
                Id = "search.usage-graph",
                Title = "Query Selected Asset Usage Graph",
                Category = "Analysis",
                Description = "Inspect semantic references and reverse usage for the selected asset",
                Keywords = "references dependencies shader material mesh",
                ExecuteAsync = WrapAsyncHandler(() => handlers.QuerySelectedAssetGraphUsageAsync)
            },
            new()
            {
                Id = "tools.build-diff",
                Title = "Build Diff / Version Comparison",
                Category = "Analysis",
                Description = "Compare assets between two builds or snapshots",
                Keywords = "compare diff delta changes",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenBuildDiffDialogAsync)
            },
            new()
            {
                Id = "tools.external-middleware",
                Title = "External Middleware Browser",
                Category = "Tools",
                Description = "Inspect external audio banks, video media, and middleware packages",
                Keywords = "wwise fmod criware usm bnk awb media",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenExternalMiddlewareAsync)
            },
            new()
            {
                Id = "tools.modding-hub",
                Title = "Modding Hub & Restore Manager",
                Category = "Modding",
                Description = "Manage applied .asmod packages, backups, batch queue, and 1-click restore",
                ShortcutHint = "Ctrl+Shift+M",
                Keywords = "mod patch backup restore queue history",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenModdingHubAsync)
            },
            new()
            {
                Id = "tools.structured-edit-workbench",
                Title = "Structured Edit & Transaction Workbench",
                Category = "Modding",
                Description = "Stage TypeTree/Transform edits, repack bundles safely with WAL journals, and run round-trip verification",
                ShortcutHint = "Ctrl+Shift+E",
                Keywords = "transaction repack verify roundtrip edit field transform journal rollback",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenStructuredEditWorkbenchAsync)
            },
            new()
            {
                Id = "tools.structured-inspector",
                Title = "Structured Object & Component Inspector",
                Category = "Inspection",
                Description = "Inspect multi-component GameObjects/assets with field search, clickable PPtr links, copy paths, and JSON/CSV export",
                ShortcutHint = "Ctrl+Shift+I",
                Keywords = "inspector component monobehaviour pptr field path csv json",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenStructuredInspectorAsync)
            },
            new()
            {
                Id = "tools.export-sanitized-diagnostics",
                Title = "Export Sanitized Diagnostic Report",
                Category = "Diagnostics",
                Description = "Export shareable JSON or text error/diagnostic report with personal paths, machine names, and secrets redacted",
                Keywords = "bug report crash log sanitize redact diagnostic export",
                ExecuteAsync = WrapAsyncHandler(() => handlers.ExportSanitizedDiagnosticReportAsync)
            },
            new()
            {
                Id = "tools.performance-diagnostics",
                Title = viewModel.Localization.GetString("PerfDiag.CommandPaletteTitle"),
                Category = "Diagnostics",
                Description = viewModel.Localization.GetString("PerfDiag.CommandPaletteDescription"),
                Keywords = "performance diagnostics metrics memory ram vram cache queue handles io frame",
                ExecuteAsync = () => viewModel.OpenPerformanceDiagnosticsCommand.ExecuteAsync()
            },
            new()
            {
                Id = "tools.plugin-manager",
                Title = "Plugin Manager",
                Category = "Tools",
                Description = "Inspect and manage installed AssetStudio plugins and analyzers",
                Keywords = "extensions analyzer plugin",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenPluginManagerAsync)
            },
            new()
            {
                Id = "tools.animator-graph",
                Title = "Animator Graph Viewer",
                Category = "Analysis",
                Description = "Inspect AnimatorController states, layers, and clip overrides",
                Keywords = "animation state machine controller clip",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenAnimatorGraphDialogAsync)
            },
            new()
            {
                Id = "preview.scene3d",
                Title = "Open Full Scene 3D Preview",
                Category = "Preview",
                Description = "Render the selected scene or hierarchy in the interactive 3D viewport",
                Keywords = "viewport 3d mesh camera",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenFullScene3DPreviewAsync)
            },
            new()
            {
                Id = "preview.live2d",
                Title = "Open Live2D Interactive Preview",
                Category = "Preview",
                Description = "Preview detected Live2D moc3 models, motions, and expressions",
                Keywords = "moc3 cubism 2d animation",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenLive2DInteractivePreviewAsync)
            },
            new()
            {
                Id = "workspace.toggle-bookmark",
                Title = "Toggle Bookmark on Selected Asset",
                Category = "Workspace",
                Description = "Star or unstar the currently selected asset in the Asset List",
                ShortcutHint = "Ctrl+D",
                Keywords = "favorite star pin bookmark",
                ExecuteAsync = () =>
                {
                    ToggleSelectedAssetBookmark();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "workspace.save-current-filter",
                Title = "Save Current Asset List Filter",
                Category = "Workspace",
                Description = "Save the active Asset List search text and type filter for quick reuse",
                Keywords = "preset filter query save",
                ExecuteAsync = () =>
                {
                    SaveCurrentAssetListFilterQuery();
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "workspace.clear-filters",
                Title = "Clear Asset List Filters",
                Category = "Workspace",
                Description = "Reset Asset List search box and type filters to show all assets",
                Keywords = "reset search filter show all",
                ExecuteAsync = _host.ClearAssetListFiltersForNavigationAsync
            },
            new()
            {
                Id = "workspace.clear-recent",
                Title = "Clear Recent Assets History",
                Category = "Workspace",
                Description = "Clear the recent assets list for the current project",
                Keywords = "history recent clean",
                ExecuteAsync = () =>
                {
                    var removed = _host.ProductivityStore.ClearRecentAssets(projectKey);
                    _host.ReportStatus($"Cleared {removed} recent asset history entry(ies).");
                    return Task.CompletedTask;
                }
            },
            new()
            {
                Id = "navigation.back",
                Title = "Navigate Back",
                Category = "Navigation",
                Description = "Jump to the previous asset in navigation history",
                ShortcutHint = "Alt+Left",
                Keywords = "history previous back",
                CanExecute = () => viewModel.NavigateBackCommand.CanExecute(),
                ExecuteAsync = _host.NavigateBackHistoryAsync
            },
            new()
            {
                Id = "navigation.forward",
                Title = "Navigate Forward",
                Category = "Navigation",
                Description = "Jump to the next asset in navigation history",
                ShortcutHint = "Alt+Right",
                Keywords = "history next forward",
                CanExecute = () => viewModel.NavigateForwardCommand.CanExecute(),
                ExecuteAsync = _host.NavigateForwardHistoryAsync
            },
            new()
            {
                Id = "file.load-folder",
                Title = "Load Folder (Lazy Indexed)",
                Category = "File",
                Description = "Open a Unity game or asset folder using lazy indexing",
                Keywords = "open project directory folder",
                ExecuteAsync = WrapAsyncHandler(() => handlers.LoadFolderAsync)
            },
            new()
            {
                Id = "file.load-file",
                Title = "Load File",
                Category = "File",
                Description = "Open one or more individual Unity asset or bundle files",
                Keywords = "open bundle assets file",
                ExecuteAsync = WrapAsyncHandler(() => handlers.LoadFileAsync)
            },
            new()
            {
                Id = "file.project-manager",
                Title = "Open Project Manager",
                Category = "File",
                Description = "Return to the Project Manager hub",
                Keywords = "projects switch workspace",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenProjectManagerAsync)
            },
            new()
            {
                Id = "export.selected",
                Title = "Export Selected Assets",
                Category = "Export",
                Description = "Convert and export currently selected assets",
                Keywords = "extract save selected",
                ExecuteAsync = _host.ExportSelectedAssetsAsync
            },
            new()
            {
                Id = "export.filtered",
                Title = "Export Filtered Assets",
                Category = "Export",
                Description = "Convert and export all assets matching the current Asset List filter",
                Keywords = "extract save filtered",
                ExecuteAsync = WrapAsyncHandler(() => handlers.ExportFilteredAssetsAsync)
            },
            new()
            {
                Id = "options.export-options",
                Title = "Export Options",
                Category = "Options",
                Description = "Configure asset conversion and export settings",
                Keywords = "settings preferences fbx png wav",
                ExecuteAsync = WrapAsyncHandler(() => handlers.ShowExportOptionsAsync)
            },
            new()
            {
                Id = "options.decryption",
                Title = "Decryption & Custom Header Settings",
                Category = "Options",
                Description = "Configure bundle decryption keys and profiles",
                Keywords = "xor key decrypt header profile",
                ExecuteAsync = WrapAsyncHandler(() => handlers.OpenDecryptionSettingsAsync)
            },
            new()
            {
                Id = "options.clear-cache",
                Title = "Clear Project Cache",
                Category = "Options",
                Description = "Clear cached index, preview thumbnails, and geometry caches for this project",
                Keywords = "sqlite cache reset disk",
                ExecuteAsync = WrapAsyncHandler(() => handlers.ClearProjectCacheAsync)
            }
        };
    }

    public static string FormatKeyGesture(string? rawKeyToken, bool ctrl, bool alt, bool shift, bool meta)
    {
        var keyToken = KeyboardShortcutRegistry.NormalizeKeyToken(rawKeyToken);
        if (string.IsNullOrEmpty(keyToken))
        {
            return string.Empty;
        }

        var normalized = new NormalizedKeyGesture(
            Ctrl: ctrl,
            Alt: alt,
            Shift: shift,
            Meta: meta,
            Key: keyToken);
        return normalized.Format();
    }

    public bool TryHandleKeyGesture(string? gesture)
    {
        if (string.IsNullOrEmpty(gesture))
        {
            return false;
        }

        var resolvedAction = _host.ViewModel.KeyboardShortcuts.ResolvePrimaryActionForGesture(gesture);
        return !string.IsNullOrEmpty(resolvedAction) && TryDispatchShortcutAction(resolvedAction);
    }

    public bool TryDispatchShortcutAction(string actionId)
    {
        var viewModel = _host.ViewModel;

        switch (actionId)
        {
            case KeyboardShortcutActions.OpenCommandPalette:
            case KeyboardShortcutActions.OpenCommandPaletteAlt:
                return TryExecuteCommand(viewModel.OpenCommandPaletteCommand);

            case KeyboardShortcutActions.GlobalSearch:
                return TryExecuteCommand(viewModel.OpenGlobalSearchDialogCommand);

            case KeyboardShortcutActions.ToggleTaskCenter:
                return TryExecuteCommand(viewModel.ToggleTaskCenterCommand);

            case KeyboardShortcutActions.CancelActiveTask:
                return TryExecuteCommand(viewModel.CancelActiveTaskCommand);

            case KeyboardShortcutActions.SwitchWorkspaceInspection:
                viewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Inspection);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceEditing:
                viewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Editing);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceComparison:
                viewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Comparison);
                return true;

            case KeyboardShortcutActions.SwitchWorkspaceReconstruction:
                viewModel.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Reconstruction);
                return true;

            case KeyboardShortcutActions.ResetWorkspaceLayout:
                return TryExecuteCommand(viewModel.ResetWorkspaceLayoutCommand);

            case KeyboardShortcutActions.FocusSearch:
                return FocusActiveSearchBox();

            case KeyboardShortcutActions.FocusNavigation:
                return FocusNavigationRegion();

            case KeyboardShortcutActions.FocusPreview:
                return FocusPreviewRegion();

            case KeyboardShortcutActions.CycleLandmarkForward:
                return CycleLandmarkFocus(reverse: false);

            case KeyboardShortcutActions.CycleLandmarkBackward:
                return CycleLandmarkFocus(reverse: true);

            case KeyboardShortcutActions.ToggleBookmark:
                return TryExecuteCommand(viewModel.ToggleSelectedAssetBookmarkCommand);

            case KeyboardShortcutActions.OpenStructuredInspector:
                return TryExecuteCommand(viewModel.OpenStructuredInspectorCommand);

            case KeyboardShortcutActions.OpenStructuredEditWorkbench:
                return TryExecuteCommand(viewModel.OpenStructuredEditWorkbenchCommand);

            case KeyboardShortcutActions.OpenModdingHub:
                return TryExecuteCommand(viewModel.OpenModdingHubCommand);

            case KeyboardShortcutActions.OpenProjectManager:
                return TryExecuteCommand(viewModel.OpenProjectManagerCommand);

            case KeyboardShortcutActions.NavigateBack:
                return TryExecuteCommand(viewModel.NavigateBackCommand);

            case KeyboardShortcutActions.NavigateForward:
                return TryExecuteCommand(viewModel.NavigateForwardCommand);

            case KeyboardShortcutActions.NewWorkspaceTab:
                return TryExecuteCommand(viewModel.OpenNewWorkspaceTabCommand);

            case KeyboardShortcutActions.CloseActiveWorkspaceTab:
                if (viewModel.CloseActiveWorkspaceTabCommand.CanExecute())
                {
                    viewModel.CloseActiveWorkspaceTabCommand.Execute();
                    return true;
                }

                if (viewModel.WorkspaceTabs.TabCount > 1 && viewModel.WorkspaceTabs.ActiveTab?.IsPinned == true)
                {
                    _host.ReportStatus(viewModel.Localization.GetString("WorkspaceTabs.TabPinnedCannotClose"));
                    return true;
                }

                return false;

            case KeyboardShortcutActions.NextWorkspaceTab:
                return TryExecuteCommand(viewModel.ActivateNextWorkspaceTabCommand);

            case KeyboardShortcutActions.PreviousWorkspaceTab:
                return TryExecuteCommand(viewModel.ActivatePreviousWorkspaceTabCommand);

            case KeyboardShortcutActions.ReopenClosedWorkspaceTab:
                return TryExecuteCommand(viewModel.ReopenLastClosedWorkspaceTabCommand);

            default:
                return false;
        }
    }

    public bool TryHandlePreviewContextShortcut(
        string? rawKeyName,
        bool isControlOnly,
        bool isGlPreviewVisible,
        bool glHasLoadedTextures,
        bool hasTexturePreview)
    {
        if (!isControlOnly || string.IsNullOrEmpty(rawKeyName))
        {
            return false;
        }

        var viewModel = _host.ViewModel;

        if (isGlPreviewVisible)
        {
            switch (rawKeyName)
            {
                case "W":
                    viewModel.CycleWireframeModeCommand.Execute();
                    return true;

                case "S":
                    if (glHasLoadedTextures)
                    {
                        viewModel.MeshPreview.UseTextures = !viewModel.MeshPreview.UseTextures;
                    }
                    else
                    {
                        viewModel.ToggleShadeModeCommand.Execute();
                    }

                    return true;

                case "N":
                    viewModel.ToggleNormalModeCommand.Execute();
                    return true;

                case "B":
                    if (viewModel.MeshPreview.IsBoneControlsVisible)
                    {
                        viewModel.ToggleShowSkeletonCommand.Execute();
                        return true;
                    }

                    break;
            }
        }

        if (hasTexturePreview)
        {
            switch (rawKeyName)
            {
                case "R":
                    viewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Red);
                    return true;

                case "G":
                    viewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Green);
                    return true;

                case "B":
                    viewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Blue);
                    return true;

                case "A":
                    viewModel.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Alpha);
                    return true;
            }
        }

        return false;
    }

    public bool FocusActiveSearchBox()
    {
        if (!_host.ViewModel.WorkspaceLayout.ShowLeftPane)
        {
            _host.ViewModel.WorkspaceLayout.ShowLeftPane = true;
        }

        if (_host.FocusSearchBox())
        {
            _currentLandmarkIndex = 0;
            return true;
        }

        return false;
    }

    public bool FocusNavigationRegion()
    {
        if (!_host.ViewModel.WorkspaceLayout.ShowLeftPane)
        {
            _host.ViewModel.WorkspaceLayout.ShowLeftPane = true;
        }

        _currentLandmarkIndex = 0;
        return _host.FocusNavigationRegion();
    }

    public bool FocusPreviewRegion()
    {
        _currentLandmarkIndex = 1;
        return _host.FocusPreviewRegion();
    }

    public bool FocusTaskCenterRegion()
    {
        _currentLandmarkIndex = 2;
        return _host.FocusTaskCenterRegion();
    }

    public bool CycleLandmarkFocus(bool reverse)
    {
        _currentLandmarkIndex = reverse
            ? (_currentLandmarkIndex + LandmarkCount - 1) % LandmarkCount
            : (_currentLandmarkIndex + 1) % LandmarkCount;

        return _currentLandmarkIndex switch
        {
            0 => FocusNavigationRegion(),
            1 => FocusPreviewRegion(),
            _ => FocusTaskCenterRegion()
        };
    }

    public static string ResolveCanonicalAssetUniqueId(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.Handle != null && !string.IsNullOrWhiteSpace(item.Handle.UniqueID))
        {
            return item.Handle.UniqueID;
        }

        if (item.SourceFile != null)
        {
            return AssetHandle.BuildUniqueID(item.SourceFile, item.PathID);
        }

        return item.UniqueID ?? string.Empty;
    }

    public static string ResolveAssetSourceFileName(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (!string.IsNullOrWhiteSpace(item.Handle?.SerializedFileName))
        {
            return item.Handle.SerializedFileName;
        }

        return item.SourceFile?.fileName ?? string.Empty;
    }

    public static HashSet<ClassIDType> ParseSavedTypeFilter(string? rawTypeFilter)
    {
        var result = new HashSet<ClassIDType>();
        if (string.IsNullOrWhiteSpace(rawTypeFilter))
        {
            return result;
        }

        var trimmed = rawTypeFilter.Trim();
        if (string.Equals(trimmed, "All Types", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "*", StringComparison.Ordinal))
        {
            return result;
        }

        var parts = trimmed.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (Enum.TryParse<ClassIDType>(part, ignoreCase: true, out var classId))
            {
                result.Add(classId);
            }
        }

        return result;
    }

    public static string BuildDefaultSavedFilterName(string queryText, string typeFilter)
    {
        if (!string.IsNullOrWhiteSpace(typeFilter) && !string.IsNullOrWhiteSpace(queryText))
        {
            return $"{typeFilter}: {queryText}";
        }

        if (!string.IsNullOrWhiteSpace(queryText))
        {
            return queryText;
        }

        if (!string.IsNullOrWhiteSpace(typeFilter))
        {
            return $"Type: {typeFilter}";
        }

        return $"Filter {DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}";
    }

    public static HashSet<(string FileKey, long PathId)> SnapshotModifiedAssetTargets() =>
        SnapshotModifiedAssetTargets(batchQueue: null);

    public static HashSet<(string FileKey, long PathId)> SnapshotModifiedAssetTargets(ModBatchQueueService? batchQueue)
    {
        var set = new HashSet<(string FileKey, long PathId)>();
        var queued = (batchQueue ?? ModBatchQueueService.Default).GetSnapshot();
        for (var i = 0; i < queued.Count; i++)
        {
            var entry = queued[i];
            if (!string.IsNullOrWhiteSpace(entry.SerializedEntryName))
            {
                set.Add((AssetIndexArena.NormalizeSerializedFileName(entry.SerializedEntryName).ToLowerInvariant(), entry.PathId));
            }

            var leaf = Path.GetFileName(entry.SourceFilePath);
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                set.Add((AssetIndexArena.NormalizeSerializedFileName(leaf).ToLowerInvariant(), entry.PathId));
            }
        }

        return set;
    }

    public static bool IsAssetModified(HashSet<(string FileKey, long PathId)> modifiedTargets, string? sourceFile, long pathId)
    {
        if (modifiedTargets.Count == 0 || string.IsNullOrWhiteSpace(sourceFile))
        {
            return false;
        }

        var normalized = AssetIndexArena.NormalizeSerializedFileName(sourceFile).ToLowerInvariant();
        return modifiedTargets.Contains((normalized, pathId));
    }

    private void OnWorkspaceLayoutApplied(WorkspaceLayoutPreset preset)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        _host.ApplyLayoutPresetToView(preset, applyTabs: true);
        UpdateSessionRecoveryCheckpoint();
    }

    private void OnWorkspaceLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        if (e.PropertyName is nameof(WorkspaceLayoutViewModel.ShowLeftPane)
            or nameof(WorkspaceLayoutViewModel.LeftPaneWidthRatio))
        {
            var layout = _host.ViewModel.WorkspaceLayout;
            _host.ApplySplitColumnsToView(ComputeSplitLayout(layout.ShowLeftPane, layout.LeftPaneWidthRatio));
        }
    }

    private void OnPreferredCultureOptionChanged(string culture)
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        _host.AppSettings.PreferredCulture = culture;
        _host.SaveAppSettings();
    }

    private void OnKeyboardShortcutsRegistryChanged()
    {
        if (_host.IsClosingOrClosed)
        {
            return;
        }

        _host.ViewModel.KeyboardShortcuts.ApplyToSettings(_host.AppSettings);
        _host.SaveAppSettings();
        SyncWindowKeyBindings();
    }

    private static string FormatActiveTypeFilterString(IReadOnlyList<ClassIDType> selectedTypes)
    {
        if (selectedTypes == null || selectedTypes.Count == 0)
        {
            return string.Empty;
        }

        var names = selectedTypes
            .Select(static type => type.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return names.Length > 0 ? string.Join(", ", names) : string.Empty;
    }

    private static Func<Task> WrapAsyncHandler(Func<Func<Task>?> handlerProvider)
        => () => handlerProvider()?.Invoke() ?? Task.CompletedTask;

    private static bool TryExecuteCommand(ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
            return true;
        }

        return false;
    }

    private static bool MatchesAnyTypeTokenFast(string typeName, IReadOnlyList<string> tokens)
    {
        if (string.IsNullOrEmpty(typeName))
        {
            return false;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (string.Equals(typeName, token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (typeName.Length > token.Length
                && typeName.StartsWith(token, StringComparison.OrdinalIgnoreCase)
                && typeName[token.Length] == ' ')
            {
                return true;
            }
        }

        return false;
    }

    private sealed class LazyEagerCommandPaletteAssetSource : ICommandPaletteAssetSource
    {
        private readonly AssetItem[] _items;
        private readonly Lazy<HashSet<(string FileKey, long PathId)>> _lazyModifiedTargets;

        public LazyEagerCommandPaletteAssetSource(
            AssetItem[] items,
            Lazy<HashSet<(string FileKey, long PathId)>> lazyModifiedTargets)
        {
            _items = items ?? Array.Empty<AssetItem>();
            _lazyModifiedTargets = lazyModifiedTargets;
        }

        public int Count => _items.Length;
        public string GetName(int index) => _items[index].Name ?? string.Empty;
        public string GetTypeName(int index) => _items[index].TypeString ?? string.Empty;
        public string GetSourceFile(int index) => ResolveAssetSourceFileName(_items[index]);
        public string GetContainer(int index) => _items[index].Container ?? string.Empty;
        public long GetPathId(int index) => _items[index].PathID;
        public long GetByteSize(int index)
        {
            var item = _items[index];
            return item.FullSize > 0 ? item.FullSize : item.Size;
        }

        public string GetUniqueId(int index) => ResolveCanonicalAssetUniqueId(_items[index]);

        public bool GetIsModified(int index)
        {
            var modifiedTargets = _lazyModifiedTargets.Value;
            if (modifiedTargets.Count == 0)
            {
                return false;
            }

            var item = _items[index];
            return IsAssetModified(modifiedTargets, ResolveAssetSourceFileName(item), item.PathID);
        }

        public CommandPaletteAssetDescriptor Materialize(int index)
        {
            var item = _items[index];
            var sourceFile = ResolveAssetSourceFileName(item);
            var modifiedTargets = _lazyModifiedTargets.Value;
            return new CommandPaletteAssetDescriptor
            {
                UniqueId = ResolveCanonicalAssetUniqueId(item),
                Name = item.Name,
                TypeName = item.TypeString,
                AssetType = item.Type,
                SourceFile = sourceFile,
                Container = item.Container,
                PathId = item.PathID,
                ByteSize = item.FullSize > 0 ? item.FullSize : item.Size,
                IsModified = modifiedTargets.Count > 0 && IsAssetModified(modifiedTargets, sourceFile, item.PathID)
            };
        }
    }

    private sealed class ArenaCommandPaletteAssetSource : IArenaCommandPaletteScanSource
    {
        private readonly AssetIndexArena _arena;
        private readonly int[]? _exportableIndices;
        private readonly Lazy<HashSet<(string FileKey, long PathId)>> _lazyModifiedTargets;
        private readonly object _rowCacheLock = new();
        private int _cachedArenaIndex = -1;
        private SourceOriginRecord? _cachedOrigin;
        private string? _cachedUniqueId;
        private string? _cachedName;
        private string? _cachedContainer;
        private long _cachedPathId;
        private long _cachedByteSize;
        private ClassIDType _cachedType;

        public ArenaCommandPaletteAssetSource(
            AssetIndexArena arena,
            int[]? exportableIndices,
            HashSet<(string FileKey, long PathId)> modifiedTargets)
            : this(arena, exportableIndices, new Lazy<HashSet<(string FileKey, long PathId)>>(modifiedTargets))
        {
        }

        public ArenaCommandPaletteAssetSource(
            AssetIndexArena arena,
            int[]? exportableIndices,
            Lazy<HashSet<(string FileKey, long PathId)>> lazyModifiedTargets)
        {
            _arena = arena;
            _exportableIndices = exportableIndices is { Length: > 0 } ? exportableIndices : null;
            _lazyModifiedTargets = lazyModifiedTargets;
        }

        private HashSet<(string FileKey, long PathId)> ModifiedTargets => _lazyModifiedTargets.Value;

        public int Count => _exportableIndices?.Length ?? _arena.Count;

        private int MapIndex(int index) => _exportableIndices != null ? _exportableIndices[index] : index;

        public int ScanMatches(
            string rankingQuery,
            string[] queryTokens,
            bool queryHasDigits,
            bool hasExactPathIdQuery,
            long exactPathId,
            AssetAdvancedFilterSpec? advancedSpec,
            ParsedAssetFilterQuery? parsedAdvanced,
            CommandPaletteScope scope,
            HashSet<string> bookmarkedUniqueIds,
            HashSet<string>? emittedAssetIds,
            int maxResults,
            List<(int AssetIndex, int Score, int Sequence, bool IsBookmarked)> results,
            ref int nextSequence,
            CancellationToken cancellationToken)
        {
            var totalCount = Count;
            if (totalCount == 0 || maxResults <= 0)
            {
                return 0;
            }

            var bookmarkedArenaIndices = ResolveArenaIndices(bookmarkedUniqueIds, out var unresolvedBookmarks);
            bool unresolvedEmitted = false;
            var emittedArenaIndices = emittedAssetIds is { Count: > 0 }
                ? ResolveArenaIndices(emittedAssetIds, out unresolvedEmitted)
                : null;
            bool hasUnresolvedEmitted = emittedAssetIds is { Count: > 0 } && unresolvedEmitted;

            var heap = new PriorityQueue<(int AssetIndex, int Score, int Sequence, bool IsBookmarked), (int Score, int NegSeq)>(maxResults + 1);
            var matchedTotal = 0;

            if (advancedSpec != null && parsedAdvanced != null)
            {
                matchedTotal = ScanAdvanced(
                    rankingQuery,
                    queryTokens,
                    queryHasDigits,
                    hasExactPathIdQuery,
                    exactPathId,
                    advancedSpec,
                    parsedAdvanced,
                    scope,
                    bookmarkedUniqueIds,
                    bookmarkedArenaIndices,
                    unresolvedBookmarks,
                    emittedAssetIds,
                    emittedArenaIndices,
                    hasUnresolvedEmitted,
                    maxResults,
                    heap,
                    ref nextSequence,
                    cancellationToken);
            }
            else
            {
                matchedTotal = ScanPlain(
                    rankingQuery,
                    queryTokens,
                    queryHasDigits,
                    hasExactPathIdQuery,
                    exactPathId,
                    scope,
                    bookmarkedUniqueIds,
                    bookmarkedArenaIndices,
                    unresolvedBookmarks,
                    emittedAssetIds,
                    emittedArenaIndices,
                    hasUnresolvedEmitted,
                    maxResults,
                    heap,
                    ref nextSequence,
                    cancellationToken);
            }

            while (heap.Count > 0)
            {
                results.Add(heap.Dequeue());
            }

            return matchedTotal;
        }

        private HashSet<int> ResolveArenaIndices(HashSet<string> uniqueIds, out bool hasUnresolved)
        {
            hasUnresolved = false;
            if (uniqueIds.Count == 0)
            {
                return new HashSet<int>();
            }

            var set = new HashSet<int>(uniqueIds.Count);
            foreach (var uid in uniqueIds)
            {
                if (_arena.TryGetIndexByUniqueId(uid, out var idx))
                {
                    set.Add(idx);
                }
                else
                {
                    hasUnresolved = true;
                }
            }

            return set;
        }

        private int ScanPlain(
            string rankingQuery,
            string[] queryTokens,
            bool queryHasDigits,
            bool hasExactPathIdQuery,
            long exactPathId,
            CommandPaletteScope scope,
            HashSet<string> bookmarkedUniqueIds,
            HashSet<int> bookmarkedArenaIndices,
            bool hasUnresolvedBookmarks,
            HashSet<string>? emittedAssetIds,
            HashSet<int>? emittedArenaIndices,
            bool hasUnresolvedEmitted,
            int maxResults,
            PriorityQueue<(int AssetIndex, int Score, int Sequence, bool IsBookmarked), (int Score, int NegSeq)> heap,
            ref int nextSequence,
            CancellationToken cancellationToken)
        {
            var totalCount = Count;
            var isSingleToken = queryTokens.Length <= 1;
            var querySpan = rankingQuery.AsSpan();
            var pathIdNeedle = queryHasDigits ? rankingQuery : string.Empty;

            var preparedTokens = PrepareNeedles(isSingleToken ? new[] { rankingQuery } : queryTokens);
            var typeScoreCache = new Dictionary<ClassIDType, int>(64);
            var originScoreCache = new Dictionary<int, int>(64);
            var originNameCache = new Dictionary<int, string>(64);

            var candidateIndices = new List<int>(256);
            var candidateSlots = new List<int>(256);
            var matchedArenaIndices = new HashSet<int>(Math.Min(maxResults, 128));
            var matchedTotal = 0;
            const int chunkSize = 4096;

            for (var chunkStart = 0; chunkStart < totalCount; chunkStart += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunkEnd = Math.Min(chunkStart + chunkSize, totalCount);
                candidateIndices.Clear();
                candidateSlots.Clear();

                _arena.ExecuteReadLocked(
                    (
                        Start: chunkStart,
                        End: chunkEnd,
                        Indices: _exportableIndices,
                        Tokens: preparedTokens,
                        IsSingleToken: isSingleToken,
                        HasExactPathId: hasExactPathIdQuery,
                        ExactPathId: exactPathId,
                        QueryHasDigits: queryHasDigits,
                        PathIdNeedle: pathIdNeedle,
                        TypeScores: typeScoreCache,
                        OriginScores: originScoreCache,
                        OriginNames: originNameCache,
                        OutArena: candidateIndices,
                        OutSlots: candidateSlots
                    ),
                    static (view, state) =>
                    {
                        var arenaCount = view.Count;
                        for (var slot = state.Start; slot < state.End; slot++)
                        {
                            var arenaIndex = state.Indices != null ? state.Indices[slot] : slot;
                            if ((uint)arenaIndex >= (uint)arenaCount)
                            {
                                continue;
                            }

                            var pathId = view.GetPathId(arenaIndex);
                            var type = view.GetType(arenaIndex);
                            var originId = view.GetOriginId(arenaIndex);

                            bool matches;
                            if (state.IsSingleToken)
                            {
                                var tok = state.Tokens[0];
                                matches = (state.HasExactPathId && pathId == state.ExactPathId)
                                    || (state.QueryHasDigits && pathId != 0 && CommandPaletteViewModel.ScorePathId(pathId, tok.Chars.AsSpan()) > 0)
                                    || GetOrComputeTypeScore(type, state.Tokens, state.TypeScores) > 0
                                    || GetOrComputeOriginScore(view, arenaIndex, originId, state.Tokens, state.OriginScores, state.OriginNames) > 0
                                    || view.NameContainsOrdinalIgnoreCase(arenaIndex, tok.UpperAscii, tok.Chars, tok.IsAscii)
                                    || view.ContainerContainsOrdinalIgnoreCase(arenaIndex, tok.UpperAscii, tok.Chars, tok.IsAscii);
                            }
                            else
                            {
                                matches = true;
                                for (var t = 0; t < state.Tokens.Length; t++)
                                {
                                    var tok = state.Tokens[t];
                                    var tokenHit = (tok.HasDigits && pathId != 0 && CommandPaletteViewModel.ScorePathId(pathId, tok.Chars.AsSpan()) > 0)
                                        || TokenMatchesTypeOrOrigin(view, arenaIndex, type, originId, tok, state.OriginNames)
                                        || view.NameContainsOrdinalIgnoreCase(arenaIndex, tok.UpperAscii, tok.Chars, tok.IsAscii)
                                        || view.ContainerContainsOrdinalIgnoreCase(arenaIndex, tok.UpperAscii, tok.Chars, tok.IsAscii);
                                    if (!tokenHit)
                                    {
                                        matches = false;
                                        break;
                                    }
                                }
                            }

                            if (matches)
                            {
                                state.OutArena.Add(arenaIndex);
                                state.OutSlots.Add(slot);
                            }
                        }
                    });

                for (var c = 0; c < candidateIndices.Count; c++)
                {
                    if ((c & 255) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var arenaIndex = candidateIndices[c];
                    var slot = candidateSlots[c];

                    if (emittedArenaIndices != null && emittedArenaIndices.Contains(arenaIndex))
                    {
                        continue;
                    }

                    if (hasUnresolvedEmitted && emittedAssetIds != null && emittedAssetIds.Contains(_arena.GetUniqueId(arenaIndex)))
                    {
                        continue;
                    }

                    var (type, pathId, originId, name, container) = _arena.ExecuteReadLocked(
                        arenaIndex,
                        static (view, idx) => (
                            view.GetType(idx),
                            view.GetPathId(idx),
                            view.GetOriginId(idx),
                            view.GetName(idx),
                            view.GetContainer(idx)));

                    if (!originNameCache.TryGetValue(originId, out var sourceFile))
                    {
                        sourceFile = _arena.GetOrigin(arenaIndex).SerializedFileName;
                        originNameCache[originId] = sourceFile;
                    }

                    var typeName = AssetItem.GetCachedTypeString(type);
                    var score = CommandPaletteViewModel.ScoreAssetFieldsForScan(
                        name,
                        typeName,
                        sourceFile,
                        container,
                        pathId,
                        querySpan,
                        queryTokens,
                        queryHasDigits,
                        hasExactPathIdQuery,
                        exactPathId,
                        pathIdNeedle);
                    if (score <= 0)
                    {
                        continue;
                    }

                    var isBookmarked = bookmarkedArenaIndices.Contains(arenaIndex)
                        || (hasUnresolvedBookmarks && bookmarkedUniqueIds.Contains(_arena.GetUniqueId(arenaIndex)));
                    if (scope == CommandPaletteScope.Assets && isBookmarked)
                    {
                        score += 80;
                    }

                    matchedTotal++;
                    if (matchedTotal <= maxResults)
                    {
                        matchedArenaIndices.Add(arenaIndex);
                    }
                    PushHeap(heap, (slot, score, nextSequence++, isBookmarked), maxResults);
                }
            }

            if (matchedTotal < maxResults && rankingQuery.Length > 0 && !cancellationToken.IsCancellationRequested)
            {
                matchedTotal += ScanFuzzyFallback(
                    rankingQuery,
                    queryTokens,
                    preparedTokens,
                    queryHasDigits,
                    hasExactPathIdQuery,
                    exactPathId,
                    scope,
                    bookmarkedUniqueIds,
                    bookmarkedArenaIndices,
                    hasUnresolvedBookmarks,
                    emittedAssetIds,
                    emittedArenaIndices,
                    hasUnresolvedEmitted,
                    matchedArenaIndices,
                    maxResults,
                    heap,
                    ref nextSequence,
                    originNameCache,
                    cancellationToken);
            }

            return matchedTotal;
        }

        private int ScanFuzzyFallback(
            string rankingQuery,
            string[] queryTokens,
            PreparedNeedle[] preparedTokens,
            bool queryHasDigits,
            bool hasExactPathIdQuery,
            long exactPathId,
            CommandPaletteScope scope,
            HashSet<string> bookmarkedUniqueIds,
            HashSet<int> bookmarkedArenaIndices,
            bool hasUnresolvedBookmarks,
            HashSet<string>? emittedAssetIds,
            HashSet<int>? emittedArenaIndices,
            bool hasUnresolvedEmitted,
            HashSet<int> alreadyMatchedArenaIndices,
            int maxResults,
            PriorityQueue<(int AssetIndex, int Score, int Sequence, bool IsBookmarked), (int Score, int NegSeq)> heap,
            ref int nextSequence,
            Dictionary<int, string> originNameCache,
            CancellationToken cancellationToken)
        {
            var totalCount = Count;
            var querySpan = rankingQuery.AsSpan();
            var pathIdNeedle = queryHasDigits ? rankingQuery : string.Empty;
            var nameIdBitmaskCache = preparedTokens.Length <= 32 ? new Dictionary<int, uint>(1024) : null;
            var nameIdArrayCache = preparedTokens.Length > 32 ? new Dictionary<int, bool[]>(256) : null;
            var typeTokenMaskCache = new Dictionary<ClassIDType, uint>(64);
            var typeTokenArrayCache = preparedTokens.Length > 32 ? new Dictionary<ClassIDType, bool[]>(64) : null;
            var originTokenMaskCache = new Dictionary<int, uint>(64);
            var originTokenArrayCache = preparedTokens.Length > 32 ? new Dictionary<int, bool[]>(64) : null;
            var dirTokenMaskCache = preparedTokens.Length <= 32 ? new Dictionary<int, uint>(256) : null;
            var dirTokenArrayCache = preparedTokens.Length > 32 ? new Dictionary<int, bool[]>(256) : null;
            var matchedTotal = 0;
            var candidateIndices = new List<int>(64);
            var candidateSlots = new List<int>(64);
            const int chunkSize = 4096;

            using var scratch = new ScanUtf8Scratch();

            for (var chunkStart = 0; chunkStart < totalCount; chunkStart += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunkEnd = Math.Min(chunkStart + chunkSize, totalCount);
                candidateIndices.Clear();
                candidateSlots.Clear();

                _arena.ExecuteReadLocked(
                    (
                        Start: chunkStart,
                        End: chunkEnd,
                        Indices: _exportableIndices,
                        Tokens: preparedTokens,
                        AlreadyMatched: alreadyMatchedArenaIndices,
                        NameMasks: nameIdBitmaskCache,
                        NameArrays: nameIdArrayCache,
                        TypeMasks: typeTokenMaskCache,
                        TypeArrays: typeTokenArrayCache,
                        OriginMasks: originTokenMaskCache,
                        OriginArrays: originTokenArrayCache,
                        DirMasks: dirTokenMaskCache,
                        DirArrays: dirTokenArrayCache,
                        OriginNames: originNameCache,
                        Scratch: scratch,
                        OutArena: candidateIndices,
                        OutSlots: candidateSlots
                    ),
                    static (view, state) =>
                    {
                        var arenaCount = view.Count;
                        var tokenCount = state.Tokens.Length;
                        var useBitmask = tokenCount <= 32;
                        var allMask = useBitmask
                            ? (tokenCount == 32 ? uint.MaxValue : ((1u << tokenCount) - 1u))
                            : 0u;

                        for (var slot = state.Start; slot < state.End; slot++)
                        {
                            var arenaIndex = state.Indices != null ? state.Indices[slot] : slot;
                            if ((uint)arenaIndex >= (uint)arenaCount || state.AlreadyMatched.Contains(arenaIndex))
                            {
                                continue;
                            }

                            var type = view.GetType(arenaIndex);
                            var originId = view.GetOriginId(arenaIndex);
                            var nameId = view.GetNameId(arenaIndex);
                            var pathId = view.GetPathId(arenaIndex);

                            if (useBitmask)
                            {
                                if (!state.TypeMasks.TryGetValue(type, out var typeMask))
                                {
                                    var typeName = AssetItem.GetCachedTypeString(type).AsSpan();
                                    typeMask = 0u;
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        if (CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), typeName) > 0)
                                        {
                                            typeMask |= 1u << t;
                                        }
                                    }

                                    state.TypeMasks[type] = typeMask;
                                }

                                if (!state.OriginMasks.TryGetValue(originId, out var originMask))
                                {
                                    if (!state.OriginNames.TryGetValue(originId, out var sourceFile))
                                    {
                                        sourceFile = view.GetOrigin(arenaIndex).SerializedFileName;
                                        state.OriginNames[originId] = sourceFile;
                                    }

                                    var fileSpan = sourceFile.AsSpan();
                                    originMask = 0u;
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        if (CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), fileSpan) > 0)
                                        {
                                            originMask |= 1u << t;
                                        }
                                    }

                                    state.OriginMasks[originId] = originMask;
                                }

                                if (!state.NameMasks!.TryGetValue(nameId, out var nameMask))
                                {
                                    var nameSpan = state.Scratch.DecodeUtf8(view.GetNameUtf8(arenaIndex));
                                    nameMask = 0u;
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        if (CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), nameSpan) > 0)
                                        {
                                            nameMask |= 1u << t;
                                        }
                                    }

                                    state.NameMasks[nameId] = nameMask;
                                }

                                var remaining = allMask & ~(typeMask | originMask | nameMask);
                                if (remaining != 0u)
                                {
                                    var dirId = view.GetContainerDirId(arenaIndex);
                                    if (dirId > 0)
                                    {
                                        if (!state.DirMasks!.TryGetValue(dirId, out var dirMask))
                                        {
                                            var dirSpan = state.Scratch.DecodeContainerDir(view, dirId);
                                            dirMask = 0u;
                                            for (var t = 0; t < tokenCount; t++)
                                            {
                                                if (CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), dirSpan) > 0)
                                                {
                                                    dirMask |= 1u << t;
                                                }
                                            }

                                            state.DirMasks[dirId] = dirMask;
                                        }

                                        remaining &= ~dirMask;
                                    }

                                    if (remaining != 0u)
                                    {
                                        var containerDecoded = false;
                                        var containerSpan = ReadOnlySpan<char>.Empty;
                                        for (var t = 0; t < tokenCount; t++)
                                        {
                                            var bit = 1u << t;
                                            if ((remaining & bit) == 0u)
                                            {
                                                continue;
                                            }

                                            var tok = state.Tokens[t];
                                            if (tok.HasDigits && pathId != 0 && CommandPaletteViewModel.ScorePathId(pathId, tok.Chars.AsSpan()) > 0)
                                            {
                                                remaining &= ~bit;
                                                continue;
                                            }

                                            if (!containerDecoded)
                                            {
                                                containerSpan = state.Scratch.DecodeContainer(view, arenaIndex, dirId);
                                                containerDecoded = true;
                                            }

                                            if (CommandPaletteViewModel.ScoreText(tok.Chars.AsSpan(), containerSpan) > 0)
                                            {
                                                remaining &= ~bit;
                                            }
                                            else
                                            {
                                                break;
                                            }
                                        }
                                    }
                                }

                                if (remaining == 0u)
                                {
                                    state.OutArena.Add(arenaIndex);
                                    state.OutSlots.Add(slot);
                                }
                            }
                            else
                            {
                                if (!state.TypeArrays!.TryGetValue(type, out var typeHits))
                                {
                                    var typeName = AssetItem.GetCachedTypeString(type).AsSpan();
                                    typeHits = new bool[tokenCount];
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        typeHits[t] = CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), typeName) > 0;
                                    }

                                    state.TypeArrays[type] = typeHits;
                                }

                                if (!state.OriginArrays!.TryGetValue(originId, out var originHits))
                                {
                                    if (!state.OriginNames.TryGetValue(originId, out var sourceFile))
                                    {
                                        sourceFile = view.GetOrigin(arenaIndex).SerializedFileName;
                                        state.OriginNames[originId] = sourceFile;
                                    }

                                    var fileSpan = sourceFile.AsSpan();
                                    originHits = new bool[tokenCount];
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        originHits[t] = CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), fileSpan) > 0;
                                    }

                                    state.OriginArrays[originId] = originHits;
                                }

                                if (!state.NameArrays!.TryGetValue(nameId, out var nameHits))
                                {
                                    var nameSpan = state.Scratch.DecodeUtf8(view.GetNameUtf8(arenaIndex));
                                    nameHits = new bool[tokenCount];
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        nameHits[t] = CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), nameSpan) > 0;
                                    }

                                    state.NameArrays[nameId] = nameHits;
                                }

                                var dirId = view.GetContainerDirId(arenaIndex);
                                bool[]? dirHits = null;
                                if (dirId > 0 && !state.DirArrays!.TryGetValue(dirId, out dirHits))
                                {
                                    var dirSpan = state.Scratch.DecodeContainerDir(view, dirId);
                                    dirHits = new bool[tokenCount];
                                    for (var t = 0; t < tokenCount; t++)
                                    {
                                        dirHits[t] = CommandPaletteViewModel.ScoreText(state.Tokens[t].Chars.AsSpan(), dirSpan) > 0;
                                    }

                                    state.DirArrays[dirId] = dirHits;
                                }

                                var containerDecoded = false;
                                var containerSpan = ReadOnlySpan<char>.Empty;
                                var allMatched = true;
                                for (var t = 0; t < tokenCount; t++)
                                {
                                    if (typeHits[t] || originHits[t] || nameHits[t] || (dirHits != null && dirHits[t]))
                                    {
                                        continue;
                                    }

                                    var tok = state.Tokens[t];
                                    if (tok.HasDigits && pathId != 0 && CommandPaletteViewModel.ScorePathId(pathId, tok.Chars.AsSpan()) > 0)
                                    {
                                        continue;
                                    }

                                    if (!containerDecoded)
                                    {
                                        containerSpan = state.Scratch.DecodeContainer(view, arenaIndex, dirId);
                                        containerDecoded = true;
                                    }

                                    if (CommandPaletteViewModel.ScoreText(tok.Chars.AsSpan(), containerSpan) <= 0)
                                    {
                                        allMatched = false;
                                        break;
                                    }
                                }

                                if (allMatched)
                                {
                                    state.OutArena.Add(arenaIndex);
                                    state.OutSlots.Add(slot);
                                }
                            }
                        }
                    });

                for (var c = 0; c < candidateIndices.Count; c++)
                {
                    if ((c & 255) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var arenaIndex = candidateIndices[c];
                    var slot = candidateSlots[c];

                    if (emittedArenaIndices != null && emittedArenaIndices.Contains(arenaIndex))
                    {
                        continue;
                    }

                    if (hasUnresolvedEmitted && emittedAssetIds != null && emittedAssetIds.Contains(_arena.GetUniqueId(arenaIndex)))
                    {
                        continue;
                    }

                    var (type, pathId, originId, name, container) = _arena.ExecuteReadLocked(
                        arenaIndex,
                        static (view, idx) => (
                            view.GetType(idx),
                            view.GetPathId(idx),
                            view.GetOriginId(idx),
                            view.GetName(idx),
                            view.GetContainer(idx)));

                    if (!originNameCache.TryGetValue(originId, out var sourceFile))
                    {
                        sourceFile = _arena.GetOrigin(arenaIndex).SerializedFileName;
                        originNameCache[originId] = sourceFile;
                    }

                    var score = CommandPaletteViewModel.ScoreAssetFieldsForScan(
                        name,
                        AssetItem.GetCachedTypeString(type),
                        sourceFile,
                        container,
                        pathId,
                        querySpan,
                        queryTokens,
                        queryHasDigits,
                        hasExactPathIdQuery,
                        exactPathId,
                        pathIdNeedle);
                    if (score <= 0)
                    {
                        continue;
                    }

                    var isBookmarked = bookmarkedArenaIndices.Contains(arenaIndex)
                        || (hasUnresolvedBookmarks && bookmarkedUniqueIds.Contains(_arena.GetUniqueId(arenaIndex)));
                    if (scope == CommandPaletteScope.Assets && isBookmarked)
                    {
                        score += 80;
                    }

                    matchedTotal++;
                    PushHeap(heap, (slot, score, nextSequence++, isBookmarked), maxResults);
                }
            }

            return matchedTotal;
        }

        private int ScanAdvanced(
            string rankingQuery,
            string[] queryTokens,
            bool queryHasDigits,
            bool hasExactPathIdQuery,
            long exactPathId,
            AssetAdvancedFilterSpec advancedSpec,
            ParsedAssetFilterQuery parsed,
            CommandPaletteScope scope,
            HashSet<string> bookmarkedUniqueIds,
            HashSet<int> bookmarkedArenaIndices,
            bool hasUnresolvedBookmarks,
            HashSet<string>? emittedAssetIds,
            HashSet<int>? emittedArenaIndices,
            bool hasUnresolvedEmitted,
            int maxResults,
            PriorityQueue<(int AssetIndex, int Score, int Sequence, bool IsBookmarked), (int Score, int NegSeq)> heap,
            ref int nextSequence,
            CancellationToken cancellationToken)
        {
            var totalCount = Count;
            var querySpan = rankingQuery.AsSpan();
            var pathIdNeedle = queryHasDigits ? rankingQuery : string.Empty;

            var structuredTypes = advancedSpec.GetStructuredTypes();
            long? effectiveMin = advancedSpec.MinByteSize.HasValue && parsed.MinByteSize.HasValue
                ? Math.Max(advancedSpec.MinByteSize.Value, parsed.MinByteSize.Value)
                : advancedSpec.MinByteSize ?? parsed.MinByteSize;
            long? effectiveMax = advancedSpec.MaxByteSize.HasValue && parsed.MaxByteSize.HasValue
                ? Math.Min(advancedSpec.MaxByteSize.Value, parsed.MaxByteSize.Value)
                : advancedSpec.MaxByteSize ?? parsed.MaxByteSize;
            HashSet<long>? pathIdSet = parsed.PathIds.Count > 0 ? new HashSet<long>(parsed.PathIds) : null;
            var typeMatchCache = new Dictionary<ClassIDType, bool>(64);
            var originNameCache = new Dictionary<int, string>(64);
            var containerNeedles = parsed.ContainerTokens.Count > 0 ? PrepareNeedles(parsed.ContainerTokens) : Array.Empty<PreparedNeedle>();
            var excludeContainerNeedles = parsed.ExcludeContainerTokens.Count > 0 ? PrepareNeedles(parsed.ExcludeContainerTokens) : Array.Empty<PreparedNeedle>();
            var containerDirMasks = containerNeedles.Length > 0 ? new bool[containerNeedles.Length][] : Array.Empty<bool[]>();
            for (var k = 0; k < containerNeedles.Length; k++)
            {
                containerDirMasks[k] = _arena.BuildContainerDirMatchMaskNormalized(containerNeedles[k].Chars);
            }

            var excludeContainerDirMasks = excludeContainerNeedles.Length > 0 ? new bool[excludeContainerNeedles.Length][] : Array.Empty<bool[]>();
            for (var k = 0; k < excludeContainerNeedles.Length; k++)
            {
                excludeContainerDirMasks[k] = _arena.BuildContainerDirMatchMaskNormalized(excludeContainerNeedles[k].Chars);
            }

            var modifiedTargets = ModifiedTargets;
            bool requiresFav = advancedSpec.FavoritesOnly || parsed.FavoritesFilter == true;
            bool excludesFav = parsed.FavoritesFilter == false;
            bool requiresMod = advancedSpec.ModifiedOnly || parsed.ModifiedFilter == true;
            bool excludesMod = parsed.ModifiedFilter == false;
            HashSet<long>? modifiedPathIds = null;
            if (modifiedTargets.Count > 0)
            {
                modifiedPathIds = new HashSet<long>(modifiedTargets.Count);
                foreach (var entry in modifiedTargets)
                {
                    modifiedPathIds.Add(entry.PathId);
                }
            }

            var candidateIndices = new List<int>(256);
            var candidateSlots = new List<int>(256);
            var matchedTotal = 0;
            const int chunkSize = 4096;

            for (var chunkStart = 0; chunkStart < totalCount; chunkStart += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunkEnd = Math.Min(chunkStart + chunkSize, totalCount);
                candidateIndices.Clear();
                candidateSlots.Clear();

                _arena.ExecuteReadLocked(
                    (
                        Start: chunkStart,
                        End: chunkEnd,
                        Indices: _exportableIndices,
                        Parsed: parsed,
                        StructuredTypes: structuredTypes,
                        EffectiveMin: effectiveMin,
                        EffectiveMax: effectiveMax,
                        PathIdSet: pathIdSet,
                        TypeCache: typeMatchCache,
                        ContainerNeedles: containerNeedles,
                        ContainerDirMasks: containerDirMasks,
                        ExcludeContainerNeedles: excludeContainerNeedles,
                        ExcludeContainerDirMasks: excludeContainerDirMasks,
                        RequiresFav: requiresFav,
                        ExcludesFav: excludesFav,
                        RequiresMod: requiresMod,
                        BookmarkedIndices: bookmarkedArenaIndices,
                        HasUnresolvedBookmarks: hasUnresolvedBookmarks,
                        ModifiedPathIds: modifiedPathIds,
                        OutArena: candidateIndices,
                        OutSlots: candidateSlots
                    ),
                    static (view, state) =>
                    {
                        var arenaCount = view.Count;
                        for (var slot = state.Start; slot < state.End; slot++)
                        {
                            var arenaIndex = state.Indices != null ? state.Indices[slot] : slot;
                            if ((uint)arenaIndex >= (uint)arenaCount)
                            {
                                continue;
                            }

                            var byteSize = view.GetByteSize(arenaIndex);
                            if (state.EffectiveMin.HasValue && byteSize < state.EffectiveMin.Value)
                            {
                                continue;
                            }

                            if (state.EffectiveMax.HasValue && byteSize > state.EffectiveMax.Value)
                            {
                                continue;
                            }

                            var pathId = view.GetPathId(arenaIndex);
                            if (state.PathIdSet != null && !state.PathIdSet.Contains(pathId))
                            {
                                continue;
                            }

                            if (state.RequiresFav && !state.HasUnresolvedBookmarks && !state.BookmarkedIndices.Contains(arenaIndex))
                            {
                                continue;
                            }

                            if (state.ExcludesFav && state.BookmarkedIndices.Contains(arenaIndex))
                            {
                                continue;
                            }

                            if (state.RequiresMod && (state.ModifiedPathIds == null || !state.ModifiedPathIds.Contains(pathId)))
                            {
                                continue;
                            }

                            var type = view.GetType(arenaIndex);
                            if (!state.TypeCache.TryGetValue(type, out var typeOk))
                            {
                                var typeName = AssetItem.GetCachedTypeString(type);
                                typeOk = (state.StructuredTypes.Count == 0 || MatchesAnyTypeTokenFast(typeName, state.StructuredTypes))
                                    && (state.Parsed.TypeTokens.Count == 0 || MatchesAnyTypeTokenFast(typeName, state.Parsed.TypeTokens))
                                    && (state.Parsed.ExcludeTypeTokens.Count == 0 || !MatchesAnyTypeTokenFast(typeName, state.Parsed.ExcludeTypeTokens));
                                state.TypeCache[type] = typeOk;
                            }

                            if (!typeOk)
                            {
                                continue;
                            }

                            var containerOk = true;
                            for (var k = 0; k < state.ContainerNeedles.Length; k++)
                            {
                                var cn = state.ContainerNeedles[k];
                                if (!view.ContainerContainsPathNormalizedOrdinalIgnoreCase(arenaIndex, state.ContainerDirMasks[k], cn.UpperAscii, cn.Chars, cn.IsAscii, cn.CanMatchPureAscii, cn.HasNoSeparator))
                                {
                                    containerOk = false;
                                    break;
                                }
                            }

                            if (!containerOk)
                            {
                                continue;
                            }

                            for (var k = 0; k < state.ExcludeContainerNeedles.Length; k++)
                            {
                                var cn = state.ExcludeContainerNeedles[k];
                                if (view.ContainerContainsPathNormalizedOrdinalIgnoreCase(arenaIndex, state.ExcludeContainerDirMasks[k], cn.UpperAscii, cn.Chars, cn.IsAscii, cn.CanMatchPureAscii, cn.HasNoSeparator))
                                {
                                    containerOk = false;
                                    break;
                                }
                            }

                            if (!containerOk)
                            {
                                continue;
                            }

                            state.OutArena.Add(arenaIndex);
                            state.OutSlots.Add(slot);
                        }
                    });

                for (var c = 0; c < candidateIndices.Count; c++)
                {
                    if ((c & 255) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var arenaIndex = candidateIndices[c];
                    var slot = candidateSlots[c];

                    if (emittedArenaIndices != null && emittedArenaIndices.Contains(arenaIndex))
                    {
                        continue;
                    }

                    var uniqueId = _arena.GetUniqueId(arenaIndex);
                    if (hasUnresolvedEmitted && emittedAssetIds != null && emittedAssetIds.Contains(uniqueId))
                    {
                        continue;
                    }

                    var (type, pathId, byteSize, originId, name, container) = _arena.ExecuteReadLocked(
                        arenaIndex,
                        static (view, idx) => (
                            view.GetType(idx),
                            view.GetPathId(idx),
                            view.GetByteSize(idx),
                            view.GetOriginId(idx),
                            view.GetName(idx),
                            view.GetContainer(idx)));

                    if (!originNameCache.TryGetValue(originId, out var sourceFile))
                    {
                        sourceFile = _arena.GetOrigin(arenaIndex).SerializedFileName;
                        originNameCache[originId] = sourceFile;
                    }

                    var isBookmarked = bookmarkedArenaIndices.Contains(arenaIndex)
                        || (hasUnresolvedBookmarks && bookmarkedUniqueIds.Contains(uniqueId));
                    var isModified = modifiedPathIds != null
                        && modifiedPathIds.Contains(pathId)
                        && IsAssetModified(modifiedTargets, sourceFile, pathId);

                    if (excludesMod && isModified)
                    {
                        continue;
                    }

                    var typeName = AssetItem.GetCachedTypeString(type);
                    var target = new AssetFilterTarget(
                        uniqueId,
                        name,
                        typeName,
                        sourceFile,
                        container,
                        pathId,
                        byteSize,
                        isBookmarked,
                        isModified);

                    if (!AssetAdvancedFilterEngine.Matches(advancedSpec, target))
                    {
                        continue;
                    }

                    var score = querySpan.IsEmpty
                        ? 500
                        : CommandPaletteViewModel.ScoreAssetFieldsForScan(
                            name,
                            typeName,
                            sourceFile,
                            container,
                            pathId,
                            querySpan,
                            queryTokens,
                            queryHasDigits,
                            hasExactPathIdQuery,
                            exactPathId,
                            pathIdNeedle);
                    if (score <= 0)
                    {
                        score = 450;
                    }

                    if (scope == CommandPaletteScope.Assets && isBookmarked)
                    {
                        score += 80;
                    }

                    matchedTotal++;
                    PushHeap(heap, (slot, score, nextSequence++, isBookmarked), maxResults);
                }
            }

            return matchedTotal;
        }

        private sealed class ScanUtf8Scratch : IDisposable
        {
            private byte[]? _utf8Buffer = ArrayPool<byte>.Shared.Rent(512);
            private char[]? _charBuffer = ArrayPool<char>.Shared.Rent(512);

            private byte[] EnsureUtf8Capacity(int required)
            {
                var buffer = _utf8Buffer!;
                if (buffer.Length >= required)
                {
                    return buffer;
                }

                var next = ArrayPool<byte>.Shared.Rent(required);
                ArrayPool<byte>.Shared.Return(buffer);
                _utf8Buffer = next;
                return next;
            }

            private char[] EnsureCharCapacity(int required)
            {
                var buffer = _charBuffer!;
                if (buffer.Length >= required)
                {
                    return buffer;
                }

                var next = ArrayPool<char>.Shared.Rent(required);
                ArrayPool<char>.Shared.Return(buffer);
                _charBuffer = next;
                return next;
            }

            public ReadOnlySpan<char> DecodeUtf8(ReadOnlySpan<byte> utf8)
            {
                if (utf8.IsEmpty)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                var charCount = Encoding.UTF8.GetCharCount(utf8);
                var chars = EnsureCharCapacity(charCount);
                var written = Encoding.UTF8.GetChars(utf8, chars.AsSpan(0, charCount));
                return chars.AsSpan(0, written);
            }

            public ReadOnlySpan<char> DecodeContainerDir(AssetIndexArena.ArenaReadView view, int dirId)
            {
                if (dirId <= 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                var dirLen = view.GetContainerDirUtf8Length(dirId);
                if (dirLen <= 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                var utf8 = EnsureUtf8Capacity(dirLen);
                var copied = view.CopyContainerDirUtf8(dirId, utf8.AsSpan(0, dirLen));
                if (copied <= 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                return DecodeUtf8(utf8.AsSpan(0, copied));
            }

            public ReadOnlySpan<char> DecodeContainer(AssetIndexArena.ArenaReadView view, int arenaIndex, int dirId)
            {
                var leafUtf8 = view.GetContainerLeafUtf8(arenaIndex);
                var dirLen = dirId > 0 ? view.GetContainerDirUtf8Length(dirId) : 0;
                if (dirLen <= 0)
                {
                    return DecodeUtf8(leafUtf8);
                }

                var totalLen = checked(dirLen + leafUtf8.Length);
                var utf8 = EnsureUtf8Capacity(totalLen);
                var copied = view.CopyContainerDirUtf8(dirId, utf8.AsSpan(0, dirLen));
                if (copied != dirLen)
                {
                    return view.GetContainer(arenaIndex).AsSpan();
                }

                if (!leafUtf8.IsEmpty)
                {
                    leafUtf8.CopyTo(utf8.AsSpan(copied, leafUtf8.Length));
                }

                return DecodeUtf8(utf8.AsSpan(0, copied + leafUtf8.Length));
            }

            public void Dispose()
            {
                var utf8 = _utf8Buffer;
                _utf8Buffer = null;
                if (utf8 != null)
                {
                    ArrayPool<byte>.Shared.Return(utf8);
                }

                var chars = _charBuffer;
                _charBuffer = null;
                if (chars != null)
                {
                    ArrayPool<char>.Shared.Return(chars);
                }
            }
        }

        private readonly struct PreparedNeedle
        {
            public readonly string Text;
            public readonly char[] Chars;
            public readonly byte[] UpperAscii;
            public readonly bool IsAscii;
            public readonly bool CanMatchPureAscii;
            public readonly bool HasNoSeparator;
            public readonly bool HasDigits;

            public PreparedNeedle(string text)
            {
                Text = text;
                Chars = text.ToCharArray();
                IsAscii = Ascii.IsValid(Chars);
                CanMatchPureAscii = IsAscii || AssetIndexArena.CanNeedleMatchPureAscii(Chars);
                if (IsAscii)
                {
                    UpperAscii = new byte[Chars.Length];
                    for (var i = 0; i < Chars.Length; i++)
                    {
                        var ch = Chars[i];
                        UpperAscii[i] = (byte)(ch is >= 'a' and <= 'z' ? ch - ('a' - 'A') : ch);
                    }
                }
                else
                {
                    UpperAscii = Array.Empty<byte>();
                }

                HasNoSeparator = IsAscii
                    ? ((ReadOnlySpan<byte>)UpperAscii).IndexOfAny((byte)'/', (byte)'\\') < 0
                    : ((ReadOnlySpan<char>)Chars).IndexOfAny('/', '\\') < 0;

                var hasDigits = false;
                for (var i = 0; i < Chars.Length; i++)
                {
                    if (Chars[i] is >= '0' and <= '9')
                    {
                        hasDigits = true;
                        break;
                    }
                }

                HasDigits = hasDigits;
            }
        }

        private static PreparedNeedle[] PrepareNeedles(IReadOnlyList<string> tokens)
        {
            var prepared = new PreparedNeedle[tokens.Count];
            for (var i = 0; i < tokens.Count; i++)
            {
                prepared[i] = new PreparedNeedle(tokens[i]);
            }

            return prepared;
        }

        private static int GetOrComputeTypeScore(
            ClassIDType type,
            PreparedNeedle[] tokens,
            Dictionary<ClassIDType, int> cache)
        {
            if (cache.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var typeName = AssetItem.GetCachedTypeString(type);
            var score = typeName.AsSpan().IndexOf(tokens[0].Chars, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0;
            cache[type] = score;
            return score;
        }

        private static int GetOrComputeOriginScore(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            int originId,
            PreparedNeedle[] tokens,
            Dictionary<int, int> scoreCache,
            Dictionary<int, string> nameCache)
        {
            if (scoreCache.TryGetValue(originId, out var cached))
            {
                return cached;
            }

            if (!nameCache.TryGetValue(originId, out var sourceFile))
            {
                sourceFile = view.GetOrigin(arenaIndex).SerializedFileName;
                nameCache[originId] = sourceFile;
            }

            var score = sourceFile.AsSpan().IndexOf(tokens[0].Chars, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0;
            scoreCache[originId] = score;
            return score;
        }

        private static bool TokenMatchesTypeOrOrigin(
            AssetIndexArena.ArenaReadView view,
            int arenaIndex,
            ClassIDType type,
            int originId,
            PreparedNeedle token,
            Dictionary<int, string> originNameCache)
        {
            if (AssetItem.GetCachedTypeString(type).AsSpan().IndexOf(token.Chars, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!originNameCache.TryGetValue(originId, out var sourceFile))
            {
                sourceFile = view.GetOrigin(arenaIndex).SerializedFileName;
                originNameCache[originId] = sourceFile;
            }

            return sourceFile.AsSpan().IndexOf(token.Chars, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void PushHeap(
            PriorityQueue<(int AssetIndex, int Score, int Sequence, bool IsBookmarked), (int Score, int NegSeq)> heap,
            (int AssetIndex, int Score, int Sequence, bool IsBookmarked) item,
            int limit)
        {
            var key = (item.Score, -item.Sequence);
            if (heap.Count < limit)
            {
                heap.Enqueue(item, key);
                return;
            }

            if (heap.TryPeek(out _, out var worst) && key.CompareTo(worst) > 0)
            {
                heap.DequeueEnqueue(item, key);
            }
        }

        private void EnsureRowMetadataLocked(int arenaIndex)
        {
            if (_cachedArenaIndex == arenaIndex)
            {
                return;
            }

            _cachedArenaIndex = arenaIndex;
            _cachedOrigin = null;
            _cachedUniqueId = null;
            _cachedName = null;
            _cachedContainer = null;

            (_cachedType, _cachedPathId, _cachedByteSize) = _arena.ExecuteReadLocked(
                arenaIndex,
                static (view, idx) => (view.GetType(idx), view.GetPathId(idx), view.GetByteSize(idx)));
        }

        private SourceOriginRecord GetOriginCachedLocked(int arenaIndex)
        {
            EnsureRowMetadataLocked(arenaIndex);
            return _cachedOrigin ??= _arena.GetOrigin(arenaIndex);
        }

        public string GetName(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return _cachedName ??= _arena.GetName(arenaIndex);
            }
        }

        public string GetTypeName(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return AssetItem.GetCachedTypeString(_cachedType);
            }
        }

        public string GetSourceFile(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                return GetOriginCachedLocked(arenaIndex).SerializedFileName;
            }
        }

        public string GetContainer(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return _cachedContainer ??= _arena.GetContainer(arenaIndex);
            }
        }

        public long GetPathId(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return _cachedPathId;
            }
        }

        public long GetByteSize(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return _cachedByteSize;
            }
        }

        public string GetUniqueId(int index)
        {
            var arenaIndex = MapIndex(index);
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                return _cachedUniqueId ??= _arena.GetUniqueId(arenaIndex);
            }
        }

        public bool GetIsModified(int index)
        {
            var modifiedTargets = ModifiedTargets;
            if (modifiedTargets.Count == 0)
            {
                return false;
            }

            var arenaIndex = MapIndex(index);
            string sourceFile;
            long pathId;
            lock (_rowCacheLock)
            {
                sourceFile = GetOriginCachedLocked(arenaIndex).SerializedFileName;
                pathId = _cachedPathId;
            }

            return IsAssetModified(modifiedTargets, sourceFile, pathId);
        }

        public CommandPaletteAssetDescriptor Materialize(int index)
        {
            var arenaIndex = MapIndex(index);
            var modifiedTargets = ModifiedTargets;
            string uniqueId;
            string name;
            string container;
            string sourceFile;
            long pathId;
            long byteSize;
            ClassIDType type;
            lock (_rowCacheLock)
            {
                EnsureRowMetadataLocked(arenaIndex);
                sourceFile = GetOriginCachedLocked(arenaIndex).SerializedFileName;
                pathId = _cachedPathId;
                byteSize = _cachedByteSize;
                type = _cachedType;
                uniqueId = _cachedUniqueId ??= _arena.GetUniqueId(arenaIndex);
                name = _cachedName ??= _arena.GetName(arenaIndex);
                container = _cachedContainer ??= _arena.GetContainer(arenaIndex);
            }

            return new CommandPaletteAssetDescriptor
            {
                UniqueId = uniqueId,
                Name = name,
                TypeName = AssetItem.GetCachedTypeString(type),
                AssetType = type,
                SourceFile = sourceFile,
                Container = container,
                PathId = pathId,
                ByteSize = byteSize,
                IsModified = modifiedTargets.Count > 0 && IsAssetModified(modifiedTargets, sourceFile, pathId)
            };
        }
    }
}
