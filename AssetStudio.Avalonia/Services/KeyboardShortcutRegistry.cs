#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services;

public static class KeyboardShortcutActions
{
    public const string OpenCommandPalette = "palette.open";
    public const string OpenCommandPaletteAlt = "palette.open.alt";
    public const string GlobalSearch = "search.global";
    public const string ToggleTaskCenter = "tasks.toggle";
    public const string CancelActiveTask = "tasks.cancel-active";
    public const string SwitchWorkspaceInspection = "workspace.activity.inspection";
    public const string SwitchWorkspaceEditing = "workspace.activity.editing";
    public const string SwitchWorkspaceComparison = "workspace.activity.comparison";
    public const string SwitchWorkspaceReconstruction = "workspace.activity.reconstruction";
    public const string ResetWorkspaceLayout = "workspace.layout.reset";
    public const string FocusSearch = "focus.search";
    public const string FocusNavigation = "focus.navigation";
    public const string FocusPreview = "focus.preview";
    public const string CycleLandmarkForward = "focus.landmark.next";
    public const string CycleLandmarkBackward = "focus.landmark.previous";
    public const string ToggleBookmark = "workspace.toggle-bookmark";
    public const string OpenStructuredInspector = "tools.structured-inspector";
    public const string OpenStructuredEditWorkbench = "tools.structured-edit-workbench";
    public const string OpenModdingHub = "tools.modding-hub";
    public const string OpenProjectManager = "file.project-manager";
    public const string NavigateBack = "navigation.back";
    public const string NavigateForward = "navigation.forward";
    public const string NewWorkspaceTab = "workspace.tabs.new";
    public const string CloseActiveWorkspaceTab = "workspace.tabs.close";
    public const string NextWorkspaceTab = "workspace.tabs.next";
    public const string PreviousWorkspaceTab = "workspace.tabs.previous";
    public const string ReopenClosedWorkspaceTab = "workspace.tabs.reopen";
}

