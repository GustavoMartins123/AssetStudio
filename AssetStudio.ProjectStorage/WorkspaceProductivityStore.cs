#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.ProjectStorage;

public sealed class AssetBookmarkEntry
{
    public string ProjectKey { get; set; } = string.Empty;
    public string UniqueId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string SourceFile { get; set; } = string.Empty;
    public long PathId { get; set; }
    public string Container { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public DateTime CreatedUtc { get; set; }

    internal AssetBookmarkEntry Clone()
    {
        return new AssetBookmarkEntry
        {
            ProjectKey = ProjectKey,
            UniqueId = UniqueId,
            Name = Name,
            TypeName = TypeName,
            SourceFile = SourceFile,
            PathId = PathId,
            Container = Container,
            Note = Note,
            Tags = Tags != null ? new List<string>(Tags) : new List<string>(),
            CreatedUtc = CreatedUtc
        };
    }
}

public sealed class RecentAssetEntry
{
    public string ProjectKey { get; set; } = string.Empty;
    public string UniqueId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string SourceFile { get; set; } = string.Empty;
    public long PathId { get; set; }
    public string Container { get; set; } = string.Empty;
    public DateTime VisitedUtc { get; set; }

    internal RecentAssetEntry Clone()
    {
        return new RecentAssetEntry
        {
            ProjectKey = ProjectKey,
            UniqueId = UniqueId,
            Name = Name,
            TypeName = TypeName,
            SourceFile = SourceFile,
            PathId = PathId,
            Container = Container,
            VisitedUtc = VisitedUtc
        };
    }
}

public sealed class SavedFilterQueryEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string QueryText { get; set; } = string.Empty;
    public string TypeFilter { get; set; } = string.Empty;
    public string ContainerFilter { get; set; } = string.Empty;
    public long? MinByteSize { get; set; }
    public long? MaxByteSize { get; set; }
    public bool UseRegex { get; set; }
    public bool FavoritesOnly { get; set; }
    public bool ModifiedOnly { get; set; }
    public bool IncludeTextAssetContents { get; set; }
    public DateTime CreatedUtc { get; set; }

    internal SavedFilterQueryEntry Clone()
    {
        return new SavedFilterQueryEntry
        {
            Id = Id,
            Name = Name,
            ProjectKey = ProjectKey,
            QueryText = QueryText,
            TypeFilter = TypeFilter,
            ContainerFilter = ContainerFilter,
            MinByteSize = MinByteSize,
            MaxByteSize = MaxByteSize,
            UseRegex = UseRegex,
            FavoritesOnly = FavoritesOnly,
            ModifiedOnly = ModifiedOnly,
            IncludeTextAssetContents = IncludeTextAssetContents,
            CreatedUtc = CreatedUtc
        };
    }
}

/// <summary>
/// Thread-safe, atomic-write JSON persistence store for workspace bookmarks/favorites,
/// bounded per-project recent asset history, and reusable saved filter queries.
/// </summary>
public sealed class WorkspaceProductivityStore
{
    public const int MaxRecentAssetsPerProject = 50;
    private const int CurrentSchemaVersion = 4;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<WorkspaceProductivityStore> SharedInstance =
        new(() => new WorkspaceProductivityStore());

    private readonly object _syncRoot = new();
    private readonly object _ioLock = new();
    private readonly string _storePath;
    private WorkspaceProductivityDocument _document = new();
    private bool _loaded;
    private long _saveVersion;
    private long _persistedSaveVersion;

    public WorkspaceProductivityStore(string? storePath = null)
    {
        _storePath = string.IsNullOrWhiteSpace(storePath)
            ? DefaultStorePath
            : storePath.Trim();
    }

