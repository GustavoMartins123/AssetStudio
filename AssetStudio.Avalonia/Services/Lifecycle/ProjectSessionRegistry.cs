#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Lifecycle;

public sealed record ManagedProjectSessionSnapshot(
    string SessionId,
    string ProjectKey,
    string ProjectRootPath,
    bool IsLazyMode,
    int SessionOrder,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime LastActivatedAtUtc,
    string ActiveTabId,
    IReadOnlyList<WorkspaceTabContext> Tabs,
    IReadOnlyList<WorkspaceTabStateSnapshot> TabSnapshots);

public sealed record MultiSessionWorkspaceSnapshot(
    DateTime CapturedAtUtc,
    string? ActiveSessionId,
    IReadOnlyList<ManagedProjectSessionSnapshot> Sessions);

public sealed class ActiveProjectSessionChangedEventArgs : EventArgs
{
    public ActiveProjectSessionChangedEventArgs(
        ManagedProjectSession? previousSession,
        ManagedProjectSession? currentSession)
    {
        PreviousSession = previousSession;
        CurrentSession = currentSession;
    }

    public ManagedProjectSession? PreviousSession { get; }

    public ManagedProjectSession? CurrentSession { get; }
}

public sealed class ProjectSessionClosedEventArgs : EventArgs
{
    public ProjectSessionClosedEventArgs(
        ManagedProjectSession closedSession,
        ManagedProjectSession? nextActiveSession)
    {
        ClosedSession = closedSession ?? throw new ArgumentNullException(nameof(closedSession));
        NextActiveSession = nextActiveSession;
    }

    public ManagedProjectSession ClosedSession { get; }

    public ManagedProjectSession? NextActiveSession { get; }
}

public sealed class ProjectSessionsReorderedEventArgs : EventArgs
{
    public ProjectSessionsReorderedEventArgs(
        string movedSessionId,
        int oldIndex,
        int newIndex,
        IReadOnlyList<ManagedProjectSession> orderedSessions)
    {
        MovedSessionId = movedSessionId ?? string.Empty;
        OldIndex = oldIndex;
        NewIndex = newIndex;
        OrderedSessions = orderedSessions ?? Array.Empty<ManagedProjectSession>();
    }

    public string MovedSessionId { get; }

    public int OldIndex { get; }

    public int NewIndex { get; }

    public IReadOnlyList<ManagedProjectSession> OrderedSessions { get; }
}

/// <summary>
/// Isolated multi-project session entry pairing a <see cref="ProjectSessionScope"/>, its
/// <see cref="WorkspaceScope"/>, and an optional ref-counted <see cref="RenderDeviceScope"/> lease.
/// </summary>
public sealed class ManagedProjectSession : IDisposable, IAsyncDisposable
{
    private int _disposed;

    public ManagedProjectSession(
        ProjectSessionScope projectSession,
        WorkspaceScope workspace,
        SharedResourceLease<RenderDeviceScope>? renderDeviceLease,
        int sessionOrder,
        bool isActive,
        DateTime createdAtUtc)
    {
        ProjectSession = projectSession ?? throw new ArgumentNullException(nameof(projectSession));
        Workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        RenderDeviceLease = renderDeviceLease;
        SessionOrder = Math.Max(0, sessionOrder);
        IsActive = isActive;
        CreatedAtUtc = createdAtUtc.Kind == DateTimeKind.Utc ? createdAtUtc : createdAtUtc.ToUniversalTime();
        LastActivatedAtUtc = CreatedAtUtc;
    }

    public string SessionId => ProjectSession.SessionId;

    public long SessionGeneration => ProjectSession.SessionGeneration;

    public string ProjectKey => ProjectSession.ProjectKey;

    public string ProjectRootPath => ProjectSession.ProjectRootPath;

    public ProjectSessionScope ProjectSession { get; }

    public WorkspaceScope Workspace { get; }

