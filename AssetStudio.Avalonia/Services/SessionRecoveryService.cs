#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.ProjectStorage;

namespace AssetStudio.Avalonia.Services;

public sealed class SessionRestorePlan
{
    public string SessionId { get; init; } = string.Empty;
    public string ProjectKey { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string ProjectName { get; init; } = string.Empty;
    public string ProjectRootPath { get; init; } = string.Empty;
    public IReadOnlyList<string> OpenLoadPaths { get; init; } = Array.Empty<string>();
    public bool IsLazyMode { get; init; } = true;
    public WorkspaceActivityKind ActiveActivity { get; init; } = WorkspaceActivityKind.Inspection;
    public WorkspaceLeftTab SelectedLeftTab { get; init; } = WorkspaceLeftTab.SceneHierarchy;
    public WorkspaceRightTab SelectedRightTab { get; init; } = WorkspaceRightTab.Preview;
    public string SelectedAssetUniqueId { get; init; } = string.Empty;
    public long SelectedAssetPathId { get; init; }
    public string SelectedAssetName { get; init; } = string.Empty;
    public string ActiveSearchQuery { get; init; } = string.Empty;

    /// <summary>
    /// Workspace recovery restores navigation and layout context only and never re-applies uncommitted drafts.
    /// </summary>
    public bool UncommittedEditsApplied => false;

    public int SkippedUncommittedDraftCount { get; init; }

    public IReadOnlyList<UncommittedDraftDescriptor> UncommittedDrafts { get; init; } =
        Array.Empty<UncommittedDraftDescriptor>();
}

public sealed class SessionRecoveryService : IDisposable
{
    private const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<SessionRecoveryService> SharedInstance =
        new(() => new SessionRecoveryService());

    private readonly object _syncRoot = new();
    private readonly object _ioLock = new();
    private readonly string _checkpointPath;
    private SessionRecoveryState? _activeSession;
    private CancellationTokenSource? _debounceCts;
    private Task? _activeFlushTask;
    private long _scheduledWriteVersion;
    private bool _hasPendingScheduledWrite;
    private int _disposed;

    public SessionRecoveryService(string? checkpointPath = null)
    {
        _checkpointPath = string.IsNullOrWhiteSpace(checkpointPath)
            ? DefaultCheckpointPath
            : checkpointPath.Trim();
    }

    public static string DefaultCheckpointPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AssetStudio",
        "session-recovery.json");

    public static SessionRecoveryService Shared => SharedInstance.Value;

    public string CheckpointPath => _checkpointPath;

    public SessionRecoveryState? CurrentSessionSnapshot
    {
        get
        {
            lock (_syncRoot)
            {
                return _activeSession?.Clone();
            }
        }
    }

    public SessionRecoveryState? DetectPendingRecovery()
    {
        SessionRecoveryState? persisted;
        lock (_ioLock)
        {
            persisted = ReadStateUnsafe();
        }

        if (persisted == null || persisted.IsCleanShutdown)
        {
            return null;
        }

        return persisted.HasMeaningfulSessionData()
            ? persisted.Clone()
            : null;
    }

    public SessionRecoveryState BeginSession(
        string? projectKey = null,
        string? projectId = null,
        string? projectName = null,
        string? projectRootPath = null,
        WorkspaceActivityKind activity = WorkspaceActivityKind.Inspection,
        WorkspaceLeftTab leftTab = WorkspaceLeftTab.SceneHierarchy,
        WorkspaceRightTab rightTab = WorkspaceRightTab.Preview)
    {
        var now = DateTime.UtcNow;
        SessionRecoveryState toWrite;
        SessionRecoveryState snapshot;
        CancellationTokenSource? debounceToCancel;
        long version;
        lock (_syncRoot)
        {
            _activeSession = new SessionRecoveryState
            {
                SchemaVersion = CurrentSchemaVersion,
                SessionId = Guid.NewGuid().ToString("N"),
                ProcessId = Environment.ProcessId,
                ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(projectKey),
                ProjectId = (projectId ?? string.Empty).Trim(),
                ProjectName = (projectName ?? string.Empty).Trim(),
                ProjectRootPath = (projectRootPath ?? string.Empty).Trim(),
                OpenLoadPaths = new List<string>(),
                IsLazyMode = true,
                ActiveActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection,
                SelectedLeftTab = Enum.IsDefined(leftTab) ? leftTab : WorkspaceLeftTab.SceneHierarchy,
                SelectedRightTab = Enum.IsDefined(rightTab) ? rightTab : WorkspaceRightTab.Preview,
                StartedUtc = now,
                LastCheckpointUtc = now,
                IsCleanShutdown = false,
                UncommittedEdits = new UncommittedEditsSummary()
            };

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            _hasPendingScheduledWrite = false;
            version = Interlocked.Increment(ref _scheduledWriteVersion);
            toWrite = _activeSession.Clone();
            snapshot = _activeSession.Clone();
        }

        CancelDebounceCts(debounceToCancel);
        WriteStateAtomicallySerialized(toWrite, version);
        return snapshot;
    }

