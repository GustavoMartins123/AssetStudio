#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.ProjectStorage;

public enum WorkspaceActivityKind
{
    Inspection = 0,
    Editing = 1,
    Comparison = 2,
    Reconstruction = 3
}

public enum WorkspaceLeftTab
{
    SceneHierarchy = 0,
    AssetList = 1,
    AssetClasses = 2
}

public enum WorkspaceRightTab
{
    Preview = 0,
    Dump = 1,
    References = 2,
    Script = 3
}

public sealed class WorkspaceLayoutPreset
{
    public const double MinSplitRatio = 0.15;
    public const double MaxSplitRatio = 0.85;

    public WorkspaceActivityKind Activity { get; set; } = WorkspaceActivityKind.Inspection;
    public WorkspaceLeftTab LeftTab { get; set; } = WorkspaceLeftTab.AssetList;
    public WorkspaceRightTab RightTab { get; set; } = WorkspaceRightTab.Preview;
    public bool ShowLeftPane { get; set; } = true;
    public bool ShowPreviewInfoBar { get; set; } = true;
    public bool ShowTaskCenterPanel { get; set; }
    public bool ShowAssemblyExplorer { get; set; }
    public bool ShowReferencesSummary { get; set; } = true;
    public double LeftPaneWidthRatio { get; set; } = 0.68;
    public double RightSplitRatio { get; set; } = 0.50;
    public bool DisplayAll { get; set; }
    public bool DisplayInfo { get; set; } = true;
    public bool EnablePreview { get; set; } = true;
    public string PreferredSearchFilter { get; set; } = string.Empty;
    public string PreferredTypeFilter { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public static double ClampRatio(double value, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        return Math.Clamp(value, MinSplitRatio, MaxSplitRatio);
    }

    public static WorkspaceLayoutPreset CreateDefault(WorkspaceActivityKind activity)
    {
        return activity switch
        {
            WorkspaceActivityKind.Editing => new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Editing,
                LeftTab = WorkspaceLeftTab.AssetList,
                RightTab = WorkspaceRightTab.Dump,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = false,
                LeftPaneWidthRatio = 0.45,
                RightSplitRatio = 0.65,
                DisplayAll = false,
                DisplayInfo = true,
                EnablePreview = true,
                PreferredSearchFilter = string.Empty,
                PreferredTypeFilter = string.Empty,
                UpdatedUtc = DateTime.UtcNow
            },
            WorkspaceActivityKind.Comparison => new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Comparison,
                LeftTab = WorkspaceLeftTab.AssetList,
                RightTab = WorkspaceRightTab.References,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = 0.55,
                RightSplitRatio = 0.50,
                DisplayAll = true,
                DisplayInfo = true,
                EnablePreview = true,
                PreferredSearchFilter = string.Empty,
                PreferredTypeFilter = string.Empty,
                UpdatedUtc = DateTime.UtcNow
            },
            WorkspaceActivityKind.Reconstruction => new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Reconstruction,
                LeftTab = WorkspaceLeftTab.SceneHierarchy,
                RightTab = WorkspaceRightTab.Script,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = true,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = 0.48,
                RightSplitRatio = 0.55,
                DisplayAll = true,
                DisplayInfo = true,
                EnablePreview = true,
                PreferredSearchFilter = string.Empty,
                PreferredTypeFilter = string.Empty,
                UpdatedUtc = DateTime.UtcNow
            },
            _ => new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Inspection,
                LeftTab = WorkspaceLeftTab.AssetList,
                RightTab = WorkspaceRightTab.Preview,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = 0.68,
                RightSplitRatio = 0.50,
                DisplayAll = false,
                DisplayInfo = true,
                EnablePreview = true,
                PreferredSearchFilter = string.Empty,
                PreferredTypeFilter = string.Empty,
                UpdatedUtc = DateTime.UtcNow
            }
        };
    }

    public WorkspaceLayoutPreset Normalize()
    {
        var activity = Enum.IsDefined(Activity) ? Activity : WorkspaceActivityKind.Inspection;
        var defaults = CreateDefault(activity);

        return new WorkspaceLayoutPreset
        {
            Activity = activity,
            LeftTab = Enum.IsDefined(LeftTab) ? LeftTab : defaults.LeftTab,
            RightTab = Enum.IsDefined(RightTab) ? RightTab : defaults.RightTab,
            ShowLeftPane = ShowLeftPane,
            ShowPreviewInfoBar = ShowPreviewInfoBar,
            ShowTaskCenterPanel = ShowTaskCenterPanel,
            ShowAssemblyExplorer = ShowAssemblyExplorer,
            ShowReferencesSummary = ShowReferencesSummary,
            LeftPaneWidthRatio = ClampRatio(LeftPaneWidthRatio, defaults.LeftPaneWidthRatio),
            RightSplitRatio = ClampRatio(RightSplitRatio, defaults.RightSplitRatio),
            DisplayAll = DisplayAll,
            DisplayInfo = DisplayInfo,
            EnablePreview = EnablePreview,
            PreferredSearchFilter = (PreferredSearchFilter ?? string.Empty).Trim(),
            PreferredTypeFilter = (PreferredTypeFilter ?? string.Empty).Trim(),
            UpdatedUtc = UpdatedUtc == default
                ? DateTime.UtcNow
                : (UpdatedUtc.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(UpdatedUtc, DateTimeKind.Utc)
                    : UpdatedUtc.ToUniversalTime())
        };
    }

    public WorkspaceLayoutPreset Clone()
    {
        return new WorkspaceLayoutPreset
        {
            Activity = Activity,
            LeftTab = LeftTab,
            RightTab = RightTab,
            ShowLeftPane = ShowLeftPane,
            ShowPreviewInfoBar = ShowPreviewInfoBar,
            ShowTaskCenterPanel = ShowTaskCenterPanel,
            ShowAssemblyExplorer = ShowAssemblyExplorer,
            ShowReferencesSummary = ShowReferencesSummary,
            LeftPaneWidthRatio = LeftPaneWidthRatio,
            RightSplitRatio = RightSplitRatio,
            DisplayAll = DisplayAll,
            DisplayInfo = DisplayInfo,
            EnablePreview = EnablePreview,
            PreferredSearchFilter = PreferredSearchFilter,
            PreferredTypeFilter = PreferredTypeFilter,
            UpdatedUtc = UpdatedUtc
        };
    }
}