    public static string DefaultStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AssetStudio",
        "workspace-productivity.json");

    public static WorkspaceProductivityStore Shared => SharedInstance.Value;

    public string StorePath => _storePath;

    public void Reload()
    {
        lock (_syncRoot)
        {
            LoadCore();
            _loaded = true;
        }
    }

    public void Flush()
    {
        lock (_ioLock)
        {
        }
    }

    private void EnsureLoadedUnsafe()
    {
        if (_loaded)
        {
            return;
        }

        LoadCore();
        _loaded = true;
    }

    public bool ToggleBookmark(
        string projectKey,
        string uniqueId,
        string name,
        string typeName,
        string sourceFile = "",
        long pathId = 0,
        string container = "",
        string note = "",
        IEnumerable<string>? tags = null)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedUniqueId = NormalizeUniqueId(uniqueId);
        if (string.IsNullOrEmpty(normalizedUniqueId))
        {
            return false;
        }

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        bool added;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existingIndex = FindBookmarkIndexUnsafe(normalizedProject, normalizedUniqueId);
            if (existingIndex >= 0)
            {
                _document.Bookmarks.RemoveAt(existingIndex);
                snapshot = CaptureSaveSnapshotUnsafe();
                added = false;
            }
            else
            {
                var entry = new AssetBookmarkEntry
                {
                    ProjectKey = normalizedProject,
                    UniqueId = normalizedUniqueId,
                    Name = (name ?? string.Empty).Trim(),
                    TypeName = (typeName ?? string.Empty).Trim(),
                    SourceFile = (sourceFile ?? string.Empty).Trim(),
                    PathId = pathId,
                    Container = (container ?? string.Empty).Trim(),
                    Note = (note ?? string.Empty).Trim(),
                    Tags = NormalizeTags(tags),
                    CreatedUtc = DateTime.UtcNow
                };

                _document.Bookmarks.Add(entry);
                snapshot = CaptureSaveSnapshotUnsafe();
                added = true;
            }
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return added;
    }

    public bool ToggleBookmark(AssetBookmarkEntry entry)
    {
        if (entry == null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        return ToggleBookmark(
            entry.ProjectKey,
            entry.UniqueId,
            entry.Name,
            entry.TypeName,
            entry.SourceFile,
            entry.PathId,
            entry.Container,
            entry.Note,
            entry.Tags);
    }

    public bool IsBookmarked(string projectKey, string uniqueId)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedUniqueId = NormalizeUniqueId(uniqueId);
        if (string.IsNullOrEmpty(normalizedUniqueId))
        {
            return false;
        }

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            return FindBookmarkIndexUnsafe(normalizedProject, normalizedUniqueId) >= 0;
        }
    }

    public IReadOnlyList<AssetBookmarkEntry> GetBookmarks(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            return _document.Bookmarks
                .Where(b => ProjectKeysEqual(b.ProjectKey, normalizedProject))
                .OrderByDescending(b => b.CreatedUtc)
                .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.UniqueId, StringComparer.Ordinal)
                .Select(b => b.Clone())
                .ToList();
        }
    }

    public bool UpdateBookmarkNoteAndTags(
        string projectKey,
        string uniqueId,
        string? note,
        IEnumerable<string>? tags)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedUniqueId = NormalizeUniqueId(uniqueId);
        if (string.IsNullOrEmpty(normalizedUniqueId))
        {
            return false;
        }

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var index = FindBookmarkIndexUnsafe(normalizedProject, normalizedUniqueId);
            if (index < 0)
            {
                return false;
            }

            var bookmark = _document.Bookmarks[index];
            bookmark.Note = (note ?? string.Empty).Trim();
            bookmark.Tags = NormalizeTags(tags);
            snapshot = CaptureSaveSnapshotUnsafe();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return true;
    }

    public bool RemoveBookmark(string projectKey, string uniqueId)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedUniqueId = NormalizeUniqueId(uniqueId);
        if (string.IsNullOrEmpty(normalizedUniqueId))
        {
            return false;
        }

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var index = FindBookmarkIndexUnsafe(normalizedProject, normalizedUniqueId);
            if (index < 0)
            {
                return false;
            }

            _document.Bookmarks.RemoveAt(index);
            snapshot = CaptureSaveSnapshotUnsafe();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return true;
    }

    public HashSet<string> GetBookmarkedUniqueIds(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bookmark in _document.Bookmarks)
            {
                if (ProjectKeysEqual(bookmark.ProjectKey, normalizedProject)
                    && !string.IsNullOrEmpty(bookmark.UniqueId))
                {
                    ids.Add(bookmark.UniqueId);
                }
            }

            return ids;
        }
    }

    public RecentAssetEntry? RecordRecentAsset(
        string projectKey,
        string uniqueId,
        string name,
        string typeName,
        string sourceFile = "",
        long pathId = 0,
        string container = "",
        DateTime? visitedUtc = null)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedUniqueId = NormalizeUniqueId(uniqueId);
        if (string.IsNullOrEmpty(normalizedUniqueId))
        {
            return null;
        }

        var timestamp = visitedUtc.HasValue
            ? (visitedUtc.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(visitedUtc.Value, DateTimeKind.Utc)
                : visitedUtc.Value.ToUniversalTime())
            : DateTime.UtcNow;

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        RecentAssetEntry result;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            for (var i = _document.RecentAssets.Count - 1; i >= 0; i--)
            {
                var existing = _document.RecentAssets[i];
                if (ProjectKeysEqual(existing.ProjectKey, normalizedProject)
                    && string.Equals(existing.UniqueId, normalizedUniqueId, StringComparison.Ordinal))
                {
                    _document.RecentAssets.RemoveAt(i);
                }
            }

            var entry = new RecentAssetEntry
            {
                ProjectKey = normalizedProject,
                UniqueId = normalizedUniqueId,
                Name = (name ?? string.Empty).Trim(),
                TypeName = (typeName ?? string.Empty).Trim(),
                SourceFile = (sourceFile ?? string.Empty).Trim(),
                PathId = pathId,
                Container = (container ?? string.Empty).Trim(),
                VisitedUtc = timestamp
            };

            _document.RecentAssets.Insert(0, entry);
            EnforceRecentLruForProjectUnsafe(normalizedProject, reorderByTimestamp: visitedUtc.HasValue);
            snapshot = CaptureSaveSnapshotUnsafe();
            result = entry.Clone();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return result;
    }

    public IReadOnlyList<RecentAssetEntry> GetRecentAssets(string projectKey, int maxCount = 25)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<RecentAssetEntry>();
        }

        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var matches = _document.RecentAssets
                .Where(r => ProjectKeysEqual(r.ProjectKey, normalizedProject))
                .OrderByDescending(r => r.VisitedUtc)
                .Take(maxCount)
                .Select(r => r.Clone())
                .ToList();

            return matches;
        }
    }

    public int ClearRecentAssets(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        (WorkspaceProductivityDocument Snapshot, long Version)? snapshot = null;
        int removed;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            removed = _document.RecentAssets.RemoveAll(r => ProjectKeysEqual(r.ProjectKey, normalizedProject));
            if (removed > 0)
            {
                snapshot = CaptureSaveSnapshotUnsafe();
            }
        }

        if (snapshot.HasValue)
        {
            PersistSnapshot(snapshot.Value.Snapshot, snapshot.Value.Version);
        }

        return removed;
    }

    public SavedFilterQueryEntry SaveFilterQuery(SavedFilterQueryEntry query)
    {
        if (query == null)
        {
            throw new ArgumentNullException(nameof(query));
        }

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        SavedFilterQueryEntry result;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var id = string.IsNullOrWhiteSpace(query.Id)
                ? Guid.NewGuid().ToString("N")
                : query.Id.Trim();

            var existingIndex = _document.SavedFilterQueries.FindIndex(
                q => string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase));

            var createdUtc = query.CreatedUtc != default
                ? (query.CreatedUtc.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(query.CreatedUtc, DateTimeKind.Utc)
                    : query.CreatedUtc.ToUniversalTime())
                : (existingIndex >= 0 ? _document.SavedFilterQueries[existingIndex].CreatedUtc : DateTime.UtcNow);

            var normalizedName = string.IsNullOrWhiteSpace(query.Name)
                ? (!string.IsNullOrWhiteSpace(query.QueryText) ? query.QueryText.Trim() : "Saved Filter")
                : query.Name.Trim();

            var normalized = new SavedFilterQueryEntry
            {
                Id = id,
                Name = normalizedName,
                ProjectKey = NormalizeProjectKey(query.ProjectKey),
                QueryText = (query.QueryText ?? string.Empty).Trim(),
                TypeFilter = (query.TypeFilter ?? string.Empty).Trim(),
                ContainerFilter = (query.ContainerFilter ?? string.Empty).Trim(),
                MinByteSize = query.MinByteSize is >= 0 ? query.MinByteSize : null,
                MaxByteSize = query.MaxByteSize is >= 0 ? query.MaxByteSize : null,
                UseRegex = query.UseRegex,
                FavoritesOnly = query.FavoritesOnly,
                ModifiedOnly = query.ModifiedOnly,
                IncludeTextAssetContents = query.IncludeTextAssetContents,
                CreatedUtc = createdUtc
            };

            if (existingIndex >= 0)
            {
                _document.SavedFilterQueries[existingIndex] = normalized;
            }
            else
            {
                _document.SavedFilterQueries.Add(normalized);
            }

            snapshot = CaptureSaveSnapshotUnsafe();
            result = normalized.Clone();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return result;
    }

    public bool DeleteFilterQuery(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmedId = id.Trim();

        (WorkspaceProductivityDocument Snapshot, long Version)? snapshot = null;
        int removed;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            removed = _document.SavedFilterQueries.RemoveAll(
                q => string.Equals(q.Id, trimmedId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                snapshot = CaptureSaveSnapshotUnsafe();
            }
        }

        if (snapshot.HasValue)
        {
            PersistSnapshot(snapshot.Value.Snapshot, snapshot.Value.Version);
            return true;
        }

        return false;
    }

    public IReadOnlyList<SavedFilterQueryEntry> GetSavedFilterQueries(string? projectKey = null)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            return _document.SavedFilterQueries
                .Where(q => string.IsNullOrEmpty(q.ProjectKey)
                    || (!string.IsNullOrEmpty(normalizedProject) && ProjectKeysEqual(q.ProjectKey, normalizedProject)))
                .OrderBy(q => string.IsNullOrEmpty(q.ProjectKey) ? 1 : 0)
                .ThenBy(q => q.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(q => q.CreatedUtc)
                .ThenBy(q => q.Id, StringComparer.Ordinal)
                .Select(q => q.Clone())
                .ToList();
        }
    }

    public ProjectWorkspaceLayoutState GetProjectWorkspaceLayoutState(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existing = FindProjectLayoutUnsafe(normalizedProject);
            var state = existing != null
                ? existing.Clone()
                : new ProjectWorkspaceLayoutState
                {
                    ProjectKey = normalizedProject,
                    ActiveActivity = WorkspaceActivityKind.Inspection,
                    UpdatedUtc = DateTime.UtcNow
                };

            EnsureAllActivityPresets(state);
            return state;
        }
    }

    public WorkspaceLayoutPreset GetWorkspaceLayoutPreset(string projectKey, WorkspaceActivityKind activity)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection;

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existing = FindProjectLayoutUnsafe(normalizedProject);
            if (existing != null)
            {
                return existing.GetOrCreatePreset(normalizedActivity);
            }

            return WorkspaceLayoutPreset.CreateDefault(normalizedActivity);
        }
    }

    public WorkspaceActivityKind GetActiveWorkspaceActivity(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existing = FindProjectLayoutUnsafe(normalizedProject);
            if (existing != null && Enum.IsDefined(existing.ActiveActivity))
            {
                return existing.ActiveActivity;
            }

            return WorkspaceActivityKind.Inspection;
        }
    }

    public WorkspaceActivityKind SetActiveWorkspaceActivity(string projectKey, WorkspaceActivityKind activity)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection;

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var state = GetOrCreateProjectLayoutUnsafe(normalizedProject);
            state.ActiveActivity = normalizedActivity;
            state.UpdatedUtc = DateTime.UtcNow;
            snapshot = CaptureSaveSnapshotUnsafe();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return normalizedActivity;
    }

    public WorkspaceLayoutPreset SaveWorkspaceLayoutPreset(
        string projectKey,
        WorkspaceLayoutPreset preset,
        bool setAsActive = false)
    {
        if (preset == null)
        {
            throw new ArgumentNullException(nameof(preset));
        }

        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedPreset = preset.Normalize();
        normalizedPreset.UpdatedUtc = DateTime.UtcNow;

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        WorkspaceLayoutPreset result;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var state = GetOrCreateProjectLayoutUnsafe(normalizedProject);
            state.SetPreset(normalizedPreset);
            if (setAsActive)
            {
                state.ActiveActivity = normalizedPreset.Activity;
            }

            state.UpdatedUtc = DateTime.UtcNow;
            snapshot = CaptureSaveSnapshotUnsafe();
            result = normalizedPreset.Clone();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return result;
    }

    public WorkspaceLayoutPreset ResetWorkspaceLayoutPreset(string projectKey, WorkspaceActivityKind activity)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);
        var normalizedActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection;
        var defaultPreset = WorkspaceLayoutPreset.CreateDefault(normalizedActivity);

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        WorkspaceLayoutPreset result;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var state = GetOrCreateProjectLayoutUnsafe(normalizedProject);
            state.SetPreset(defaultPreset);
            state.UpdatedUtc = DateTime.UtcNow;
            snapshot = CaptureSaveSnapshotUnsafe();
            result = defaultPreset.Clone();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return result;
    }

    public bool ResetProjectWorkspaceLayouts(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        (WorkspaceProductivityDocument Snapshot, long Version)? snapshot = null;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var removed = _document.ProjectLayouts.RemoveAll(l => ProjectKeysEqual(l.ProjectKey, normalizedProject));
            if (removed > 0)
            {
                snapshot = CaptureSaveSnapshotUnsafe();
            }
        }

        if (snapshot.HasValue)
        {
            PersistSnapshot(snapshot.Value.Snapshot, snapshot.Value.Version);
            return true;
        }

        return false;
    }

    public ProjectWorkspaceTabsState GetProjectWorkspaceTabsState(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existing = FindProjectTabsUnsafe(normalizedProject);
            if (existing != null)
            {
                return existing.Clone();
            }

            return new ProjectWorkspaceTabsState
            {
                ProjectKey = normalizedProject,
                UpdatedUtc = DateTime.UtcNow
            };
        }
    }

    public ProjectWorkspaceTabsState SaveProjectWorkspaceTabsState(
        string projectKey,
        IEnumerable<WorkspaceTabContext> tabs,
        string? activeTabId)
    {
        if (tabs == null)
        {
            throw new ArgumentNullException(nameof(tabs));
        }

        var normalizedProject = NormalizeProjectKey(projectKey);
        var state = new ProjectWorkspaceTabsState
        {
            ProjectKey = normalizedProject,
            ActiveTabId = (activeTabId ?? string.Empty).Trim(),
            Tabs = tabs.Where(static t => t != null).Select(static t => t.Clone()).ToList(),
            UpdatedUtc = DateTime.UtcNow
        };

        return SaveProjectWorkspaceTabsState(state);
    }

    public ProjectWorkspaceTabsState SaveProjectWorkspaceTabsState(ProjectWorkspaceTabsState state)
    {
        if (state == null)
        {
            throw new ArgumentNullException(nameof(state));
        }

        var normalized = state.Normalize();
        normalized.ProjectKey = NormalizeProjectKey(normalized.ProjectKey);
        normalized.UpdatedUtc = DateTime.UtcNow;

        (WorkspaceProductivityDocument Snapshot, long Version) snapshot;
        ProjectWorkspaceTabsState result;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var existingIndex = FindProjectTabsIndexUnsafe(normalized.ProjectKey);
            if (existingIndex >= 0)
            {
                _document.ProjectTabs[existingIndex] = normalized;
            }
            else
            {
                _document.ProjectTabs.Add(normalized);
            }

            snapshot = CaptureSaveSnapshotUnsafe();
            result = normalized.Clone();
        }

        PersistSnapshot(snapshot.Snapshot, snapshot.Version);
        return result;
    }

    public bool ClearProjectWorkspaceTabs(string projectKey)
    {
        var normalizedProject = NormalizeProjectKey(projectKey);

        (WorkspaceProductivityDocument Snapshot, long Version)? snapshot = null;
        lock (_syncRoot)
        {
            EnsureLoadedUnsafe();
            var removed = _document.ProjectTabs.RemoveAll(t => ProjectKeysEqual(t.ProjectKey, normalizedProject));
            if (removed > 0)
            {
                snapshot = CaptureSaveSnapshotUnsafe();
            }
        }

        if (snapshot.HasValue)
        {
            PersistSnapshot(snapshot.Value.Snapshot, snapshot.Value.Version);
            return true;
        }

        return false;
    }

    internal static string NormalizeProjectKey(string? projectKey)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            return string.Empty;
        }

        var trimmed = projectKey.Trim();
        if (trimmed.Length > 1)
        {
            var withoutTrailing = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(withoutTrailing))
            {
                if (withoutTrailing.Length == 2 && withoutTrailing[1] == ':')
                {
                    return withoutTrailing + Path.DirectorySeparatorChar;
                }

                return withoutTrailing;
            }
        }

        return trimmed;
    }

    private static string NormalizeUniqueId(string? uniqueId)
    {
        return string.IsNullOrWhiteSpace(uniqueId) ? string.Empty : uniqueId.Trim();
    }

    private static bool ProjectKeysEqual(string? storedNormalizedKey, string normalizedTarget)
    {
        return string.Equals(
            storedNormalizedKey ?? string.Empty,
            normalizedTarget,
            StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        var result = new List<string>();
        if (tags == null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var cleaned = raw.Trim();
            if (seen.Add(cleaned))
            {
                result.Add(cleaned);
            }
        }

        return result;
    }

    private int FindBookmarkIndexUnsafe(string normalizedProject, string normalizedUniqueId)
    {
        for (var i = 0; i < _document.Bookmarks.Count; i++)
        {
            var item = _document.Bookmarks[i];
            if (ProjectKeysEqual(item.ProjectKey, normalizedProject)
                && string.Equals(item.UniqueId, normalizedUniqueId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private ProjectWorkspaceLayoutState? FindProjectLayoutUnsafe(string normalizedProject)
    {
        for (var i = 0; i < _document.ProjectLayouts.Count; i++)
        {
            var item = _document.ProjectLayouts[i];
            if (ProjectKeysEqual(item.ProjectKey, normalizedProject))
            {
                return item;
            }
        }

        return null;
    }

    private int FindProjectTabsIndexUnsafe(string normalizedProject)
    {
        for (var i = 0; i < _document.ProjectTabs.Count; i++)
        {
            if (ProjectKeysEqual(_document.ProjectTabs[i].ProjectKey, normalizedProject))
            {
                return i;
            }
        }

        return -1;
    }

    private ProjectWorkspaceTabsState? FindProjectTabsUnsafe(string normalizedProject)
    {
        var index = FindProjectTabsIndexUnsafe(normalizedProject);
        return index >= 0 ? _document.ProjectTabs[index] : null;
    }

    private ProjectWorkspaceLayoutState GetOrCreateProjectLayoutUnsafe(string normalizedProject)
    {
        var existing = FindProjectLayoutUnsafe(normalizedProject);
        if (existing != null)
        {
            return existing;
        }

        var created = new ProjectWorkspaceLayoutState
        {
            ProjectKey = normalizedProject,
            ActiveActivity = WorkspaceActivityKind.Inspection,
            UpdatedUtc = DateTime.UtcNow
        };
        _document.ProjectLayouts.Add(created);
        return created;
    }

    private static void EnsureAllActivityPresets(ProjectWorkspaceLayoutState state)
    {
        var activities = new[]
        {
            WorkspaceActivityKind.Inspection,
            WorkspaceActivityKind.Editing,
            WorkspaceActivityKind.Comparison,
            WorkspaceActivityKind.Reconstruction
        };

        for (var i = 0; i < activities.Length; i++)
        {
            var activity = activities[i];
            if (!state.Presets.Any(p => p.Activity == activity))
            {
                state.Presets.Add(WorkspaceLayoutPreset.CreateDefault(activity));
            }
        }
    }

    private void EnforceRecentLruForProjectUnsafe(string normalizedProject, bool reorderByTimestamp)
    {
        var projectEntries = new List<RecentAssetEntry>();
        var otherEntries = new List<RecentAssetEntry>(_document.RecentAssets.Count);

        foreach (var entry in _document.RecentAssets)
        {
            if (ProjectKeysEqual(entry.ProjectKey, normalizedProject))
            {
                projectEntries.Add(entry);
            }
            else
            {
                otherEntries.Add(entry);
            }
        }

        IEnumerable<RecentAssetEntry> orderedProjectEntries = reorderByTimestamp
            ? projectEntries.OrderByDescending(e => e.VisitedUtc)
            : projectEntries;

        var keptProjectEntries = orderedProjectEntries
            .Take(MaxRecentAssetsPerProject)
            .ToList();

        _document.RecentAssets.Clear();
        _document.RecentAssets.AddRange(keptProjectEntries);
        _document.RecentAssets.AddRange(otherEntries);
    }

    private void LoadCore()
    {
        if (!File.Exists(_storePath))
        {
            _document = new WorkspaceProductivityDocument();
            return;
        }

        string json;
        try
        {
            json = File.ReadAllText(_storePath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to read workspace productivity store '{_storePath}': {ex.Message}");
            _document = new WorkspaceProductivityDocument();
            return;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            _document = new WorkspaceProductivityDocument();
            return;
        }

        WorkspaceProductivityDocument? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<WorkspaceProductivityDocument>(json, SerializerOptions);
        }
        catch (Exception ex)
        {
            var backupPath = TryPreserveBackupFile(_storePath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Failed to parse workspace productivity store '{_storePath}'; preserved backup at '{backupPath}' and recovered with empty state: {ex.Message}"
                : $"Failed to parse workspace productivity store '{_storePath}'; failed to create backup and recovered with empty state: {ex.Message}");
            _document = new WorkspaceProductivityDocument();
            return;
        }

        if (loaded == null)
        {
            var backupPath = TryPreserveBackupFile(_storePath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Workspace productivity store '{_storePath}' deserialized to null; preserved backup at '{backupPath}' and recovered with empty state."
                : $"Workspace productivity store '{_storePath}' deserialized to null; failed to create backup and recovered with empty state.");
            _document = new WorkspaceProductivityDocument();
            return;
        }

        if (loaded.SchemaVersion > CurrentSchemaVersion)
        {
            var backupPath = TryPreserveBackupFile(_storePath, $"future-v{loaded.SchemaVersion}");
            Logger.Warning(backupPath != null
                ? $"Workspace productivity store '{_storePath}' uses unsupported future schemaVersion {loaded.SchemaVersion} (max supported {CurrentSchemaVersion}); preserved backup at '{backupPath}' and loaded empty state."
                : $"Workspace productivity store '{_storePath}' uses unsupported future schemaVersion {loaded.SchemaVersion} (max supported {CurrentSchemaVersion}); failed to create backup and loaded empty state.");
            _document = new WorkspaceProductivityDocument();
            return;
        }

        _document = SanitizeDocument(loaded);
    }

    internal static string? TryPreserveBackupFile(string sourcePath, string reasonTag)
    {
        try
        {
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            var primaryBackupPath = $"{sourcePath}.{reasonTag}.bak";
            if (File.Exists(primaryBackupPath) && FilesHaveIdenticalContent(sourcePath, primaryBackupPath))
            {
                return primaryBackupPath;
            }

            if (!File.Exists(primaryBackupPath))
            {
                try
                {
                    File.Copy(sourcePath, primaryBackupPath, overwrite: false);
                    return primaryBackupPath;
                }
                catch (IOException) when (File.Exists(primaryBackupPath))
                {
                    if (FilesHaveIdenticalContent(sourcePath, primaryBackupPath))
                    {
                        return primaryBackupPath;
                    }
                }
            }

            var fileName = Path.GetFileName(sourcePath);
            var directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory))
            {
                directory = ".";
            }

            var fallbackPattern = $"{fileName}.{reasonTag}-*.bak";
            foreach (var candidatePath in Directory.EnumerateFiles(directory, fallbackPattern))
            {
                if (FilesHaveIdenticalContent(sourcePath, candidatePath))
                {
                    return candidatePath;
                }
            }

            var fallbackPath = $"{sourcePath}.{reasonTag}-{DateTime.UtcNow.Ticks}.bak";
            try
            {
                File.Copy(sourcePath, fallbackPath, overwrite: false);
                return fallbackPath;
            }
            catch (IOException) when (File.Exists(fallbackPath))
            {
                if (FilesHaveIdenticalContent(sourcePath, fallbackPath))
                {
                    return fallbackPath;
                }

                var uniqueFallbackPath = $"{sourcePath}.{reasonTag}-{DateTime.UtcNow.Ticks}-{Guid.NewGuid():N}.bak";
                File.Copy(sourcePath, uniqueFallbackPath, overwrite: false);
                return uniqueFallbackPath;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to preserve backup copy for '{sourcePath}': {ex.Message}");
            return null;
        }
    }

    private static bool FilesHaveIdenticalContent(string leftPath, string rightPath)
    {
        try
        {
            using var left = new FileStream(leftPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 65536,
                Options = FileOptions.SequentialScan
            });
            using var right = new FileStream(rightPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 65536,
                Options = FileOptions.SequentialScan
            });
            if (left.Length != right.Length)
            {
                return false;
            }

            const int bufferSize = 65536;
            var leftBuf = ArrayPool<byte>.Shared.Rent(bufferSize);
            var rightBuf = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                var leftSpan = leftBuf.AsSpan(0, bufferSize);
                var rightSpan = rightBuf.AsSpan(0, bufferSize);
                while (true)
                {
                    var leftRead = left.ReadAtLeast(leftSpan, bufferSize, throwOnEndOfStream: false);
                    var rightRead = right.ReadAtLeast(rightSpan, bufferSize, throwOnEndOfStream: false);
                    if (leftRead != rightRead)
                    {
                        return false;
                    }

                    if (leftRead == 0)
                    {
                        return true;
                    }

                    if (!leftSpan.Slice(0, leftRead).SequenceEqual(rightSpan.Slice(0, rightRead)))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(leftBuf);
                ArrayPool<byte>.Shared.Return(rightBuf);
            }
        }
        catch
        {
            return false;
        }
    }

    private static WorkspaceProductivityDocument SanitizeDocument(WorkspaceProductivityDocument? raw)
    {
        var sanitized = new WorkspaceProductivityDocument();
        if (raw == null || raw.SchemaVersion > CurrentSchemaVersion)
        {
            return sanitized;
        }

        if (raw.Bookmarks != null)
        {
            var seenBookmarks = new HashSet<(string Project, string UniqueId)>();
            foreach (var b in raw.Bookmarks)
            {
                if (b == null)
                {
                    continue;
                }

                var projectKey = NormalizeProjectKey(b.ProjectKey);
                var uniqueId = NormalizeUniqueId(b.UniqueId);
                if (string.IsNullOrEmpty(uniqueId))
                {
                    continue;
                }

                if (!seenBookmarks.Add((projectKey.ToLowerInvariant(), uniqueId)))
                {
                    continue;
                }

                sanitized.Bookmarks.Add(new AssetBookmarkEntry
                {
                    ProjectKey = projectKey,
                    UniqueId = uniqueId,
                    Name = (b.Name ?? string.Empty).Trim(),
                    TypeName = (b.TypeName ?? string.Empty).Trim(),
                    SourceFile = (b.SourceFile ?? string.Empty).Trim(),
                    PathId = b.PathId,
                    Container = (b.Container ?? string.Empty).Trim(),
                    Note = (b.Note ?? string.Empty).Trim(),
                    Tags = NormalizeTags(b.Tags),
                    CreatedUtc = b.CreatedUtc == default ? DateTime.UtcNow : b.CreatedUtc.ToUniversalTime()
                });
            }
        }

        if (raw.RecentAssets != null)
        {
            var countByProject = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var seenRecent = new HashSet<(string Project, string UniqueId)>();
            foreach (var r in raw.RecentAssets)
            {
                if (r == null)
                {
                    continue;
                }

                var projectKey = NormalizeProjectKey(r.ProjectKey);
                var uniqueId = NormalizeUniqueId(r.UniqueId);
                if (string.IsNullOrEmpty(uniqueId))
                {
                    continue;
                }

                if (!seenRecent.Add((projectKey.ToLowerInvariant(), uniqueId)))
                {
                    continue;
                }

                countByProject.TryGetValue(projectKey, out var currentCount);
                if (currentCount >= MaxRecentAssetsPerProject)
                {
                    continue;
                }

                countByProject[projectKey] = currentCount + 1;
                sanitized.RecentAssets.Add(new RecentAssetEntry
                {
                    ProjectKey = projectKey,
                    UniqueId = uniqueId,
                    Name = (r.Name ?? string.Empty).Trim(),
                    TypeName = (r.TypeName ?? string.Empty).Trim(),
                    SourceFile = (r.SourceFile ?? string.Empty).Trim(),
                    PathId = r.PathId,
                    Container = (r.Container ?? string.Empty).Trim(),
                    VisitedUtc = r.VisitedUtc == default ? DateTime.UtcNow : r.VisitedUtc.ToUniversalTime()
                });
            }
        }

        if (raw.SavedFilterQueries != null)
        {
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var q in raw.SavedFilterQueries)
            {
                if (q == null)
                {
                    continue;
                }

                var id = string.IsNullOrWhiteSpace(q.Id) ? Guid.NewGuid().ToString("N") : q.Id.Trim();
                if (!seenIds.Add(id))
                {
                    continue;
                }

                sanitized.SavedFilterQueries.Add(new SavedFilterQueryEntry
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(q.Name) ? "Saved Filter" : q.Name.Trim(),
                    ProjectKey = NormalizeProjectKey(q.ProjectKey),
                    QueryText = (q.QueryText ?? string.Empty).Trim(),
                    TypeFilter = (q.TypeFilter ?? string.Empty).Trim(),
                    ContainerFilter = (q.ContainerFilter ?? string.Empty).Trim(),
                    MinByteSize = q.MinByteSize is >= 0 ? q.MinByteSize : null,
                    MaxByteSize = q.MaxByteSize is >= 0 ? q.MaxByteSize : null,
                    UseRegex = q.UseRegex,
                    FavoritesOnly = q.FavoritesOnly,
                    ModifiedOnly = q.ModifiedOnly,
                    IncludeTextAssetContents = q.IncludeTextAssetContents,
                    CreatedUtc = q.CreatedUtc == default ? DateTime.UtcNow : q.CreatedUtc.ToUniversalTime()
                });
            }
        }

        if (raw.ProjectLayouts != null)
        {
            var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var layout in raw.ProjectLayouts)
            {
                if (layout == null)
                {
                    continue;
                }

                var projectKey = NormalizeProjectKey(layout.ProjectKey);
                if (!seenProjects.Add(projectKey))
                {
                    continue;
                }

                var cleanLayout = new ProjectWorkspaceLayoutState
                {
                    ProjectKey = projectKey,
                    ActiveActivity = Enum.IsDefined(layout.ActiveActivity)
                        ? layout.ActiveActivity
                        : WorkspaceActivityKind.Inspection,
                    UpdatedUtc = layout.UpdatedUtc == default
                        ? DateTime.UtcNow
                        : layout.UpdatedUtc.ToUniversalTime()
                };

                if (layout.Presets != null)
                {
                    var seenActivities = new HashSet<WorkspaceActivityKind>();
                    foreach (var preset in layout.Presets)
                    {
                        if (preset == null)
                        {
                            continue;
                        }

                        var normalizedPreset = preset.Normalize();
                        if (seenActivities.Add(normalizedPreset.Activity))
                        {
                            cleanLayout.Presets.Add(normalizedPreset);
                        }
                    }
                }

                sanitized.ProjectLayouts.Add(cleanLayout);
            }
        }

        if (raw.ProjectTabs != null)
        {
            var seenTabProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var projectTabs in raw.ProjectTabs)
            {
                if (projectTabs == null)
                {
                    continue;
                }

                var cleanTabs = projectTabs.Normalize();
                cleanTabs.ProjectKey = NormalizeProjectKey(cleanTabs.ProjectKey);
                if (!seenTabProjects.Add(cleanTabs.ProjectKey))
                {
                    continue;
                }

                sanitized.ProjectTabs.Add(cleanTabs);
            }
        }

        return sanitized;
    }

    private (WorkspaceProductivityDocument Snapshot, long Version) CaptureSaveSnapshotUnsafe()
    {
        var version = ++_saveVersion;
        return (_document.Clone(), version);
    }

    private void PersistSnapshot(WorkspaceProductivityDocument snapshot, long version)
    {
        lock (_ioLock)
        {
            if (version <= _persistedSaveVersion)
            {
                return;
            }

            byte[] utf8Bytes;
            try
            {
                utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, SerializerOptions);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to serialize workspace productivity store '{_storePath}': {ex.Message}");
                return;
            }

            try
            {
                var directory = Path.GetDirectoryName(_storePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var tempPath = _storePath + $".{Guid.NewGuid():N}.tmp";

                try
                {
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(utf8Bytes, 0, utf8Bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    File.Move(tempPath, _storePath, overwrite: true);
                    _persistedSaveVersion = version;
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try
                        {
                            File.Delete(tempPath);
                        }
                        catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException)
                        {
                            Logger.Warning($"Failed to delete temporary workspace productivity file '{tempPath}': {cleanupEx.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save workspace productivity store '{_storePath}': {ex.Message}");
            }
        }
    }

    private sealed class WorkspaceProductivityDocument
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public List<AssetBookmarkEntry> Bookmarks { get; set; } = new();
        public List<RecentAssetEntry> RecentAssets { get; set; } = new();
        public List<SavedFilterQueryEntry> SavedFilterQueries { get; set; } = new();
        public List<ProjectWorkspaceLayoutState> ProjectLayouts { get; set; } = new();
        public List<ProjectWorkspaceTabsState> ProjectTabs { get; set; } = new();

        public WorkspaceProductivityDocument Clone()
        {
            var bookmarks = new List<AssetBookmarkEntry>(Bookmarks.Count);
            for (var i = 0; i < Bookmarks.Count; i++)
            {
                bookmarks.Add(Bookmarks[i].Clone());
            }

            var recentAssets = new List<RecentAssetEntry>(RecentAssets.Count);
            for (var i = 0; i < RecentAssets.Count; i++)
            {
                recentAssets.Add(RecentAssets[i].Clone());
            }

            var savedQueries = new List<SavedFilterQueryEntry>(SavedFilterQueries.Count);
            for (var i = 0; i < SavedFilterQueries.Count; i++)
            {
                savedQueries.Add(SavedFilterQueries[i].Clone());
            }

            var projectLayouts = new List<ProjectWorkspaceLayoutState>(ProjectLayouts.Count);
            for (var i = 0; i < ProjectLayouts.Count; i++)
            {
                projectLayouts.Add(ProjectLayouts[i].Clone());
            }

            var projectTabs = new List<ProjectWorkspaceTabsState>(ProjectTabs.Count);
            for (var i = 0; i < ProjectTabs.Count; i++)
            {
                projectTabs.Add(ProjectTabs[i].Clone());
            }

            return new WorkspaceProductivityDocument
            {
                SchemaVersion = SchemaVersion,
                Bookmarks = bookmarks,
                RecentAssets = recentAssets,
                SavedFilterQueries = savedQueries,
                ProjectLayouts = projectLayouts,
                ProjectTabs = projectTabs
            };
        }
    }
}