    public Task BeginSessionAsync(string projectRoot, string projectName, CancellationToken cancellationToken = default)
        => BeginSessionAsyncCore(
            projectKey: projectRoot,
            projectId: null,
            projectName: projectName,
            projectRootPath: projectRoot,
            activity: WorkspaceActivityKind.Inspection,
            leftTab: WorkspaceLeftTab.SceneHierarchy,
            rightTab: WorkspaceRightTab.Preview,
            cancellationToken: cancellationToken);

    public Task BeginSessionAsync(
        string? projectKey,
        string? projectId,
        string? projectName,
        string? projectRootPath,
        WorkspaceActivityKind activity = WorkspaceActivityKind.Inspection,
        WorkspaceLeftTab leftTab = WorkspaceLeftTab.SceneHierarchy,
        WorkspaceRightTab rightTab = WorkspaceRightTab.Preview,
        CancellationToken cancellationToken = default)
        => BeginSessionAsyncCore(
            projectKey: projectKey,
            projectId: projectId,
            projectName: projectName,
            projectRootPath: projectRootPath,
            activity: activity,
            leftTab: leftTab,
            rightTab: rightTab,
            cancellationToken: cancellationToken);

    private Task BeginSessionAsyncCore(
        string? projectKey,
        string? projectId,
        string? projectName,
        string? projectRootPath,
        WorkspaceActivityKind activity,
        WorkspaceLeftTab leftTab,
        WorkspaceRightTab rightTab,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var now = DateTime.UtcNow;
        SessionRecoveryState toWrite;
        CancellationTokenSource? debounceToCancel;
        long version;
        lock (_syncRoot)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.CompletedTask;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            _activeSession = new SessionRecoveryState
            {
                SchemaVersion = CurrentSchemaVersion,
                SessionId = Guid.NewGuid().ToString("N"),
                ProcessId = Environment.ProcessId,
                ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(projectKey),
                ProjectId = (projectId ?? string.Empty).Trim(),
                ProjectName = (projectName ?? string.Empty).Trim(),
                ProjectRootPath = (projectRootPath ?? string.Empty).Trim(),
                OpenLoadPaths = new List<string>(),
                IsLazyMode = true,
                ActiveActivity = Enum.IsDefined(activity) ? activity : WorkspaceActivityKind.Inspection,
                SelectedLeftTab = Enum.IsDefined(leftTab) ? leftTab : WorkspaceLeftTab.SceneHierarchy,
                SelectedRightTab = Enum.IsDefined(rightTab) ? rightTab : WorkspaceRightTab.Preview,
                StartedUtc = now,
                LastCheckpointUtc = now,
                IsCleanShutdown = false,
                UncommittedEdits = new UncommittedEditsSummary()
            };

            debounceToCancel = _debounceCts;
            _debounceCts = null;
            _hasPendingScheduledWrite = false;
            version = Interlocked.Increment(ref _scheduledWriteVersion);
            toWrite = _activeSession.Clone();
        }

