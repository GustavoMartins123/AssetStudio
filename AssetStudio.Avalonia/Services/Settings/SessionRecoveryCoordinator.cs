#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services.Settings;

public sealed record SessionCheckpointContext
{
    public string ProjectKey { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectName { get; init; } = string.Empty;
    public string ProjectRootPath { get; init; } = string.Empty;
    public IReadOnlyList<string> OpenLoadPaths { get; init; } = Array.Empty<string>();
    public bool IsLazyMode { get; init; } = true;
    public string ActiveSearchQuery { get; init; } = string.Empty;
    public string SelectedAssetUniqueId { get; init; } = string.Empty;
    public long SelectedAssetPathId { get; init; }
    public string SelectedAssetName { get; init; } = string.Empty;
}

public sealed record SessionRestoreCallbacks
{
    public Func<bool>? IsClosing { get; init; }
    public Action<int>? ApplyLeftTabIndex { get; init; }
    public Action<int>? ApplyRightTabIndex { get; init; }
    public Action<string>? ApplySearchBoxText { get; init; }
    public Action<string>? ReportStatus { get; init; }
    public Func<SessionRestorePlan, Task>? AfterLayoutRestoredAsync { get; init; }
}

public sealed record DeferredRecoveredSession(
    SessionRecoveryEntry Entry);

public sealed class SessionRecoveryCoordinator : IDisposable
{
    private readonly SessionRecoveryService _service;
    private readonly SessionRecoveryViewModel _recoveryViewModel;
    private readonly WorkspaceLayoutViewModel _workspaceLayout;
    private readonly AssetListViewModel _assetList;
    private readonly LocalizationViewModel _localization;
    private readonly Func<SessionRestorePlan, Task> _restoreHandler;
    private readonly object _deferredSessionsLock = new();
    private readonly List<DeferredRecoveredSession> _deferredSessions = new();
    private readonly HashSet<DeferredRecoveredSession> _materializingDeferredSessions = new();
    private SessionRestoreCallbacks _callbacks = new();
    private bool _initialized;
    private bool _disposed;

    public SessionRecoveryCoordinator(
        SessionRecoveryService service,
        SessionRecoveryViewModel recoveryViewModel,
        WorkspaceLayoutViewModel workspaceLayout,
        AssetListViewModel assetList,
        LocalizationViewModel localization)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _recoveryViewModel = recoveryViewModel ?? throw new ArgumentNullException(nameof(recoveryViewModel));
        _workspaceLayout = workspaceLayout ?? throw new ArgumentNullException(nameof(workspaceLayout));
        _assetList = assetList ?? throw new ArgumentNullException(nameof(assetList));
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
        _restoreHandler = RestoreFromPlanAsync;
    }

    public SessionRecoveryService Service => _service;

    public bool IsInitialized => _initialized;

    public IReadOnlyList<DeferredRecoveredSession> DeferredSessions
    {
        get
        {
            lock (_deferredSessionsLock)
            {
                return _deferredSessions.Count == 0
                    ? Array.Empty<DeferredRecoveredSession>()
                    : _deferredSessions.ToArray();
            }
        }
    }

    public string MultiSessionCheckpointPath
    {
        get
        {
            var directory = Path.GetDirectoryName(_service.CheckpointPath);
            return string.IsNullOrEmpty(directory)
                ? "multi-session-recovery.json"
                : Path.Combine(directory, "multi-session-recovery.json");
        }
    }

    public bool Initialize(SessionCheckpointContext initialContext, SessionRestoreCallbacks? callbacks = null)
    {
        ArgumentNullException.ThrowIfNull(initialContext);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _callbacks = callbacks ?? new SessionRestoreCallbacks();
        if (_initialized)
        {
            return _recoveryViewModel.HasPendingRecovery;
        }

        _initialized = true;
        _recoveryViewModel.RestoreWorkspaceHandlerAsync = _restoreHandler;

        var hasPendingRecovery = _recoveryViewModel.CheckForPendingRecovery();
        BeginActiveCheckpoint(initialContext);
        return hasPendingRecovery;
    }

