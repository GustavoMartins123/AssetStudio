#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

public sealed record SupportedCultureInfo(
    string Name,
    string DisplayName,
    string NativeName);

public sealed class CultureChangedEventArgs : EventArgs
{
    public CultureChangedEventArgs(CultureInfo previousCulture, CultureInfo currentCulture)
    {
        PreviousCulture = previousCulture;
        CurrentCulture = currentCulture;
    }

    public CultureInfo PreviousCulture { get; }
    public CultureInfo CurrentCulture { get; }
}

public sealed class LocalizationService
{
    public const string DefaultCultureName = "en-US";
    public const string PortugueseBrazilCultureName = "pt-BR";

    private static readonly Lazy<LocalizationService> DefaultInstance =
        new(() => new LocalizationService(DefaultCultureName));

    private readonly object _syncRoot = new();
    private readonly Dictionary<string, Dictionary<string, string>> _dictionaries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SupportedCultureInfo> _supportedCultures = new();

    private CultureInfo _currentCulture;
    private volatile LookupSnapshot _snapshot;

    public LocalizationService(string? initialCultureName = null)
    {
        RegisterBuiltInDictionaries();
        _currentCulture = ResolveCultureInfo(initialCultureName);
        _snapshot = BuildSnapshotUnsafe(_currentCulture);
    }

    public static LocalizationService Default => DefaultInstance.Value;

    public event EventHandler<CultureChangedEventArgs>? CultureChanged;

    public CultureInfo CurrentCulture
    {
        get
        {
            lock (_syncRoot)
            {
                return _currentCulture;
            }
        }
    }

    public string CurrentCultureName => _snapshot.Culture.Name;

    public IReadOnlyList<SupportedCultureInfo> SupportedCultures
    {
        get
        {
            lock (_syncRoot)
            {
                return _supportedCultures.ToArray();
            }
        }
    }

    public bool SetCulture(string? cultureName)
    {
        var target = ResolveCultureInfo(cultureName);
        CultureInfo previous;

        lock (_syncRoot)
        {
            if (string.Equals(_currentCulture.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            previous = _currentCulture;
            _currentCulture = target;
            _snapshot = BuildSnapshotUnsafe(_currentCulture);
        }

        CultureChanged?.Invoke(this, new CultureChangedEventArgs(previous, target));
        return true;
    }

    public void RegisterCulture(
        string cultureName,
        string displayName,
        string nativeName,
        IReadOnlyDictionary<string, string> entries)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            throw new ArgumentException("Culture name must not be empty.", nameof(cultureName));
        }

        ArgumentNullException.ThrowIfNull(entries);

        var normalized = NormalizeCultureKey(cultureName);
        lock (_syncRoot)
        {
            var dict = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
            foreach (var kv in entries)
            {
                if (!string.IsNullOrEmpty(kv.Key))
                {
                    dict[kv.Key] = kv.Value ?? string.Empty;
                }
            }

            _dictionaries[normalized] = dict;
            var existingIdx = _supportedCultures.FindIndex(
                c => string.Equals(c.Name, normalized, StringComparison.OrdinalIgnoreCase));
            var info = new SupportedCultureInfo(normalized, displayName, nativeName);
            if (existingIdx >= 0)
            {
                _supportedCultures[existingIdx] = info;
            }
            else
            {
                _supportedCultures.Add(info);
            }

            _snapshot = BuildSnapshotUnsafe(_currentCulture);
        }
    }

    public void RegisterOverride(string cultureName, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(cultureName) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var normalized = NormalizeCultureKey(cultureName);
        lock (_syncRoot)
        {
            if (!_dictionaries.TryGetValue(normalized, out var dict))
            {
                dict = new Dictionary<string, string>(StringComparer.Ordinal);
                _dictionaries[normalized] = dict;
            }

            dict[key] = value ?? string.Empty;
            _snapshot = BuildSnapshotUnsafe(_currentCulture);
        }
    }

    public IReadOnlyCollection<string> GetRegisteredKeys(string cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return Array.Empty<string>();
        }

