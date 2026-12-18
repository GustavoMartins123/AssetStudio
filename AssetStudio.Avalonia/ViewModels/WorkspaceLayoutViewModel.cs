#nullable enable
using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class WorkspaceLayoutViewModel : ViewModelBase, IDisposable
{
    public const string DefaultProjectKey = "default-workspace";

    private readonly WorkspaceProductivityStore _store;
    private readonly LocalizationService _localization;
    private bool _suppressPersistence;
    private bool _disposed;

    private string _activeProjectKey = DefaultProjectKey;
    private WorkspaceActivityKind _activeActivity = WorkspaceActivityKind.Inspection;
    private WorkspaceLeftTab _selectedLeftTab = WorkspaceLeftTab.AssetList;
    private WorkspaceRightTab _selectedRightTab = WorkspaceRightTab.Preview;
    private bool _showLeftPane = true;
    private bool _showPreviewInfoBar = true;
    private bool _showTaskCenterPanel;
    private bool _showAssemblyExplorer;
    private bool _showReferencesSummary = true;
    private double _leftPaneWidthRatio = 0.68;
    private double _rightSplitRatio = 0.50;
    private bool _displayAllPreference;
    private bool _displayInfoPreference = true;
    private bool _enablePreviewPreference = true;
    private string _preferredSearchFilter = string.Empty;
    private string _preferredTypeFilter = string.Empty;

    public WorkspaceLayoutViewModel(
        WorkspaceProductivityStore? store = null,
        LocalizationService? localization = null,
        string? initialProjectKey = null)
    {
        _store = store ?? WorkspaceProductivityStore.Shared;
        _localization = localization ?? LocalizationService.Default;

        SwitchActivityCommand = new RelayCommand<WorkspaceActivityKind>(SwitchActivity);
        SelectInspectionActivityCommand = new RelayCommand(() => SwitchActivity(WorkspaceActivityKind.Inspection));
        SelectEditingActivityCommand = new RelayCommand(() => SwitchActivity(WorkspaceActivityKind.Editing));
        SelectComparisonActivityCommand = new RelayCommand(() => SwitchActivity(WorkspaceActivityKind.Comparison));
        SelectReconstructionActivityCommand = new RelayCommand(() => SwitchActivity(WorkspaceActivityKind.Reconstruction));
        ResetCurrentLayoutCommand = new RelayCommand(ResetCurrentLayoutToDefault);
        ToggleLeftPaneCommand = new RelayCommand(() => ShowLeftPane = !ShowLeftPane);

        _localization.CultureChanged += OnLocalizationCultureChanged;

        LoadForProject(string.IsNullOrWhiteSpace(initialProjectKey) ? DefaultProjectKey : initialProjectKey, raiseAppliedEvent: false);
    }

    public event Action<WorkspaceLayoutPreset>? LayoutApplied;

    public WorkspaceProductivityStore Store => _store;

    public RelayCommand<WorkspaceActivityKind> SwitchActivityCommand { get; }
    public RelayCommand SelectInspectionActivityCommand { get; }
    public RelayCommand SelectEditingActivityCommand { get; }
    public RelayCommand SelectComparisonActivityCommand { get; }
    public RelayCommand SelectReconstructionActivityCommand { get; }
    public RelayCommand ResetCurrentLayoutCommand { get; }
    public RelayCommand ToggleLeftPaneCommand { get; }

    public string ActiveProjectKey
    {
        get => _activeProjectKey;
        private set => SetProperty(ref _activeProjectKey, value);
    }

    public WorkspaceActivityKind ActiveActivity
    {
        get => _activeActivity;
        set => SwitchActivity(value);
    }

    public bool IsInspectionActive
    {
        get => _activeActivity == WorkspaceActivityKind.Inspection;
        set
        {
            if (value)
            {
                SwitchActivity(WorkspaceActivityKind.Inspection);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public bool IsEditingActive
    {
        get => _activeActivity == WorkspaceActivityKind.Editing;
        set
        {
            if (value)
            {
                SwitchActivity(WorkspaceActivityKind.Editing);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public bool IsComparisonActive
    {
        get => _activeActivity == WorkspaceActivityKind.Comparison;
        set
        {
            if (value)
            {
                SwitchActivity(WorkspaceActivityKind.Comparison);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public bool IsReconstructionActive
    {
        get => _activeActivity == WorkspaceActivityKind.Reconstruction;
        set
        {
            if (value)
            {
                SwitchActivity(WorkspaceActivityKind.Reconstruction);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public WorkspaceLeftTab SelectedLeftTab
    {
        get => _selectedLeftTab;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : WorkspaceLeftTab.AssetList;
            if (SetProperty(ref _selectedLeftTab, normalized))
            {
                OnPropertyChanged(nameof(SelectedLeftTabIndex));
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public int SelectedLeftTabIndex
    {
        get => (int)_selectedLeftTab;
        set
        {
            if (value is >= 0 and <= 2)
            {
                SelectedLeftTab = (WorkspaceLeftTab)value;
            }
        }
    }

    public WorkspaceRightTab SelectedRightTab
    {
        get => _selectedRightTab;
        set
        {
            var normalized = Enum.IsDefined(value) ? value : WorkspaceRightTab.Preview;
            if (SetProperty(ref _selectedRightTab, normalized))
            {
                OnPropertyChanged(nameof(SelectedRightTabIndex));
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public int SelectedRightTabIndex
    {
        get => (int)_selectedRightTab;
        set
        {
            if (value is >= 0 and <= 3)
            {
                SelectedRightTab = (WorkspaceRightTab)value;
            }
        }
    }

    public bool ShowLeftPane
    {
        get => _showLeftPane;
        set
        {
            if (SetProperty(ref _showLeftPane, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool ShowPreviewInfoBar
    {
        get => _showPreviewInfoBar;
        set
        {
            if (SetProperty(ref _showPreviewInfoBar, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool ShowTaskCenterPanel
    {
        get => _showTaskCenterPanel;
        set
        {
            if (SetProperty(ref _showTaskCenterPanel, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool ShowAssemblyExplorer
    {
        get => _showAssemblyExplorer;
        set
        {
            if (SetProperty(ref _showAssemblyExplorer, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool ShowReferencesSummary
    {
        get => _showReferencesSummary;
        set
        {
            if (SetProperty(ref _showReferencesSummary, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public double LeftPaneWidthRatio
    {
        get => _leftPaneWidthRatio;
        set
        {
            var clamped = WorkspaceLayoutPreset.ClampRatio(value, _leftPaneWidthRatio);
            if (Math.Abs(_leftPaneWidthRatio - clamped) > 0.0005)
            {
                _leftPaneWidthRatio = clamped;
                OnPropertyChanged();
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public double RightSplitRatio
    {
        get => _rightSplitRatio;
        set
        {
            var clamped = WorkspaceLayoutPreset.ClampRatio(value, _rightSplitRatio);
            if (Math.Abs(_rightSplitRatio - clamped) > 0.0005)
            {
                _rightSplitRatio = clamped;
                OnPropertyChanged();
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool DisplayAllPreference
    {
        get => _displayAllPreference;
        set
        {
            if (SetProperty(ref _displayAllPreference, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool DisplayInfoPreference
    {
        get => _displayInfoPreference;
        set
        {
            if (SetProperty(ref _displayInfoPreference, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public bool EnablePreviewPreference
    {
        get => _enablePreviewPreference;
        set
        {
            if (SetProperty(ref _enablePreviewPreference, value))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public string PreferredSearchFilter
    {
        get => _preferredSearchFilter;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _preferredSearchFilter, clean))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public string PreferredTypeFilter
    {
        get => _preferredTypeFilter;
        set
        {
            var clean = (value ?? string.Empty).Trim();
            if (SetProperty(ref _preferredTypeFilter, clean))
            {
                PersistCurrentPresetIfAllowed();
            }
        }
    }

    public string ActiveActivityDisplayName => GetActivityDisplayName(_activeActivity);

    public string ActiveActivityDescription => GetActivityDescription(_activeActivity);

    public string GetActivityDisplayName(WorkspaceActivityKind activity)
    {
        return activity switch
        {
            WorkspaceActivityKind.Editing => _localization.GetString("Workspace.Editing"),
            WorkspaceActivityKind.Comparison => _localization.GetString("Workspace.Comparison"),
            WorkspaceActivityKind.Reconstruction => _localization.GetString("Workspace.Reconstruction"),
            _ => _localization.GetString("Workspace.Inspection")
        };
    }

    public string GetActivityDescription(WorkspaceActivityKind activity)
    {
        return activity switch
        {
            WorkspaceActivityKind.Editing => _localization.GetString("Workspace.Editing.Description"),
            WorkspaceActivityKind.Comparison => _localization.GetString("Workspace.Comparison.Description"),
            WorkspaceActivityKind.Reconstruction => _localization.GetString("Workspace.Reconstruction.Description"),
            _ => _localization.GetString("Workspace.Inspection.Description")
        };
    }

    public void LoadForProject(string projectKey, bool raiseAppliedEvent = true)
    {
        var normalizedKey = string.IsNullOrWhiteSpace(projectKey)
            ? DefaultProjectKey
            : WorkspaceProductivityStore.NormalizeProjectKey(projectKey);

        ActiveProjectKey = normalizedKey;
        var projectState = _store.GetProjectWorkspaceLayoutState(normalizedKey);
        var activePreset = projectState.GetOrCreatePreset(projectState.ActiveActivity);
        ApplyPresetToProperties(activePreset, raiseAppliedEvent);
    }

    public void SwitchActivity(WorkspaceActivityKind activity)
    {
        var normalizedActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection;

        if (!_suppressPersistence && _activeActivity != normalizedActivity)
        {
            CaptureAndSaveCurrentLayout(setAsActive: false);
        }

        _store.SetActiveWorkspaceActivity(_activeProjectKey, normalizedActivity);
        var preset = _store.GetWorkspaceLayoutPreset(_activeProjectKey, normalizedActivity);
        ApplyPresetToProperties(preset, raiseAppliedEvent: true);
    }

    public void ResetCurrentLayoutToDefault()
    {
        var resetPreset = _store.ResetWorkspaceLayoutPreset(_activeProjectKey, _activeActivity);
        ApplyPresetToProperties(resetPreset, raiseAppliedEvent: true);
    }

    public WorkspaceLayoutPreset CreateCurrentPresetSnapshot()
    {
        return new WorkspaceLayoutPreset
        {
            Activity = _activeActivity,
            LeftTab = _selectedLeftTab,
            RightTab = _selectedRightTab,
            ShowLeftPane = _showLeftPane,
            ShowPreviewInfoBar = _showPreviewInfoBar,
            ShowTaskCenterPanel = _showTaskCenterPanel,
            ShowAssemblyExplorer = _showAssemblyExplorer,
            ShowReferencesSummary = _showReferencesSummary,
            LeftPaneWidthRatio = _leftPaneWidthRatio,
            RightSplitRatio = _rightSplitRatio,
            DisplayAll = _displayAllPreference,
            DisplayInfo = _displayInfoPreference,
            EnablePreview = _enablePreviewPreference,
            PreferredSearchFilter = _preferredSearchFilter,
            PreferredTypeFilter = _preferredTypeFilter,
            UpdatedUtc = DateTime.UtcNow
        }.Normalize();
    }

    public void CaptureAndSaveCurrentLayout(bool setAsActive = true)
    {
        var snapshot = CreateCurrentPresetSnapshot();
        _store.SaveWorkspaceLayoutPreset(_activeProjectKey, snapshot, setAsActive: setAsActive);
    }

    public void SyncFromExternalViewState(
        WorkspaceLeftTab? leftTab = null,
        WorkspaceRightTab? rightTab = null,
        bool? showPreviewInfoBar = null,
        bool? showTaskCenterPanel = null,
        bool? showAssemblyExplorer = null,
        double? leftPaneWidthRatio = null,
        bool? displayAll = null,
        bool? displayInfo = null,
        bool? enablePreview = null,
        string? searchFilter = null,
        bool persist = true)
    {
        var changed = false;
        var prevSuppress = _suppressPersistence;
        _suppressPersistence = true;
        try
        {
            if (leftTab.HasValue && _selectedLeftTab != leftTab.Value)
            {
                _selectedLeftTab = leftTab.Value;
                OnPropertyChanged(nameof(SelectedLeftTab));
                OnPropertyChanged(nameof(SelectedLeftTabIndex));
                changed = true;
            }

            if (rightTab.HasValue && _selectedRightTab != rightTab.Value)
            {
                _selectedRightTab = rightTab.Value;
                OnPropertyChanged(nameof(SelectedRightTab));
                OnPropertyChanged(nameof(SelectedRightTabIndex));
                changed = true;
            }

            if (showPreviewInfoBar.HasValue && _showPreviewInfoBar != showPreviewInfoBar.Value)
            {
                _showPreviewInfoBar = showPreviewInfoBar.Value;
                OnPropertyChanged(nameof(ShowPreviewInfoBar));
                changed = true;
            }

            if (showTaskCenterPanel.HasValue && _showTaskCenterPanel != showTaskCenterPanel.Value)
            {
                _showTaskCenterPanel = showTaskCenterPanel.Value;
                OnPropertyChanged(nameof(ShowTaskCenterPanel));
                changed = true;
            }

            if (showAssemblyExplorer.HasValue && _showAssemblyExplorer != showAssemblyExplorer.Value)
            {
                _showAssemblyExplorer = showAssemblyExplorer.Value;
                OnPropertyChanged(nameof(ShowAssemblyExplorer));
                changed = true;
            }

            if (leftPaneWidthRatio.HasValue)
            {
                var clamped = WorkspaceLayoutPreset.ClampRatio(leftPaneWidthRatio.Value, _leftPaneWidthRatio);
                if (Math.Abs(_leftPaneWidthRatio - clamped) > 0.002)
                {
                    _leftPaneWidthRatio = clamped;
                    OnPropertyChanged(nameof(LeftPaneWidthRatio));
                    changed = true;
                }
            }

            if (displayAll.HasValue && _displayAllPreference != displayAll.Value)
            {
                _displayAllPreference = displayAll.Value;
                OnPropertyChanged(nameof(DisplayAllPreference));
                changed = true;
            }

            if (displayInfo.HasValue && _displayInfoPreference != displayInfo.Value)
            {
                _displayInfoPreference = displayInfo.Value;
                OnPropertyChanged(nameof(DisplayInfoPreference));
                changed = true;
            }

            if (enablePreview.HasValue && _enablePreviewPreference != enablePreview.Value)
            {
                _enablePreviewPreference = enablePreview.Value;
                OnPropertyChanged(nameof(EnablePreviewPreference));
                changed = true;
            }

            if (searchFilter != null)
            {
                var clean = searchFilter.Trim();
                if (!string.Equals(_preferredSearchFilter, clean, StringComparison.Ordinal))
                {
                    _preferredSearchFilter = clean;
                    OnPropertyChanged(nameof(PreferredSearchFilter));
                    changed = true;
                }
            }
        }
        finally
        {
            _suppressPersistence = prevSuppress;
        }

        if (changed && persist && !_suppressPersistence)
        {
            CaptureAndSaveCurrentLayout(setAsActive: true);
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
    }

    private void ApplyPresetToProperties(WorkspaceLayoutPreset rawPreset, bool raiseAppliedEvent)
    {
        var preset = rawPreset.Normalize();
        var previousSuppress = _suppressPersistence;
        _suppressPersistence = true;
        try
        {
            var activityChanged = _activeActivity != preset.Activity;
            _activeActivity = preset.Activity;
            _selectedLeftTab = preset.LeftTab;
            _selectedRightTab = preset.RightTab;
            _showLeftPane = preset.ShowLeftPane;
            _showPreviewInfoBar = preset.ShowPreviewInfoBar;
            _showTaskCenterPanel = preset.ShowTaskCenterPanel;
            _showAssemblyExplorer = preset.ShowAssemblyExplorer;
            _showReferencesSummary = preset.ShowReferencesSummary;
            _leftPaneWidthRatio = preset.LeftPaneWidthRatio;
            _rightSplitRatio = preset.RightSplitRatio;
            _displayAllPreference = preset.DisplayAll;
            _displayInfoPreference = preset.DisplayInfo;
            _enablePreviewPreference = preset.EnablePreview;
            _preferredSearchFilter = preset.PreferredSearchFilter;
            _preferredTypeFilter = preset.PreferredTypeFilter;

            if (activityChanged)
            {
                OnPropertyChanged(nameof(ActiveActivity));
            }

            OnPropertyChanged(nameof(IsInspectionActive));
            OnPropertyChanged(nameof(IsEditingActive));
            OnPropertyChanged(nameof(IsComparisonActive));
            OnPropertyChanged(nameof(IsReconstructionActive));
            OnPropertyChanged(nameof(ActiveActivityDisplayName));
            OnPropertyChanged(nameof(ActiveActivityDescription));
            OnPropertyChanged(nameof(SelectedLeftTab));
            OnPropertyChanged(nameof(SelectedLeftTabIndex));
            OnPropertyChanged(nameof(SelectedRightTab));
            OnPropertyChanged(nameof(SelectedRightTabIndex));
            OnPropertyChanged(nameof(ShowLeftPane));
            OnPropertyChanged(nameof(ShowPreviewInfoBar));
            OnPropertyChanged(nameof(ShowTaskCenterPanel));
            OnPropertyChanged(nameof(ShowAssemblyExplorer));
            OnPropertyChanged(nameof(ShowReferencesSummary));
            OnPropertyChanged(nameof(LeftPaneWidthRatio));
            OnPropertyChanged(nameof(RightSplitRatio));
            OnPropertyChanged(nameof(DisplayAllPreference));
            OnPropertyChanged(nameof(DisplayInfoPreference));
            OnPropertyChanged(nameof(EnablePreviewPreference));
            OnPropertyChanged(nameof(PreferredSearchFilter));
            OnPropertyChanged(nameof(PreferredTypeFilter));
        }
        finally
        {
            _suppressPersistence = previousSuppress;
        }

        if (raiseAppliedEvent)
        {
            LayoutApplied?.Invoke(preset.Clone());
        }
    }

    private void PersistCurrentPresetIfAllowed()
    {
        if (_suppressPersistence)
        {
            return;
        }

        CaptureAndSaveCurrentLayout(setAsActive: true);
    }

    private void OnLocalizationCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ActiveActivityDisplayName));
        OnPropertyChanged(nameof(ActiveActivityDescription));
    }
}