    public SharedResourceLease<RenderDeviceScope>? RenderDeviceLease { get; }

    public int SessionOrder { get; internal set; }

    public bool IsActive { get; internal set; }

    public DateTime CreatedAtUtc { get; }

    public DateTime LastActivatedAtUtc { get; internal set; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || ProjectSession.IsDisposed;

    public ExecutionContextToken CreateExecutionToken(long requestGeneration = 0L, string operationId = "")
    {
        var activeTab = Workspace.ActiveTabScope;
        return ProjectSession.CreateExecutionToken(
            tabId: activeTab?.TabId ?? string.Empty,
            tabGeneration: activeTab?.TabGeneration ?? 0L,
            requestGeneration: requestGeneration,
            operationId: operationId);
    }

    public ManagedProjectSessionSnapshot CaptureSnapshot()
    {
        var tabs = Workspace.Tabs.ExportTabContexts();
        var openTabScopes = Workspace.OpenTabScopes;
        var tabSnapshots = new List<WorkspaceTabStateSnapshot>(openTabScopes.Count);
        foreach (var tabScope in openTabScopes)
        {
            if (!tabScope.IsDisposed)
            {
                tabSnapshots.Add(tabScope.CaptureSnapshot());
            }
        }

        return new ManagedProjectSessionSnapshot(
            SessionId: SessionId,
            ProjectKey: ProjectKey,
            ProjectRootPath: ProjectRootPath,
            IsLazyMode: ProjectSession.IsLazyMode,
            SessionOrder: SessionOrder,
            IsActive: IsActive,
            CreatedAtUtc: CreatedAtUtc,
            LastActivatedAtUtc: LastActivatedAtUtc,
            ActiveTabId: Workspace.Tabs.ActiveTabId,
            Tabs: tabs,
            TabSnapshots: tabSnapshots);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IsActive = false;
        DisposeSafely(RenderDeviceLease);
        DisposeSafely(Workspace);
        DisposeSafely(ProjectSession);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IsActive = false;
        DisposeSafely(RenderDeviceLease);
        try
        {
            await Workspace.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await ProjectSession.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void DisposeSafely(IDisposable? disposable)
    {
        if (disposable == null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch
        {
        }
    }
}

/// <summary>
/// Pure, UI-independent multi-project session registry managing multiple simultaneous isolated
/// project contexts, deterministic active-session switching, reordering, selective teardown,
/// and multi-session snapshot capture.
/// </summary>
public sealed class ProjectSessionRegistry : IDisposable, IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly ApplicationScope _applicationScope;
    private readonly Func<ProjectSessionScopeOptions?, ProjectSessionScope> _projectSessionFactory;
    private readonly Func<ProjectSessionScope, WorkspaceScope> _workspaceFactory;
    private readonly Func<string, SharedResourceLease<RenderDeviceScope>?>? _renderDeviceLeaseFactory;
    private readonly List<ManagedProjectSession> _sessions = new();
    private ManagedProjectSession? _activeSession;
    private int _disposed;

    public ProjectSessionRegistry(
        ApplicationScope applicationScope,
        Func<ProjectSessionScopeOptions?, ProjectSessionScope> projectSessionFactory,
        Func<ProjectSessionScope, WorkspaceScope> workspaceFactory,
        Func<string, SharedResourceLease<RenderDeviceScope>?>? renderDeviceLeaseFactory = null)
    {
        _applicationScope = applicationScope ?? throw new ArgumentNullException(nameof(applicationScope));
        _projectSessionFactory = projectSessionFactory ?? throw new ArgumentNullException(nameof(projectSessionFactory));
        _workspaceFactory = workspaceFactory ?? throw new ArgumentNullException(nameof(workspaceFactory));
        _renderDeviceLeaseFactory = renderDeviceLeaseFactory;
    }

    public event Action<ActiveProjectSessionChangedEventArgs>? ActiveSessionChanged;

    public event Action<ProjectSessionClosedEventArgs>? SessionClosed;

    public event Action<ProjectSessionsReorderedEventArgs>? SessionsReordered;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ManagedProjectSession? ActiveSession
    {
        get
        {
            lock (_lock)
            {
                return _activeSession;
            }
        }
    }

    public IReadOnlyList<ManagedProjectSession> Sessions
    {
        get
        {
            lock (_lock)
            {
                return _sessions.Count == 0
                    ? Array.Empty<ManagedProjectSession>()
                    : _sessions.ToArray();
            }
        }
    }

    public int SessionCount
    {
        get
        {
            lock (_lock)
            {
                return _sessions.Count;
            }
        }
    }

    public ManagedProjectSession OpenSession(
        ProjectSessionScopeOptions? options = null,
        bool activate = true,
        bool acquireRenderDeviceLease = true,
        Action<ManagedProjectSession>? onDeactivating = null,
        Action<ManagedProjectSession>? onActivated = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        ProjectSessionScope? projectSession = null;
        WorkspaceScope? workspace = null;
        SharedResourceLease<RenderDeviceScope>? renderLease = null;

        try
        {
            projectSession = _projectSessionFactory(options);
            workspace = _workspaceFactory(projectSession);
            if (acquireRenderDeviceLease && _renderDeviceLeaseFactory != null)
            {
                renderLease = _renderDeviceLeaseFactory(projectSession.SessionId);
            }
        }
        catch
        {
            try { renderLease?.Dispose(); } catch { }
            try { workspace?.Dispose(); } catch { }
            try { projectSession?.Dispose(); } catch { }
            throw;
        }

        var now = _applicationScope.Clock.UtcNow;
        ManagedProjectSession created;
        ManagedProjectSession? previousActive = null;
        var shouldActivate = false;

        lock (_lock)
        {
            if (IsDisposed)
            {
                try { renderLease?.Dispose(); } catch { }
                try { workspace.Dispose(); } catch { }
                try { projectSession.Dispose(); } catch { }
                throw new ObjectDisposedException(nameof(ProjectSessionRegistry));
            }

            shouldActivate = activate || _activeSession == null;
            if (shouldActivate && _activeSession != null)
            {
                previousActive = _activeSession;
            }

            created = new ManagedProjectSession(
                projectSession: projectSession,
                workspace: workspace,
                renderDeviceLease: renderLease,
                sessionOrder: _sessions.Count,
                isActive: false,
                createdAtUtc: now);
            _sessions.Add(created);
            RenumberSessionOrderUnsafe();
        }

        if (shouldActivate)
        {
            if (previousActive != null && !previousActive.IsDisposed)
            {
                previousActive.Workspace.ActiveTabScope?.Suspend();
                onDeactivating?.Invoke(previousActive);
            }

            lock (_lock)
            {
                if (!created.IsDisposed && _sessions.Contains(created))
                {
                    if (previousActive != null)
                    {
                        previousActive.IsActive = false;
                    }

                    created.IsActive = true;
                    created.LastActivatedAtUtc = _applicationScope.Clock.UtcNow;
                    _activeSession = created;
                }
            }

            created.Workspace.ActiveTabScope?.Resume();
            onActivated?.Invoke(created);
            ActiveSessionChanged?.Invoke(new ActiveProjectSessionChangedEventArgs(previousActive, created));
        }
        else
        {
            created.Workspace.ActiveTabScope?.Suspend();
        }

        return created;
    }

    public bool TryGetSession(string? sessionId, [NotNullWhen(true)] out ManagedProjectSession? session)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            session = null;
            return false;
        }

        lock (_lock)
        {
            for (var i = 0; i < _sessions.Count; i++)
            {
                var candidate = _sessions[i];
                if (string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal) && !candidate.IsDisposed)
                {
                    session = candidate;
                    return true;
                }
            }

            session = null;
            return false;
        }
    }