public sealed class ProjectWorkspaceLayoutState
{
    public string ProjectKey { get; set; } = string.Empty;
    public WorkspaceActivityKind ActiveActivity { get; set; } = WorkspaceActivityKind.Inspection;
    public List<WorkspaceLayoutPreset> Presets { get; set; } = new();
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public WorkspaceLayoutPreset GetOrCreatePreset(WorkspaceActivityKind activity)
    {
        var normalizedActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection;
        var existing = Presets.FirstOrDefault(p => p.Activity == normalizedActivity);
        return existing != null
            ? existing.Normalize()
            : WorkspaceLayoutPreset.CreateDefault(normalizedActivity);
    }

    public void SetPreset(WorkspaceLayoutPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var normalized = preset.Normalize();
        var index = Presets.FindIndex(p => p.Activity == normalized.Activity);
        if (index >= 0)
        {
            Presets[index] = normalized;
        }
        else
        {
            Presets.Add(normalized);
        }

        UpdatedUtc = DateTime.UtcNow;
    }

    public ProjectWorkspaceLayoutState Clone()
    {
        var clone = new ProjectWorkspaceLayoutState
        {
            ProjectKey = ProjectKey,
            ActiveActivity = Enum.IsDefined(ActiveActivity) ? ActiveActivity : WorkspaceActivityKind.Inspection,
            UpdatedUtc = UpdatedUtc
        };

        if (Presets != null)
        {
            for (var i = 0; i < Presets.Count; i++)
            {
                if (Presets[i] != null)
                {
                    clone.Presets.Add(Presets[i].Clone());
                }
            }
        }

        return clone;
    }
}