public readonly record struct NormalizedKeyGesture(
    bool Ctrl,
    bool Alt,
    bool Shift,
    bool Meta,
    string Key)
{
    public bool IsEmpty => string.IsNullOrEmpty(Key);

    public string Format()
    {
        if (IsEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(24);
        if (Ctrl)
        {
            sb.Append("Ctrl+");
        }

        if (Alt)
        {
            sb.Append("Alt+");
        }

        if (Shift)
        {
            sb.Append("Shift+");
        }

        if (Meta)
        {
            sb.Append("Meta+");
        }

        sb.Append(Key);
        return sb.ToString();
    }
}

public sealed class KeyboardShortcutRegistry
{
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, KeyboardShortcutDefinition> _definitions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<KeyboardShortcutDefinition> _orderedDefinitions = new();
    private readonly Dictionary<string, string> _overrides =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile LookupIndex _lookupIndex;

    public KeyboardShortcutRegistry()
    {
        RegisterBuiltInDefaults();
        _lookupIndex = RebuildLookupIndexUnsafe();
    }

    public event Action? ShortcutsChanged;

    public IReadOnlyList<KeyboardShortcutDefinition> Definitions
    {
        get
        {
            lock (_syncRoot)
            {
                return _orderedDefinitions.ToArray();
            }
        }
    }

    public string GetGesture(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return string.Empty;
        }

        var index = _lookupIndex;
        return index.GestureByActionId.TryGetValue(actionId, out var gesture)
            ? gesture
            : string.Empty;
    }

    public string GetGestureForCommandPaletteId(string commandPaletteId)
    {
        if (string.IsNullOrWhiteSpace(commandPaletteId))
        {
            return string.Empty;
        }

        var index = _lookupIndex;
        return index.GestureByCommandPaletteId.TryGetValue(commandPaletteId, out var gesture)
            ? gesture
            : string.Empty;
    }

    public bool IsOverridden(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return false;
        }

        lock (_syncRoot)
        {
            return _overrides.ContainsKey(actionId.Trim());
        }
    }

    public bool SetOverride(string actionId, string? rawGesture)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return false;
        }

        var trimmedId = actionId.Trim();
        var normalizedGesture = NormalizeGesture(rawGesture);

        lock (_syncRoot)
        {
            if (!_definitions.TryGetValue(trimmedId, out var def) || !def.IsConfigurable)
            {
                return false;
            }

            if (string.Equals(normalizedGesture, NormalizeGesture(def.DefaultGesture), StringComparison.OrdinalIgnoreCase))
            {
                if (!_overrides.Remove(trimmedId))
                {
                    return false;
                }
            }
            else
            {
                if (_overrides.TryGetValue(trimmedId, out var existing)
                    && string.Equals(existing, normalizedGesture, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                _overrides[trimmedId] = normalizedGesture;
            }

            _lookupIndex = RebuildLookupIndexUnsafe();
        }

        ShortcutsChanged?.Invoke();
        return true;
    }

    public bool ClearOverride(string actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return false;
        }

        bool removed;
        lock (_syncRoot)
        {
            removed = _overrides.Remove(actionId.Trim());
            if (removed)
            {
                _lookupIndex = RebuildLookupIndexUnsafe();
            }
        }

        if (removed)
        {
            ShortcutsChanged?.Invoke();
        }

        return removed;
    }

    public void ResetToDefaults()
    {
        bool hadOverrides;
        lock (_syncRoot)
        {
            hadOverrides = _overrides.Count > 0;
            _overrides.Clear();
            _lookupIndex = RebuildLookupIndexUnsafe();
        }

        if (hadOverrides)
        {
            ShortcutsChanged?.Invoke();
        }
    }

    public IReadOnlyList<KeyboardShortcutConflict> FindConflicts()
    {
        var index = _lookupIndex;
        var conflicts = new List<KeyboardShortcutConflict>();

        foreach (var kv in index.ActionIdsByGesture)
        {
            if (kv.Value.Length > 1)
            {
                conflicts.Add(new KeyboardShortcutConflict(kv.Key, kv.Value));
            }
        }

        conflicts.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.NormalizedGesture, b.NormalizedGesture));
        return conflicts;
    }

    public IReadOnlyList<string> ResolveActionsForGesture(string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return Array.Empty<string>();
        }

        var index = _lookupIndex;
        if (index.ActionIdsByGesture.TryGetValue(gesture, out var direct))
        {
            return direct;
        }

        var normalized = NormalizeGesture(gesture);
        if (string.IsNullOrEmpty(normalized))
        {
            return Array.Empty<string>();
        }

        return index.ActionIdsByGesture.TryGetValue(normalized, out var matched)
            ? matched
            : Array.Empty<string>();
    }

    public string? ResolvePrimaryActionForGesture(string? gesture)
    {
        var actions = ResolveActionsForGesture(gesture);
        return actions.Count > 0 ? actions[0] : null;
    }

    public void LoadFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_syncRoot)
        {
            _overrides.Clear();
            if (settings.CustomKeyboardShortcuts != null)
            {
                foreach (var kv in settings.CustomKeyboardShortcuts)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                    {
                        continue;
                    }

                    var actionId = kv.Key.Trim();
                    if (!_definitions.TryGetValue(actionId, out var def) || !def.IsConfigurable)
                    {
                        continue;
                    }

                    var normalized = NormalizeGesture(kv.Value);
                    if (!string.Equals(normalized, NormalizeGesture(def.DefaultGesture), StringComparison.OrdinalIgnoreCase))
                    {
                        _overrides[actionId] = normalized;
                    }
                }
            }

            _lookupIndex = RebuildLookupIndexUnsafe();
        }

        ShortcutsChanged?.Invoke();
    }

    public void ApplyToSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_syncRoot)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _overrides)
            {
                dict[kv.Key] = kv.Value;
            }

            settings.CustomKeyboardShortcuts = dict;
        }
    }

    public static string NormalizeGesture(string? rawGesture)
    {
        return TryParseGesture(rawGesture, out var parsed)
            ? parsed.Format()
            : string.Empty;
    }

    public static bool TryParseGesture(string? rawGesture, out NormalizedKeyGesture parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(rawGesture))
        {
            return false;
        }

        var parts = rawGesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var ctrl = false;
        var alt = false;
        var shift = false;
        var meta = false;
        var key = string.Empty;

        for (var i = 0; i < parts.Length; i++)
        {
            var token = parts[i];
            if (string.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
                continue;
            }

            if (string.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Option", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
                continue;
            }

            if (string.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
                continue;
            }

            if (string.Equals(token, "Meta", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Cmd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Command", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Win", StringComparison.OrdinalIgnoreCase)
                || string.Equals(token, "Super", StringComparison.OrdinalIgnoreCase))
            {
                meta = true;
                continue;
            }

            key = NormalizeKeyToken(token);
        }

        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        parsed = new NormalizedKeyGesture(ctrl, alt, shift, meta, key);
        return true;
    }

    public static string NormalizeKeyToken(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return string.Empty;
        }

        var trimmed = rawKey.Trim();
        if (trimmed.Length == 1)
        {
            return char.ToUpperInvariant(trimmed[0]).ToString();
        }

        // Handle Avalonia digit key names D0..D9
        if (trimmed.Length == 2
            && (trimmed[0] == 'D' || trimmed[0] == 'd')
            && char.IsAsciiDigit(trimmed[1]))
        {
            return trimmed[1].ToString();
        }

        // Handle NumPad0..NumPad9
        if (trimmed.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase)
            && trimmed.Length == 7
            && char.IsAsciiDigit(trimmed[6]))
        {
            return trimmed[6].ToString();
        }

        // Handle F1..F24
        if ((trimmed[0] == 'F' || trimmed[0] == 'f')
            && trimmed.Length is 2 or 3
            && int.TryParse(trimmed.AsSpan(1), out var fn)
            && fn is >= 1 and <= 24)
        {
            return "F" + fn;
        }

        return trimmed.ToLowerInvariant() switch
        {
            "esc" or "escape" => "Escape",
            "ret" or "return" or "enter" => "Enter",
            "space" or "spacebar" => "Space",
            "tab" => "Tab",
            "back" or "backspace" => "Back",
            "del" or "delete" => "Delete",
            "left" => "Left",
            "right" => "Right",
            "up" => "Up",
            "down" => "Down",
            "home" => "Home",
            "end" => "End",
            "pageup" or "pgup" or "prior" => "PageUp",
            "pagedown" or "pgdn" or "next" => "PageDown",
            "oemcomma" or "," => ",",
            "oemperiod" or "." => ".",
            "oemquestion" or "/" => "/",
            "oemminus" or "-" => "-",
            "oemplus" or "=" => "=",
            _ => char.ToUpperInvariant(trimmed[0]) + trimmed[1..]
        };
    }

    private LookupIndex RebuildLookupIndexUnsafe()
    {
        var gestureByAction = new Dictionary<string, string>(_orderedDefinitions.Count, StringComparer.OrdinalIgnoreCase);
        var gestureByCommandId = new Dictionary<string, string>(_orderedDefinitions.Count, StringComparer.OrdinalIgnoreCase);
        var actionListsByGesture = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < _orderedDefinitions.Count; i++)
        {
            var def = _orderedDefinitions[i];
            var activeGesture = _overrides.TryGetValue(def.ActionId, out var custom)
                ? NormalizeGesture(custom)
                : NormalizeGesture(def.DefaultGesture);

            gestureByAction[def.ActionId] = activeGesture;

            if (!string.IsNullOrWhiteSpace(def.CommandPaletteId)
                && !gestureByCommandId.ContainsKey(def.CommandPaletteId)
                && !string.IsNullOrEmpty(activeGesture))
            {
                gestureByCommandId[def.CommandPaletteId] = activeGesture;
            }

            if (!string.IsNullOrEmpty(activeGesture))
            {
                if (!actionListsByGesture.TryGetValue(activeGesture, out var list))
                {
                    list = new List<string>(1);
                    actionListsByGesture[activeGesture] = list;
                }

                list.Add(def.ActionId);
            }
        }

        var actionArraysByGesture = new Dictionary<string, string[]>(actionListsByGesture.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in actionListsByGesture)
        {
            actionArraysByGesture[kv.Key] = kv.Value.ToArray();
        }

        return new LookupIndex(gestureByAction, gestureByCommandId, actionArraysByGesture);
    }

    private void RegisterBuiltInDefaults()
    {
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenCommandPalette,
            Category = "Search",
            DisplayNameKey = "Action.CommandPalette",
            DefaultTitle = "Quick Search & Command Palette",
            DefaultGesture = "Ctrl+K",
            CommandPaletteId = "palette.open"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenCommandPaletteAlt,
            Category = "Search",
            DisplayNameKey = "Action.CommandPalette",
            DefaultTitle = "Quick Search & Command Palette (Alternate)",
            DefaultGesture = "Ctrl+P",
            CommandPaletteId = "palette.open.alt"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.GlobalSearch,
            Category = "Search",
            DisplayNameKey = "Action.GlobalSearch",
            DefaultTitle = "Global Project Search",
            DefaultGesture = "Ctrl+Shift+F",
            CommandPaletteId = "search.global"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.ToggleTaskCenter,
            Category = "Tasks",
            DisplayNameKey = "Action.ToggleTaskCenter",
            DefaultTitle = "Toggle Task Center",
            DefaultGesture = "Ctrl+Shift+T",
            CommandPaletteId = "tasks.toggle"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.CancelActiveTask,
            Category = "Tasks",
            DisplayNameKey = "Action.CancelAll",
            DefaultTitle = "Cancel Active Tasks",
            DefaultGesture = "Ctrl+Shift+X",
            CommandPaletteId = "tasks.cancel-active"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.SwitchWorkspaceInspection,
            Category = "Workspace",
            DisplayNameKey = "Workspace.Inspection",
            DefaultTitle = "Switch Workspace: Inspection",
            DefaultGesture = "Ctrl+1",
            CommandPaletteId = "workspace.activity.inspection"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.SwitchWorkspaceEditing,
            Category = "Workspace",
            DisplayNameKey = "Workspace.Editing",
            DefaultTitle = "Switch Workspace: Editing",
            DefaultGesture = "Ctrl+2",
            CommandPaletteId = "workspace.activity.editing"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.SwitchWorkspaceComparison,
            Category = "Workspace",
            DisplayNameKey = "Workspace.Comparison",
            DefaultTitle = "Switch Workspace: Comparison",
            DefaultGesture = "Ctrl+3",
            CommandPaletteId = "workspace.activity.comparison"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.SwitchWorkspaceReconstruction,
            Category = "Workspace",
            DisplayNameKey = "Workspace.Reconstruction",
            DefaultTitle = "Switch Workspace: Reconstruction",
            DefaultGesture = "Ctrl+4",
            CommandPaletteId = "workspace.activity.reconstruction"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.ResetWorkspaceLayout,
            Category = "Workspace",
            DisplayNameKey = "Workspace.ResetCurrent",
            DefaultTitle = "Reset Current Workspace Layout",
            DefaultGesture = "Ctrl+Shift+0",
            CommandPaletteId = "workspace.layout.reset"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.FocusSearch,
            Category = "Navigation",
            DisplayNameKey = "A11y.AssetSearch",
            DefaultTitle = "Focus Active Search Box",
            DefaultGesture = "Ctrl+F",
            CommandPaletteId = "focus.search"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.FocusNavigation,
            Category = "Navigation",
            DisplayNameKey = "A11y.LeftNavigationPane",
            DefaultTitle = "Focus Navigation Pane",
            DefaultGesture = "Alt+1",
            CommandPaletteId = "focus.navigation"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.FocusPreview,
            Category = "Navigation",
            DisplayNameKey = "A11y.RightWorkspacePane",
            DefaultTitle = "Focus Main Workspace / Preview",
            DefaultGesture = "Alt+2",
            CommandPaletteId = "focus.preview"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.CycleLandmarkForward,
            Category = "Navigation",
            DisplayNameKey = "Shortcuts.Category.Navigation",
            DefaultTitle = "Focus Next Landmark Region",
            DefaultGesture = "F6",
            CommandPaletteId = "focus.landmark.next"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.CycleLandmarkBackward,
            Category = "Navigation",
            DisplayNameKey = "Shortcuts.Category.Navigation",
            DefaultTitle = "Focus Previous Landmark Region",
            DefaultGesture = "Shift+F6",
            CommandPaletteId = "focus.landmark.previous"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.ToggleBookmark,
            Category = "Workspace",
            DisplayNameKey = "Workspace.BarLabel",
            DefaultTitle = "Toggle Bookmark on Selected Asset",
            DefaultGesture = "Ctrl+D",
            CommandPaletteId = "workspace.toggle-bookmark"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenStructuredInspector,
            Category = "Inspection",
            DisplayNameKey = "Workspace.Inspection",
            DefaultTitle = "Structured Object & Component Inspector",
            DefaultGesture = "Ctrl+Shift+I",
            CommandPaletteId = "tools.structured-inspector"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenStructuredEditWorkbench,
            Category = "Editing",
            DisplayNameKey = "Workspace.Editing",
            DefaultTitle = "Structured Edit & Transaction Workbench",
            DefaultGesture = "Ctrl+Shift+E",
            CommandPaletteId = "tools.structured-edit-workbench"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenModdingHub,
            Category = "Editing",
            DisplayNameKey = "Menu.Modding",
            DefaultTitle = "Modding Hub & Restore Manager",
            DefaultGesture = "Ctrl+Shift+M",
            CommandPaletteId = "tools.modding-hub"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.OpenProjectManager,
            Category = "Navigation",
            DisplayNameKey = "Action.Projects",
            DefaultTitle = "Open Project Manager",
            DefaultGesture = "Ctrl+Shift+P",
            CommandPaletteId = "file.project-manager"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.NavigateBack,
            Category = "Navigation",
            DisplayNameKey = "Shortcuts.Category.Navigation",
            DefaultTitle = "Navigate Back",
            DefaultGesture = "Alt+Left",
            CommandPaletteId = "navigation.back"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.NavigateForward,
            Category = "Navigation",
            DisplayNameKey = "Shortcuts.Category.Navigation",
            DefaultTitle = "Navigate Forward",
            DefaultGesture = "Alt+Right",
            CommandPaletteId = "navigation.forward"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.NewWorkspaceTab,
            Category = "Workspace",
            DisplayNameKey = "WorkspaceTabs.NewTab",
            DefaultTitle = "New Workspace Tab",
            DefaultGesture = "Ctrl+T",
            CommandPaletteId = "workspace.tabs.new"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.CloseActiveWorkspaceTab,
            Category = "Workspace",
            DisplayNameKey = "WorkspaceTabs.CloseTab",
            DefaultTitle = "Close Active Workspace Tab",
            DefaultGesture = "Ctrl+W",
            CommandPaletteId = "workspace.tabs.close"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.NextWorkspaceTab,
            Category = "Workspace",
            DisplayNameKey = "WorkspaceTabs.NextTab",
            DefaultTitle = "Next Workspace Tab",
            DefaultGesture = "Ctrl+Tab",
            CommandPaletteId = "workspace.tabs.next"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.PreviousWorkspaceTab,
            Category = "Workspace",
            DisplayNameKey = "WorkspaceTabs.PreviousTab",
            DefaultTitle = "Previous Workspace Tab",
            DefaultGesture = "Ctrl+Shift+Tab",
            CommandPaletteId = "workspace.tabs.previous"
        });
        AddDefinition(new KeyboardShortcutDefinition
        {
            ActionId = KeyboardShortcutActions.ReopenClosedWorkspaceTab,
            Category = "Workspace",
            DisplayNameKey = "WorkspaceTabs.ReopenClosedTab",
            DefaultTitle = "Reopen Closed Workspace Tab",
            DefaultGesture = "Ctrl+Alt+T",
            CommandPaletteId = "workspace.tabs.reopen"
        });
    }

    private void AddDefinition(KeyboardShortcutDefinition definition)
    {
        _definitions[definition.ActionId] = definition;
        _orderedDefinitions.Add(definition);
    }

    private sealed class LookupIndex
    {
        public LookupIndex(
            Dictionary<string, string> gestureByActionId,
            Dictionary<string, string> gestureByCommandPaletteId,
            Dictionary<string, string[]> actionIdsByGesture)
        {
            GestureByActionId = gestureByActionId;
            GestureByCommandPaletteId = gestureByCommandPaletteId;
            ActionIdsByGesture = actionIdsByGesture;
        }

        public Dictionary<string, string> GestureByActionId { get; }
        public Dictionary<string, string> GestureByCommandPaletteId { get; }
        public Dictionary<string, string[]> ActionIdsByGesture { get; }
    }
}
