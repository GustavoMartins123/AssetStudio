#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia.Services.Workspace;

public sealed record WorkspaceTabRestorePlan(
    IReadOnlyList<WorkspaceTabContext> OrderedContexts,
    int ActiveTabIndex);

public sealed record WorkspaceTabSnapshotDiff(
    IReadOnlyList<WorkspaceTabContext> Added,
    IReadOnlyList<WorkspaceTabContext> Removed,
    IReadOnlyList<WorkspaceTabContext> Modified,
    bool ActiveTabChanged)
{
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0 || ActiveTabChanged;
}

public sealed record WorkspaceTabSnapshotDocument(
    string ProjectKey,
    string ActiveTabId,
    IReadOnlyList<WorkspaceTabContext> Tabs);

/// <summary>
/// Pure Avalonia-free domain service owning workspace tab serialization, debounced/atomic disk persistence,
/// session recovery mapping, restore normalization, tooltip/key helpers, and snapshot diff/merge logic.
/// </summary>
public sealed class WorkspaceTabPersistenceService : IDisposable
{
    public const string DefaultProjectKey = "default-workspace";

    private static readonly JsonSerializerOptions SnapshotSerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed record PendingTabSaveSnapshot(
        string ProjectKey,
        List<WorkspaceTabContext> Tabs,
        string ActiveTabId);

    private readonly WorkspaceProductivityStore? _store;
    private readonly object _saveSync = new();
    private PendingTabSaveSnapshot? _pendingSaveSnapshot;
    private CancellationTokenSource? _saveDelayCts;
    private Task? _backgroundSaveTask;
    private long _saveDueTickMs;
    private int _activeFlushWaiters;
    private int _completedBackgroundSaveCount;
    private TimeSpan _saveDebounceDelay = TimeSpan.FromMilliseconds(120);
    private bool _hadPersistedTabsForActiveProject;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public WorkspaceTabPersistenceService(WorkspaceProductivityStore? store = null)
    {
        _store = store;
    }

    public bool HasBackingStore => _store != null;

    internal TimeSpan SaveDebounceDelay
    {
        get => _saveDebounceDelay;
        set => _saveDebounceDelay = value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    internal int CompletedBackgroundSaveCount => Volatile.Read(ref _completedBackgroundSaveCount);

    internal bool HasPendingBackgroundSave
    {
        get
        {
            lock (_saveSync)
            {
                return _pendingSaveSnapshot != null || (_backgroundSaveTask != null && !_backgroundSaveTask.IsCompleted);
            }
        }
    }

    public static string NormalizeProjectKey(string? projectKey)
    {
        return string.IsNullOrWhiteSpace(projectKey)
            ? DefaultProjectKey
            : WorkspaceProductivityStore.NormalizeProjectKey(projectKey);
    }

    public ProjectWorkspaceTabsState? LoadForProject(string projectKey)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        FlushPendingSave();

        var normalizedKey = NormalizeProjectKey(projectKey);
        if (_store != null)
        {
            var persisted = _store.GetProjectWorkspaceTabsState(normalizedKey);
            if (persisted.Tabs.Count > 0)
            {
                _hadPersistedTabsForActiveProject = true;
                return persisted;
            }
        }

        _hadPersistedTabsForActiveProject = false;
        return null;
    }