    public ManagedProjectSession? FindByProjectKey(string? projectKey)
    {
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            return null;
        }

        var normalized = WorkspaceProductivityStore.NormalizeProjectKey(projectKey);
        lock (_lock)
        {
            for (var i = 0; i < _sessions.Count; i++)
            {
                var candidate = _sessions[i];
                if (!candidate.IsDisposed
                    && (string.Equals(candidate.ProjectKey, projectKey, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(candidate.ProjectKey, normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }

            return null;
        }
    }

    public bool ActivateSession(
        string sessionId,
        Action<ManagedProjectSession>? onDeactivating = null,
        Action<ManagedProjectSession>? onActivated = null)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        ManagedProjectSession? previous;
        ManagedProjectSession? target;

        lock (_lock)
        {
            target = FindSessionUnsafe(sessionId);
            if (target == null || target.IsDisposed)
            {
                return false;
            }

            if (ReferenceEquals(_activeSession, target))
            {
                return true;
            }

            previous = _activeSession;
        }

        if (previous != null && !previous.IsDisposed)
        {
            previous.Workspace.ActiveTabScope?.Suspend();
            onDeactivating?.Invoke(previous);
        }

        lock (_lock)
        {
            if (IsDisposed || target.IsDisposed || !_sessions.Contains(target))
            {
                return false;
            }

            if (_activeSession != null)
            {
                _activeSession.IsActive = false;
            }

            target.IsActive = true;
            target.LastActivatedAtUtc = _applicationScope.Clock.UtcNow;
            _activeSession = target;
        }

        target.Workspace.ActiveTabScope?.Resume();
        onActivated?.Invoke(target);
        ActiveSessionChanged?.Invoke(new ActiveProjectSessionChangedEventArgs(previous, target));
        return true;
    }

    public bool ReorderSession(int oldIndex, int newIndex)
    {
        if (IsDisposed)
        {
            return false;
        }

        string movedSessionId;
        IReadOnlyList<ManagedProjectSession> orderedSnapshot;

        lock (_lock)
        {
            if (oldIndex < 0 || oldIndex >= _sessions.Count || newIndex < 0 || newIndex >= _sessions.Count)
            {
                return false;
            }

            if (oldIndex == newIndex)
            {
                return false;
            }

            var item = _sessions[oldIndex];
            _sessions.RemoveAt(oldIndex);
            _sessions.Insert(newIndex, item);
            RenumberSessionOrderUnsafe();
            movedSessionId = item.SessionId;
            orderedSnapshot = _sessions.ToArray();
        }

        SessionsReordered?.Invoke(new ProjectSessionsReorderedEventArgs(movedSessionId, oldIndex, newIndex, orderedSnapshot));
        return true;
    }

    public bool ReorderSession(string sessionId, int targetIndex)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        int oldIndex;
        lock (_lock)
        {
            oldIndex = FindSessionIndexUnsafe(sessionId);
            if (oldIndex < 0 || targetIndex < 0 || targetIndex >= _sessions.Count)
            {
                return false;
            }
        }

        return ReorderSession(oldIndex, targetIndex);
    }

    public Task<bool> CloseSessionAsync(string sessionId)
        => CloseSessionAsync(sessionId, onClosing: null, onNextActivated: null);

    public async Task<bool> CloseSessionAsync(
        string sessionId,
        Action<ManagedProjectSession>? onClosing,
        Action<ManagedProjectSession>? onNextActivated = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        ManagedProjectSession? target;
        ManagedProjectSession? nextActive = null;
        var activeChanged = false;

        lock (_lock)
        {
            var index = FindSessionIndexUnsafe(sessionId);
            if (index < 0)
            {
                return false;
            }

            target = _sessions[index];
            _sessions.RemoveAt(index);
            RenumberSessionOrderUnsafe();

            if (ReferenceEquals(_activeSession, target))
            {
                activeChanged = true;
                target.IsActive = false;
                if (_sessions.Count > 0)
                {
                    var nextIndex = Math.Min(index, _sessions.Count - 1);
                    nextActive = _sessions[nextIndex];
                    nextActive.IsActive = true;
                    nextActive.LastActivatedAtUtc = _applicationScope.Clock.UtcNow;
                }

                _activeSession = nextActive;
            }
            else
            {
                nextActive = _activeSession;
            }
        }

        onClosing?.Invoke(target);
        await target.DisposeAsync().ConfigureAwait(false);

        if (activeChanged && nextActive != null && !nextActive.IsDisposed)
        {
            nextActive.Workspace.ActiveTabScope?.Resume();
            onNextActivated?.Invoke(nextActive);
        }

        if (activeChanged)
        {
            ActiveSessionChanged?.Invoke(new ActiveProjectSessionChangedEventArgs(target, nextActive));
        }

        SessionClosed?.Invoke(new ProjectSessionClosedEventArgs(target, nextActive));
        return true;
    }

    public async Task CloseAllSessionsAsync()
    {
        List<ManagedProjectSession> toClose;
        ManagedProjectSession? previousActive;

        lock (_lock)
        {
            if (_sessions.Count == 0)
            {
                return;
            }

            toClose = new List<ManagedProjectSession>(_sessions);
            _sessions.Clear();
            previousActive = _activeSession;
            _activeSession = null;
        }

        for (var i = toClose.Count - 1; i >= 0; i--)
        {
            var session = toClose[i];
            session.IsActive = false;
            await session.DisposeAsync().ConfigureAwait(false);
            SessionClosed?.Invoke(new ProjectSessionClosedEventArgs(session, null));
        }

        if (previousActive != null)
        {
            ActiveSessionChanged?.Invoke(new ActiveProjectSessionChangedEventArgs(previousActive, null));
        }
    }

    public MultiSessionWorkspaceSnapshot CaptureMultiSessionSnapshot()
    {
        ManagedProjectSession[] ordered;
        string? activeId;
        lock (_lock)
        {
            ordered = _sessions.ToArray();
            activeId = _activeSession?.SessionId;
        }

        var snapshots = new List<ManagedProjectSessionSnapshot>(ordered.Length);
        for (var i = 0; i < ordered.Length; i++)
        {
            var session = ordered[i];
            if (!session.IsDisposed)
            {
                snapshots.Add(session.CaptureSnapshot());
            }
        }

        return new MultiSessionWorkspaceSnapshot(
            CapturedAtUtc: _applicationScope.Clock.UtcNow,
            ActiveSessionId: activeId,
            Sessions: snapshots);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<ManagedProjectSession> toClose;
        lock (_lock)
        {
            toClose = new List<ManagedProjectSession>(_sessions);
            _sessions.Clear();
            _activeSession = null;
        }

        for (var i = toClose.Count - 1; i >= 0; i--)
        {
            toClose[i].Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<ManagedProjectSession> toClose;
        lock (_lock)
        {
            toClose = new List<ManagedProjectSession>(_sessions);
            _sessions.Clear();
            _activeSession = null;
        }

        for (var i = toClose.Count - 1; i >= 0; i--)
        {
            await toClose[i].DisposeAsync().ConfigureAwait(false);
        }
    }

    private ManagedProjectSession? FindSessionUnsafe(string sessionId)
    {
        var index = FindSessionIndexUnsafe(sessionId);
        return index >= 0 ? _sessions[index] : null;
    }

    private int FindSessionIndexUnsafe(string sessionId)
    {
        for (var i = 0; i < _sessions.Count; i++)
        {
            if (string.Equals(_sessions[i].SessionId, sessionId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void RenumberSessionOrderUnsafe()
    {
        for (var i = 0; i < _sessions.Count; i++)
        {
            _sessions[i].SessionOrder = i;
        }
    }
}
