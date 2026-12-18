#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.ProjectStorage;

public sealed class KeyboardShortcutBindingEntry
{
    public string ActionId { get; set; } = string.Empty;
    public string Gesture { get; set; } = string.Empty;
}

public sealed class KeyboardShortcutDefinition
{
    public string ActionId { get; init; } = string.Empty;
    public string Category { get; init; } = "General";
    public string DisplayNameKey { get; init; } = string.Empty;
    public string DefaultTitle { get; init; } = string.Empty;
    public string DefaultGesture { get; init; } = string.Empty;
    public string CommandPaletteId { get; init; } = string.Empty;
    public bool IsConfigurable { get; init; } = true;
}

public sealed record KeyboardShortcutConflict(
    string NormalizedGesture,
    IReadOnlyList<string> ActionIds);
