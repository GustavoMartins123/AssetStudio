#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class SessionRecoveryViewModel : ViewModelBase, IDisposable
{
    private readonly SessionRecoveryService _service;
    private readonly LocalizationService _localization;
    private readonly BulkObservableCollection<UncommittedDraftDescriptor> _uncommittedDrafts = new();
    private bool _disposed;

    private SessionRecoveryState? _pendingState;
    private bool _hasPendingRecovery;
    private bool _isDismissed;
    private bool _hasUncommittedEdits;
    private int _uncommittedDraftCount;
    private string _bannerTitle = string.Empty;
    private string _bannerSummary = string.Empty;
    private string _uncommittedEditsWarningText = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _lastRestoreSucceeded;
    private SessionRestorePlan? _lastRestorePlan;

    public SessionRecoveryViewModel(
        SessionRecoveryService? service = null,
        LocalizationService? localization = null)
    {
        _service = service ?? SessionRecoveryService.Shared;
        _localization = localization ?? LocalizationService.Default;

        RestoreWorkspaceSessionCommand = new AsyncRelayCommand(
            ExecuteRestoreWorkspaceSessionAsync,
            canExecute: () => !_disposed && HasPendingRecovery);
        DismissRecoveryCommand = new RelayCommand(
            ExecuteDismissRecovery,
            canExecute: () => !_disposed && HasPendingRecovery);
        DiscardPendingDraftsCommand = new RelayCommand(
            ExecuteDiscardPendingDrafts,
            canExecute: () => !_disposed && HasUncommittedEdits);

        _localization.CultureChanged += OnLocalizationCultureChanged;
    }

    public SessionRecoveryService Service => _service;

    public ObservableCollection<UncommittedDraftDescriptor> UncommittedDrafts => _uncommittedDrafts;

    public AsyncRelayCommand RestoreWorkspaceSessionCommand { get; }
    public RelayCommand DismissRecoveryCommand { get; }
    public RelayCommand DiscardPendingDraftsCommand { get; }

    public Func<SessionRestorePlan, Task>? RestoreWorkspaceHandlerAsync { get; set; }

    public SessionRecoveryState? PendingState
    {
        get => _pendingState;
        private set => SetProperty(ref _pendingState, value);
    }

    public bool HasPendingRecovery
    {
        get => _hasPendingRecovery;
        private set
        {
            if (SetProperty(ref _hasPendingRecovery, value))
            {
                OnPropertyChanged(nameof(IsBannerVisible));
                RestoreWorkspaceSessionCommand.NotifyCanExecuteChanged();
                DismissRecoveryCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsDismissed
    {
        get => _isDismissed;
        private set
        {
            if (SetProperty(ref _isDismissed, value))
            {
                OnPropertyChanged(nameof(IsBannerVisible));
            }
        }
    }

    public bool IsBannerVisible => _hasPendingRecovery && !_isDismissed;

    public bool HasUncommittedEdits
    {
        get => _hasUncommittedEdits;
        private set
        {
            if (SetProperty(ref _hasUncommittedEdits, value))
            {
                DiscardPendingDraftsCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public int UncommittedDraftCount
    {
        get => _uncommittedDraftCount;
        private set => SetProperty(ref _uncommittedDraftCount, value);
    }

    public string BannerTitle
    {
        get => _bannerTitle;
        private set => SetProperty(ref _bannerTitle, value);
    }

    public string BannerSummary
    {
        get => _bannerSummary;
        private set => SetProperty(ref _bannerSummary, value);
    }

    public string UncommittedEditsWarningText
    {
        get => _uncommittedEditsWarningText;
        private set => SetProperty(ref _uncommittedEditsWarningText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool LastRestoreSucceeded
    {
        get => _lastRestoreSucceeded;
        private set => SetProperty(ref _lastRestoreSucceeded, value);
    }

    /// <summary>
    /// Uncommitted edits are never re-applied automatically during crash recovery.
    /// </summary>
    public bool LastRestoreAppliedUncommittedEdits => false;

    public SessionRestorePlan? LastRestorePlan
    {
        get => _lastRestorePlan;
        private set => SetProperty(ref _lastRestorePlan, value);
    }

    public bool CheckForPendingRecovery()
    {
        var detected = _service.DetectPendingRecovery();
        if (detected == null)
        {
            ClearPendingState();
            return false;
        }

        ApplyDetectedRecovery(detected);
        return true;
    }

    public void RefreshLocalizedStrings()
    {
        if (_pendingState == null)
        {
            BannerTitle = string.Empty;
            BannerSummary = string.Empty;
            UncommittedEditsWarningText = string.Empty;
            return;
        }

        BannerTitle = _localization.GetString("Recovery.BannerTitle");

        var projectLabel = !string.IsNullOrWhiteSpace(_pendingState.ProjectName)
            ? _pendingState.ProjectName
            : (!string.IsNullOrWhiteSpace(_pendingState.ProjectRootPath)
                ? _pendingState.ProjectRootPath
                : _localization.GetString("Recovery.UnnamedProject"));
        var activityLabel = GetLocalizedActivityName(_pendingState.ActiveActivity);
        var tabLabel = GetLocalizedRightTabName(_pendingState.SelectedRightTab);

        BannerSummary = !string.IsNullOrWhiteSpace(_pendingState.SelectedAssetName)
            ? _localization.FormatString("Recovery.BannerSummaryWithAsset", projectLabel, activityLabel, tabLabel, _pendingState.SelectedAssetName)
            : _localization.FormatString("Recovery.BannerSummary", projectLabel, activityLabel, tabLabel);

        if (_hasUncommittedEdits)
        {
            var warning = _localization.GetString("Recovery.UncommittedWarning");
            var countLine = _localization.FormatPlural(
                "Recovery.UncommittedCount.Singular",
                "Recovery.UncommittedCount.Plural",
                Math.Max(1, _uncommittedDraftCount));
            UncommittedEditsWarningText = $"{warning} ({countLine})";
        }
        else
        {
            UncommittedEditsWarningText = string.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _localization.CultureChanged -= OnLocalizationCultureChanged;
        RestoreWorkspaceSessionCommand.NotifyCanExecuteChanged();
        DismissRecoveryCommand.NotifyCanExecuteChanged();
        DiscardPendingDraftsCommand.NotifyCanExecuteChanged();
    }

    private void ApplyDetectedRecovery(SessionRecoveryState state)
    {
        PendingState = state.Clone();

        var draftSummary = PendingState.UncommittedEdits;
        var hasDrafts = draftSummary != null && (draftSummary.HasUncommittedEdits || draftSummary.DraftCount > 0 || draftSummary.Drafts.Count > 0);
        var clonedDrafts = new List<UncommittedDraftDescriptor>(draftSummary?.Drafts?.Count ?? 0);
        if (draftSummary?.Drafts != null)
        {
            for (var i = 0; i < draftSummary.Drafts.Count; i++)
            {
                if (draftSummary.Drafts[i] != null)
                {
                    clonedDrafts.Add(draftSummary.Drafts[i].Clone());
                }
            }
        }

        _uncommittedDrafts.ReplaceAll(clonedDrafts);

        UncommittedDraftCount = hasDrafts ? Math.Max(UncommittedDrafts.Count, draftSummary!.DraftCount) : 0;
        HasUncommittedEdits = hasDrafts;
        IsDismissed = false;
        HasPendingRecovery = true;
        LastRestoreSucceeded = false;
        LastRestorePlan = null;
        RefreshLocalizedStrings();
    }

    private async Task ExecuteRestoreWorkspaceSessionAsync()
    {
        if (_pendingState == null || _disposed)
        {
            return;
        }

        var plan = _service.BuildSafeRestorePlan(_pendingState);
        if (RestoreWorkspaceHandlerAsync != null)
        {
            await RestoreWorkspaceHandlerAsync(plan);
        }

        LastRestorePlan = plan;
        LastRestoreSucceeded = true;

        var projectLabel = !string.IsNullOrWhiteSpace(plan.ProjectName)
            ? plan.ProjectName
            : (!string.IsNullOrWhiteSpace(plan.ProjectRootPath)
                ? plan.ProjectRootPath
                : _localization.GetString("Recovery.UnnamedProject"));
        StatusMessage = _localization.FormatString("Recovery.RestoredStatus", projectLabel);

        ClearPendingState();
    }

    private void ExecuteDismissRecovery()
    {
        if (_disposed)
        {
            return;
        }

        _service.ClearPersistedRecovery();
        ClearPendingState();
        StatusMessage = _localization.GetString("Recovery.DismissedStatus");
    }

    private void ExecuteDiscardPendingDrafts()
    {
        if (_disposed || !HasUncommittedEdits)
        {
            return;
        }

        _uncommittedDrafts.ReplaceAll(Array.Empty<UncommittedDraftDescriptor>());
        UncommittedDraftCount = 0;
        HasUncommittedEdits = false;
        if (_pendingState != null)
        {
            _pendingState.UncommittedEdits = new UncommittedEditsSummary();
        }

        RefreshLocalizedStrings();
        StatusMessage = _localization.GetString("Recovery.DraftsDiscardedStatus");
    }

    private void ClearPendingState()
    {
        PendingState = null;
        _uncommittedDrafts.ReplaceAll(Array.Empty<UncommittedDraftDescriptor>());
        UncommittedDraftCount = 0;
        HasUncommittedEdits = false;
        HasPendingRecovery = false;
        IsDismissed = true;
        RefreshLocalizedStrings();
    }

    private string GetLocalizedActivityName(WorkspaceActivityKind activity)
    {
        return activity switch
        {
            WorkspaceActivityKind.Editing => _localization.GetString("Workspace.Editing"),
            WorkspaceActivityKind.Comparison => _localization.GetString("Workspace.Comparison"),
            WorkspaceActivityKind.Reconstruction => _localization.GetString("Workspace.Reconstruction"),
            _ => _localization.GetString("Workspace.Inspection")
        };
    }

    private string GetLocalizedRightTabName(WorkspaceRightTab tab)
    {
        return tab switch
        {
            WorkspaceRightTab.Dump => _localization.GetString("Tab.Dump"),
            WorkspaceRightTab.References => _localization.GetString("Tab.References"),
            WorkspaceRightTab.Script => _localization.GetString("Tab.Script"),
            _ => _localization.GetString("Tab.Preview")
        };
    }

    private void OnLocalizationCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        RefreshLocalizedStrings();
    }
}
