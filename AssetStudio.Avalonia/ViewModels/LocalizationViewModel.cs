#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class LocalizationViewModel : ViewModelBase, IDisposable
{
    private readonly LocalizationService _service;
    private readonly KeyboardShortcutRegistry? _shortcuts;
    private bool _disposed;

    public LocalizationViewModel(
        LocalizationService? service = null,
        KeyboardShortcutRegistry? shortcuts = null)
    {
        _service = service ?? new LocalizationService();
        _shortcuts = shortcuts;

        SelectEnglishCommand = new RelayCommand(() => CurrentCultureName = LocalizationService.DefaultCultureName);
        SelectPortugueseBrazilCommand = new RelayCommand(() => CurrentCultureName = LocalizationService.PortugueseBrazilCultureName);
        SetCultureCommand = new RelayCommand<string>(culture =>
        {
            if (!string.IsNullOrWhiteSpace(culture))
            {
                CurrentCultureName = culture;
            }
        });

        _service.CultureChanged += OnServiceCultureChanged;
        if (_shortcuts != null)
        {
            _shortcuts.ShortcutsChanged += OnShortcutsChanged;
        }
    }

    public event Action<string>? CulturePreferenceChanged;

    public LocalizationService Service => _service;

    public CultureInfo CurrentCulture => _service.CurrentCulture;

    public IReadOnlyList<SupportedCultureInfo> SupportedCultures => _service.SupportedCultures;

    public RelayCommand SelectEnglishCommand { get; }
    public RelayCommand SelectPortugueseBrazilCommand { get; }
    public RelayCommand<string> SetCultureCommand { get; }

    public string this[string key] => _service.GetString(key);

    public string CurrentCultureName
    {
        get => _service.CurrentCultureName;
        set
        {
            if (_service.SetCulture(value))
            {
                CulturePreferenceChanged?.Invoke(_service.CurrentCultureName);
            }
        }
    }

    public bool IsEnglishSelected
    {
        get => string.Equals(_service.CurrentCultureName, LocalizationService.DefaultCultureName, StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value)
            {
                CurrentCultureName = LocalizationService.DefaultCultureName;
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    public bool IsPortugueseBrazilSelected
    {
        get => string.Equals(_service.CurrentCultureName, LocalizationService.PortugueseBrazilCultureName, StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value)
            {
                CurrentCultureName = LocalizationService.PortugueseBrazilCultureName;
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    // Menu headers
    public string MenuFile => _service.GetString("Menu.File");
    public string MenuOptions => _service.GetString("Menu.Options");
    public string MenuModel => _service.GetString("Menu.Model");
    public string MenuExport => _service.GetString("Menu.Export");
    public string MenuFilterType => _service.GetString("Menu.FilterType");
    public string MenuAnalysis => _service.GetString("Menu.Analysis");
    public string MenuModding => _service.GetString("Menu.Modding");
    public string MenuDebug => _service.GetString("Menu.Debug");
    public string MenuHelp => _service.GetString("Menu.Help");
    public string MenuIndexing => _service.GetString("Menu.Indexing");
    public string MenuWorkspace => _service.GetString("Menu.Workspace");
    public string MenuLanguage => _service.GetString("Menu.Language");
    public string MenuTheme => _service.GetString("Menu.Theme");
    public string MenuTaskCenter => _service.GetString("Menu.TaskCenter");

    // Language options
    public string LanguageEnglishLabel => _service.GetString("Language.EnUs");
    public string LanguagePortugueseBrazilLabel => _service.GetString("Language.PtBr");

    // Common actions
    public string ProjectsButtonLabel => _service.GetString("Action.Projects");
    public string ProjectsButtonTooltip => _service.FormatString(
        "Action.ProjectsTooltip",
        _shortcuts?.GetGesture(KeyboardShortcutActions.OpenProjectManager) ?? "Ctrl+Shift+P");
    public string ResetLayoutLabel => _service.GetString("Action.ResetLayout");
    public string ShowLeftPaneLabel => _service.GetString("Action.ShowLeftPane");
    public string ToggleTaskCenterLabel => _service.GetString("Action.ToggleTaskCenter");
    public string ResetShortcutsLabel => _service.GetString("Action.ResetShortcuts");

    // Workspace bar & activities
    public string WorkspaceBarLabel => _service.GetString("Workspace.BarLabel");
    public string WorkspaceInspectionLabel => _service.GetString("Workspace.Inspection");
    public string WorkspaceEditingLabel => _service.GetString("Workspace.Editing");
    public string WorkspaceComparisonLabel => _service.GetString("Workspace.Comparison");
    public string WorkspaceReconstructionLabel => _service.GetString("Workspace.Reconstruction");
    public string WorkspaceResetCurrentLabel => _service.GetString("Workspace.ResetCurrent");

    // Workspace tabs
    public string WorkspaceTabsNewTabLabel => _service.GetString("WorkspaceTabs.NewTab");
    public string WorkspaceTabsDuplicateTabLabel => _service.GetString("WorkspaceTabs.DuplicateTab");
    public string WorkspaceTabsOpenInNewTabLabel => _service.GetString("WorkspaceTabs.OpenInNewTab");
    public string WorkspaceTabsCloseTabLabel => _service.GetString("WorkspaceTabs.CloseTab");
    public string WorkspaceTabsCloseOtherTabsLabel => _service.GetString("WorkspaceTabs.CloseOtherTabs");
    public string WorkspaceTabsCloseTabsToRightLabel => _service.GetString("WorkspaceTabs.CloseTabsToRight");
    public string WorkspaceTabsPinTabLabel => _service.GetString("WorkspaceTabs.PinTab");
    public string WorkspaceTabsUnpinTabLabel => _service.GetString("WorkspaceTabs.UnpinTab");
    public string WorkspaceTabsTogglePinTabLabel => _service.GetString("WorkspaceTabs.TogglePinTab");
    public string WorkspaceTabsNextTabLabel => _service.GetString("WorkspaceTabs.NextTab");
    public string WorkspaceTabsPreviousTabLabel => _service.GetString("WorkspaceTabs.PreviousTab");
    public string WorkspaceTabsReopenClosedTabLabel => _service.GetString("WorkspaceTabs.ReopenClosedTab");
    public string WorkspaceTabsNewTabTooltip => _service.FormatString(
        "WorkspaceTabs.NewTabTooltip",
        _shortcuts?.GetGesture(KeyboardShortcutActions.NewWorkspaceTab) ?? "Ctrl+T");
    public string WorkspaceTabsCloseTabTooltip => _service.FormatString(
        "WorkspaceTabs.CloseTabTooltip",
        _shortcuts?.GetGesture(KeyboardShortcutActions.CloseActiveWorkspaceTab) ?? "Ctrl+W");
    public string WorkspaceTabsReopenClosedTabTooltip => _service.FormatString(
        "WorkspaceTabs.ReopenClosedTabTooltip",
        _shortcuts?.GetGesture(KeyboardShortcutActions.ReopenClosedWorkspaceTab) ?? "Ctrl+Alt+T");

    // Task Center
    public string TaskCenterTitle => _service.GetString("TaskCenter.Title");
    public string TaskCenterCancelAllLabel => _service.GetString("Action.CancelAll");
    public string TaskCenterClearCompletedLabel => _service.GetString("Action.ClearCompleted");
    public string TaskCenterCopyDiagnosticsLabel => _service.GetString("Action.CopyDiagnostics");
    public string MenuPerformanceDiagnostics => _service.GetString("Menu.PerformanceDiagnostics");
    public string PerformanceDiagnosticsLabel => _service.GetString("Action.PerformanceDiagnostics");
    public string PerformanceDiagnosticsTooltip => _service.GetString("Action.PerformanceDiagnosticsTooltip");
    public string TaskCenterCloseLabel => _service.GetString("Action.Close");
    public string TaskCenterEmptyText => _service.GetString("TaskCenter.Empty");
    public string TaskCenterCancelTaskLabel => _service.GetString("TaskCenter.CancelTask");
    public string TaskCenterToggleTooltip => _service.FormatString(
        "TaskCenter.ToggleTooltip",
        _shortcuts?.GetGesture(KeyboardShortcutActions.ToggleTaskCenter) ?? "Ctrl+Shift+T");

    // Session Recovery
    public string RecoveryRestoreLabel => _service.GetString("Action.RestoreWorkspace");
    public string RecoveryDismissLabel => _service.GetString("Action.Dismiss");
    public string RecoveryDiscardDraftsLabel => _service.GetString("Action.DiscardDrafts");
    public string RecoveryUncommittedWarning => _service.GetString("Recovery.UncommittedWarning");

    // Accessibility names
    public string A11yMainMenu => _service.GetString("A11y.MainMenu");
    public string A11yBackToProjects => _service.GetString("A11y.BackToProjects");
    public string A11yWorkspaceBar => _service.GetString("A11y.WorkspaceBar");
    public string A11yRecoveryBanner => _service.GetString("A11y.RecoveryBanner");
    public string A11yLeftNavigationPane => _service.GetString("A11y.LeftNavigationPane");
    public string A11yLeftTabs => _service.GetString("A11y.LeftTabs");
    public string A11ySceneSearch => _service.GetString("A11y.SceneSearch");
    public string A11yAssetSearch => _service.GetString("A11y.AssetSearch");
    public string A11yClassSearch => _service.GetString("A11y.ClassSearch");
    public string A11yRightWorkspacePane => _service.GetString("A11y.RightWorkspacePane");
    public string A11yRightTabs => _service.GetString("A11y.RightTabs");
    public string A11yPreviewHost => _service.GetString("A11y.PreviewHost");
    public string A11yTaskCenterPanel => _service.GetString("A11y.TaskCenterPanel");
    public string A11yTaskCenterToggle => _service.GetString("A11y.TaskCenterToggle");
    public string A11yStatusBar => _service.GetString("A11y.StatusBar");
    public string A11yWorkspaceTabStrip => _service.GetString("A11y.WorkspaceTabStrip");
    public string A11yNewWorkspaceTabButton => _service.GetString("A11y.NewWorkspaceTabButton");
    public string A11yCloseWorkspaceTabButton => _service.GetString("A11y.CloseWorkspaceTabButton");

    public string GetString(string key) => _service.GetString(key);

    public string FormatString(string key, params object[] args) => _service.FormatString(key, args);

    public string FormatPlural(string singularKey, string pluralKey, long count, params object[] extraArgs)
        => _service.FormatPlural(singularKey, pluralKey, count, extraArgs);

    public string FormatNumber(long value) => _service.FormatNumber(value);

    public string FormatNumber(double value, string format = "N2") => _service.FormatNumber(value, format);

    public string FormatDateTime(DateTime value, string format = "g") => _service.FormatDateTime(value, format);

    public string FormatByteSize(long bytes) => _service.FormatByteSize(bytes);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _service.CultureChanged -= OnServiceCultureChanged;
        if (_shortcuts != null)
        {
            _shortcuts.ShortcutsChanged -= OnShortcutsChanged;
        }
    }

    private void OnServiceCultureChanged(object? sender, CultureChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CurrentCulture));
        OnPropertyChanged(nameof(CurrentCultureName));
        OnPropertyChanged(nameof(IsEnglishSelected));
        OnPropertyChanged(nameof(IsPortugueseBrazilSelected));
        OnPropertyChanged("Item[]");
        OnPropertyChanged("Item");
        OnPropertyChanged(string.Empty);
    }

    private void OnShortcutsChanged()
    {
        OnPropertyChanged(nameof(ProjectsButtonTooltip));
        OnPropertyChanged(nameof(TaskCenterToggleTooltip));
        OnPropertyChanged(nameof(WorkspaceTabsNewTabTooltip));
        OnPropertyChanged(nameof(WorkspaceTabsCloseTabTooltip));
        OnPropertyChanged(nameof(WorkspaceTabsReopenClosedTabTooltip));
    }
}
