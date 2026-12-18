#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.ProjectStorage;

public sealed class WorkspaceTabHistoryEntry
{
    public string AssetUniqueId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public int AssetTypeId { get; set; }
    public long PathId { get; set; }
    public string SerializedFileName { get; set; } = string.Empty;

    public bool HasIdentity => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;

    public WorkspaceTabHistoryEntry Normalize()
    {
        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = (AssetUniqueId ?? string.Empty).Trim(),
            Name = (Name ?? string.Empty).Trim(),
            TypeName = (TypeName ?? string.Empty).Trim(),
            AssetTypeId = AssetTypeId,
            PathId = PathId,
            SerializedFileName = (SerializedFileName ?? string.Empty).Trim()
        };
    }

    public WorkspaceTabHistoryEntry Clone()
    {
        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = AssetUniqueId,
            Name = Name,
            TypeName = TypeName,
            AssetTypeId = AssetTypeId,
            PathId = PathId,
            SerializedFileName = SerializedFileName
        };
    }
}

public sealed class WorkspaceTabContext
{
    public string TabId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string AssetUniqueId { get; set; } = string.Empty;
    public long PathId { get; set; }
    public string AssetType { get; set; } = string.Empty;
    public int AssetTypeId { get; set; }
    public string SerializedFileName { get; set; } = string.Empty;
    public WorkspaceRightTab ActiveRightTab { get; set; } = WorkspaceRightTab.Preview;
    public WorkspaceLeftTab ActiveLeftTab { get; set; } = WorkspaceLeftTab.AssetList;
    public string SearchQuery { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public bool IsActive { get; set; }
    public List<WorkspaceTabHistoryEntry> BackHistory { get; set; } = new();
    public List<WorkspaceTabHistoryEntry> ForwardHistory { get; set; } = new();
    public DateTime OpenedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastActivatedUtc { get; set; } = DateTime.UtcNow;

    public bool HasAsset => !string.IsNullOrWhiteSpace(AssetUniqueId) || PathId != 0;

    public WorkspaceTabContext Normalize()
    {
        var now = DateTime.UtcNow;
        var opened = NormalizeUtc(OpenedUtc, now);
        var lastActivated = NormalizeUtc(LastActivatedUtc, opened);

        var back = new List<WorkspaceTabHistoryEntry>(BackHistory?.Count ?? 0);
        if (BackHistory != null)
        {
            for (var i = 0; i < BackHistory.Count; i++)
            {
                var entry = BackHistory[i];
                if (entry != null)
                {
                    var normalizedEntry = entry.Normalize();
                    if (normalizedEntry.HasIdentity)
                    {
                        back.Add(normalizedEntry);
                    }
                }
            }
        }

        var forward = new List<WorkspaceTabHistoryEntry>(ForwardHistory?.Count ?? 0);
        if (ForwardHistory != null)
        {
            for (var i = 0; i < ForwardHistory.Count; i++)
            {
                var entry = ForwardHistory[i];
                if (entry != null)
                {
                    var normalizedEntry = entry.Normalize();
                    if (normalizedEntry.HasIdentity)
                    {
                        forward.Add(normalizedEntry);
                    }
                }
            }
        }

        return new WorkspaceTabContext
        {
            TabId = string.IsNullOrWhiteSpace(TabId) ? Guid.NewGuid().ToString("N") : TabId.Trim(),
            Title = (Title ?? string.Empty).Trim(),
            Subtitle = (Subtitle ?? string.Empty).Trim(),
            AssetUniqueId = (AssetUniqueId ?? string.Empty).Trim(),
            PathId = PathId,
            AssetType = (AssetType ?? string.Empty).Trim(),
            AssetTypeId = AssetTypeId,
            SerializedFileName = (SerializedFileName ?? string.Empty).Trim(),
            ActiveRightTab = Enum.IsDefined(ActiveRightTab) ? ActiveRightTab : WorkspaceRightTab.Preview,
            ActiveLeftTab = Enum.IsDefined(ActiveLeftTab) ? ActiveLeftTab : WorkspaceLeftTab.AssetList,
            SearchQuery = SearchQuery ?? string.Empty,
            IsPinned = IsPinned,
            IsActive = IsActive,
            BackHistory = back,
            ForwardHistory = forward,
            OpenedUtc = opened,
            LastActivatedUtc = lastActivated
        };
    }

    public WorkspaceTabContext Clone()
    {
        var back = new List<WorkspaceTabHistoryEntry>(BackHistory?.Count ?? 0);
        if (BackHistory != null)
        {
            for (var i = 0; i < BackHistory.Count; i++)
            {
                if (BackHistory[i] != null)
                {
                    back.Add(BackHistory[i].Clone());
                }
            }
        }

        var forward = new List<WorkspaceTabHistoryEntry>(ForwardHistory?.Count ?? 0);
        if (ForwardHistory != null)
        {
            for (var i = 0; i < ForwardHistory.Count; i++)
            {
                if (ForwardHistory[i] != null)
                {
                    forward.Add(ForwardHistory[i].Clone());
                }
            }
        }

        return new WorkspaceTabContext
        {
            TabId = TabId,
            Title = Title,
            Subtitle = Subtitle,
            AssetUniqueId = AssetUniqueId,
            PathId = PathId,
            AssetType = AssetType,
            AssetTypeId = AssetTypeId,
            SerializedFileName = SerializedFileName,
            ActiveRightTab = Enum.IsDefined(ActiveRightTab) ? ActiveRightTab : WorkspaceRightTab.Preview,
            ActiveLeftTab = Enum.IsDefined(ActiveLeftTab) ? ActiveLeftTab : WorkspaceLeftTab.AssetList,
            SearchQuery = SearchQuery,
            IsPinned = IsPinned,
            IsActive = IsActive,
            BackHistory = back,
            ForwardHistory = forward,
            OpenedUtc = OpenedUtc,
            LastActivatedUtc = LastActivatedUtc
        };
    }

    internal static DateTime NormalizeUtc(DateTime value, DateTime fallbackUtc)
    {
        if (value == default)
        {
            return fallbackUtc;
        }

        return value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
    }
}

public sealed class ProjectWorkspaceTabsState
{
    public string ProjectKey { get; set; } = string.Empty;
    public string ActiveTabId { get; set; } = string.Empty;
    public List<WorkspaceTabContext> Tabs { get; set; } = new();
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProjectWorkspaceTabsState Normalize()
    {
        var normalized = new ProjectWorkspaceTabsState
        {
            ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(ProjectKey),
            UpdatedUtc = WorkspaceTabContext.NormalizeUtc(UpdatedUtc, DateTime.UtcNow)
        };

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Tabs != null)
        {
            for (var i = 0; i < Tabs.Count; i++)
            {
                var raw = Tabs[i];
                if (raw == null)
                {
                    continue;
                }

                var clean = raw.Normalize();
                if (!seenIds.Add(clean.TabId))
                {
                    clean.TabId = Guid.NewGuid().ToString("N");
                    seenIds.Add(clean.TabId);
                }

                normalized.Tabs.Add(clean);
            }
        }