    public SessionRecoveryState BeginActiveCheckpoint(SessionCheckpointContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _service.BeginSession(
            projectKey: context.ProjectKey,
            projectId: context.ProjectId,
            projectName: context.ProjectName,
            projectRootPath: context.ProjectRootPath,
            activity: _workspaceLayout.ActiveActivity,
            leftTab: _workspaceLayout.SelectedLeftTab,
            rightTab: _workspaceLayout.SelectedRightTab);
    }

    public SessionRecoveryState? UpdateCheckpoint(
        SessionCheckpointContext context,
        bool debounced = false,
        int debounceMilliseconds = 150)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return null;
        }

        var openPaths = context.OpenLoadPaths != null
            ? context.OpenLoadPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList()
            : new List<string>();
        var activeActivity = _workspaceLayout.ActiveActivity;
        var leftTab = _workspaceLayout.SelectedLeftTab;
        var rightTab = _workspaceLayout.SelectedRightTab;
        var searchQuery = !string.IsNullOrEmpty(context.ActiveSearchQuery)
            ? context.ActiveSearchQuery
            : (_assetList.SearchText ?? string.Empty);

        void Apply(SessionRecoveryState state)
        {
            state.ProjectKey = context.ProjectKey ?? string.Empty;
            state.ProjectId = context.ProjectId ?? string.Empty;
            state.ProjectName = context.ProjectName ?? string.Empty;
            state.ProjectRootPath = context.ProjectRootPath ?? string.Empty;
            state.OpenLoadPaths = openPaths;
            state.IsLazyMode = context.IsLazyMode;
            state.ActiveActivity = activeActivity;
            state.SelectedLeftTab = leftTab;
            state.SelectedRightTab = rightTab;
            state.ActiveSearchQuery = searchQuery;

            if (!string.IsNullOrWhiteSpace(context.SelectedAssetUniqueId)
                || context.SelectedAssetPathId != 0
                || !string.IsNullOrWhiteSpace(context.SelectedAssetName))
            {
                state.SelectedAssetUniqueId = context.SelectedAssetUniqueId ?? string.Empty;
                state.SelectedAssetPathId = context.SelectedAssetPathId;
                state.SelectedAssetName = context.SelectedAssetName ?? string.Empty;
            }
        }

        return debounced
            ? _service.ScheduleCheckpoint(Apply, debounceMilliseconds)
            : _service.UpdateCheckpoint(Apply);
    }

    public SessionRecoveryState? UpdateUncommittedDrafts(IEnumerable<UncommittedDraftDescriptor>? drafts)
    {
        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return null;
        }

        return _service.UpdateUncommittedEdits(drafts);
    }

    public async Task RestoreFromPlanAsync(SessionRestorePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_disposed || (_callbacks.IsClosing?.Invoke() ?? false))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(plan.ProjectKey))
        {
            _workspaceLayout.LoadForProject(plan.ProjectKey, raiseAppliedEvent: false);
        }

        _workspaceLayout.SwitchActivity(plan.ActiveActivity);
        _workspaceLayout.SelectedLeftTab = plan.SelectedLeftTab;
        _workspaceLayout.SelectedRightTab = plan.SelectedRightTab;

        _callbacks.ApplyLeftTabIndex?.Invoke((int)plan.SelectedLeftTab);
        _callbacks.ApplyRightTabIndex?.Invoke((int)plan.SelectedRightTab);

        if (!string.IsNullOrWhiteSpace(plan.ActiveSearchQuery))
        {
            _assetList.SearchText = plan.ActiveSearchQuery;
            _callbacks.ApplySearchBoxText?.Invoke(plan.ActiveSearchQuery);
        }

        if (_callbacks.AfterLayoutRestoredAsync != null)
        {
            await _callbacks.AfterLayoutRestoredAsync(plan);
        }

        var projectLabel = string.IsNullOrWhiteSpace(plan.ProjectName)
            ? _localization.GetString("Recovery.UnnamedProject")
            : plan.ProjectName;
        var status = _localization.FormatString("Recovery.RestoredStatus", projectLabel);
        _callbacks.ReportStatus?.Invoke(status);
    }

    public void MarkCleanShutdown()
    {
        try
        {
            _service.FlushPendingCheckpoint();
            _service.MarkCleanShutdown();
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to mark clean shutdown in session recovery store: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public MultiSessionRecoverySnapshot CaptureMultiSessionRecoverySnapshot(
        ProjectSessionRegistry registry,
        bool isCleanShutdown = false)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var workspaceSnapshot = registry.CaptureMultiSessionSnapshot();
        var liveSessionsById = new Dictionary<string, ManagedProjectSession>(StringComparer.Ordinal);
        var liveSessions = registry.Sessions;
        for (var i = 0; i < liveSessions.Count; i++)
        {
            liveSessionsById[liveSessions[i].SessionId] = liveSessions[i];
        }

        var entries = new List<SessionRecoveryEntry>(workspaceSnapshot.Sessions.Count);
        for (var i = 0; i < workspaceSnapshot.Sessions.Count; i++)
        {
            var snap = workspaceSnapshot.Sessions[i];
            liveSessionsById.TryGetValue(snap.SessionId, out var liveSession);

            var openLoadPaths = liveSession?.ProjectSession.LoadState.LastLoadedPaths is { Length: > 0 } loadedPaths
                ? loadedPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToList()
                : new List<string>();

            var layout = liveSession?.Workspace.Layout;
            var projectRecord = liveSession?.ProjectSession.ProjectContext?.Project;

            var clonedTabs = new List<WorkspaceTabContext>(snap.Tabs.Count);
            for (var t = 0; t < snap.Tabs.Count; t++)
            {
                if (snap.Tabs[t] != null)
                {
                    clonedTabs.Add(snap.Tabs[t].Clone());
                }
            }

            entries.Add(new SessionRecoveryEntry
            {
                SessionId = snap.SessionId,
                ProjectKey = snap.ProjectKey,
                ProjectId = projectRecord?.Id ?? string.Empty,
                ProjectName = projectRecord?.Name ?? string.Empty,
                ProjectRootPath = snap.ProjectRootPath,
                OpenLoadPaths = openLoadPaths,
                IsLazyMode = snap.IsLazyMode,
                SessionOrder = snap.SessionOrder,
                IsActive = snap.IsActive,
                ActiveActivity = layout?.ActiveActivity ?? WorkspaceActivityKind.Inspection,
                SelectedLeftTab = layout?.SelectedLeftTab ?? WorkspaceLeftTab.AssetList,
                SelectedRightTab = layout?.SelectedRightTab ?? WorkspaceRightTab.Preview,
                ActiveSearchQuery = liveSession?.ProjectSession.Selection.ActiveSearchQuery ?? string.Empty,
                ActiveTabId = snap.ActiveTabId,
                OpenTabs = clonedTabs,
                CreatedUtc = snap.CreatedAtUtc,
                LastActivatedUtc = snap.LastActivatedAtUtc,
                UncommittedEdits = new UncommittedEditsSummary()
            });
        }

        return new MultiSessionRecoverySnapshot
        {
            SchemaVersion = 1,
            CapturedUtc = workspaceSnapshot.CapturedAtUtc,
            ActiveSessionId = workspaceSnapshot.ActiveSessionId ?? string.Empty,
            IsCleanShutdown = isCleanShutdown,
            Sessions = entries
        }.Normalize();
    }

    public void SaveMultiSessionRecoverySnapshot(
        MultiSessionRecoverySnapshot snapshot,
        string? filePath = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var targetPath = string.IsNullOrWhiteSpace(filePath)
            ? MultiSessionCheckpointPath
            : filePath.Trim();

        var json = WorkspaceTabPersistenceService.SerializeMultiSessionSnapshotToJson(snapshot);
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to delete temporary session recovery file '{tempPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }
        }
    }

    public MultiSessionRecoverySnapshot? TryLoadMultiSessionRecoverySnapshot(string? filePath = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(filePath)
            ? MultiSessionCheckpointPath
            : filePath.Trim();

        try
        {
            if (!File.Exists(targetPath))
            {
                return null;
            }

            var json = File.ReadAllText(targetPath, Encoding.UTF8);
            return WorkspaceTabPersistenceService.DeserializeMultiSessionSnapshotFromJson(json);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to load multi-session recovery snapshot '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            TryBackupCorruptRecoverySnapshot(targetPath);
            return null;
        }
    }

    private static void TryBackupCorruptRecoverySnapshot(string targetPath)
    {
        try
        {
            if (!File.Exists(targetPath))
            {
                return;
            }

            var directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory))
            {
                directory = Directory.GetCurrentDirectory();
            }

            var targetInfo = new FileInfo(targetPath);
            var fileName = Path.GetFileName(targetPath);
            var searchPattern = $"{fileName}.corrupt.*.bak";
            byte[]? targetHash = null;

            foreach (var existingBackup in Directory.EnumerateFiles(directory, searchPattern))
            {
                try
                {
                    var existingInfo = new FileInfo(existingBackup);
                    if (existingInfo.Length != targetInfo.Length)
                    {
                        continue;
                    }

                    targetHash ??= ComputeFileSha256(targetPath);
                    var existingHash = ComputeFileSha256(existingBackup);
                    if (CryptographicOperations.FixedTimeEquals(targetHash, existingHash))
                    {
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warning($"Failed to inspect existing corrupt recovery backup '{existingBackup}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
            }

            var backupPath = $"{targetPath}.corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";
            File.Copy(targetPath, backupPath, overwrite: true);
            Logger.Warning($"Backed up corrupt recovery snapshot to '{backupPath}'.");
        }
        catch (Exception backupEx)
        {
            Logger.Warning($"Failed to back up corrupt recovery snapshot '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(backupEx)}");
        }
    }

    private static byte[] ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream);
    }

    public void ClearMultiSessionRecoverySnapshot(string? filePath = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(filePath)
            ? MultiSessionCheckpointPath
            : filePath.Trim();

        try
        {
            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to clear multi-session recovery snapshot '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    [Obsolete("Prefer RestoreSessionsIntoRegistryAsync to avoid blocking the calling thread.")]
    public IReadOnlyList<ManagedProjectSession> RestoreSessionsIntoRegistry(
        ProjectSessionRegistry registry,
        MultiSessionRecoverySnapshot snapshot,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory = null,
        bool clearExistingFirst = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (clearExistingFirst)
        {
            Task.Run(() => registry.CloseAllSessionsAsync()).GetAwaiter().GetResult();
        }

        return RestoreSessionsIntoRegistryCore(registry, snapshot, optionsFactory, deferInactiveSessions: false);
    }

    public async Task<IReadOnlyList<ManagedProjectSession>> RestoreSessionsIntoRegistryAsync(
        ProjectSessionRegistry registry,
        MultiSessionRecoverySnapshot snapshot,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory = null,
        bool closeExistingFirst = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (closeExistingFirst)
        {
            await registry.CloseAllSessionsAsync().ConfigureAwait(false);
        }

        return RestoreSessionsIntoRegistryCore(registry, snapshot, optionsFactory, deferInactiveSessions: false);
    }

    public Task<IReadOnlyList<ManagedProjectSession>> RestoreSessionsProgressivelyAsync(
        ProjectSessionRegistry registry,
        MultiSessionRecoverySnapshot snapshot,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory = null,
        bool closeExistingFirst = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!closeExistingFirst)
        {
            return Task.FromResult(
                RestoreSessionsIntoRegistryCore(registry, snapshot, optionsFactory, deferInactiveSessions: true));
        }

        return RestoreSessionsProgressivelyAfterCloseAsync(registry, snapshot, optionsFactory);
    }

    private async Task<IReadOnlyList<ManagedProjectSession>> RestoreSessionsProgressivelyAfterCloseAsync(
        ProjectSessionRegistry registry,
        MultiSessionRecoverySnapshot snapshot,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory)
    {
        await registry.CloseAllSessionsAsync().ConfigureAwait(false);
        return RestoreSessionsIntoRegistryCore(registry, snapshot, optionsFactory, deferInactiveSessions: true);
    }

    public ManagedProjectSession? MaterializeDeferredSession(
        string sessionKey,
        ProjectSessionRegistry registry,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory = null,
        bool activate = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return null;
        }

        DeferredRecoveredSession? matched = null;
        lock (_deferredSessionsLock)
        {
            for (var i = 0; i < _deferredSessions.Count; i++)
            {
                var candidate = _deferredSessions[i];
                if ((string.Equals(candidate.Entry.SessionId, sessionKey, StringComparison.Ordinal)
                    || string.Equals(candidate.Entry.ProjectKey, sessionKey, StringComparison.OrdinalIgnoreCase))
                    && _materializingDeferredSessions.Add(candidate))
                {
                    matched = candidate;
                    break;
                }
            }
        }

        if (matched == null)
        {
            return null;
        }

        ManagedProjectSession session;
        try
        {
            session = MaterializeSingleSessionEntry(registry, matched.Entry, optionsFactory);
        }
        catch
        {
            lock (_deferredSessionsLock)
            {
                _materializingDeferredSessions.Remove(matched);
            }

            throw;
        }

        lock (_deferredSessionsLock)
        {
            _materializingDeferredSessions.Remove(matched);
            _deferredSessions.Remove(matched);
        }

        if (activate)
        {
            registry.ActivateSession(session.SessionId);
        }

        return session;
    }

    public ManagedProjectSession? ActivateOrMaterializeSession(
        string sessionKey,
        ProjectSessionRegistry registry,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            return null;
        }

        var existingSessions = registry.Sessions;
        for (var i = 0; i < existingSessions.Count; i++)
        {
            var existing = existingSessions[i];
            if (string.Equals(existing.SessionId, sessionKey, StringComparison.Ordinal)
                || string.Equals(existing.ProjectKey, sessionKey, StringComparison.OrdinalIgnoreCase))
            {
                registry.ActivateSession(existing.SessionId);
                return existing;
            }
        }

        return MaterializeDeferredSession(sessionKey, registry, optionsFactory, activate: true);
    }

    private IReadOnlyList<ManagedProjectSession> RestoreSessionsIntoRegistryCore(
        ProjectSessionRegistry registry,
        MultiSessionRecoverySnapshot snapshot,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory,
        bool deferInactiveSessions)
    {
        var normalized = snapshot.Normalize();
        if (normalized.Sessions.Count == 0)
        {
            lock (_deferredSessionsLock)
            {
                _deferredSessions.Clear();
            }

            return Array.Empty<ManagedProjectSession>();
        }

        if (deferInactiveSessions)
        {
            var activeIndex = -1;
            for (var i = 0; i < normalized.Sessions.Count; i++)
            {
                var entry = normalized.Sessions[i];
                if (string.Equals(entry.SessionId, normalized.ActiveSessionId, StringComparison.Ordinal)
                    || (activeIndex < 0 && entry.IsActive))
                {
                    activeIndex = i;
                }
            }

            if (activeIndex < 0)
            {
                activeIndex = 0;
            }

            var deferred = new List<DeferredRecoveredSession>(Math.Max(0, normalized.Sessions.Count - 1));
            for (var i = 0; i < normalized.Sessions.Count; i++)
            {
                if (i == activeIndex)
                {
                    continue;
                }

                var entry = normalized.Sessions[i];
                deferred.Add(new DeferredRecoveredSession(entry));
            }

            lock (_deferredSessionsLock)
            {
                _deferredSessions.Clear();
                _deferredSessions.AddRange(deferred);
            }

            var activeSession = MaterializeSingleSessionEntry(registry, normalized.Sessions[activeIndex], optionsFactory);
            registry.ActivateSession(activeSession.SessionId);
            return new[] { activeSession };
        }

        lock (_deferredSessionsLock)
        {
            _deferredSessions.Clear();
        }

        var restored = new List<ManagedProjectSession>(normalized.Sessions.Count);
        ManagedProjectSession? desiredActiveSession = null;

        for (var i = 0; i < normalized.Sessions.Count; i++)
        {
            var entry = normalized.Sessions[i];
            var session = MaterializeSingleSessionEntry(registry, entry, optionsFactory);
            restored.Add(session);

            if (string.Equals(entry.SessionId, normalized.ActiveSessionId, StringComparison.Ordinal)
                || (desiredActiveSession == null && entry.IsActive))
            {
                desiredActiveSession = session;
            }
        }

        desiredActiveSession ??= restored[0];
        registry.ActivateSession(desiredActiveSession.SessionId);
        return restored;
    }

    private static ManagedProjectSession MaterializeSingleSessionEntry(
        ProjectSessionRegistry registry,
        SessionRecoveryEntry entry,
        Func<SessionRecoveryEntry, ProjectSessionScopeOptions>? optionsFactory)
    {
        var options = optionsFactory != null
            ? optionsFactory(entry)
            : new ProjectSessionScopeOptions
            {
                ProjectKey = entry.ProjectKey,
                ProjectRootPath = entry.ProjectRootPath,
                IsLazyMode = entry.IsLazyMode
            };

        var session = registry.OpenSession(options, activate: false);

        if (entry.OpenLoadPaths.Count > 0)
        {
            session.ProjectSession.LoadState.LastLoadedPaths = entry.OpenLoadPaths.ToArray();
        }

        if (!string.IsNullOrEmpty(entry.ActiveSearchQuery))
        {
            session.ProjectSession.Selection.ActiveSearchQuery = entry.ActiveSearchQuery;
        }

        session.Workspace.Layout.SyncFromExternalViewState(
            leftTab: entry.SelectedLeftTab,
            rightTab: entry.SelectedRightTab,
            searchFilter: entry.ActiveSearchQuery,
            persist: false);

        if (entry.OpenTabs.Count > 0)
        {
            session.Workspace.Tabs.RestoreFromContexts(
                entry.OpenTabs,
                entry.ActiveTabId,
                persist: false,
                raiseActivatedEvent: false);
        }

        var activeTab = session.Workspace.Tabs.ActiveTab;
        if (activeTab != null)
        {
            var tabScope = session.Workspace.CreateTabScope(activeTab.TabId, activeTab.ToContext(), activate: true);
            activeTab.IsMaterialized = true;
            if (activeTab.ExtendedState != null && !tabScope.IsDisposed)
            {
                var capturer = new WorkspaceTabStateCapturer();
                capturer.SyncExtendedStateToTabScope(tabScope, activeTab, activeTab.ExtendedState);
            }
        }

        return session;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_deferredSessionsLock)
        {
            _deferredSessions.Clear();
        }

        if (_initialized)
        {
            _initialized = false;
            if (ReferenceEquals(_recoveryViewModel.RestoreWorkspaceHandlerAsync, _restoreHandler))
            {
                _recoveryViewModel.RestoreWorkspaceHandlerAsync = null;
            }
        }
    }
}