    public void SaveImmediate(string projectKey, List<WorkspaceTabContext> contexts, string activeTabId, bool shouldPersistState)
    {
        if (IsDisposed || _store == null)
        {
            return;
        }

        if (!shouldPersistState && !_hadPersistedTabsForActiveProject)
        {
            FlushPendingSave();
            return;
        }

        _hadPersistedTabsForActiveProject = shouldPersistState;

        Task? activeTask;
        CancellationTokenSource? delayCtsToCancel;
        lock (_saveSync)
        {
            if (_pendingSaveSnapshot != null
                && string.Equals(_pendingSaveSnapshot.ProjectKey, projectKey, StringComparison.OrdinalIgnoreCase))
            {
                _pendingSaveSnapshot = null;
            }

            _activeFlushWaiters++;
            _saveDueTickMs = 0;
            delayCtsToCancel = _saveDelayCts;
            _saveDelayCts = null;
            activeTask = _backgroundSaveTask;
        }

        try
        {
            CancelDelayCts(delayCtsToCancel);
            if (activeTask != null)
            {
                try
                {
                    activeTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Background workspace tab save failed before immediate save: {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_saveSync)
            {
                _activeFlushWaiters--;
            }
        }
        _store.SaveProjectWorkspaceTabsState(projectKey, contexts, activeTabId);
    }

    public void ScheduleSave(string projectKey, List<WorkspaceTabContext> contexts, string activeTabId, bool shouldPersistState)
    {
        if (IsDisposed || _store == null)
        {
            return;
        }

        if (!shouldPersistState && !_hadPersistedTabsForActiveProject)
        {
            return;
        }

        var snapshot = new PendingTabSaveSnapshot(projectKey, contexts, activeTabId);
        _hadPersistedTabsForActiveProject = shouldPersistState;

        lock (_saveSync)
        {
            if (IsDisposed)
            {
                return;
            }

            _pendingSaveSnapshot = snapshot;
            var delayMs = (long)Math.Max(0, _saveDebounceDelay.TotalMilliseconds);
            _saveDueTickMs = Environment.TickCount64 + delayMs;
            if (_backgroundSaveTask == null || _backgroundSaveTask.IsCompleted)
            {
                var task = Task.Run(RunBackgroundSaveLoopAsync);
                _backgroundSaveTask = task;
                AsyncTaskObserver.Observe(task, "workspace-tab-persistence");
            }
        }
    }

    public void FlushPendingSave()
    {
        if (_store == null)
        {
            return;
        }

        Task? activeTask;
        CancellationTokenSource? delayCtsToCancel;
        lock (_saveSync)
        {
            _activeFlushWaiters++;
            _saveDueTickMs = 0;
            delayCtsToCancel = _saveDelayCts;
            _saveDelayCts = null;
            activeTask = _backgroundSaveTask;
        }

        try
        {
            CancelDelayCts(delayCtsToCancel);
            if (activeTask != null)
            {
                try
                {
                    activeTask.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Background workspace tab save failed during flush: {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_saveSync)
            {
                _activeFlushWaiters--;
            }
        }

        PendingTabSaveSnapshot? remaining;
        lock (_saveSync)
        {
            remaining = _pendingSaveSnapshot;
            _pendingSaveSnapshot = null;
        }

        if (remaining != null)
        {
            try
            {
                _store.SaveProjectWorkspaceTabsState(remaining.ProjectKey, remaining.Tabs, remaining.ActiveTabId);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to flush workspace tabs for '{remaining.ProjectKey}': {ex.Message}");
            }
        }
    }

    public async Task FlushPendingSaveAsync(CancellationToken cancellationToken = default)
    {
        if (_store == null)
        {
            return;
        }

        Task? activeTask;
        CancellationTokenSource? delayCtsToCancel;
        lock (_saveSync)
        {
            _activeFlushWaiters++;
            _saveDueTickMs = 0;
            delayCtsToCancel = _saveDelayCts;
            _saveDelayCts = null;
            activeTask = _backgroundSaveTask;
        }

        try
        {
            CancelDelayCts(delayCtsToCancel);
            if (activeTask != null)
            {
                try
                {
                    await activeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Background workspace tab save failed during async flush: {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_saveSync)
            {
                _activeFlushWaiters--;
            }
        }

        PendingTabSaveSnapshot? remaining;
        lock (_saveSync)
        {
            remaining = _pendingSaveSnapshot;
            _pendingSaveSnapshot = null;
        }

        if (remaining != null)
        {
            await Task.Run(() =>
            {
                try
                {
                    _store.SaveProjectWorkspaceTabsState(remaining.ProjectKey, remaining.Tabs, remaining.ActiveTabId);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to flush workspace tabs for '{remaining.ProjectKey}': {ex.Message}");
                }
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunBackgroundSaveLoopAsync()
    {
        CancellationTokenSource? ownedDelayCts = null;
        try
        {
            while (true)
            {
                CancellationToken delayToken;
                CancellationTokenSource? previousDelayCts = null;
                CancellationTokenSource? nextDelayCts = null;
                long remainingMs;
                lock (_saveSync)
                {
                    if (_pendingSaveSnapshot == null)
                    {
                        _backgroundSaveTask = null;
                        previousDelayCts = _saveDelayCts;
                        _saveDelayCts = null;
                        remainingMs = -1;
                        delayToken = CancellationToken.None;
                    }
                    else
                    {
                        remainingMs = (_activeFlushWaiters > 0 || IsDisposed)
                            ? 0
                            : _saveDueTickMs - Environment.TickCount64;
                        if (remainingMs > 0)
                        {
                            previousDelayCts = _saveDelayCts;
                            nextDelayCts = new CancellationTokenSource();
                            _saveDelayCts = nextDelayCts;
                            delayToken = nextDelayCts.Token;
                        }
                        else
                        {
                            delayToken = CancellationToken.None;
                        }
                    }
                }

                if (previousDelayCts != null)
                {
                    CancelDelayCts(previousDelayCts);
                    DisposeDelayCts(previousDelayCts);
                    if (ReferenceEquals(previousDelayCts, ownedDelayCts))
                    {
                        ownedDelayCts = null;
                    }
                }

                if (nextDelayCts != null)
                {
                    if (ownedDelayCts != null && !ReferenceEquals(ownedDelayCts, nextDelayCts))
                    {
                        DisposeDelayCts(ownedDelayCts);
                    }

                    ownedDelayCts = nextDelayCts;
                }

                if (remainingMs < 0)
                {
                    return;
                }

                if (remainingMs > 0)
                {
                    try
                    {
                        await Task.Delay((int)Math.Min(remainingMs, int.MaxValue), delayToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    finally
                    {
                        if (nextDelayCts != null)
                        {
                            lock (_saveSync)
                            {
                                if (ReferenceEquals(_saveDelayCts, nextDelayCts))
                                {
                                    _saveDelayCts = null;
                                }
                            }

                            DisposeDelayCts(nextDelayCts);
                            if (ReferenceEquals(ownedDelayCts, nextDelayCts))
                            {
                                ownedDelayCts = null;
                            }
                        }
                    }
                    continue;
                }

                PendingTabSaveSnapshot? toWrite;
                lock (_saveSync)
                {
                    if (_pendingSaveSnapshot == null)
                    {
                        _backgroundSaveTask = null;
                        return;
                    }

                    if (_activeFlushWaiters == 0 && !IsDisposed && _saveDueTickMs - Environment.TickCount64 > 0)
                    {
                        continue;
                    }

                    toWrite = _pendingSaveSnapshot;
                    _pendingSaveSnapshot = null;
                }

                try
                {
                    _store!.SaveProjectWorkspaceTabsState(toWrite.ProjectKey, toWrite.Tabs, toWrite.ActiveTabId);
                    Interlocked.Increment(ref _completedBackgroundSaveCount);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to persist workspace tabs for '{toWrite.ProjectKey}': {ex.Message}");
                }
            }
        }
        finally
        {
            if (ownedDelayCts != null)
            {
                lock (_saveSync)
                {
                    if (ReferenceEquals(_saveDelayCts, ownedDelayCts))
                    {
                        _saveDelayCts = null;
                    }
                }

                DisposeDelayCts(ownedDelayCts);
            }
        }
    }

    private static void CancelDelayCts(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DisposeDelayCts(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static WorkspaceTabRestorePlan BuildRestorePlan(
        IList<WorkspaceTabContext> rawContexts,
        string? activeTabId)
    {
        ArgumentNullException.ThrowIfNull(rawContexts);

        // Keep pinned tabs grouped at the start while preserving relative ordering.
        var pinned = new List<WorkspaceTabContext>();
        var unpinned = new List<WorkspaceTabContext>(rawContexts.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawContexts.Count; i++)
        {
            var clean = rawContexts[i].Normalize();
            if (!seenIds.Add(clean.TabId))
            {
                clean.TabId = Guid.NewGuid().ToString("N");
                seenIds.Add(clean.TabId);
            }

            if (clean.IsPinned)
            {
                pinned.Add(clean);
            }
            else
            {
                unpinned.Add(clean);
            }
        }

        var ordered = new List<WorkspaceTabContext>(pinned.Count + unpinned.Count);
        ordered.AddRange(pinned);
        ordered.AddRange(unpinned);

        var trimmedActiveId = (activeTabId ?? string.Empty).Trim();
        var activeIndex = -1;
        var markedActiveFallbackIndex = -1;

        for (var i = 0; i < ordered.Count; i++)
        {
            var ctx = ordered[i];
            var wasMarkedActive = ctx.IsActive;
            ctx.IsActive = false;

            if (!string.IsNullOrEmpty(trimmedActiveId)
                && string.Equals(ctx.TabId, trimmedActiveId, StringComparison.OrdinalIgnoreCase))
            {
                activeIndex = i;
            }
            else if (markedActiveFallbackIndex < 0 && wasMarkedActive)
            {
                markedActiveFallbackIndex = i;
            }
        }

        if (activeIndex < 0)
        {
            activeIndex = markedActiveFallbackIndex >= 0
                ? markedActiveFallbackIndex
                : (ordered.Count > 0 ? 0 : -1);
        }

        return new WorkspaceTabRestorePlan(ordered, activeIndex);
    }

    public static WorkspaceTabContext CreateDefaultTabContext(
        WorkspaceLeftTab leftTab = WorkspaceLeftTab.AssetList,
        bool isActive = false)
    {
        var now = DateTime.UtcNow;
        return new WorkspaceTabContext
        {
            TabId = Guid.NewGuid().ToString("N"),
            ActiveLeftTab = leftTab,
            ActiveRightTab = WorkspaceRightTab.Preview,
            IsActive = isActive,
            OpenedUtc = now,
            LastActivatedUtc = now
        };
    }

    public static WorkspaceTabContext CreateDuplicatedTabContext(WorkspaceTabContext source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var clone = source.Clone();
        var now = DateTime.UtcNow;
        clone.TabId = Guid.NewGuid().ToString("N");
        clone.IsPinned = false;
        clone.IsActive = false;
        clone.OpenedUtc = now;
        clone.LastActivatedUtc = now;
        return clone;
    }

    public static WorkspaceTabContext PrepareReopenedTabContext(
        WorkspaceTabContext closedContext,
        Func<string, bool> tabIdExists)
    {
        ArgumentNullException.ThrowIfNull(closedContext);
        ArgumentNullException.ThrowIfNull(tabIdExists);

        var reopened = closedContext.Clone();
        if (tabIdExists(reopened.TabId))
        {
            reopened.TabId = Guid.NewGuid().ToString("N");
        }

        reopened.IsPinned = false;
        reopened.IsActive = false;
        reopened.LastActivatedUtc = DateTime.UtcNow;
        return reopened;
    }

    public static string SerializeSnapshotToJson(string projectKey, string activeTabId, IReadOnlyList<WorkspaceTabContext> tabs)
    {
        var doc = new WorkspaceTabSnapshotDocument(
            ProjectKey: NormalizeProjectKey(projectKey),
            ActiveTabId: (activeTabId ?? string.Empty).Trim(),
            Tabs: tabs?.Select(static t => t.Clone()).ToArray() ?? Array.Empty<WorkspaceTabContext>());
        return JsonSerializer.Serialize(doc, SnapshotSerializerOptions);
    }

    public static WorkspaceTabSnapshotDocument? DeserializeSnapshotFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var doc = JsonSerializer.Deserialize<WorkspaceTabSnapshotDocument>(json, SnapshotSerializerOptions);
            if (doc == null)
            {
                return null;
            }

            var normalizedTabs = doc.Tabs?
                .Where(static t => t != null)
                .Select(static t => t.Normalize())
                .ToArray() ?? Array.Empty<WorkspaceTabContext>();

            return new WorkspaceTabSnapshotDocument(
                ProjectKey: NormalizeProjectKey(doc.ProjectKey),
                ActiveTabId: (doc.ActiveTabId ?? string.Empty).Trim(),
                Tabs: normalizedTabs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string SerializeMultiSessionSnapshotToJson(MultiSessionRecoverySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var normalized = snapshot.Normalize();
        return JsonSerializer.Serialize(normalized, SnapshotSerializerOptions);
    }

    public static MultiSessionRecoverySnapshot? DeserializeMultiSessionSnapshotFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<MultiSessionRecoverySnapshot>(json, SnapshotSerializerOptions);
            return parsed?.Normalize();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void ApplyToSessionRecoveryState(
        SessionRecoveryState state,
        IReadOnlyList<WorkspaceTabContext> tabs,
        string? activeTabId)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.OpenTabs = tabs?.Select(static t => t.Clone()).ToList() ?? new List<WorkspaceTabContext>();
        state.ActiveTabId = (activeTabId ?? string.Empty).Trim();
    }

    public static (IReadOnlyList<WorkspaceTabContext> Tabs, string ActiveTabId)? ExtractFromSessionRecoveryState(
        SessionRecoveryState? state)
    {
        if (state?.OpenTabs == null || state.OpenTabs.Count == 0)
        {
            return null;
        }

        return (state.OpenTabs.Where(static t => t != null).Select(static t => t.Clone()).ToList(),
            (state.ActiveTabId ?? string.Empty).Trim());
    }

    public static WorkspaceTabSnapshotDiff ComputeSnapshotDiff(
        IReadOnlyList<WorkspaceTabContext> previousTabs,
        string? previousActiveTabId,
        IReadOnlyList<WorkspaceTabContext> nextTabs,
        string? nextActiveTabId)
    {
        var prevMap = new Dictionary<string, WorkspaceTabContext>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < previousTabs.Count; i++)
        {
            var ctx = previousTabs[i];
            if (!string.IsNullOrWhiteSpace(ctx.TabId))
            {
                prevMap[ctx.TabId] = ctx;
            }
        }

        var nextMap = new Dictionary<string, WorkspaceTabContext>(StringComparer.OrdinalIgnoreCase);
        var added = new List<WorkspaceTabContext>();
        var modified = new List<WorkspaceTabContext>();

        for (var i = 0; i < nextTabs.Count; i++)
        {
            var next = nextTabs[i];
            if (!string.IsNullOrWhiteSpace(next.TabId))
            {
                nextMap[next.TabId] = next;
            }

            if (!prevMap.TryGetValue(next.TabId, out var prev))
            {
                added.Add(next.Clone());
            }
            else if (!AreContextsEquivalent(prev, next))
            {
                modified.Add(next.Clone());
            }
        }

        var removed = new List<WorkspaceTabContext>();
        for (var i = 0; i < previousTabs.Count; i++)
        {
            var prev = previousTabs[i];
            if (!nextMap.ContainsKey(prev.TabId))
            {
                removed.Add(prev.Clone());
            }
        }

        var activeChanged = !string.Equals(
            (previousActiveTabId ?? string.Empty).Trim(),
            (nextActiveTabId ?? string.Empty).Trim(),
            StringComparison.OrdinalIgnoreCase);

        return new WorkspaceTabSnapshotDiff(added, removed, modified, activeChanged);
    }

    public static List<WorkspaceTabContext> MergeTabSnapshots(
        IReadOnlyList<WorkspaceTabContext> baseTabs,
        IReadOnlyList<WorkspaceTabContext> incomingTabs)
    {
        var merged = new List<WorkspaceTabContext>(baseTabs.Count + incomingTabs.Count);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < baseTabs.Count; i++)
        {
            var clean = baseTabs[i].Normalize();
            if (!indexById.ContainsKey(clean.TabId))
            {
                indexById[clean.TabId] = merged.Count;
                merged.Add(clean);
            }
        }

        for (var i = 0; i < incomingTabs.Count; i++)
        {
            var clean = incomingTabs[i].Normalize();
            if (indexById.TryGetValue(clean.TabId, out var existingIndex))
            {
                var existing = merged[existingIndex];
                if (clean.LastActivatedUtc >= existing.LastActivatedUtc)
                {
                    if (clean.ExtendedState == null
                        && existing.ExtendedState != null
                        && clean.ContentKind == existing.ContentKind
                        && string.Equals(clean.AssetUniqueId, existing.AssetUniqueId, StringComparison.OrdinalIgnoreCase))
                    {
                        clean.ExtendedState = existing.ExtendedState.Clone();
                    }

                    merged[existingIndex] = clean;
                }
            }
            else
            {
                indexById[clean.TabId] = merged.Count;
                merged.Add(clean);
            }
        }

        var plan = BuildRestorePlan(merged, activeTabId: null);
        return new List<WorkspaceTabContext>(plan.OrderedContexts);
    }

    public static bool AreContextsEquivalent(WorkspaceTabContext left, WorkspaceTabContext right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return string.Equals(left.TabId, right.TabId, StringComparison.OrdinalIgnoreCase)
            && left.ContentKind == right.ContentKind
            && string.Equals(left.Title, right.Title, StringComparison.Ordinal)
            && string.Equals(left.Subtitle, right.Subtitle, StringComparison.Ordinal)
            && string.Equals(left.AssetUniqueId, right.AssetUniqueId, StringComparison.OrdinalIgnoreCase)
            && left.PathId == right.PathId
            && string.Equals(left.SerializedFileName, right.SerializedFileName, StringComparison.OrdinalIgnoreCase)
            && left.ActiveRightTab == right.ActiveRightTab
            && left.ActiveLeftTab == right.ActiveLeftTab
            && string.Equals(left.SearchQuery, right.SearchQuery, StringComparison.Ordinal)
            && left.IsPinned == right.IsPinned
            && string.Equals(left.HierarchyNodeName, right.HierarchyNodeName, StringComparison.Ordinal)
            && left.HierarchyNodePathId == right.HierarchyNodePathId
            && string.Equals(left.HierarchySceneFileName, right.HierarchySceneFileName, StringComparison.OrdinalIgnoreCase)
            && AreScene3DStatesEquivalent(left.Scene3DState, right.Scene3DState)
            && WorkspaceTabExtendedState.AreEqual(left.ExtendedState, right.ExtendedState);
    }

    private static bool AreScene3DStatesEquivalent(WorkspaceTabScene3DState? left, WorkspaceTabScene3DState? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;
        return string.Equals(left.SceneCacheKey, right.SceneCacheKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.SceneSerializedFileName, right.SceneSerializedFileName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.SceneTitle, right.SceneTitle, StringComparison.Ordinal)
            && left.TargetNodePathId == right.TargetNodePathId
            && left.EntireScene == right.EntireScene
            && left.HasCameraPose == right.HasCameraPose
            && MathF.Abs(left.CameraPosX - right.CameraPosX) <= 1e-4f
            && MathF.Abs(left.CameraPosY - right.CameraPosY) <= 1e-4f
            && MathF.Abs(left.CameraPosZ - right.CameraPosZ) <= 1e-4f
            && MathF.Abs(left.CameraYaw - right.CameraYaw) <= 1e-4f
            && MathF.Abs(left.CameraPitch - right.CameraPitch) <= 1e-4f
            && left.IsShaderViewEnabled == right.IsShaderViewEnabled
            && left.SelectedDisplayModeIndex == right.SelectedDisplayModeIndex
            && left.UseSceneLights == right.UseSceneLights
            && left.ShowRenderers == right.ShowRenderers
            && left.ShowColliders == right.ShowColliders
            && left.ShowTriggers == right.ShowTriggers
            && left.ShowInactiveObjects == right.ShowInactiveObjects
            && left.VisibleLayerMask == right.VisibleLayerMask
            && left.SelectedMeshDebugModeIndex == right.SelectedMeshDebugModeIndex
            && left.ShowVolumeOverlay == right.ShowVolumeOverlay
            && left.ShowCameraOverlay == right.ShowCameraOverlay
            && left.ShowLightOverlay == right.ShowLightOverlay
            && left.EnableShadows == right.EnableShadows
            && left.EnableSkybox == right.EnableSkybox
            && left.EnableSceneFog == right.EnableSceneFog
            && left.Uses2DRenderer == right.Uses2DRenderer;
    }

    public static string BuildSubtitle(string? assetType, string? serializedFileName)
    {
        var type = (assetType ?? string.Empty).Trim();
        var file = (serializedFileName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(file))
        {
            return $"{type} • {file}";
        }

        return !string.IsNullOrEmpty(type) ? type : file;
    }

    public static string ComputeAssetLookupKey(
        WorkspaceTabContentKind contentKind,
        string? assetUniqueId,
        long pathId,
        string? serializedFileName)
    {
        if (contentKind == WorkspaceTabContentKind.Scene3D
            || contentKind == WorkspaceTabContentKind.SceneHierarchyNode)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(assetUniqueId))
        {
            return assetUniqueId.Trim();
        }

        if (pathId != 0)
        {
            return $"{(serializedFileName ?? string.Empty).Trim()}#{pathId.ToString(CultureInfo.InvariantCulture)}";
        }

        return string.Empty;
    }

    public static string ComputeAssetLookupKey(WorkspaceTabContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ComputeAssetLookupKey(context.ContentKind, context.AssetUniqueId, context.PathId, context.SerializedFileName);
    }

    public static bool MatchesScene3DTarget(WorkspaceTabScene3DState? current, WorkspaceTabScene3DState? other)
    {
        if (current == null || !current.HasIdentity || other == null || !other.HasIdentity)
        {
            return false;
        }

        if (current.EntireScene != other.EntireScene
            || current.TargetNodePathId != other.TargetNodePathId)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(current.SceneCacheKey)
            && !string.IsNullOrWhiteSpace(other.SceneCacheKey))
        {
            return string.Equals(current.SceneCacheKey, other.SceneCacheKey, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(current.SceneSerializedFileName)
            && !string.IsNullOrWhiteSpace(other.SceneSerializedFileName))
        {
            return string.Equals(current.SceneSerializedFileName, other.SceneSerializedFileName, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(current.SceneTitle)
            && string.Equals(current.SceneTitle, other.SceneTitle, StringComparison.OrdinalIgnoreCase);
    }

    public static bool HistoryEntriesEqual(WorkspaceTabHistoryEntry left, WorkspaceTabHistoryEntry right)
    {
        if (!string.IsNullOrWhiteSpace(left.AssetUniqueId) && !string.IsNullOrWhiteSpace(right.AssetUniqueId))
        {
            return string.Equals(left.AssetUniqueId, right.AssetUniqueId, StringComparison.OrdinalIgnoreCase);
        }

        return left.PathId != 0
            && left.PathId == right.PathId
            && string.Equals(left.SerializedFileName, right.SerializedFileName, StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveDisplayTitle(
        string title,
        WorkspaceTabContentKind contentKind,
        WorkspaceTabScene3DState? scene3DState,
        string hierarchyNodeName,
        string fallbackNewTabLabel)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            return title;
        }

        if (contentKind == WorkspaceTabContentKind.Scene3D && scene3DState != null)
        {
            if (!string.IsNullOrWhiteSpace(scene3DState.SceneTitle))
            {
                return scene3DState.SceneTitle;
            }

            if (!string.IsNullOrWhiteSpace(scene3DState.TargetNodeName))
            {
                return scene3DState.TargetNodeName;
            }
        }

        if (contentKind == WorkspaceTabContentKind.SceneHierarchyNode
            && !string.IsNullOrWhiteSpace(hierarchyNodeName))
        {
            return hierarchyNodeName;
        }

        return fallbackNewTabLabel;
    }

    public static string BuildTabTooltip(
        string displayTitle,
        WorkspaceTabContentKind contentKind,
        WorkspaceTabScene3DState? scene3DState,
        string subtitle,
        string assetType,
        string serializedFileName,
        long pathId,
        string hierarchySceneFileName,
        long hierarchyNodePathId,
        bool isPinned,
        string pinStatusLabel)
    {
        var sb = new StringBuilder(64);
        sb.Append(displayTitle);
        if (contentKind == WorkspaceTabContentKind.Scene3D && scene3DState != null)
        {
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                sb.Append('\n').Append(subtitle);
            }
            else
            {
                sb.Append("\nScene 3D");
            }

            if (!string.IsNullOrWhiteSpace(scene3DState.SceneSerializedFileName))
            {
                sb.Append(" • ").Append(scene3DState.SceneSerializedFileName);
            }

            if (!scene3DState.EntireScene && scene3DState.TargetNodePathId != 0)
            {
                sb.Append("\nPathID: ").Append(scene3DState.TargetNodePathId.ToString(CultureInfo.InvariantCulture));
            }
        }
        else if (contentKind == WorkspaceTabContentKind.SceneHierarchyNode)
        {
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                sb.Append('\n').Append(subtitle);
            }
            else if (!string.IsNullOrWhiteSpace(hierarchySceneFileName))
            {
                sb.Append("\nScene Hierarchy • ").Append(hierarchySceneFileName);
            }
            else
            {
                sb.Append("\nScene Hierarchy");
            }

            if (hierarchyNodePathId != 0)
            {
                sb.Append("\nPathID: ").Append(hierarchyNodePathId.ToString(CultureInfo.InvariantCulture));
            }
        }
        else if (!string.IsNullOrWhiteSpace(subtitle))
        {
            sb.Append('\n').Append(subtitle);
        }
        else if (!string.IsNullOrWhiteSpace(assetType) || !string.IsNullOrWhiteSpace(serializedFileName))
        {
            sb.Append('\n');
            if (!string.IsNullOrWhiteSpace(assetType))
            {
                sb.Append(assetType);
                if (!string.IsNullOrWhiteSpace(serializedFileName))
                {
                    sb.Append(" • ");
                }
            }

            if (!string.IsNullOrWhiteSpace(serializedFileName))
            {
                sb.Append(serializedFileName);
            }
        }

        if (contentKind != WorkspaceTabContentKind.Scene3D
            && contentKind != WorkspaceTabContentKind.SceneHierarchyNode
            && pathId != 0)
        {
            sb.Append("\nPathID: ").Append(pathId.ToString(CultureInfo.InvariantCulture));
        }

        if (isPinned)
        {
            sb.Append('\n').Append(pinStatusLabel);
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_saveSync)
        {
            _activeFlushWaiters++;
        }

        try
        {
            FlushPendingSave();
            CancellationTokenSource? delayCtsToCancel;
            lock (_saveSync)
            {
                delayCtsToCancel = _saveDelayCts;
                _saveDelayCts = null;
            }
            CancelDelayCts(delayCtsToCancel);
        }
        finally
        {
            lock (_saveSync)
            {
                _activeFlushWaiters--;
            }
        }
    }
}
