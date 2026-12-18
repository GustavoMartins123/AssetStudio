#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.ProjectStorage;

public sealed class UncommittedDraftDescriptor
{
    public string AssetUniqueId { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string AssetType { get; set; } = string.Empty;
    public string SourceFile { get; set; } = string.Empty;
    public long PathId { get; set; }
    public string Summary { get; set; } = string.Empty;
    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    public UncommittedDraftDescriptor Clone()
    {
        return new UncommittedDraftDescriptor
        {
            AssetUniqueId = AssetUniqueId,
            AssetName = AssetName,
            AssetType = AssetType,
            SourceFile = SourceFile,
            PathId = PathId,
            Summary = Summary,
            ModifiedUtc = ModifiedUtc
        };
    }
}

public sealed class UncommittedEditsSummary
{
    public bool HasUncommittedEdits { get; set; }
    public int DraftCount { get; set; }
    public List<UncommittedDraftDescriptor> Drafts { get; set; } = new();

    public UncommittedEditsSummary Clone()
    {
        var clone = new UncommittedEditsSummary
        {
            HasUncommittedEdits = HasUncommittedEdits,
            DraftCount = DraftCount
        };

        if (Drafts != null)
        {
            for (var i = 0; i < Drafts.Count; i++)
            {
                if (Drafts[i] != null)
                {
                    clone.Drafts.Add(Drafts[i].Clone());
                }
            }
        }

        return clone;
    }
}

public sealed class SessionRecoveryState
{
    public int SchemaVersion { get; set; } = 1;
    public string SessionId { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public string ProjectKey { get; set; } = string.Empty;
    public string ProjectId { get; set; } = string.Empty;
    public string ProjectName { get; set; } = string.Empty;
    public string ProjectRootPath { get; set; } = string.Empty;
    public List<string> OpenLoadPaths { get; set; } = new();
    public bool IsLazyMode { get; set; } = true;
    public WorkspaceActivityKind ActiveActivity { get; set; } = WorkspaceActivityKind.Inspection;
    public WorkspaceLeftTab SelectedLeftTab { get; set; } = WorkspaceLeftTab.SceneHierarchy;
    public WorkspaceRightTab SelectedRightTab { get; set; } = WorkspaceRightTab.Preview;
    public string SelectedAssetUniqueId { get; set; } = string.Empty;
    public long SelectedAssetPathId { get; set; }
    public string SelectedAssetName { get; set; } = string.Empty;
    public string ActiveSearchQuery { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastCheckpointUtc { get; set; } = DateTime.UtcNow;
    public bool IsCleanShutdown { get; set; }
    public List<WorkspaceTabContext> OpenTabs { get; set; } = new();
    public string ActiveTabId { get; set; } = string.Empty;
    public UncommittedEditsSummary UncommittedEdits { get; set; } = new();

    public bool HasMeaningfulSessionData()
    {
        return !string.IsNullOrWhiteSpace(ProjectRootPath)
            || !string.IsNullOrWhiteSpace(ProjectId)
            || !string.IsNullOrWhiteSpace(ProjectName)
            || (OpenLoadPaths != null && OpenLoadPaths.Count > 0)
            || (OpenTabs != null && OpenTabs.Count > 0)
            || !string.IsNullOrWhiteSpace(SelectedAssetUniqueId)
            || !string.IsNullOrWhiteSpace(ActiveSearchQuery)
            || (UncommittedEdits != null && (UncommittedEdits.HasUncommittedEdits || UncommittedEdits.DraftCount > 0));
    }

    public SessionRecoveryState Clone()
    {
        var clonedTabs = new List<WorkspaceTabContext>(OpenTabs?.Count ?? 0);
        if (OpenTabs != null)
        {
            for (var i = 0; i < OpenTabs.Count; i++)
            {
                if (OpenTabs[i] != null)
                {
                    clonedTabs.Add(OpenTabs[i].Clone());
                }
            }
        }

        return new SessionRecoveryState
        {
            SchemaVersion = SchemaVersion,
            SessionId = SessionId,
            ProcessId = ProcessId,
            ProjectKey = ProjectKey,
            ProjectId = ProjectId,
            ProjectName = ProjectName,
            ProjectRootPath = ProjectRootPath,
            OpenLoadPaths = OpenLoadPaths != null ? new List<string>(OpenLoadPaths) : new List<string>(),
            IsLazyMode = IsLazyMode,
            ActiveActivity = Enum.IsDefined(ActiveActivity) ? ActiveActivity : WorkspaceActivityKind.Inspection,
            SelectedLeftTab = Enum.IsDefined(SelectedLeftTab) ? SelectedLeftTab : WorkspaceLeftTab.SceneHierarchy,
            SelectedRightTab = Enum.IsDefined(SelectedRightTab) ? SelectedRightTab : WorkspaceRightTab.Preview,
            SelectedAssetUniqueId = SelectedAssetUniqueId,
            SelectedAssetPathId = SelectedAssetPathId,
            SelectedAssetName = SelectedAssetName,
            ActiveSearchQuery = ActiveSearchQuery,
            StartedUtc = StartedUtc,
            LastCheckpointUtc = LastCheckpointUtc,
            IsCleanShutdown = IsCleanShutdown,
            OpenTabs = clonedTabs,
            ActiveTabId = ActiveTabId ?? string.Empty,
            UncommittedEdits = UncommittedEdits?.Clone() ?? new UncommittedEditsSummary()
        };
    }
}