        var desiredActiveId = (ActiveTabId ?? string.Empty).Trim();
        var activeIndex = -1;
        if (!string.IsNullOrEmpty(desiredActiveId))
        {
            for (var i = 0; i < normalized.Tabs.Count; i++)
            {
                if (string.Equals(normalized.Tabs[i].TabId, desiredActiveId, StringComparison.OrdinalIgnoreCase))
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0)
        {
            for (var i = 0; i < normalized.Tabs.Count; i++)
            {
                if (normalized.Tabs[i].IsActive)
                {
                    activeIndex = i;
                    break;
                }
            }
        }

        if (activeIndex < 0 && normalized.Tabs.Count > 0)
        {
            activeIndex = 0;
        }

        for (var i = 0; i < normalized.Tabs.Count; i++)
        {
            normalized.Tabs[i].IsActive = i == activeIndex;
        }

        normalized.ActiveTabId = activeIndex >= 0 ? normalized.Tabs[activeIndex].TabId : string.Empty;
        return normalized;
    }

    public ProjectWorkspaceTabsState Clone()
    {
        var clone = new ProjectWorkspaceTabsState
        {
            ProjectKey = ProjectKey,
            ActiveTabId = ActiveTabId,
            UpdatedUtc = UpdatedUtc,
            Tabs = new List<WorkspaceTabContext>(Tabs?.Count ?? 0)
        };

        if (Tabs != null)
        {
            for (var i = 0; i < Tabs.Count; i++)
            {
                if (Tabs[i] != null)
                {
                    clone.Tabs.Add(Tabs[i].Clone());
                }
            }
        }

        return clone;
    }
}