        var normalized = NormalizeCultureKey(cultureName);
        lock (_syncRoot)
        {
            return _dictionaries.TryGetValue(normalized, out var dict)
                ? dict.Keys.ToArray()
                : Array.Empty<string>();
        }
    }

    public string GetString(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        var snapshot = _snapshot;
        return snapshot.ResolvedStrings.TryGetValue(key, out var value)
            ? value
            : key;
    }

    public string GetString(string key, string cultureName)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        var target = ResolveCultureInfo(cultureName);
        lock (_syncRoot)
        {
            return ResolveKeyUnsafe(target, key);
        }
    }

    public string FormatString(string key, params object[] args)
    {
        var template = GetString(key);
        if (args == null || args.Length == 0)
        {
            return template;
        }

        try
        {
            return string.Format(_snapshot.Culture, template, args);
        }
        catch (FormatException ex)
        {
            Logger.Warning($"Localization format failed for key '{key}' ({_snapshot.Culture.Name}): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return template;
        }
    }

    public string FormatPlural(string singularKey, string pluralKey, long count, params object[] extraArgs)
    {
        var selectedKey = Math.Abs(count) == 1 ? singularKey : pluralKey;
        var template = GetString(selectedKey);
        var formattedCount = count.ToString("N0", _snapshot.Culture);

        object[] allArgs;
        if (extraArgs == null || extraArgs.Length == 0)
        {
            allArgs = new object[] { formattedCount };
        }
        else
        {
            allArgs = new object[extraArgs.Length + 1];
            allArgs[0] = formattedCount;
            Array.Copy(extraArgs, 0, allArgs, 1, extraArgs.Length);
        }

        try
        {
            return string.Format(_snapshot.Culture, template, allArgs);
        }
        catch (FormatException ex)
        {
            Logger.Warning($"Localization plural format failed for key '{selectedKey}' ({_snapshot.Culture.Name}): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            return template;
        }
    }

    public string FormatNumber(long value)
    {
        return value.ToString("N0", _snapshot.Culture);
    }

    public string FormatNumber(double value, string format = "N2")
    {
        return value.ToString(string.IsNullOrEmpty(format) ? "N2" : format, _snapshot.Culture);
    }

    public string FormatDateTime(DateTime value, string format = "g")
    {
        var local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        return local.ToString(string.IsNullOrEmpty(format) ? "g" : format, _snapshot.Culture);
    }

    public string FormatByteSize(long bytes)
    {
        var culture = _snapshot.Culture;
        var negative = bytes < 0;
        double value = negative ? Math.Abs((double)bytes) : bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        var unitIndex = 0;

        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        var prefix = negative ? "-" : string.Empty;
        if (unitIndex == 0)
        {
            return string.Format(culture, "{0}{1:N0} {2}", prefix, value, units[unitIndex]);
        }

        return string.Format(culture, "{0}{1:N2} {2}", prefix, value, units[unitIndex]);
    }

    private string ResolveKeyUnsafe(CultureInfo culture, string key)
    {
        if (_dictionaries.TryGetValue(culture.Name, out var exactDict)
            && exactDict.TryGetValue(key, out var exactValue))
        {
            return exactValue;
        }

        var parent = culture.Parent;
        while (parent != null && !string.IsNullOrEmpty(parent.Name) && !Equals(parent, CultureInfo.InvariantCulture))
        {
            if (_dictionaries.TryGetValue(parent.Name, out var parentDict)
                && parentDict.TryGetValue(key, out var parentValue))
            {
                return parentValue;
            }

            if (Equals(parent.Parent, parent))
            {
                break;
            }

            parent = parent.Parent;
        }

        if (_dictionaries.TryGetValue(DefaultCultureName, out var fallbackDict)
            && fallbackDict.TryGetValue(key, out var fallbackValue))
        {
            return fallbackValue;
        }

        return key;
    }

    private LookupSnapshot BuildSnapshotUnsafe(CultureInfo culture)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);

        // Layer 1: default fallback (en-US)
        if (_dictionaries.TryGetValue(DefaultCultureName, out var defaultDict))
        {
            foreach (var kv in defaultDict)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        // Layer 2: parent chain (outermost neutral parent to nearest parent)
        var parents = new Stack<CultureInfo>();
        var parent = culture.Parent;
        while (parent != null && !string.IsNullOrEmpty(parent.Name) && !Equals(parent, CultureInfo.InvariantCulture))
        {
            parents.Push(parent);
            if (Equals(parent.Parent, parent))
            {
                break;
            }

            parent = parent.Parent;
        }

        while (parents.Count > 0)
        {
            var p = parents.Pop();
            if (_dictionaries.TryGetValue(p.Name, out var parentDict))
            {
                foreach (var kv in parentDict)
                {
                    merged[kv.Key] = kv.Value;
                }
            }
        }

        // Layer 3: exact culture
        if (_dictionaries.TryGetValue(culture.Name, out var exactDict))
        {
            foreach (var kv in exactDict)
            {
                merged[kv.Key] = kv.Value;
            }
        }

        return new LookupSnapshot(culture, merged);
    }

    private static CultureInfo ResolveCultureInfo(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return CultureInfo.GetCultureInfo(DefaultCultureName);
        }

        var normalized = NormalizeCultureKey(cultureName);
        try
        {
            var info = CultureInfo.GetCultureInfo(normalized);
            return string.IsNullOrEmpty(info.Name)
                ? CultureInfo.GetCultureInfo(DefaultCultureName)
                : info;
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo(DefaultCultureName);
        }
    }

    private static string NormalizeCultureKey(string cultureName)
    {
        return cultureName.Trim().Replace('_', '-');
    }

    private void RegisterBuiltInDictionaries()
    {
        var enUs = CreateEnglishStrings();
        var ptBr = CreatePortugueseBrazilStrings();

        _dictionaries[DefaultCultureName] = enUs;
        _dictionaries["en"] = new Dictionary<string, string>(enUs, StringComparer.Ordinal);
        _dictionaries[PortugueseBrazilCultureName] = ptBr;
        _dictionaries["pt"] = new Dictionary<string, string>(ptBr, StringComparer.Ordinal);

        _supportedCultures.Add(new SupportedCultureInfo(DefaultCultureName, "English (US)", "English (United States)"));
        _supportedCultures.Add(new SupportedCultureInfo(PortugueseBrazilCultureName, "Português (Brasil)", "Português (Brasil)"));
    }

    private static Dictionary<string, string> CreateEnglishStrings()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Top-level menus
            ["Menu.File"] = "_File",
            ["Menu.Options"] = "_Options",
            ["Menu.Model"] = "_Model",
            ["Menu.Export"] = "_Export",
            ["Menu.FilterType"] = "Filter _Type",
            ["Menu.Analysis"] = "_Analysis",
            ["Menu.Modding"] = "_Modding",
            ["Menu.Debug"] = "_Debug",
            ["Menu.Help"] = "_Help",
            ["Menu.Indexing"] = "_Indexing",
            ["Menu.Workspace"] = "_Workspace",
            ["Menu.Language"] = "Language",
            ["Menu.Theme"] = "Theme",
            ["Menu.TaskCenter"] = "Task Center",

            // Language options
            ["Language.EnUs"] = "English (US)",
            ["Language.PtBr"] = "Português (Brasil)",
            ["Language.SwitchedStatus"] = "Language switched to {0}.",

            // Common actions
            ["Action.Projects"] = "Projects",
            ["Action.ProjectsTooltip"] = "Close current project and return to Projects ({0})",
            ["Action.CommandPalette"] = "Quick Search & Command Palette...",
            ["Action.GlobalSearch"] = "Global Project Search...",
            ["Action.Cancel"] = "Cancel",
            ["Action.CancelAll"] = "Cancel All",
            ["Action.ClearCompleted"] = "Clear History",
            ["Action.CopyDiagnostics"] = "Copy Diagnostics",
            ["ShaderCode.Open"] = "Shader code",
            ["ShaderCode.Report"] = "Execution report (JSON)",
            ["ShaderCode.ResourceMap"] = "Resource bindings (JSON)",
            ["ShaderCode.Pin"] = "Pin text",
            ["ShaderCode.Clear"] = "Clear comparison",
            ["ShaderCode.Test"] = "Test variant",
            ["ShaderCode.Compare"] = "Compare routes",
            ["ShaderCode.Reset"] = "Use session settings",
            ["ShaderCode.CopyReport"] = "Copy report",
            ["ShaderCode.Testing"] = "Testing the selected pipeline…",
            ["ShaderCode.Changed"] = "Graphics settings changed. Test this variant again.",
            ["ShaderCode.Specializations"] = "Specializations (UInt32) · 0=4, 1=8",
            ["ShaderCode.InvalidSpecialization"] = "Enter unique UInt32 pairs, such as 0=4, 1=8. Previous values remain active.",
            ["ShaderCode.Apply"] = "Apply",
            ["ShaderCode.PipelineReady"] = "Pipeline created · no draw or dispatch",
            ["ShaderCode.Dispatch"] = "Run kernel",
            ["ShaderCode.Dispatching"] = "Running the selected kernel…",
            ["ShaderCode.Groups"] = "Groups X",
            ["ShaderCode.Words"] = "UInt32 buffer · 0, 1, 7, 15",
            ["ShaderCode.Gles"] = "Test triangle",
            ["ShaderCode.GlesProfile"] = "Offscreen OpenGL ES profile",
            ["ShaderCode.GlesAttachment"] = "Color attachment",
            ["ShaderCode.Previous"] = "Compatibility",
            ["ShaderCode.Required"] = "Translation required",
            ["ShaderCode.Session"] = "Session",
            ["ShaderCode.DifferentSize"] = "The frames have different dimensions. Pixel comparison is unavailable.",
            ["ShaderCode.PixelDifference"] = "{0:N0} of {1:N0} pixels differ. Maximum RGBA channel difference is {2}/255.",
            ["ShaderCode.Copy"] = "Copy",
            ["ShaderCode.Save"] = "Save…",
            ["ShaderCode.Close"] = "Close",
            ["ShaderCode.Original"] = "Stored source",
            ["ShaderCode.Disassembly"] = "Disassembly",
            ["ShaderCode.Reflection"] = "Reflection (JSON)",
            ["ShaderCode.Diagnostics"] = "Diagnostics",
            ["ShaderCode.Generated"] = "Generated by AssetStudio · No compilation or execution",
            ["ShaderCode.Preparing"] = "Reading shader…",
            ["ShaderCode.Unavailable"] = "No compiled variant in this build for the selected pass.",
            ["ShaderCode.Resource"] = "Find a resource",
            ["ShaderCode.Entry"] = "Entry point",
            ["ShaderCode.NoKernel"] = "No kernel selected.",
            ["ShaderCode.NoMatch"] = "The preview variant is missing or ambiguous. Select a pass and variant.",
            ["ShaderCode.Saved"] = "Saved",
            ["ShaderCode.Copied"] = "Copied",
            ["ShaderCode.Selection"] = "Select a shader, a material or an object with a resolved material slot.",
            ["ShaderCode.Stage"] = "Stage",
            ["ShaderCode.Pass"] = "Platform and pass",
            ["ShaderCode.Variant"] = "Variant",
            ["Action.Close"] = "Close",
            ["Action.Dismiss"] = "Dismiss",
            ["Action.RestoreWorkspace"] = "Restore Workspace",
            ["Action.DiscardDrafts"] = "Discard Drafts",
            ["Action.ResetLayout"] = "Reset Layout",
            ["Action.ShowLeftPane"] = "Show Navigation Pane",
            ["Action.ToggleTaskCenter"] = "Toggle Task Center",
            ["Action.ResetShortcuts"] = "Reset Keyboard Shortcuts to Defaults",

            // Tabs
            ["Tab.SceneHierarchy"] = "Scene Hierarchy",
            ["Tab.AssetList"] = "Asset List",
            ["Tab.AssetClasses"] = "Asset Classes",
            ["Tab.Preview"] = "Preview",
            ["Tab.Dump"] = "Dump",
            ["Tab.References"] = "References",
            ["Tab.Script"] = "Script",

            // Workspace activity layouts
            ["Workspace.BarLabel"] = "Workspace:",
            ["Workspace.Inspection"] = "Inspection",
            ["Workspace.Inspection.Description"] = "Balanced navigation, asset preview, and metadata inspection",
            ["Workspace.Editing"] = "Editing",
            ["Workspace.Editing.Description"] = "Focused asset list with wider structured inspector and editing workspace",
            ["Workspace.Comparison"] = "Comparison",
            ["Workspace.Comparison.Description"] = "Search, filtering, references, and cross-build comparison focus",
            ["Workspace.Reconstruction"] = "Reconstruction",
            ["Workspace.Reconstruction.Description"] = "Scene hierarchy with assembly explorer and script reconstruction focus",
            ["Workspace.ResetCurrent"] = "Reset Current Activity Layout",
            ["Workspace.ResetStatus"] = "Reset '{0}' workspace layout to defaults.",
            ["Workspace.SwitchedStatus"] = "Switched workspace layout to {0}.",

            // Workspace tabs
            ["WorkspaceTabs.NewTab"] = "New Tab",
            ["WorkspaceTabs.DuplicateTab"] = "Duplicate Active Tab",
            ["WorkspaceTabs.OpenInNewTab"] = "Open in New Tab",
            ["WorkspaceTabs.CloseTab"] = "Close Tab",
            ["WorkspaceTabs.CloseOtherTabs"] = "Close Other Tabs",
            ["WorkspaceTabs.CloseTabsToRight"] = "Close Tabs to the Right",
            ["WorkspaceTabs.PinTab"] = "Pin Tab",
            ["WorkspaceTabs.UnpinTab"] = "Unpin Tab",
            ["WorkspaceTabs.TogglePinTab"] = "Pin / Unpin Active Tab",
            ["WorkspaceTabs.NextTab"] = "Next Tab",
            ["WorkspaceTabs.PreviousTab"] = "Previous Tab",
            ["WorkspaceTabs.ReopenClosedTab"] = "Reopen Closed Tab",
            ["WorkspaceTabs.PinnedBadge"] = "Pinned",
            ["WorkspaceTabs.NewTabTooltip"] = "Open a new workspace tab ({0})",
            ["WorkspaceTabs.CloseTabTooltip"] = "Close tab ({0})",
            ["WorkspaceTabs.ReopenClosedTabTooltip"] = "Reopen last closed tab ({0})",
            ["WorkspaceTabs.TabPinnedCannotClose"] = "Pinned tabs cannot be closed until unpinned.",
            ["WorkspaceTabs.OpenedStatus"] = "Opened workspace tab: {0}.",
            ["WorkspaceTabs.ClosedStatus"] = "Closed workspace tab: {0}.",
            ["WorkspaceTabs.ReopenedStatus"] = "Reopened workspace tab: {0}.",

            // Task Center
            ["TaskCenter.Title"] = "Task Center",
            ["TaskCenter.StatusBadge.Idle"] = "Tasks",
            ["TaskCenter.StatusBadge.Active.Singular"] = "Tasks: {0} active",
            ["TaskCenter.StatusBadge.Active.Plural"] = "Tasks: {0} active",
            ["TaskCenter.StatusBadge.Failed.Singular"] = "Tasks: {0} failed",
            ["TaskCenter.StatusBadge.Failed.Plural"] = "Tasks: {0} failed",
            ["TaskCenter.HeaderSummary"] = "{0} active • {1} queued • {2} completed • {3} failed",
            ["TaskCenter.Empty"] = "No active or recent background tasks.",
            ["TaskCenter.ToggleTooltip"] = "Show or hide the unified background Task Center ({0})",
            ["TaskCenter.CancelTask"] = "Cancel",
            ["TaskCenter.DiagnosticsCopied"] = "Copied Task Center diagnostics to clipboard.",
            ["TaskCenter.DiagnosticsUnavailable"] = "Clipboard is unavailable for Task Center diagnostics.",
            ["TaskCenter.HistoryCleared.Singular"] = "Cleared {0} completed task from history.",
            ["TaskCenter.HistoryCleared.Plural"] = "Cleared {0} completed tasks from history.",
            ["TaskCenter.State.Queued"] = "Queued",
            ["TaskCenter.State.Running"] = "Running",
            ["TaskCenter.State.Cancelling"] = "Cancelling",
            ["TaskCenter.State.Completed"] = "Completed",
            ["TaskCenter.State.Cancelled"] = "Cancelled",
            ["TaskCenter.State.Failed"] = "Failed",
            ["TaskCenter.Category.Loading"] = "Loading",
            ["TaskCenter.Category.Indexing"] = "Indexing",
            ["TaskCenter.Category.Preview"] = "Preview",
            ["TaskCenter.Category.Export"] = "Export",
            ["TaskCenter.Category.Patching"] = "Patching",
            ["TaskCenter.Category.Reconstruction"] = "Reconstruction",
            ["TaskCenter.Category.Analysis"] = "Analysis",
            ["TaskCenter.Category.General"] = "General",

            // Session Recovery
            ["Recovery.BannerTitle"] = "Previous session ended unexpectedly",
            ["Recovery.BannerSummary"] = "Last session: {0} • Workspace: {1} • Tab: {2}",
            ["Recovery.BannerSummaryWithAsset"] = "Last session: {0} • Workspace: {1} • Tab: {2} • Asset: {3}",
            ["Recovery.UnnamedProject"] = "Untitled Workspace",
            ["Recovery.UncommittedWarning"] = "Uncommitted edits from the previous session were NOT re-applied automatically to protect source integrity.",
            ["Recovery.UncommittedCount.Singular"] = "{0} uncommitted draft was left unsaved and was not applied.",
            ["Recovery.UncommittedCount.Plural"] = "{0} uncommitted drafts were left unsaved and were not applied.",
            ["Recovery.RestoredStatus"] = "Restored workspace session ({0}). Uncommitted edits were not re-applied.",
            ["Recovery.DismissedStatus"] = "Dismissed previous session recovery prompt.",
            ["Recovery.DraftsDiscardedStatus"] = "Cleared pending uncommitted draft metadata from recovery record.",

            ["Effects.Title"] = "Effects",
            ["Effects.PreviewAll"] = "Preview all",
            ["Effects.Summary"] = "Camera effects ({0:N0}) · Highlight components ({1:N0})",
            ["Effects.NoFeature"] = "This camera has no Highlight Plus renderer feature.",
            ["Effects.NoTargets"] = "No objects in this scene have an eligible highlight target.",
            ["Effects.NeedsShaders"] = "Previewing highlights requires original shaders.",
            ["Effects.PreviewHint"] = "Reconstructs highlights on visible objects with HighlightEffect, even when switched off. The list and exports keep the original settings.",
            ["Effects.Enabled"] = "Enabled",
            ["Effects.Disabled"] = "Disabled",
            ["Effects.Supported"] = "Enabled · Available",
            ["Effects.Partial"] = "Enabled · Partial preview",
            ["Effects.Unavailable"] = "Enabled · Preview unavailable",
            ["Effects.MissingResource"] = "Enabled · Missing resource",
            ["Effects.Unresolved"] = "Missing resource",
            ["Effects.Reconstruction"] = "The preview reconstructs highlights from scene components. It does not simulate gameplay events.",
            ["Effects.HighlightDisabled"] = "Highlight Plus is disabled in the original renderer.",
            ["Effects.HighlightOn"] = "Highlight on",
            ["Effects.HighlightOff"] = "Highlight off",
            ["Effects.Component"] = "HighlightEffect · {0} · {1} · Targets ({2:N0})",
            ["Effects.ObjectActive"] = "Active object",
            ["Effects.ObjectInactive"] = "Inactive object",
            ["Effects.Ignored"] = " · Ignored",

            // Status & Plurals
            ["Status.Ready"] = "Ready",
            ["Status.ItemCount.Singular"] = "{0} item",
            ["Status.ItemCount.Plural"] = "{0} items",
            ["Status.FileCount.Singular"] = "{0} file",
            ["Status.FileCount.Plural"] = "{0} files",
            ["Status.TaskCount.Singular"] = "{0} task",
            ["Status.TaskCount.Plural"] = "{0} tasks",

            // Shortcut categories
            ["Shortcuts.Category.Navigation"] = "Navigation",
            ["Shortcuts.Category.Workspace"] = "Workspace",
            ["Shortcuts.Category.Search"] = "Search",
            ["Shortcuts.Category.Editing"] = "Editing",
            ["Shortcuts.Category.Tasks"] = "Tasks",
            ["Shortcuts.Category.Preview"] = "Preview",
            ["Shortcuts.Category.General"] = "General",
            ["Shortcuts.ResetStatus"] = "Keyboard shortcuts reset to defaults.",

            // Accessibility landmark names
            ["A11y.MainMenu"] = "Main application menu bar",
            ["A11y.BackToProjects"] = "Return to Project Manager",
            ["A11y.WorkspaceBar"] = "Activity workspace switcher bar",
            ["A11y.RecoveryBanner"] = "Unexpected session recovery banner",
            ["A11y.LeftNavigationPane"] = "Navigation pane",
            ["A11y.LeftTabs"] = "Navigation view tabs",
            ["A11y.SceneSearch"] = "Search scene hierarchy",
            ["A11y.AssetSearch"] = "Filter asset list",
            ["A11y.ClassSearch"] = "Filter asset classes",
            ["A11y.RightWorkspacePane"] = "Main inspection and preview workspace",
            ["A11y.RightTabs"] = "Inspector and preview tabs",
            ["A11y.PreviewHost"] = "Asset preview viewport",
            ["A11y.TaskCenterPanel"] = "Background task center panel",
            ["A11y.TaskCenterToggle"] = "Toggle background task center",
            ["A11y.StatusBar"] = "Application status bar",
            ["A11y.WorkspaceTabStrip"] = "Workspace document tabs",
            ["A11y.NewWorkspaceTabButton"] = "Open new workspace tab",
            ["A11y.CloseWorkspaceTabButton"] = "Close workspace tab",

            // Diagnostic outcomes
            ["Diagnostic.Outcome.Succeeded"] = "Succeeded",
            ["Diagnostic.Outcome.Partial"] = "Completed with warnings",
            ["Diagnostic.Outcome.Canceled"] = "Canceled",
            ["Diagnostic.Outcome.Skipped"] = "Skipped",
            ["Diagnostic.Outcome.UnsupportedFormat"] = "Unsupported format",
            ["Diagnostic.Outcome.MissingDependency"] = "Missing dependency",
            ["Diagnostic.Outcome.UnavailableResource"] = "Unavailable resource",
            ["Diagnostic.Outcome.InvalidData"] = "Invalid data",
            ["Diagnostic.Outcome.ProcessingFailed"] = "Processing failed",
            ["Diagnostic.Outcome.DeviceFailed"] = "Device failed",
            ["Diagnostic.Outcome.IoFailed"] = "I/O failed",
            ["Diagnostic.Outcome.RecoveryFailed"] = "Recovery failed",

            // Diagnostic reasons
            ["Diagnostic.Reason.DependencyMissing"] = "A required dependency or companion file is missing.",
            ["Diagnostic.Reason.ResourceUnavailable"] = "The requested file or resource is unavailable.",
            ["Diagnostic.Reason.PermissionDenied"] = "Access permission was denied.",
            ["Diagnostic.Reason.DeviceFailed"] = "The hardware device failed to initialize or execute.",
            ["Diagnostic.Reason.DeviceLost"] = "The hardware device was lost or disconnected.",
            ["Diagnostic.Reason.RecoveryFailed"] = "Automatic recovery did not succeed.",
            ["Diagnostic.Reason.MemoryPressure"] = "Available memory was insufficient to complete the operation.",
            ["Diagnostic.Reason.TimedOut"] = "The operation timed out.",
            ["Diagnostic.Reason.InvalidData"] = "The input data is invalid or corrupted.",
            ["Diagnostic.Reason.Skipped"] = "The item was skipped.",

            // Performance diagnostics
            ["Menu.PerformanceDiagnostics"] = "Performance Diagnostics...",
            ["Action.PerformanceDiagnostics"] = "Performance",
            ["Action.PerformanceDiagnosticsTooltip"] = "Open live performance and resource diagnostics",
            ["PerfDiag.Title"] = "Performance Diagnostics",
            ["PerfDiag.Subtitle"] = "Local-only resource, cache, queue, and timing observability",
            ["PerfDiag.PrivacyNotice"] = "Privacy: All metrics stay local on this machine. No external telemetry is sent. Local paths, filenames, project names, and asset contents are excluded from exported reports.",
            ["PerfDiag.DetailedToggle"] = "Detailed Collection",
            ["PerfDiag.DetailedActiveBadge"] = "Active",
            ["PerfDiag.DetailedInactiveBadge"] = "Inactive (low overhead)",
            ["PerfDiag.Refresh"] = "Refresh",
            ["PerfDiag.ResetCounters"] = "Reset Counters",
            ["PerfDiag.CopySummary"] = "Copy Summary",
            ["PerfDiag.ExportReport"] = "Export Report (.json)...",
            ["PerfDiag.Close"] = "Close",
            ["PerfDiag.ReadyStatus"] = "Ready to open Performance Diagnostics.",
            ["PerfDiag.StatusRefreshed"] = "Snapshot updated at {0}.",
            ["PerfDiag.StatusDetailedEnabled"] = "Detailed collection enabled while this window is open.",
            ["PerfDiag.StatusDetailedDisabled"] = "Detailed collection paused. Background overhead returned to zero.",
            ["PerfDiag.StatusReset"] = "Detailed counters reset.",
            ["PerfDiag.StatusCopied"] = "Performance summary copied to clipboard.",
            ["PerfDiag.StatusCopyUnavailable"] = "Clipboard is unavailable.",
            ["PerfDiag.StatusExported"] = "Exported performance report to '{0}'.",
            ["PerfDiag.StatusExportFailed"] = "Failed to export performance report: {0}",
            ["PerfDiag.SaveDialogTitle"] = "Export Performance Report",
            ["PerfDiag.SaveFilterJson"] = "JSON performance report (.json)",
            ["PerfDiag.TabOverview"] = "Memory & Pressure",
            ["PerfDiag.TabObjectsResources"] = "Objects & Resources",
            ["PerfDiag.TabIoHandles"] = "I/O & Handles",
            ["PerfDiag.TabQueuesOps"] = "Queues & Operations",
            ["PerfDiag.TabCaches"] = "Caches",
            ["PerfDiag.TabTimings"] = "Timings & Frames",
            ["PerfDiag.SectionRam"] = "RAM & Memory Cleanup",
            ["PerfDiag.SectionVram"] = "Graphics Memory (VRAM)",
            ["PerfDiag.SectionPressure"] = "Memory Pressure",
            ["PerfDiag.SectionBudgets"] = "Budgets by Category",
            ["PerfDiag.SectionObjects"] = "Objects",
            ["PerfDiag.SectionResident"] = "Resident Resources",
            ["PerfDiag.SectionResidentBreakdown"] = "Resident Breakdown by Category",
            ["PerfDiag.SectionHandles"] = "File Handles",
            ["PerfDiag.SectionIo"] = "I/O Activity",
            ["PerfDiag.SectionQueues"] = "Processing Queues",
            ["PerfDiag.SectionWorkloadLanes"] = "Workload Lanes",
            ["PerfDiag.SectionActiveOps"] = "Operations in Progress",
            ["PerfDiag.SectionCaches"] = "Cache Hit & Miss Summary",
            ["PerfDiag.SectionLoadTimes"] = "Loading Times",
            ["PerfDiag.SectionExportTimes"] = "Export Times",
            ["PerfDiag.SectionFrameTimes"] = "Frame Times",
            ["PerfDiag.ColCategory"] = "Category",
            ["PerfDiag.ColLeases"] = "Leases",
            ["PerfDiag.ColReserved"] = "Reserved",
            ["PerfDiag.ColRetained"] = "Retained",
            ["PerfDiag.ColPeak"] = "Peak",
            ["PerfDiag.ColWaits"] = "Waits",
            ["PerfDiag.ColDenied"] = "Denied",
            ["PerfDiag.ColResident"] = "Resident",
            ["PerfDiag.ColPersisted"] = "Persisted",
            ["PerfDiag.ColLane"] = "Lane",
            ["PerfDiag.ColActive"] = "Active",
            ["PerfDiag.ColInteractive"] = "Int.",
            ["PerfDiag.ColNormal"] = "Norm.",
            ["PerfDiag.ColBackground"] = "Bg.",
            ["PerfDiag.ColLatency"] = "Latency",
            ["PerfDiag.ColAcquired"] = "Acquired",
            ["PerfDiag.ColCanceled"] = "Canceled",
            ["PerfDiag.ColHits"] = "Hits",
            ["PerfDiag.ColMisses"] = "Misses",
            ["PerfDiag.ColRatio"] = "Ratio",
            ["PerfDiag.ColEvictions"] = "Evictions",
            ["PerfDiag.ColReclaimed"] = "Reclaimed",
            ["PerfDiag.ColStage"] = "Stage",
            ["PerfDiag.ColCount"] = "Count",
            ["PerfDiag.ColMean"] = "Mean",
            ["PerfDiag.ColP50"] = "P50",
            ["PerfDiag.ColP95"] = "P95",
            ["PerfDiag.ColP99"] = "P99",
            ["PerfDiag.ColMax"] = "Max",
            ["PerfDiag.ColLast"] = "Last",
            ["PerfDiag.SummaryObjects"] = "Materialized: {0} • Indexed: {1}",
            ["PerfDiag.SummaryResident"] = "{0} resident",
            ["PerfDiag.SummaryHandles"] = "Pool: {0} / {1} • System: {2}",
            ["PerfDiag.SummaryIo"] = "Reads: {0} • Writes: {1}",
            ["PerfDiag.SummaryQueues"] = "Workers: {0}",
            ["PerfDiag.SummaryCaches"] = "{0}% ({1} hits / {2} misses)",
            ["PerfDiag.SummaryShaderCache"] = "Memory hits: {0} • Disk hits: {1} • Disk misses: {2} • Invalidations: {3}",
            ["PerfDiag.SummaryFrameTimes"] = "{0} • Mean {1} • P95 {2}",
            ["PerfDiag.RowWorkingSet"] = "Working Set",
            ["PerfDiag.RowPrivateMemory"] = "Private Memory",
            ["PerfDiag.RowManagedHeap"] = "Managed Heap",
            ["PerfDiag.RowAvailablePhysical"] = "Available Physical Memory",
            ["PerfDiag.RowTotalPhysical"] = "Total Physical Memory",
            ["PerfDiag.RowGcCollections"] = "Memory Cleanup Cycles (0 / 1 / 2)",
            ["PerfDiag.RowGcPauseTime"] = "Memory Cleanup Pause Time",
            ["PerfDiag.RowGraphicsEngine"] = "Graphics Engine",
            ["PerfDiag.RowUsedMemory"] = "Used Memory",
            ["PerfDiag.RowAvailableBudget"] = "Available Budget",
            ["PerfDiag.RowSharedHostMemory"] = "Shared Host Memory",
            ["PerfDiag.RowUnifiedOverlapAvoided"] = "Unified Memory Overlap Avoided",
            ["PerfDiag.RowActiveGpuDevices"] = "Active GPU Devices",
            ["PerfDiag.RowFragmentation"] = "Fragmentation",
            ["PerfDiag.RowPressureLevel"] = "Pressure Level",
            ["PerfDiag.RowSystemMemoryLoad"] = "System Memory Load",
            ["PerfDiag.RowBudgetUtilization"] = "Budget Utilization Ratio",
            ["PerfDiag.RowLastRecoveryReclaimed"] = "Last Recovery Reclaimed",
            ["PerfDiag.RowActiveActions"] = "Active Actions",
            ["PerfDiag.RowMaterializedObjects"] = "Materialized Objects",
            ["PerfDiag.RowCachedObjects"] = "Cached Objects",
            ["PerfDiag.RowObjectDecodes"] = "Object Decodes",
            ["PerfDiag.RowCoalescedLoads"] = "Coalesced Loads",
            ["PerfDiag.RowIndexedObjects"] = "Indexed Objects",
            ["PerfDiag.RowIndexedOrigins"] = "Indexed Origins",
            ["PerfDiag.RowInternedStrings"] = "Shared Strings",
            ["PerfDiag.RowSemanticLinks"] = "Semantic Links",
            ["PerfDiag.RowTotalResident"] = "Total Resident Memory",
            ["PerfDiag.RowTotalPersisted"] = "Total Persisted Disk Cache",
            ["PerfDiag.RowTrackedResources"] = "Tracked Resources",
            ["PerfDiag.RowPinnedResources"] = "Pinned Resources",
            ["PerfDiag.RowBlockStreamCache"] = "Compressed Block Cache",
            ["PerfDiag.RowGpuResidentCount"] = "GPU Resident Count",
            ["PerfDiag.RowGpuResidentMemory"] = "GPU Resident Memory",
            ["PerfDiag.RowPooledOpenHandles"] = "Pooled Open Handles",
            ["PerfDiag.RowRegisteredPoolEntries"] = "Registered Pool Entries",
            ["PerfDiag.RowPoolEvictions"] = "Pool Evictions",
            ["PerfDiag.RowPoolReopens"] = "Pool Reopens",
            ["PerfDiag.RowIndexConnectionsOpened"] = "Index Connections Opened",
            ["PerfDiag.RowIndexConnectionReuses"] = "Index Connection Reuses",
            ["PerfDiag.RowSystemOpenHandles"] = "System Open Handles",
            ["PerfDiag.RowReadOps"] = "Read Operations",
            ["PerfDiag.RowBytesRead"] = "Bytes Read",
            ["PerfDiag.RowWriteOps"] = "Write Operations",
            ["PerfDiag.RowBytesWritten"] = "Bytes Written",
            ["PerfDiag.RowSeekOps"] = "Seek Operations",
            ["PerfDiag.RowDecompressedBlocks"] = "Decompressed Blocks",
            ["PerfDiag.RowDecompressedBytes"] = "Decompressed Bytes",
            ["PerfDiag.RowDirectCopyReads"] = "Direct Copy Reads",
            ["PerfDiag.RowActiveWorkers"] = "Active Workers",
            ["PerfDiag.RowPendingIndexWrites"] = "Pending Index Writes",
            ["PerfDiag.RowPendingPreviewWrites"] = "Pending Preview Writes",
            ["PerfDiag.RowPendingPreviewBytes"] = "Pending Preview Queue Bytes",
            ["PerfDiag.RowPendingThumbnailWrites"] = "Pending Thumbnail Writes",
            ["PerfDiag.RowExportInFlightBytes"] = "Export In-Flight Bytes",
            ["PerfDiag.RowExportPeakInFlightBytes"] = "Export Peak In-Flight Bytes",
            ["PerfDiag.RowExportQueueWaits"] = "Export Queue Waits",
            ["PerfDiag.StageTotalFrame"] = "Total Frame",
            ["PerfDiag.StagePreparation"] = "Preparation",
            ["PerfDiag.StageDraw"] = "Draw",
            ["PerfDiag.StagePostProcessing"] = "Post-Processing",
            ["PerfDiag.StageFinalOutput"] = "Final Output",
            ["PerfDiag.StageGpuFrame"] = "GPU Frame",
            ["PerfDiag.Unavailable"] = "Unavailable",
            ["PerfDiag.InactiveHint"] = "Enable Detailed Collection to record this metric.",
            ["PerfDiag.NoEntries"] = "No entries recorded.",
            ["PerfDiag.CommandPaletteTitle"] = "Performance Diagnostics",
            ["PerfDiag.CommandPaletteDescription"] = "Open live resource, cache, queue, and timing diagnostics (disabled by default)"
        };
    }

    private static Dictionary<string, string> CreatePortugueseBrazilStrings()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Top-level menus
            ["Menu.File"] = "_Arquivo",
            ["Menu.Options"] = "_Opções",
            ["Menu.Model"] = "_Modelo",
            ["Menu.Export"] = "_Exportar",
            ["Menu.FilterType"] = "Filtrar _Tipo",
            ["Menu.Analysis"] = "_Análise",
            ["Menu.Modding"] = "_Modding",
            ["Menu.Debug"] = "_Depuração",
            ["Menu.Help"] = "A_juda",
            ["Menu.Indexing"] = "_Indexação",
            ["Menu.Workspace"] = "Área de _Trabalho",
            ["Menu.Language"] = "Idioma",
            ["Menu.Theme"] = "Tema",
            ["Menu.TaskCenter"] = "Central de Tarefas",

            // Language options
            ["Language.EnUs"] = "English (US)",
            ["Language.PtBr"] = "Português (Brasil)",
            ["Language.SwitchedStatus"] = "Idioma alterado para {0}.",

            // Common actions
            ["Action.Projects"] = "Projetos",
            ["Action.ProjectsTooltip"] = "Fechar projeto atual e voltar aos Projetos ({0})",
            ["Action.CommandPalette"] = "Busca Rápida e Paleta de Comandos...",
            ["Action.GlobalSearch"] = "Busca Global no Projeto...",
            ["Action.Cancel"] = "Cancelar",
            ["Action.CancelAll"] = "Cancelar Todas",
            ["Action.ClearCompleted"] = "Limpar Histórico",
            ["Action.CopyDiagnostics"] = "Copiar Diagnóstico",
            ["ShaderCode.Open"] = "Código do shader",
            ["ShaderCode.Report"] = "Relatório de execução (JSON)",
            ["ShaderCode.ResourceMap"] = "Vínculos dos recursos (JSON)",
            ["ShaderCode.Pin"] = "Fixar texto",
            ["ShaderCode.Clear"] = "Limpar comparação",
            ["ShaderCode.Test"] = "Testar variante",
            ["ShaderCode.Compare"] = "Comparar rotas",
            ["ShaderCode.Reset"] = "Usar ajustes da sessão",
            ["ShaderCode.CopyReport"] = "Copiar relatório",
            ["ShaderCode.Testing"] = "Testando o programa selecionado…",
            ["ShaderCode.Changed"] = "Os ajustes gráficos mudaram. Teste esta variante novamente.",
            ["ShaderCode.Specializations"] = "Especializações (UInt32) · 0=4, 1=8",
            ["ShaderCode.InvalidSpecialization"] = "Informe pares UInt32 sem repetir índices, como 0=4, 1=8. Os valores anteriores continuam ativos.",
            ["ShaderCode.Apply"] = "Aplicar",
            ["ShaderCode.PipelineReady"] = "Programa criado · sem desenho ou execução de kernel",
            ["ShaderCode.Dispatch"] = "Executar kernel",
            ["ShaderCode.Dispatching"] = "Executando o kernel selecionado…",
            ["ShaderCode.Groups"] = "Grupos em X",
            ["ShaderCode.Words"] = "Buffer UInt32 · 0, 1, 7, 15",
            ["ShaderCode.Gles"] = "Testar triângulo",
            ["ShaderCode.GlesProfile"] = "Perfil de teste OpenGL ES",
            ["ShaderCode.GlesAttachment"] = "Saída de cor",
            ["ShaderCode.Previous"] = "Compatibilidade",
            ["ShaderCode.Required"] = "Tradução obrigatória",
            ["ShaderCode.Session"] = "Sessão",
            ["ShaderCode.DifferentSize"] = "Os quadros têm tamanhos diferentes. A comparação por pixel está indisponível.",
            ["ShaderCode.PixelDifference"] = "Pixels diferentes em {0:N0} de {1:N0} posições. A maior diferença por canal RGBA foi {2}/255.",
            ["ShaderCode.Copy"] = "Copiar",
            ["ShaderCode.Save"] = "Salvar…",
            ["ShaderCode.Close"] = "Fechar",
            ["ShaderCode.Original"] = "Fonte armazenada",
            ["ShaderCode.Disassembly"] = "Desmontagem",
            ["ShaderCode.Reflection"] = "Reflexão (JSON)",
            ["ShaderCode.Diagnostics"] = "Diagnóstico",
            ["ShaderCode.Generated"] = "Gerado pelo AssetStudio · Sem compilação ou execução",
            ["ShaderCode.Preparing"] = "Lendo shader…",
            ["ShaderCode.Unavailable"] = "Não há variante compilada neste build para o passe selecionado.",
            ["ShaderCode.Resource"] = "Localizar recurso",
            ["ShaderCode.Entry"] = "Ponto de entrada",
            ["ShaderCode.NoKernel"] = "Nenhum kernel selecionado.",
            ["ShaderCode.NoMatch"] = "A variante do preview está ausente ou é ambígua. Selecione um passe e uma variante.",
            ["ShaderCode.Saved"] = "Salvo",
            ["ShaderCode.Copied"] = "Copiado",
            ["ShaderCode.Selection"] = "Selecione um shader, um material ou um objeto com material identificado.",
            ["ShaderCode.Stage"] = "Estágio",
            ["ShaderCode.Pass"] = "Plataforma e passe",
            ["ShaderCode.Variant"] = "Variante",
            ["Action.Close"] = "Fechar",
            ["Action.Dismiss"] = "Dispensar",
            ["Action.RestoreWorkspace"] = "Restaurar Sessão",
            ["Action.DiscardDrafts"] = "Descartar Rascunhos",
            ["Action.ResetLayout"] = "Redefinir Layout",
            ["Action.ShowLeftPane"] = "Mostrar Painel de Navegação",
            ["Action.ToggleTaskCenter"] = "Alternar Central de Tarefas",
            ["Action.ResetShortcuts"] = "Restaurar Atalhos de Teclado Padrão",

            // Tabs
            ["Tab.SceneHierarchy"] = "Hierarquia de Cena",
            ["Tab.AssetList"] = "Lista de Assets",
            ["Tab.AssetClasses"] = "Classes de Assets",
            ["Tab.Preview"] = "Visualização",
            ["Tab.Dump"] = "Dump",
            ["Tab.References"] = "Referências",
            ["Tab.Script"] = "Script",

            // Workspace activity layouts
            ["Workspace.BarLabel"] = "Espaço:",
            ["Workspace.Inspection"] = "Inspeção",
            ["Workspace.Inspection.Description"] = "Navegação equilibrada, visualização de assets e inspeção de metadados",
            ["Workspace.Editing"] = "Edição",
            ["Workspace.Editing.Description"] = "Lista de assets focada com painel ampliado de inspeção e edição estruturada",
            ["Workspace.Comparison"] = "Comparação",
            ["Workspace.Comparison.Description"] = "Foco em busca, filtros, referências e comparação entre versões",
            ["Workspace.Reconstruction"] = "Reconstrução",
            ["Workspace.Reconstruction.Description"] = "Hierarquia de cena com explorador de assemblies e reconstrução de scripts",
            ["Workspace.ResetCurrent"] = "Redefinir Layout da Atividade Atual",
            ["Workspace.ResetStatus"] = "Layout da atividade '{0}' redefinido para o padrão.",
            ["Workspace.SwitchedStatus"] = "Layout da área de trabalho alterado para {0}.",

            // Workspace tabs
            ["WorkspaceTabs.NewTab"] = "Nova Aba",
            ["WorkspaceTabs.DuplicateTab"] = "Duplicar Aba Atual",
            ["WorkspaceTabs.OpenInNewTab"] = "Abrir em Nova Aba",
            ["WorkspaceTabs.CloseTab"] = "Fechar Aba",
            ["WorkspaceTabs.CloseOtherTabs"] = "Fechar Outras Abas",
            ["WorkspaceTabs.CloseTabsToRight"] = "Fechar Abas à Direita",
            ["WorkspaceTabs.PinTab"] = "Fixar Aba",
            ["WorkspaceTabs.UnpinTab"] = "Desafixar Aba",
            ["WorkspaceTabs.TogglePinTab"] = "Fixar / Desafixar Aba Atual",
            ["WorkspaceTabs.NextTab"] = "Próxima Aba",
            ["WorkspaceTabs.PreviousTab"] = "Aba Anterior",
            ["WorkspaceTabs.ReopenClosedTab"] = "Reabrir Aba Fechada",
            ["WorkspaceTabs.PinnedBadge"] = "Fixada",
            ["WorkspaceTabs.NewTabTooltip"] = "Abrir uma nova aba na área de trabalho ({0})",
            ["WorkspaceTabs.CloseTabTooltip"] = "Fechar aba ({0})",
            ["WorkspaceTabs.ReopenClosedTabTooltip"] = "Reabrir última aba fechada ({0})",
            ["WorkspaceTabs.TabPinnedCannotClose"] = "Abas fixadas não podem ser fechadas até serem desafixadas.",
            ["WorkspaceTabs.OpenedStatus"] = "Aba da área de trabalho aberta: {0}.",
            ["WorkspaceTabs.ClosedStatus"] = "Aba da área de trabalho fechada: {0}.",
            ["WorkspaceTabs.ReopenedStatus"] = "Aba da área de trabalho reaberta: {0}.",

            // Task Center
            ["TaskCenter.Title"] = "Central de Tarefas",
            ["TaskCenter.StatusBadge.Idle"] = "Tarefas",
            ["TaskCenter.StatusBadge.Active.Singular"] = "Tarefas: {0} ativa",
            ["TaskCenter.StatusBadge.Active.Plural"] = "Tarefas: {0} ativas",
            ["TaskCenter.StatusBadge.Failed.Singular"] = "Tarefas: {0} com erro",
            ["TaskCenter.StatusBadge.Failed.Plural"] = "Tarefas: {0} com erros",
            ["TaskCenter.HeaderSummary"] = "{0} ativas • {1} na fila • {2} concluídas • {3} com erro",
            ["TaskCenter.Empty"] = "Nenhuma tarefa em segundo plano ativa ou recente.",
            ["TaskCenter.ToggleTooltip"] = "Mostrar ou ocultar a Central de Tarefas unificada ({0})",
            ["TaskCenter.CancelTask"] = "Cancelar",
            ["TaskCenter.DiagnosticsCopied"] = "Diagnóstico da Central de Tarefas copiado para a área de transferência.",
            ["TaskCenter.DiagnosticsUnavailable"] = "Área de transferência indisponível para o diagnóstico.",
            ["TaskCenter.HistoryCleared.Singular"] = "{0} tarefa concluída removida do histórico.",
            ["TaskCenter.HistoryCleared.Plural"] = "{0} tarefas concluídas removidas do histórico.",
            ["TaskCenter.State.Queued"] = "Na fila",
            ["TaskCenter.State.Running"] = "Em execução",
            ["TaskCenter.State.Cancelling"] = "Cancelando",
            ["TaskCenter.State.Completed"] = "Concluída",
            ["TaskCenter.State.Cancelled"] = "Cancelada",
            ["TaskCenter.State.Failed"] = "Falhou",
            ["TaskCenter.Category.Loading"] = "Carregamento",
            ["TaskCenter.Category.Indexing"] = "Indexação",
            ["TaskCenter.Category.Preview"] = "Visualização",
            ["TaskCenter.Category.Export"] = "Exportação",
            ["TaskCenter.Category.Patching"] = "Modificação",
            ["TaskCenter.Category.Reconstruction"] = "Reconstrução",
            ["TaskCenter.Category.Analysis"] = "Análise",
            ["TaskCenter.Category.General"] = "Geral",

            // Session Recovery
            ["Recovery.BannerTitle"] = "A sessão anterior foi encerrada inesperadamente",
            ["Recovery.BannerSummary"] = "Última sessão: {0} • Espaço: {1} • Aba: {2}",
            ["Recovery.BannerSummaryWithAsset"] = "Última sessão: {0} • Espaço: {1} • Aba: {2} • Asset: {3}",
            ["Recovery.UnnamedProject"] = "Área de Trabalho sem Título",
            ["Recovery.UncommittedWarning"] = "Edições não confirmadas da sessão anterior NÃO foram reaplicadas automaticamente para proteger a integridade dos arquivos originais.",
            ["Recovery.UncommittedCount.Singular"] = "{0} rascunho não salvo ficou pendente e não foi aplicado.",
            ["Recovery.UncommittedCount.Plural"] = "{0} rascunhos não salvos ficaram pendentes e não foram aplicados.",
            ["Recovery.RestoredStatus"] = "Sessão da área de trabalho restaurada ({0}). Edições não confirmadas não foram reaplicadas.",
            ["Recovery.DismissedStatus"] = "Aviso de recuperação da sessão anterior dispensado.",
            ["Recovery.DraftsDiscardedStatus"] = "Metadados de rascunhos não salvos removidos do registro de recuperação.",

            ["Effects.Title"] = "Efeitos",
            ["Effects.PreviewAll"] = "Visualizar todos",
            ["Effects.Summary"] = "Efeitos da câmera ({0:N0}) · Componentes de destaque ({1:N0})",
            ["Effects.NoFeature"] = "O renderizador desta câmera não tem o recurso Highlight Plus.",
            ["Effects.NoTargets"] = "Esta cena não tem objetos com alvos de destaque disponíveis.",
            ["Effects.NeedsShaders"] = "A prévia dos destaques requer os shaders originais.",
            ["Effects.PreviewHint"] = "Reconstrói os destaques dos objetos visíveis com HighlightEffect, mesmo quando desligados. A lista e a exportação mantêm as configurações originais.",
            ["Effects.Enabled"] = "Habilitado",
            ["Effects.Disabled"] = "Desabilitado",
            ["Effects.Supported"] = "Habilitado · Disponível",
            ["Effects.Partial"] = "Habilitado · Prévia parcial",
            ["Effects.Unavailable"] = "Habilitado · Prévia indisponível",
            ["Effects.MissingResource"] = "Habilitado · Recurso ausente",
            ["Effects.Unresolved"] = "Recurso ausente",
            ["Effects.Reconstruction"] = "A prévia reconstrói os destaques com os componentes da cena. Os eventos do jogo não são simulados.",
            ["Effects.HighlightDisabled"] = "O Highlight Plus está desabilitado no renderizador original.",
            ["Effects.HighlightOn"] = "Destaque ligado",
            ["Effects.HighlightOff"] = "Destaque desligado",
            ["Effects.Component"] = "HighlightEffect · {0} · {1} · Alvos ({2:N0})",
            ["Effects.ObjectActive"] = "Objeto ativo",
            ["Effects.ObjectInactive"] = "Objeto inativo",
            ["Effects.Ignored"] = " · Ignorado",

            // Status & Plurals
            ["Status.Ready"] = "Pronto",
            ["Status.ItemCount.Singular"] = "{0} item",
            ["Status.ItemCount.Plural"] = "{0} itens",
            ["Status.FileCount.Singular"] = "{0} arquivo",
            ["Status.FileCount.Plural"] = "{0} arquivos",
            ["Status.TaskCount.Singular"] = "{0} tarefa",
            ["Status.TaskCount.Plural"] = "{0} tarefas",

            // Shortcut categories
            ["Shortcuts.Category.Navigation"] = "Navegação",
            ["Shortcuts.Category.Workspace"] = "Área de Trabalho",
            ["Shortcuts.Category.Search"] = "Busca",
            ["Shortcuts.Category.Editing"] = "Edição",
            ["Shortcuts.Category.Tasks"] = "Tarefas",
            ["Shortcuts.Category.Preview"] = "Visualização",
            ["Shortcuts.Category.General"] = "Geral",
            ["Shortcuts.ResetStatus"] = "Atalhos de teclado restaurados para o padrão.",

            // Accessibility landmark names
            ["A11y.MainMenu"] = "Barra de menu principal do aplicativo",
            ["A11y.BackToProjects"] = "Voltar ao Gerenciador de Projetos",
            ["A11y.WorkspaceBar"] = "Barra de seleção de atividade da área de trabalho",
            ["A11y.RecoveryBanner"] = "Faixa de recuperação de sessão inesperada",
            ["A11y.LeftNavigationPane"] = "Painel de navegação",
            ["A11y.LeftTabs"] = "Abas de visualização da navegação",
            ["A11y.SceneSearch"] = "Pesquisar na hierarquia de cena",
            ["A11y.AssetSearch"] = "Filtrar lista de assets",
            ["A11y.ClassSearch"] = "Filtrar classes de assets",
            ["A11y.RightWorkspacePane"] = "Área principal de inspeção e visualização",
            ["A11y.RightTabs"] = "Abas de inspeção e visualização",
            ["A11y.PreviewHost"] = "Área de visualização de assets",
            ["A11y.TaskCenterPanel"] = "Painel da central de tarefas em segundo plano",
            ["A11y.TaskCenterToggle"] = "Alternar central de tarefas em segundo plano",
            ["A11y.StatusBar"] = "Barra de status do aplicativo",
            ["A11y.WorkspaceTabStrip"] = "Abas de documentos da área de trabalho",
            ["A11y.NewWorkspaceTabButton"] = "Abrir nova aba na área de trabalho",
            ["A11y.CloseWorkspaceTabButton"] = "Fechar aba da área de trabalho",

            // Diagnostic outcomes
            ["Diagnostic.Outcome.Succeeded"] = "Concluído",
            ["Diagnostic.Outcome.Partial"] = "Concluído com avisos",
            ["Diagnostic.Outcome.Canceled"] = "Cancelado",
            ["Diagnostic.Outcome.Skipped"] = "Ignorado",
            ["Diagnostic.Outcome.UnsupportedFormat"] = "Formato não suportado",
            ["Diagnostic.Outcome.MissingDependency"] = "Dependência ausente",
            ["Diagnostic.Outcome.UnavailableResource"] = "Recurso indisponível",
            ["Diagnostic.Outcome.InvalidData"] = "Dados inválidos",
            ["Diagnostic.Outcome.ProcessingFailed"] = "Falha no processamento",
            ["Diagnostic.Outcome.DeviceFailed"] = "Falha no dispositivo",
            ["Diagnostic.Outcome.IoFailed"] = "Falha de E/S",
            ["Diagnostic.Outcome.RecoveryFailed"] = "Falha na recuperação",

            // Diagnostic reasons
            ["Diagnostic.Reason.DependencyMissing"] = "Uma dependência ou arquivo complementar necessário está ausente.",
            ["Diagnostic.Reason.ResourceUnavailable"] = "O arquivo ou recurso solicitado está indisponível.",
            ["Diagnostic.Reason.PermissionDenied"] = "Permissão de acesso negada.",
            ["Diagnostic.Reason.DeviceFailed"] = "O dispositivo de hardware falhou ao inicializar ou executar.",
            ["Diagnostic.Reason.DeviceLost"] = "O dispositivo de hardware foi perdido ou desconectado.",
            ["Diagnostic.Reason.RecoveryFailed"] = "A recuperação automática não foi concluída.",
            ["Diagnostic.Reason.MemoryPressure"] = "A memória disponível foi insuficiente para concluir a operação.",
            ["Diagnostic.Reason.TimedOut"] = "A operação excedeu o tempo limite.",
            ["Diagnostic.Reason.InvalidData"] = "Os dados de entrada são inválidos ou estão corrompidos.",
            ["Diagnostic.Reason.Skipped"] = "O item foi ignorado.",

            // Diagnóstico de desempenho
            ["Menu.PerformanceDiagnostics"] = "Diagnóstico de Desempenho...",
            ["Action.PerformanceDiagnostics"] = "Desempenho",
            ["Action.PerformanceDiagnosticsTooltip"] = "Abrir diagnóstico de desempenho e recursos",
            ["PerfDiag.Title"] = "Diagnóstico de Desempenho",
            ["PerfDiag.Subtitle"] = "Monitoramento local de recursos, cache, filas e tempos",
            ["PerfDiag.PrivacyNotice"] = "Privacidade: Todas as métricas permanecem locais nesta máquina. Nenhuma telemetria externa é enviada. Caminhos locais, nomes de arquivos, nomes de projetos e conteúdos de assets são excluídos dos relatórios exportados.",
            ["PerfDiag.DetailedToggle"] = "Coleta Detalhada",
            ["PerfDiag.DetailedActiveBadge"] = "Ativa",
            ["PerfDiag.DetailedInactiveBadge"] = "Inativa (baixo custo)",
            ["PerfDiag.Refresh"] = "Atualizar",
            ["PerfDiag.ResetCounters"] = "Zerar Contadores",
            ["PerfDiag.CopySummary"] = "Copiar Resumo",
            ["PerfDiag.ExportReport"] = "Exportar Relatório (.json)...",
            ["PerfDiag.Close"] = "Fechar",
            ["PerfDiag.ReadyStatus"] = "Pronto para abrir o Diagnóstico de Desempenho.",
            ["PerfDiag.StatusRefreshed"] = "Leitura atualizada em {0}.",
            ["PerfDiag.StatusDetailedEnabled"] = "Coleta detalhada ativada enquanto esta janela estiver aberta.",
            ["PerfDiag.StatusDetailedDisabled"] = "Coleta detalhada pausada. Nenhum monitoramento contínuo está ativo.",
            ["PerfDiag.StatusReset"] = "Contadores detalhados zerados.",
            ["PerfDiag.StatusCopied"] = "Resumo de desempenho copiado para a área de transferência.",
            ["PerfDiag.StatusCopyUnavailable"] = "Área de transferência indisponível.",
            ["PerfDiag.StatusExported"] = "Relatório de desempenho exportado para '{0}'.",
            ["PerfDiag.StatusExportFailed"] = "Falha ao exportar relatório de desempenho: {0}",
            ["PerfDiag.SaveDialogTitle"] = "Exportar Relatório de Desempenho",
            ["PerfDiag.SaveFilterJson"] = "Relatório de desempenho JSON (.json)",
            ["PerfDiag.TabOverview"] = "Memória e Pressão",
            ["PerfDiag.TabObjectsResources"] = "Objetos e Recursos",
            ["PerfDiag.TabIoHandles"] = "E/S e Identificadores",
            ["PerfDiag.TabQueuesOps"] = "Filas e Operações",
            ["PerfDiag.TabCaches"] = "Caches",
            ["PerfDiag.TabTimings"] = "Tempos e Quadros",
            ["PerfDiag.SectionRam"] = "RAM e Limpeza de Memória",
            ["PerfDiag.SectionVram"] = "Memória de Vídeo (VRAM)",
            ["PerfDiag.SectionPressure"] = "Pressão de Memória",
            ["PerfDiag.SectionBudgets"] = "Orçamento por Categoria",
            ["PerfDiag.SectionObjects"] = "Objetos",
            ["PerfDiag.SectionResident"] = "Recursos Residentes",
            ["PerfDiag.SectionResidentBreakdown"] = "Detalhamento de Residentes por Categoria",
            ["PerfDiag.SectionHandles"] = "Arquivos Abertos",
            ["PerfDiag.SectionIo"] = "Atividade de E/S",
            ["PerfDiag.SectionQueues"] = "Filas de Processamento",
            ["PerfDiag.SectionWorkloadLanes"] = "Faixas de Execução",
            ["PerfDiag.SectionActiveOps"] = "Operações em Andamento",
            ["PerfDiag.SectionCaches"] = "Resumo de Acertos e Erros de Cache",
            ["PerfDiag.SectionLoadTimes"] = "Tempos de Carregamento",
            ["PerfDiag.SectionExportTimes"] = "Tempos de Exportação",
            ["PerfDiag.SectionFrameTimes"] = "Tempos de Quadro",
            ["PerfDiag.ColCategory"] = "Categoria",
            ["PerfDiag.ColLeases"] = "Reservas Ativas",
            ["PerfDiag.ColReserved"] = "Reservado",
            ["PerfDiag.ColRetained"] = "Retido",
            ["PerfDiag.ColPeak"] = "Pico",
            ["PerfDiag.ColWaits"] = "Esperas",
            ["PerfDiag.ColDenied"] = "Negadas",
            ["PerfDiag.ColResident"] = "Residente",
            ["PerfDiag.ColPersisted"] = "Persistido",
            ["PerfDiag.ColLane"] = "Faixa",
            ["PerfDiag.ColActive"] = "Ativas",
            ["PerfDiag.ColInteractive"] = "Int.",
            ["PerfDiag.ColNormal"] = "Norm.",
            ["PerfDiag.ColBackground"] = "2º Plano",
            ["PerfDiag.ColLatency"] = "Latência",
            ["PerfDiag.ColAcquired"] = "Adquiridas",
            ["PerfDiag.ColCanceled"] = "Canceladas",
            ["PerfDiag.ColHits"] = "Acertos",
            ["PerfDiag.ColMisses"] = "Erros",
            ["PerfDiag.ColRatio"] = "Taxa",
            ["PerfDiag.ColEvictions"] = "Descartes",
            ["PerfDiag.ColReclaimed"] = "Liberado",
            ["PerfDiag.ColStage"] = "Etapa",
            ["PerfDiag.ColCount"] = "Qtd.",
            ["PerfDiag.ColMean"] = "Média",
            ["PerfDiag.ColP50"] = "P50",
            ["PerfDiag.ColP95"] = "P95",
            ["PerfDiag.ColP99"] = "P99",
            ["PerfDiag.ColMax"] = "Máx.",
            ["PerfDiag.ColLast"] = "Último",
            ["PerfDiag.SummaryObjects"] = "Materializados: {0} • Indexados: {1}",
            ["PerfDiag.SummaryResident"] = "{0} residentes",
            ["PerfDiag.SummaryHandles"] = "Conjunto: {0} / {1} • Sistema: {2}",
            ["PerfDiag.SummaryIo"] = "Leituras: {0} • Gravações: {1}",
            ["PerfDiag.SummaryQueues"] = "Trabalhadores: {0}",
            ["PerfDiag.SummaryCaches"] = "{0}% ({1} acertos / {2} erros)",
            ["PerfDiag.SummaryShaderCache"] = "Acertos em memória: {0} • Acertos em disco: {1} • Erros em disco: {2} • Invalidações: {3}",
            ["PerfDiag.SummaryFrameTimes"] = "{0} • Média {1} • P95 {2}",
            ["PerfDiag.RowWorkingSet"] = "Memória em Uso",
            ["PerfDiag.RowPrivateMemory"] = "Memória Privada",
            ["PerfDiag.RowManagedHeap"] = "Memória Gerenciada",
            ["PerfDiag.RowAvailablePhysical"] = "Memória Física Disponível",
            ["PerfDiag.RowTotalPhysical"] = "Memória Física Total",
            ["PerfDiag.RowGcCollections"] = "Ciclos de Limpeza de Memória (0 / 1 / 2)",
            ["PerfDiag.RowGcPauseTime"] = "Tempo de Pausa da Limpeza",
            ["PerfDiag.RowGraphicsEngine"] = "Motor Gráfico",
            ["PerfDiag.RowUsedMemory"] = "Memória Usada",
            ["PerfDiag.RowAvailableBudget"] = "Orçamento Disponível",
            ["PerfDiag.RowSharedHostMemory"] = "Memória Compartilhada",
            ["PerfDiag.RowUnifiedOverlapAvoided"] = "Sobreposição de Memória Unificada Evitada",
            ["PerfDiag.RowActiveGpuDevices"] = "Dispositivos de GPU Ativos",
            ["PerfDiag.RowFragmentation"] = "Fragmentação",
            ["PerfDiag.RowPressureLevel"] = "Nível de Pressão",
            ["PerfDiag.RowSystemMemoryLoad"] = "Uso de Memória do Sistema",
            ["PerfDiag.RowBudgetUtilization"] = "Taxa de Uso do Orçamento",
            ["PerfDiag.RowLastRecoveryReclaimed"] = "Liberado na Última Recuperação",
            ["PerfDiag.RowActiveActions"] = "Ações Ativas",
            ["PerfDiag.RowMaterializedObjects"] = "Objetos Materializados",
            ["PerfDiag.RowCachedObjects"] = "Objetos em Cache",
            ["PerfDiag.RowObjectDecodes"] = "Decodificações de Objetos",
            ["PerfDiag.RowCoalescedLoads"] = "Cargas Agrupadas",
            ["PerfDiag.RowIndexedObjects"] = "Objetos Indexados",
            ["PerfDiag.RowIndexedOrigins"] = "Origens Indexadas",
            ["PerfDiag.RowInternedStrings"] = "Textos Compartilhados",
            ["PerfDiag.RowSemanticLinks"] = "Ligações Semânticas",
            ["PerfDiag.RowTotalResident"] = "Memória Residente Total",
            ["PerfDiag.RowTotalPersisted"] = "Cache em Disco Persistido Total",
            ["PerfDiag.RowTrackedResources"] = "Recursos Monitorados",
            ["PerfDiag.RowPinnedResources"] = "Recursos Fixados",
            ["PerfDiag.RowBlockStreamCache"] = "Cache de Blocos Compactados",
            ["PerfDiag.RowGpuResidentCount"] = "Itens Residentes na GPU",
            ["PerfDiag.RowGpuResidentMemory"] = "Memória Residente na GPU",
            ["PerfDiag.RowPooledOpenHandles"] = "Arquivos Abertos no Conjunto",
            ["PerfDiag.RowRegisteredPoolEntries"] = "Entradas Registradas no Conjunto",
            ["PerfDiag.RowPoolEvictions"] = "Descartes do Conjunto",
            ["PerfDiag.RowPoolReopens"] = "Reaberturas do Conjunto",
            ["PerfDiag.RowIndexConnectionsOpened"] = "Conexões de Índice Abertas",
            ["PerfDiag.RowIndexConnectionReuses"] = "Reaproveitamentos de Conexão de Índice",
            ["PerfDiag.RowSystemOpenHandles"] = "Identificadores Abertos do Sistema",
            ["PerfDiag.RowReadOps"] = "Operações de Leitura",
            ["PerfDiag.RowBytesRead"] = "Bytes Lidos",
            ["PerfDiag.RowWriteOps"] = "Operações de Escrita",
            ["PerfDiag.RowBytesWritten"] = "Bytes Escritos",
            ["PerfDiag.RowSeekOps"] = "Reposicionamentos de Leitura",
            ["PerfDiag.RowDecompressedBlocks"] = "Blocos Descompactados",
            ["PerfDiag.RowDecompressedBytes"] = "Bytes Descompactados",
            ["PerfDiag.RowDirectCopyReads"] = "Leituras por Cópia Direta",
            ["PerfDiag.RowActiveWorkers"] = "Trabalhadores Ativos",
            ["PerfDiag.RowPendingIndexWrites"] = "Gravações de Índice Pendentes",
            ["PerfDiag.RowPendingPreviewWrites"] = "Gravações de Prévia Pendentes",
            ["PerfDiag.RowPendingPreviewBytes"] = "Bytes na Fila de Prévia",
            ["PerfDiag.RowPendingThumbnailWrites"] = "Gravações de Miniaturas Pendentes",
            ["PerfDiag.RowExportInFlightBytes"] = "Bytes em Exportação",
            ["PerfDiag.RowExportPeakInFlightBytes"] = "Pico de Bytes em Exportação",
            ["PerfDiag.RowExportQueueWaits"] = "Esperas na Fila de Exportação",
            ["PerfDiag.StageTotalFrame"] = "Quadro Total",
            ["PerfDiag.StagePreparation"] = "Preparação",
            ["PerfDiag.StageDraw"] = "Desenho",
            ["PerfDiag.StagePostProcessing"] = "Pós-Processamento",
            ["PerfDiag.StageFinalOutput"] = "Saída Final",
            ["PerfDiag.StageGpuFrame"] = "Quadro na GPU",
            ["PerfDiag.Unavailable"] = "Indisponível",
            ["PerfDiag.InactiveHint"] = "Ative a Coleta Detalhada para registrar esta métrica.",
            ["PerfDiag.NoEntries"] = "Nenhum registro no momento.",
            ["PerfDiag.CommandPaletteTitle"] = "Diagnóstico de Desempenho",
            ["PerfDiag.CommandPaletteDescription"] = "Abrir diagnóstico de recursos, cache, filas e tempos (desativado por padrão)"
        };
    }

    private sealed class LookupSnapshot
    {
        public LookupSnapshot(CultureInfo culture, Dictionary<string, string> resolvedStrings)
        {
            Culture = culture;
            ResolvedStrings = resolvedStrings;
        }

        public CultureInfo Culture { get; }
        public Dictionary<string, string> ResolvedStrings { get; }
    }
}