        CancelDebounceCts(debounceToCancel);
        var writeTask = Task.Run(() => WriteStateAtomicallySerialized(toWrite, version), CancellationToken.None);
        TrackActiveFlushTask(writeTask);
        AsyncTaskObserver.Observe(writeTask, "session-recovery-begin-session");
        return cancellationToken.CanBeCanceled ? writeTask.WaitAsync(cancellationToken) : writeTask;
    }

    public SessionRecoveryState ScheduleCheckpoint(Action<SessionRecoveryState> updateAction, int debounceMilliseconds = 150)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        int delayMs = Math.Clamp(debounceMilliseconds, 0, 2000);
        SessionRecoveryState snapshot;
        long version;
        CancellationTokenSource? previousDebounce;
        CancellationTokenSource? nextDebounce = null;
        CancellationToken delayToken = default;

        lock (_syncRoot)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return _activeSession?.Clone() ?? new SessionRecoveryState();
            }

            _activeSession ??= new SessionRecoveryState
            {
                SchemaVersion = CurrentSchemaVersion,
                SessionId = Guid.NewGuid().ToString("N"),
                ProcessId = Environment.ProcessId,
                StartedUtc = DateTime.UtcNow,
                IsCleanShutdown = false
            };

            updateAction(_activeSession);
            _activeSession.IsCleanShutdown = false;
            _activeSession.LastCheckpointUtc = DateTime.UtcNow;
            _activeSession.UncommittedEdits ??= new UncommittedEditsSummary();
            _activeSession.OpenLoadPaths ??= new List<string>();
            _hasPendingScheduledWrite = true;
            version = Interlocked.Increment(ref _scheduledWriteVersion);
            snapshot = _activeSession.Clone();

            previousDebounce = _debounceCts;
            if (delayMs > 0)
            {
                nextDebounce = new CancellationTokenSource();
                _debounceCts = nextDebounce;
                delayToken = nextDebounce.Token;
            }
            else
            {
                _debounceCts = null;
            }
        }

        CancelDebounceCts(previousDebounce);
        if (delayMs == 0)
        {
            var flushTask = Task.Run(() => FlushScheduledWriteIfVersionMatches(version));
            TrackActiveFlushTask(flushTask);
            AsyncTaskObserver.Observe(flushTask, "session-recovery-checkpoint-flush");
        }
        else
        {
            var flushTask = FlushScheduledWriteAfterDelayAsync(delayMs, version, nextDebounce!, delayToken);
            TrackActiveFlushTask(flushTask);
            AsyncTaskObserver.Observe(flushTask, "session-recovery-checkpoint-flush");
        }

        return snapshot;
    }

    private void TrackActiveFlushTask(Task task)
    {
        lock (_syncRoot)
        {
            _activeFlushTask = _activeFlushTask == null || _activeFlushTask.IsCompleted
                ? task
                : Task.WhenAll(_activeFlushTask, task);
        }
    }

    private async Task FlushScheduledWriteAfterDelayAsync(
        int delayMs,
        long version,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }

            if (!token.IsCancellationRequested)
            {
                FlushScheduledWriteIfVersionMatches(version);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Scheduled session recovery checkpoint write failed: {ex.Message}");
        }
        finally
        {
            lock (_syncRoot)
            {
                if (ReferenceEquals(_debounceCts, cts))
                {
                    _debounceCts = null;
                }
            }

            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private static void CancelDebounceCts(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void FlushPendingCheckpoint()
    {
        SessionRecoveryState? toWrite = null;
        CancellationTokenSource? debounceToCancel;
        Task? pendingFlush;
        long version = 0;
        lock (_syncRoot)
        {
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            pendingFlush = _activeFlushTask;
            if (!_hasPendingScheduledWrite || _activeSession == null)
            {
                toWrite = null;
            }
            else
            {
                _hasPendingScheduledWrite = false;
                version = Interlocked.Increment(ref _scheduledWriteVersion);
                toWrite = _activeSession.Clone();
            }
        }

        CancelDebounceCts(debounceToCancel);
        if (pendingFlush != null && !pendingFlush.IsCompleted)
        {
            try
            {
                pendingFlush.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed awaiting active session recovery write during flush: {ex.Message}");
            }
        }

        if (toWrite != null)
        {
            WriteStateAtomicallySerialized(toWrite, version);
        }
        else
        {
            lock (_ioLock)
            {
            }
        }
    }

    public async Task FlushPendingCheckpointAsync(CancellationToken cancellationToken = default)
    {
        SessionRecoveryState? toWrite = null;
        CancellationTokenSource? debounceToCancel;
        Task? pendingFlush;
        long version = 0;
        lock (_syncRoot)
        {
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            pendingFlush = _activeFlushTask;
            if (!_hasPendingScheduledWrite || _activeSession == null)
            {
                toWrite = null;
            }
            else
            {
                _hasPendingScheduledWrite = false;
                version = Interlocked.Increment(ref _scheduledWriteVersion);
                toWrite = _activeSession.Clone();
            }
        }

        CancelDebounceCts(debounceToCancel);
        if (pendingFlush != null && !pendingFlush.IsCompleted)
        {
            try
            {
                await pendingFlush.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed awaiting active session recovery write during async flush: {ex.Message}");
            }
        }

        if (toWrite != null)
        {
            await Task.Run(() => WriteStateAtomicallySerialized(toWrite, version), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Task.Run(() =>
            {
                lock (_ioLock)
                {
                }
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    internal Task DrainActiveWritesAsync()
    {
        Task? pending;
        CancellationTokenSource? debounceToCancel;
        lock (_syncRoot)
        {
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            pending = _activeFlushTask;
        }

        CancelDebounceCts(debounceToCancel);
        return pending == null || pending.IsCompleted ? Task.CompletedTask : pending;
    }

    private void FlushScheduledWriteIfVersionMatches(long version)
    {
        SessionRecoveryState? toWrite = null;
        lock (_syncRoot)
        {
            if (Volatile.Read(ref _disposed) != 0
                || !_hasPendingScheduledWrite
                || Interlocked.Read(ref _scheduledWriteVersion) != version
                || _activeSession == null)
            {
                return;
            }

            _hasPendingScheduledWrite = false;
            toWrite = _activeSession.Clone();
        }

        WriteStateAtomicallySerialized(toWrite, version);
    }

    public SessionRecoveryState UpdateCheckpoint(Action<SessionRecoveryState> updateAction)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        SessionRecoveryState toWrite;
        CancellationTokenSource? debounceToCancel;
        long version;
        lock (_syncRoot)
        {
            _activeSession ??= new SessionRecoveryState
            {
                SchemaVersion = CurrentSchemaVersion,
                SessionId = Guid.NewGuid().ToString("N"),
                ProcessId = Environment.ProcessId,
                StartedUtc = DateTime.UtcNow,
                IsCleanShutdown = false
            };

            updateAction(_activeSession);
            _activeSession.IsCleanShutdown = false;
            _activeSession.LastCheckpointUtc = DateTime.UtcNow;
            _activeSession.UncommittedEdits ??= new UncommittedEditsSummary();
            _activeSession.OpenLoadPaths ??= new List<string>();
            _hasPendingScheduledWrite = false;
            version = Interlocked.Increment(ref _scheduledWriteVersion);
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            toWrite = _activeSession.Clone();
        }

        CancelDebounceCts(debounceToCancel);
        WriteStateAtomicallySerialized(toWrite, version);
        return toWrite.Clone();
    }

    public SessionRecoveryState UpdateUncommittedEdits(IEnumerable<UncommittedDraftDescriptor>? drafts)
    {
        var materialized = drafts != null
            ? drafts.Where(static d => d != null).Select(static d => d.Clone()).ToList()
            : new List<UncommittedDraftDescriptor>();

        return UpdateCheckpoint(state =>
        {
            state.UncommittedEdits = new UncommittedEditsSummary
            {
                HasUncommittedEdits = materialized.Count > 0,
                DraftCount = materialized.Count,
                Drafts = materialized
            };
        });
    }

    public void MarkCleanShutdown()
    {
        SessionRecoveryState? toWrite = null;
        CancellationTokenSource? debounceToCancel;
        long version = 0;
        lock (_syncRoot)
        {
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            if (_activeSession != null)
            {
                _activeSession.IsCleanShutdown = true;
                _activeSession.LastCheckpointUtc = DateTime.UtcNow;
                _hasPendingScheduledWrite = false;
                version = Interlocked.Increment(ref _scheduledWriteVersion);
                toWrite = _activeSession.Clone();
            }
        }

        CancelDebounceCts(debounceToCancel);
        if (toWrite != null)
        {
            WriteStateAtomicallySerialized(toWrite, version);
            return;
        }

        lock (_ioLock)
        {
            var existing = ReadStateUnsafe();
            if (existing == null)
            {
                return;
            }

            lock (_syncRoot)
            {
                if (_activeSession != null)
                {
                    return;
                }

                _activeSession = existing;
                _activeSession.IsCleanShutdown = true;
                _activeSession.LastCheckpointUtc = DateTime.UtcNow;
                _hasPendingScheduledWrite = false;
                version = Interlocked.Increment(ref _scheduledWriteVersion);
                toWrite = _activeSession.Clone();
            }

            if (Interlocked.Read(ref _scheduledWriteVersion) != version)
            {
                return;
            }

            try
            {
                WriteStateAtomicallyUnsafe(toWrite);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to persist session recovery checkpoint '{_checkpointPath}': {ex.Message}");
            }
        }
    }

    public void ClearPersistedRecovery()
    {
        CancellationTokenSource? debounceToCancel;
        long version;
        lock (_syncRoot)
        {
            _hasPendingScheduledWrite = false;
            version = Interlocked.Increment(ref _scheduledWriteVersion);
            debounceToCancel = _debounceCts;
            _debounceCts = null;
        }

        CancelDebounceCts(debounceToCancel);
        lock (_ioLock)
        {
            if (Interlocked.Read(ref _scheduledWriteVersion) != version)
            {
                return;
            }

            try
            {
                if (File.Exists(_checkpointPath))
                {
                    File.Delete(_checkpointPath);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to delete session recovery checkpoint '{_checkpointPath}': {ex.Message}");
            }
        }
    }

    private void WriteStateAtomicallySerialized(SessionRecoveryState state, long snapshotVersion)
    {
        lock (_ioLock)
        {
            if (Interlocked.Read(ref _scheduledWriteVersion) != snapshotVersion)
            {
                return;
            }

            try
            {
                WriteStateAtomicallyUnsafe(state);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to persist session recovery checkpoint '{_checkpointPath}': {ex.Message}");
            }
        }
    }

    public SessionRestorePlan BuildSafeRestorePlan(SessionRecoveryState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var drafts = state.UncommittedEdits?.Drafts != null
            ? state.UncommittedEdits.Drafts.Where(static d => d != null).Select(static d => d.Clone()).ToArray()
            : Array.Empty<UncommittedDraftDescriptor>();
        var draftCount = Math.Max(drafts.Length, state.UncommittedEdits?.DraftCount ?? 0);

        return new SessionRestorePlan
        {
            SessionId = state.SessionId ?? string.Empty,
            ProjectKey = WorkspaceProductivityStore.NormalizeProjectKey(state.ProjectKey),
            ProjectId = state.ProjectId ?? string.Empty,
            ProjectName = state.ProjectName ?? string.Empty,
            ProjectRootPath = state.ProjectRootPath ?? string.Empty,
            OpenLoadPaths = state.OpenLoadPaths != null
                ? state.OpenLoadPaths.Where(static p => !string.IsNullOrWhiteSpace(p)).ToArray()
                : Array.Empty<string>(),
            IsLazyMode = state.IsLazyMode,
            ActiveActivity = Enum.IsDefined(state.ActiveActivity)
                ? state.ActiveActivity
                : WorkspaceActivityKind.Inspection,
            SelectedLeftTab = Enum.IsDefined(state.SelectedLeftTab)
                ? state.SelectedLeftTab
                : WorkspaceLeftTab.SceneHierarchy,
            SelectedRightTab = Enum.IsDefined(state.SelectedRightTab)
                ? state.SelectedRightTab
                : WorkspaceRightTab.Preview,
            SelectedAssetUniqueId = state.SelectedAssetUniqueId ?? string.Empty,
            SelectedAssetPathId = state.SelectedAssetPathId,
            SelectedAssetName = state.SelectedAssetName ?? string.Empty,
            ActiveSearchQuery = state.ActiveSearchQuery ?? string.Empty,
            SkippedUncommittedDraftCount = draftCount,
            UncommittedDrafts = drafts
        };
    }

    private SessionRecoveryState? ReadStateUnsafe()
    {
        if (!File.Exists(_checkpointPath))
        {
            return null;
        }

        string json;
        try
        {
            json = File.ReadAllText(_checkpointPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to read session recovery checkpoint '{_checkpointPath}': {ex.Message}");
            return null;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        SessionRecoveryState? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<SessionRecoveryState>(json, SerializerOptions);
        }
        catch (Exception ex)
        {
            var backupPath = WorkspaceProductivityStore.TryPreserveBackupFile(_checkpointPath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Failed to parse session recovery checkpoint '{_checkpointPath}'; preserved backup at '{backupPath}': {ex.Message}"
                : $"Failed to parse session recovery checkpoint '{_checkpointPath}'; failed to create backup: {ex.Message}");
            return null;
        }

        if (parsed == null)
        {
            var backupPath = WorkspaceProductivityStore.TryPreserveBackupFile(_checkpointPath, "corrupt");
            Logger.Warning(backupPath != null
                ? $"Session recovery checkpoint '{_checkpointPath}' deserialized to null; preserved backup at '{backupPath}'."
                : $"Session recovery checkpoint '{_checkpointPath}' deserialized to null; failed to create backup.");
            return null;
        }

        if (parsed.SchemaVersion > CurrentSchemaVersion)
        {
            var backupPath = WorkspaceProductivityStore.TryPreserveBackupFile(_checkpointPath, $"future-v{parsed.SchemaVersion}");
            Logger.Warning(backupPath != null
                ? $"Session recovery checkpoint '{_checkpointPath}' uses unsupported future schemaVersion {parsed.SchemaVersion} (max supported {CurrentSchemaVersion}); preserved backup at '{backupPath}'."
                : $"Session recovery checkpoint '{_checkpointPath}' uses unsupported future schemaVersion {parsed.SchemaVersion} (max supported {CurrentSchemaVersion}); failed to create backup.");
            return null;
        }

        var clone = parsed.Clone();
        if (clone.SchemaVersion <= 0)
        {
            clone.SchemaVersion = CurrentSchemaVersion;
        }

        return clone;
    }

    private void WriteStateAtomicallyUnsafe(SessionRecoveryState state)
    {
        try
        {
            var directory = Path.GetDirectoryName(_checkpointPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(state, SerializerOptions);
            var tempPath = _checkpointPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(json);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _checkpointPath, overwrite: true);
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
                        Logger.Warning($"Failed to delete temporary session recovery file '{tempPath}': {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to write session recovery file '{_checkpointPath}': {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        SessionRecoveryState? pendingWrite = null;
        long pendingVersion = 0;
        CancellationTokenSource? debounceToCancel;
        Task? pendingFlush;
        lock (_syncRoot)
        {
            debounceToCancel = _debounceCts;
            _debounceCts = null;
            if (_hasPendingScheduledWrite && _activeSession != null)
            {
                _hasPendingScheduledWrite = false;
                pendingVersion = Interlocked.Increment(ref _scheduledWriteVersion);
                pendingWrite = _activeSession.Clone();
            }
            else
            {
                _hasPendingScheduledWrite = false;
            }

            pendingFlush = _activeFlushTask;
            _activeFlushTask = null;
        }

        CancelDebounceCts(debounceToCancel);
        if (pendingFlush != null && !pendingFlush.IsCompleted)
        {
            try
            {
                pendingFlush.Wait();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed awaiting active session recovery write during dispose: {ex.Message}");
            }
        }

        if (pendingWrite != null)
        {
            WriteStateAtomicallySerialized(pendingWrite, pendingVersion);
        }

        lock (_ioLock)
        {
        }
    }
}
