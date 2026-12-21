#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Settings;

public sealed record SessionCheckpointContext
{
    public string ProjectKey { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectName { get; init; } = string.Empty;
    public string ProjectRootPath { get; init; } = string.Empty;
    public IReadOnlyList<string> OpenLoadPaths { get; init; } = Array.Empty<string>();
    public bool IsLazyMode { get; init; } = true;
    public string ActiveSearchQuery { get; init; } = string.Empty;
    public string SelectedAssetUniqueId { get; init; } = string.Empty;
    public long SelectedAssetPathId { get; init; }
    public string SelectedAssetName { get; init; } = string.Empty;
}

public sealed record SessionRestoreCallbacks
{
    public Func<bool>? IsClosing { get; init; }
    public Action<int>? ApplyLeftTabIndex { get; init; }
    public Action<int>? ApplyRightTabIndex { get; init; }
    public Action<string>? ApplySearchBoxText { get; init; }
    public Action<string>? ReportStatus { get; init; }
    public Func<SessionRestorePlan, Task>? AfterLayoutRestoredAsync { get; init; }
}

public sealed class SessionRecoveryCoordinator : IDisposable
{
    private readonly SessionRecoveryService _service;
    private readonly SessionRecoveryViewModel _recoveryViewModel;
    private readonly WorkspaceLayoutViewModel _workspaceLayout;
    private readonly AssetListViewModel _assetList;
    private readonly LocalizationViewModel _localization;
    private readonly Func<SessionRestorePlan, Task> _restoreHandler;
    private SessionRestoreCallbacks _callbacks = new();
    private bool _initialized;
    private bool _disposed;

    public SessionRecoveryCoordinator(
        SessionRecoveryService service,
        SessionRecoveryViewModel recoveryViewModel,
        WorkspaceLayoutViewModel workspaceLayout,
        AssetListViewModel assetList,
        LocalizationViewModel localization)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _recoveryViewModel = recoveryViewModel ?? throw new ArgumentNullException(nameof(recoveryViewModel));
        _workspaceLayout = workspaceLayout ?? throw new ArgumentNullException(nameof(workspaceLayout));
        _assetList = assetList ?? throw new ArgumentNullException(nameof(assetList));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _restoreHandler = RestoreFromPlanAsync;
    }

    public SessionRecoveryService Service => _service;

    public bool IsInitialized => _initialized;

    public bool Initialize(SessionCheckpointContext initialContext, SessionRestoreCallbacks? callbacks = null)
    {
        ArgumentNullException.ThrowIfNull(initialContext);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _callbacks = callbacks ?? new SessionRestoreCallbacks();
        if (_initialized)
        {
            return _recoveryViewModel.HasPendingRecovery;
        }

        _initialized = true;
        _recoveryViewModel.RestoreWorkspaceHandlerAsync = _restoreHandler;

        var hasPendingRecovery = _recoveryViewModel.CheckForPendingRecovery();
        BeginActiveCheckpoint(initialContext);
        return hasPendingRecovery;
    }

    public SessionRecoveryState BeginActiveCheckpoint(SessionCheckpointContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _service.BeginSession(
            projectKey: context.ProjectKey,
            projectId: context.ProjectId,
            projectName: context.ProjectName,
            projectRootPath: context.ProjectRootPath,
            activity: _workspaceLayout.ActiveActivity,
            leftTab: _workspaceLayout.SelectedLeftTab,
            rightTab: _workspaceLayout.SelectedRightTab);
    }

    public SessionRecoveryState? UpdateCheckpoint(
        SessionCheckpointContext context,
        bool debounced = false,
        int debounceMilliseconds = 150)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return null;
        }

        var openPaths = context.OpenLoadPaths != null
            ? context.OpenLoadPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList()
            : new List<string>();
        var activeActivity = _workspaceLayout.ActiveActivity;
        var leftTab = _workspaceLayout.SelectedLeftTab;
        var rightTab = _workspaceLayout.SelectedRightTab;
        var searchQuery = !string.IsNullOrEmpty(context.ActiveSearchQuery)
            ? context.ActiveSearchQuery
            : (_assetList.SearchText ?? string.Empty);

        void Apply(SessionRecoveryState state)
        {
            state.ProjectKey = context.ProjectKey ?? string.Empty;
            state.ProjectId = context.ProjectId ?? string.Empty;
            state.ProjectName = context.ProjectName ?? string.Empty;
            state.ProjectRootPath = context.ProjectRootPath ?? string.Empty;
            state.OpenLoadPaths = openPaths;
            state.IsLazyMode = context.IsLazyMode;
            state.ActiveActivity = activeActivity;
            state.SelectedLeftTab = leftTab;
            state.SelectedRightTab = rightTab;
            state.ActiveSearchQuery = searchQuery;

            if (!string.IsNullOrWhiteSpace(context.SelectedAssetUniqueId)
                || context.SelectedAssetPathId != 0
                || !string.IsNullOrWhiteSpace(context.SelectedAssetName))
            {
                state.SelectedAssetUniqueId = context.SelectedAssetUniqueId ?? string.Empty;
                state.SelectedAssetPathId = context.SelectedAssetPathId;
                state.SelectedAssetName = context.SelectedAssetName ?? string.Empty;
            }
        }

        return debounced
            ? _service.ScheduleCheckpoint(Apply, debounceMilliseconds)
            : _service.UpdateCheckpoint(Apply);
    }

    public SessionRecoveryState? UpdateUncommittedDrafts(IEnumerable<UncommittedDraftDescriptor>? drafts)
    {
        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return null;
        }

        return _service.UpdateUncommittedEdits(drafts);
    }

    public async Task RestoreFromPlanAsync(SessionRestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            _workspaceLayout.LoadForProject(plan.ProjectKey, raiseAppliedEvent: false);
        }

        _workspaceLayout.SwitchActivity(plan.ActiveActivity);
        _workspaceLayout.SelectedLeftTab = plan.SelectedLeftTab;
        _workspaceLayout.SelectedRightTab = plan.SelectedRightTab;

        _callbacks.ApplyLeftTabIndex?.Invoke((int)plan.SelectedLeftTab);
        _callbacks.ApplyRightTabIndex?.Invoke((int)plan.SelectedRightTab);

        if (!string.IsNullOrWhiteSpace(plan.ActiveSearchQuery))
        {
            _assetList.SearchText = plan.ActiveSearchQuery;
            _callbacks.ApplySearchBoxText?.Invoke(plan.ActiveSearchQuery);
        }

        if (_callbacks.AfterLayoutRestoredAsync != null)
        {
            await _callbacks.AfterLayoutRestoredAsync(plan);
        }

        var projectLabel = string.IsNullOrWhiteSpace(plan.ProjectName)
            ? _localization.GetString("Recovery.UnnamedProject")
            : plan.ProjectName;
        var status = _localization.FormatString("Recovery.RestoredStatus", projectLabel);
        _callbacks.ReportStatus?.Invoke(status);
    }

    public void MarkCleanShutdown()
    {
        try
        {
            _service.FlushPendingCheckpoint();
            _service.MarkCleanShutdown();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_initialized)
        {
            _initialized = false;
            if (ReferenceEquals(_recoveryViewModel.RestoreWorkspaceHandlerAsync, _restoreHandler))
            {
                _recoveryViewModel.RestoreWorkspaceHandlerAsync = null;
            }
        }

        MarkCleanShutdown();
    }
}
