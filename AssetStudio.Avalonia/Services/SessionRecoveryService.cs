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

public sealed class SessionRecoveryService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<SessionRecoveryService> SharedInstance =
        new(() => new SessionRecoveryService());

    private readonly object _syncRoot = new();
    private readonly string _checkpointPath;
    private SessionRecoveryState? _activeSession;
    private long _scheduledWriteVersion;
    private bool _hasPendingScheduledWrite;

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
        lock (_syncRoot)
        {
            var persisted = ReadStateUnsafe();
            if (persisted == null || persisted.IsCleanShutdown)
            {
                return null;
            }

            return persisted.HasMeaningfulSessionData()
                ? persisted.Clone()
                : null;
        }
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
        lock (_syncRoot)
        {
            _activeSession = new SessionRecoveryState
            {
                SchemaVersion = 1,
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

            _hasPendingScheduledWrite = false;
            _scheduledWriteVersion++;
            WriteStateAtomicallyUnsafe(_activeSession);
            return _activeSession.Clone();
        }
    }

    public SessionRecoveryState ScheduleCheckpoint(Action<SessionRecoveryState> updateAction, int debounceMilliseconds = 150)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        SessionRecoveryState snapshot;
        long version;
        lock (_syncRoot)
        {
            _activeSession ??= new SessionRecoveryState
            {
                SchemaVersion = 1,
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
            version = ++_scheduledWriteVersion;
            snapshot = _activeSession.Clone();
        }

        int delayMs = Math.Clamp(debounceMilliseconds, 0, 2000);
        _ = Task.Run(async () =>
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
            }

            FlushScheduledWriteIfVersionMatches(version);
        });

        return snapshot;
    }

    public void FlushPendingCheckpoint()
    {
        lock (_syncRoot)
        {
            if (!_hasPendingScheduledWrite || _activeSession == null)
            {
                return;
            }

            _hasPendingScheduledWrite = false;
            _scheduledWriteVersion++;
            WriteStateAtomicallyUnsafe(_activeSession);
        }
    }

    private void FlushScheduledWriteIfVersionMatches(long version)
    {
        lock (_syncRoot)
        {
            if (!_hasPendingScheduledWrite || _scheduledWriteVersion != version || _activeSession == null)
            {
                return;
            }

            _hasPendingScheduledWrite = false;
            WriteStateAtomicallyUnsafe(_activeSession);
        }
    }

    public SessionRecoveryState UpdateCheckpoint(Action<SessionRecoveryState> updateAction)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        lock (_syncRoot)
        {
            _activeSession ??= new SessionRecoveryState
            {
                SchemaVersion = 1,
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
            _scheduledWriteVersion++;
            WriteStateAtomicallyUnsafe(_activeSession);
            return _activeSession.Clone();
        }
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
        lock (_syncRoot)
        {
            if (_activeSession == null)
            {
                var existing = ReadStateUnsafe();
                if (existing == null)
                {
                    return;
                }

                _activeSession = existing;
            }

            _activeSession.IsCleanShutdown = true;
            _activeSession.LastCheckpointUtc = DateTime.UtcNow;
            _hasPendingScheduledWrite = false;
            _scheduledWriteVersion++;
            WriteStateAtomicallyUnsafe(_activeSession);
        }
    }

    public void ClearPersistedRecovery()
    {
        lock (_syncRoot)
        {
            _hasPendingScheduledWrite = false;
            _scheduledWriteVersion++;
            try
            {
                if (File.Exists(_checkpointPath))
                {
                    File.Delete(_checkpointPath);
                }
            }
            catch
            {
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
        try
        {
            if (!File.Exists(_checkpointPath))
            {
                return null;
            }

            var json = File.ReadAllText(_checkpointPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var parsed = JsonSerializer.Deserialize<SessionRecoveryState>(json, SerializerOptions);
            return parsed?.Clone();
        }
        catch
        {
            return null;
        }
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
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
        }
    }
}
