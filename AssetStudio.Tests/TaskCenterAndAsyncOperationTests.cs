#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

[Collection("GlobalLoggerMutation")]
public sealed class TaskCenterAndAsyncOperationTests
{
    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class TrackingFileSystemService : IFileSystemService
    {
        private readonly string _tempRoot;
        public List<string> DeletedFiles { get; } = new();
        public List<string> DeletedDirectories { get; } = new();

        public TrackingFileSystemService(string tempRoot)
        {
            _tempRoot = tempRoot;
        }

        public bool FileExists(string path) => File.Exists(path);
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public string GetFullPath(string path) => Path.GetFullPath(path);
        public Stream OpenRead(string path) => File.OpenRead(path);
        public Stream OpenWrite(string path, bool overwrite = true) =>
            new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None);
        public Task WriteAllTextAsync(string path, string contents, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default) =>
            File.WriteAllTextAsync(path, contents, encoding ?? System.Text.Encoding.UTF8, cancellationToken);
        public Task<string> ReadAllTextAsync(string path, System.Text.Encoding? encoding = null, CancellationToken cancellationToken = default) =>
            File.ReadAllTextAsync(path, encoding ?? System.Text.Encoding.UTF8, cancellationToken);

        public string CreateTempFilePath(string prefix, string extension)
        {
            var ext = string.IsNullOrEmpty(extension) ? string.Empty : (extension.StartsWith('.') ? extension : "." + extension);
            var path = Path.Combine(_tempRoot, $"{prefix}-{Guid.NewGuid():N}{ext}");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
            return path;
        }

        public void DeleteFileIfExists(string path)
        {
            DeletedFiles.Add(path);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        public void DeleteDirectoryIfExists(string path, bool recursive = true)
        {
            DeletedDirectories.Add(path);
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive);
            }
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<(LoggerEvent Level, string Message)> Entries { get; } = new();

        public void Log(LoggerEvent loggerEvent, string message)
        {
            Entries.Enqueue((loggerEvent, message));
        }
    }

    private static void ForceFullGc()
    {
        for (var i = 0; i < 4; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    private static bool WaitForCollection(WeakReference reference, int maxAttempts = 8)
    {
        for (var i = 0; i < maxAttempts; i++)
        {
            if (!reference.IsAlive)
            {
                return true;
            }

            ForceFullGc();
        }

        return !reference.IsAlive;
    }

    private static WeakReference? CaptureInternalRecordCtsWeakRef(TaskCenterService service, string taskId)
    {
        var recordsField = typeof(TaskCenterService).GetField("_recordsById", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(recordsField);
        var records = recordsField!.GetValue(service);
        Assert.NotNull(records);
        var tryGet = records!.GetType().GetMethod("TryGetValue");
        Assert.NotNull(tryGet);
        var args = new object?[] { taskId, null };
        if (!(bool)tryGet!.Invoke(records, args)! || args[1] == null)
        {
            return null;
        }

        var ctsProp = args[1]!.GetType().GetProperty("Cts", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(ctsProp);
        var cts = ctsProp!.GetValue(args[1]);
        return cts != null ? new WeakReference(cts) : null;
    }

    private static int GetTaskCenterVmItemMapCount(TaskCenterViewModel vm)
    {
        var field = typeof(TaskCenterViewModel).GetField("_itemsById", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var map = field!.GetValue(vm) as System.Collections.ICollection;
        Assert.NotNull(map);
        return map!.Count;
    }

    [Fact]
    public async Task OperationScopeAndTaskCenter_ExposeAllDescriptorMetadataStructuredProgressSanitizedDiagnosticsAndMonotonicTimings()
    {
        using var temp = new TempTestDir("op-metadata");
        using var service = new TaskCenterService(maxConcurrency: 2);
        var taskCenterAdapter = new TaskCenterServiceAdapter(service);
        var fs = new TrackingFileSystemService(temp.Root);
        using var parentCts = new CancellationTokenSource();
        using var externalCts = new CancellationTokenSource();

        const string secretToken = "SECRET_API_KEY_987654";
        var projectRootPath = Path.Combine(temp.Root, "game-project");
        var descriptor = new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            Title = "Export Character Assets",
            Detail = "Initializing export",
            OperationKind = "export.character.bundle",
            ProjectKey = "proj-alpha",
            ProjectRootPath = projectRootPath,
            SessionId = "session-101",
            SessionGeneration = 7,
            TabId = "tab-main",
            TabGeneration = 3,
            RequestGeneration = 42,
            CompletionStrategy = OperationCompletionStrategy.PreservePartialOnCancel,
            ResourceKeys = new[] { ResourceAccessCoordinator.ExportDirectoryKey(temp.Root) },
            CanCancel = true,
            StartImmediately = false,
            ExternalCancellationToken = externalCts.Token,
            Lane = ConcurrencyLane.Io,
            Priority = WorkPriority.Interactive,
            Stage = "Prepare",
            TotalUnits = 200,
            DiagnosticRedactor = value => value.Replace(secretToken, "[REDACTED]", StringComparison.Ordinal)
        };

        Assert.Equal(projectRootPath, descriptor.ProjectRootPath);
        Assert.Equal("export.character.bundle", descriptor.OperationKind);

        var executionContext = new ExecutionContextToken("session-101", 7, "tab-main", 3, 42, string.Empty);
        using var scope = new OperationScope(
            taskCenterAdapter,
            fs,
            descriptor.Category,
            descriptor.Title,
            generationId: 42,
            projectSessionId: descriptor.SessionId,
            detail: descriptor.Detail,
            canCancel: descriptor.CanCancel,
            parentCancellationToken: parentCts.Token,
            externalCancellationToken: externalCts.Token,
            onDisposed: null,
            onDisposalError: null,
            descriptor: descriptor,
            executionContext: executionContext,
            projectKey: descriptor.ProjectKey,
            resourceAccess: new ResourceAccessCoordinator());

        Assert.False(string.IsNullOrWhiteSpace(scope.OperationId));
        Assert.Equal(scope.OperationId, scope.ExecutionContext.OperationId);
        Assert.Equal("proj-alpha", scope.ProjectKey);
        Assert.Equal("session-101", scope.ProjectSessionId);
        Assert.Equal(OperationCompletionStrategy.PreservePartialOnCancel, scope.CompletionStrategy);
        Assert.Single(scope.ResourceKeys);

        var initial = service.GetTask(scope.OperationId);
        Assert.NotNull(initial);
        Assert.Equal(scope.OperationId, initial!.Id);
        Assert.Equal(TaskCenterCategory.Export, initial.Category);
        Assert.Equal("export.character.bundle", initial.OperationKind);
        Assert.Equal("proj-alpha", initial.ProjectKey);
        Assert.Equal("session-101", initial.SessionId);
        Assert.Equal(7, initial.SessionGeneration);
        Assert.Equal("tab-main", initial.TabId);
        Assert.Equal(3, initial.TabGeneration);
        Assert.Equal(42, initial.RequestGeneration);
        Assert.Equal(OperationCompletionStrategy.PreservePartialOnCancel, initial.CompletionStrategy);
        Assert.Equal(ConcurrencyLane.Io, initial.Lane);
        Assert.Equal(WorkPriority.Interactive, initial.Priority);
        Assert.Equal("Prepare", initial.Stage);
        Assert.Equal(200, initial.TotalUnits);
        Assert.NotEqual(default, initial.CreatedUtc);
        Assert.NotNull(initial.StartedUtc);
        Assert.True(initial.Duration >= TimeSpan.Zero);
        Assert.True(initial.QueueDuration >= TimeSpan.Zero);

        var d1 = initial.Duration;
        await Task.Delay(25);
        var midRunning = service.GetTask(scope.OperationId)!;
        Assert.True(midRunning.Duration >= d1);

        // Structured progress & Paused transition
        scope.TaskHandle.ReportStructuredProgress(
            progressPercent: 50.0,
            completedUnits: 100,
            totalUnits: 200,
            stage: "Encoding",
            detail: "Encoded half of textures");
        var progSnap = service.GetTask(scope.OperationId)!;
        Assert.Equal(50.0, progSnap.ProgressPercent);
        Assert.Equal(100, progSnap.CompletedUnits);
        Assert.Equal(200, progSnap.TotalUnits);
        Assert.Equal("Encoding", progSnap.Stage);
        Assert.False(progSnap.IsPaused);

        scope.TaskHandle.MarkPaused("Waiting for disk space");
        var pausedSnap = service.GetTask(scope.OperationId)!;
        Assert.True(pausedSnap.IsPaused);
        Assert.Equal("Paused", pausedSnap.Stage);
        Assert.Equal("Waiting for disk space", pausedSnap.Detail);

        scope.TaskHandle.MarkRunning("Resumed encoding", progressPercent: 75.0);
        var resumedSnap = service.GetTask(scope.OperationId)!;
        Assert.False(resumedSnap.IsPaused);
        Assert.Equal(75.0, resumedSnap.ProgressPercent);

        // Sanitized outcome & structured diagnostics
        var rawDiag = new OperationDiagnosticRecord(
            Code: "WARN_TOKEN",
            Stage: "Upload",
            Severity: "Warning",
            Message: $"Header contained {secretToken}",
            FilePath: "hero.bundle",
            PathId: 12345,
            AssetType: "Texture2D");
        scope.CompleteWithResult(
            OperationOutcomeKind.Partial,
            summary: $"Completed with token {secretToken}",
            diagnostics: new[] { rawDiag });

        var finished = service.GetTask(scope.OperationId)!;
        Assert.Equal(TaskCenterState.Completed, finished.State);
        Assert.Equal(OperationOutcomeKind.Partial, finished.OutcomeKind);
        Assert.NotNull(finished.FinishedUtc);
        Assert.DoesNotContain(secretToken, finished.ResultSummary, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", finished.ResultSummary, StringComparison.Ordinal);
        var recordedDiag = Assert.Single(finished.Diagnostics);
        Assert.Equal("WARN_TOKEN", recordedDiag.Code);
        Assert.Equal("Upload", recordedDiag.Stage);
        Assert.Equal("Warning", recordedDiag.Severity);
        Assert.DoesNotContain(secretToken, recordedDiag.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", recordedDiag.Message, StringComparison.Ordinal);
        Assert.Equal("hero.bundle", recordedDiag.FilePath);
        Assert.Equal(12345L, recordedDiag.PathId);
        Assert.Equal("Texture2D", recordedDiag.AssetType);

        // Linked cancellation token cancels when external token cancels
        using var linkedScope = new OperationScope(
            taskCenterAdapter,
            fs,
            TaskCenterCategory.Loading,
            "Linked Cancellation Test",
            generationId: 43,
            parentCancellationToken: parentCts.Token,
            externalCancellationToken: externalCts.Token);
        Assert.False(linkedScope.CancellationToken.IsCancellationRequested);
        externalCts.Cancel();
        Assert.True(linkedScope.CancellationToken.IsCancellationRequested);

        // Queued task tracks non-negative QueueDuration and marks Superseded cleanly
        using var blockedGate = new ManualResetEventSlim(false);
        using var singleWorker = new TaskCenterService(maxConcurrency: 1);
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockerTask = singleWorker.EnqueueAsync(
            TaskCenterCategory.General,
            "Blocker",
            (_, token) =>
            {
                blockerStarted.TrySetResult();
                blockedGate.Wait(token);
                return Task.CompletedTask;
            });
        await blockerStarted.Task;

        string? queuedTaskId = null;
        var queuedWork = singleWorker.EnqueueOperationAsync(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Preview,
                Title = "Queued Preview",
                OperationKind = "preview.mesh",
                CompletionStrategy = OperationCompletionStrategy.LatestWinsSupersede
            },
            (handle, _) =>
            {
                queuedTaskId = handle.TaskId;
                return Task.CompletedTask;
            });
        var queuedEntry = singleWorker.GetSnapshot().Single(e => e.Title == "Queued Preview");
        queuedTaskId = queuedEntry.Id;
        Assert.Equal(TaskCenterState.Queued, queuedEntry.State);
        Assert.Equal(OperationCompletionStrategy.LatestWinsSupersede, queuedEntry.CompletionStrategy);
        await Task.Delay(30);
        singleWorker.MarkSuperseded(queuedTaskId, "Replaced by newer request");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedWork);

        var supersededSnap = singleWorker.GetTask(queuedTaskId)!;
        Assert.Equal(TaskCenterState.Cancelled, supersededSnap.State);
        Assert.Equal(OperationOutcomeKind.Superseded, supersededSnap.OutcomeKind);
        Assert.Equal("Superseded", supersededSnap.Stage);
        Assert.True(supersededSnap.QueueDuration > TimeSpan.Zero);

        blockedGate.Set();
        await blockerTask;
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("supersede")]
    [InlineData("fault")]
    public void OperationScope_ExecutesLifoTempCleanupAcrossAllTerminalOutcomesAndSurvivesFaultyCleanup(string outcome)
    {
        using var temp = new TempTestDir($"lifo-{outcome}");
        using var service = new TaskCenterService();
        var adapter = new TaskCenterServiceAdapter(service);
        var fs = new TrackingFileSystemService(temp.Root);
        var disposalErrors = new List<Exception>();
        var order = new List<string>();
        string tempFile;
        string tempDir = Path.Combine(temp.Root, "owned-subdir");
        Directory.CreateDirectory(tempDir);

        using (var scope = new OperationScope(
            adapter,
            fs,
            TaskCenterCategory.Export,
            $"Cleanup {outcome}",
            generationId: 1,
            onDisposalError: disposalErrors.Add))
        {
            scope.RegisterTempCleanup(() => order.Add("step-1"));
            tempFile = scope.CreateOwnedTempFile("stage", ".tmp");
            scope.RegisterTempCleanup(() => throw new IOException("Simulated cleanup fault"));
            scope.RegisterTempDirectory(tempDir);
            scope.RegisterTempCleanup(() => order.Add("step-last"));

            Assert.True(File.Exists(tempFile));
            Assert.True(Directory.Exists(tempDir));
            Assert.Equal(2, scope.OwnedTempPaths.Count);

            switch (outcome)
            {
                case "complete":
                    scope.Complete("ok");
                    break;
                case "cancel":
                    scope.Cancel();
                    scope.MarkCancelled("cancelled");
                    break;
                case "supersede":
                    scope.MarkSuperseded("superseded");
                    break;
                case "fault":
                    scope.Fail(new InvalidOperationException("boom"));
                    break;
            }
        }

        Assert.False(File.Exists(tempFile));
        Assert.False(Directory.Exists(tempDir));
        Assert.Equal(new[] { "step-last", "step-1" }, order);
        Assert.Single(disposalErrors);
        Assert.IsType<IOException>(disposalErrors[0]);
        Assert.Contains(tempFile, fs.DeletedFiles);
        Assert.Contains(tempDir, fs.DeletedDirectories);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("fail")]
    [InlineData("supersede")]
    [InlineData("abandoned-dispose")]
    public void TaskCenterService_ZeroRetentionAfterEveryTerminalPath(string terminalPath)
    {
        using var temp = new TempTestDir($"gc-{terminalPath}");
        using var service = new TaskCenterService();
        var adapter = new TaskCenterServiceAdapter(service);
        var fs = new TrackingFileSystemService(temp.Root);

        var (scopeWeak, payloadWeak, ctsWeak) = ExecuteAndTerminateOperation(service, adapter, fs, terminalPath);

        Assert.True(WaitForCollection(scopeWeak), $"OperationScope was retained after '{terminalPath}'.");
        Assert.True(WaitForCollection(payloadWeak), $"Captured closure payload was retained after '{terminalPath}'.");
        if (ctsWeak != null)
        {
            Assert.True(WaitForCollection(ctsWeak), $"Internal CTS was retained after '{terminalPath}'.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference ScopeWeak, WeakReference PayloadWeak, WeakReference? CtsWeak) ExecuteAndTerminateOperation(
        TaskCenterService service,
        ITaskCenterService adapter,
        IFileSystemService fs,
        string terminalPath)
    {
        var largePayload = new byte[512 * 1024];
        largePayload[0] = 42;
        var payloadWeak = new WeakReference(largePayload);

        var scope = new OperationScope(
            adapter,
            fs,
            TaskCenterCategory.Analysis,
            $"GC {terminalPath}",
            generationId: 1,
            projectSessionId: "gc-session",
            detail: "Testing GC release",
            canCancel: true,
            parentCancellationToken: CancellationToken.None,
            externalCancellationToken: CancellationToken.None,
            onDisposed: null,
            onDisposalError: null,
            descriptor: new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = $"GC {terminalPath}",
                OnCancelRequested = () => GC.KeepAlive(largePayload),
                DiagnosticRedactor = msg => largePayload.Length > 0 ? msg : msg
            },
            executionContext: null,
            projectKey: "gc-proj",
            resourceAccess: null);

        var scopeWeak = new WeakReference(scope);
        var ctsWeak = CaptureInternalRecordCtsWeakRef(service, scope.OperationId);

        switch (terminalPath)
        {
            case "complete":
                scope.Complete("done");
                scope.Dispose();
                break;
            case "cancel":
                scope.Cancel();
                scope.MarkCancelled("cancelled");
                scope.Dispose();
                break;
            case "fail":
                scope.Fail(new InvalidOperationException("failed"));
                scope.Dispose();
                break;
            case "supersede":
                scope.MarkSuperseded("superseded");
                scope.Dispose();
                break;
            case "abandoned-dispose":
                scope.TaskHandle.Dispose();
                scope.Dispose();
                break;
        }

        return (scopeWeak, payloadWeak, ctsWeak);
    }

    [Fact]
    public void MainWindowViewModel_IsGarbageCollectedAfterDisposeWithBridgedTasks()
    {
        using var temp = new TempTestDir("gc-main-vm");
        var vmWeak = CreateUseAndDisposeMainWindowViewModel(temp.Root);
        Assert.True(WaitForCollection(vmWeak), "MainWindowViewModel remained rooted after Dispose().");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateUseAndDisposeMainWindowViewModel(string tempRoot)
    {
        var store = new WorkspaceProductivityStore(Path.Combine(tempRoot, "prod.json"));
        var recovery = new SessionRecoveryService(Path.Combine(tempRoot, "recovery.json"));
        var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: store,
            sessionRecoveryService: recovery);

        vm.IsIndexingActive = true;
        vm.IndexingProgress.BeginIndexing(totalFiles: 5, currentFile: "a.assets");
        vm.IndexingProgress.MarkCompleted(processedFiles: 5, totalFiles: 5, detail: "done");
        var exportToken = vm.Export.BeginExport(ExportOperationMode.Raw, totalCount: 3, targetFolder: tempRoot);
        Assert.False(exportToken.IsCancellationRequested);
        vm.Export.RequestCancel();
        vm.Export.Complete(succeeded: 0, wasCancelled: true);
        vm.TaskCenter.FlushPendingUpdates();

        var weakRef = new WeakReference(vm);
        vm.Dispose();
        return weakRef;
    }

    [Fact]
    public void TaskCenterService_MultiSessionAndProjectIsolationWorkStrictly()
    {
        using var service = new TaskCenterService();
        using var vmSessionA = new TaskCenterViewModel(service, throttleMs: 0) { SessionIdFilter = "session-A" };
        using var vmProjectB = new TaskCenterViewModel(service, throttleMs: 0) { ProjectKeyFilter = "project-B" };

        using var activeA1 = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Indexing,
            Title = "Session A Active 1",
            SessionId = "session-A",
            ProjectKey = "project-A"
        });
        using var activeA2 = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Preview,
            Title = "Session A Active 2",
            SessionId = "session-A",
            ProjectKey = "project-shared"
        });
        using var doneA = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            Title = "Session A Done",
            SessionId = "session-A",
            ProjectKey = "project-A"
        });
        doneA.Complete("ok");

        using var activeB1 = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Indexing,
            Title = "Session B Active 1",
            SessionId = "session-B",
            ProjectKey = "project-B"
        });
        using var activeBProjectA = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Analysis,
            Title = "Session B Project A",
            SessionId = "session-B",
            ProjectKey = "project-A"
        });
        using var doneB = service.BeginOperation(new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            Title = "Session B Done",
            SessionId = "session-B",
            ProjectKey = "project-B"
        });
        doneB.Complete("ok");

        vmSessionA.FlushPendingUpdates();
        vmProjectB.FlushPendingUpdates();

        Assert.Equal(3, service.GetSessionSnapshot("session-A").Count);
        Assert.Equal(3, service.GetSessionSnapshot("session-B").Count);
        Assert.Equal(3, vmSessionA.TotalTaskCount);
        Assert.Equal(2, vmProjectB.TotalTaskCount);

        // Cancel session-A only; session-B remains running.
        Assert.Equal(2, service.CancelSessionTasks("session-A"));
        Assert.True(activeA1.IsCancellationRequested);
        Assert.True(activeA2.IsCancellationRequested);
        Assert.False(activeB1.IsCancellationRequested);
        Assert.False(activeBProjectA.IsCancellationRequested);
        Assert.Equal(TaskCenterState.Running, service.GetTask(activeB1.TaskId)!.State);

        // Cancel project-A only; project-B remains running.
        Assert.Equal(1, service.CancelProjectTasks("project-A"));
        Assert.True(activeBProjectA.IsCancellationRequested);
        Assert.False(activeB1.IsCancellationRequested);
        Assert.Equal(TaskCenterState.Running, service.GetTask(activeB1.TaskId)!.State);

        // Clear completed history for session-A only (doneA cleared; activeA1/A2 are Cancelling, not terminal).
        var clearedA = service.ClearCompletedHistoryForSession("session-A");
        Assert.Equal(1, clearedA);
        Assert.Null(service.GetTask(doneA.TaskId));
        Assert.NotNull(service.GetTask(doneB.TaskId));

        activeA1.MarkCancelled();
        activeA2.MarkCancelled();
        activeBProjectA.MarkCancelled();
        activeB1.Complete();
    }

    [Fact]
    public async Task TaskCenterViewModel_FlushesTrailingProgressUpdateAutomaticallyAndClearsStateOnDispose()
    {
        long fakeClockMs = 1000;
        using var service = new TaskCenterService();
        using var vm = new TaskCenterViewModel(
            service,
            throttleMs: 40,
            clockTicksProvider: () => Volatile.Read(ref fakeClockMs));

        using var handle = service.BeginTrackedTask(TaskCenterCategory.Export, "Throttled Export");
        vm.FlushPendingUpdates();
        var item = Assert.Single(vm.Tasks);

        // Keep fake clock frozen within the throttle window so every rapid tick hits the trailing-timer branch.
        handle.ReportProgress(10.0, "Step 10");
        for (var i = 11; i <= 99; i++)
        {
            handle.ReportProgress(i, $"Step {i}");
        }
        handle.ReportProgress(99.5, "Final throttled step");

        // Wait for the real trailing flush timer without manually calling FlushPendingUpdates().
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && (Math.Abs(item.ProgressPercent - 99.5) > 0.01 || item.Detail != "Final throttled step"))
        {
            await Task.Delay(15);
        }

        Assert.Equal(99.5, item.ProgressPercent, 2);
        Assert.Equal("Final throttled step", item.Detail);
        Assert.True(GetTaskCenterVmItemMapCount(vm) == 1);

        vm.Dispose();
        Assert.Empty(vm.Tasks);
        Assert.Empty(vm.ActiveTasks);
        Assert.Empty(vm.HistoryTasks);
        Assert.Equal(0, GetTaskCenterVmItemMapCount(vm));

        handle.Complete("done");
    }

    [Fact]
    public void TaskCenterService_DisposeTransitionsAllActiveStatesSafelyAndIsolatesFaultySubscribersAndPreservesFifo()
    {
        var previousLogger = Logger.Default;
        var logger = new CapturingLogger();
        Logger.Default = logger;
        try
        {
            var receivedOrder = new List<(string? TaskId, TaskCenterChangeKind Kind)>();
            TaskCenterService service = new(maxConcurrency: 2);
            var reentrantTriggered = false;

            service.TaskChanged += _ => throw new InvalidOperationException("Faulty subscriber boom");
            service.TaskChanged += evt =>
            {
                receivedOrder.Add((evt.TaskId, evt.Kind));
                if (!reentrantTriggered && evt.Kind == TaskCenterChangeKind.Added)
                {
                    reentrantTriggered = true;
                    service.ReportProgress(evt.TaskId!, 25.0, "Reentrant progress", null);
                }

                // Calling read APIs inside callback must never deadlock.
                _ = service.GetSnapshot();
            };

            var queuedHandle = service.BeginOperation(new OperationDescriptor
            {
                Category = TaskCenterCategory.Loading,
                Title = "Queued Item",
                StartImmediately = false
            });
            var runningHandle = service.BeginOperation(new OperationDescriptor
            {
                Category = TaskCenterCategory.Indexing,
                Title = "Running Item",
                StartImmediately = true
            });
            var cancellingHandle = service.BeginOperation(new OperationDescriptor
            {
                Category = TaskCenterCategory.Export,
                Title = "Cancelling Item",
                StartImmediately = true
            });
            cancellingHandle.MarkCancelling("Stopping...");

            // FIFO ordering: queued Added must arrive before its re-entrant Updated, and before subsequent items.
            var queuedEvents = receivedOrder.Where(e => e.TaskId == queuedHandle.TaskId).Select(e => e.Kind).ToList();
            Assert.Equal(new[] { TaskCenterChangeKind.Added, TaskCenterChangeKind.Updated }, queuedEvents);
            Assert.True(
                receivedOrder.FindIndex(e => e.TaskId == queuedHandle.TaskId && e.Kind == TaskCenterChangeKind.Updated)
                < receivedOrder.FindIndex(e => e.TaskId == runningHandle.TaskId && e.Kind == TaskCenterChangeKind.Added));

            service.Dispose();

            foreach (var id in new[] { queuedHandle.TaskId, runningHandle.TaskId, cancellingHandle.TaskId })
            {
                var snap = service.GetTask(id);
                Assert.NotNull(snap);
                Assert.Equal(TaskCenterState.Cancelled, snap!.State);
                Assert.NotNull(snap.FinishedUtc);
                Assert.False(snap.CanCancel);
            }

            Assert.True(queuedHandle.IsCancellationRequested);
            Assert.True(runningHandle.IsCancellationRequested);
            Assert.True(cancellingHandle.IsCancellationRequested);
            Assert.Contains(logger.Entries, e => e.Message.Contains("Faulty subscriber boom", StringComparison.Ordinal));

            queuedHandle.Dispose();
            runningHandle.Dispose();
            cancellingHandle.Dispose();
        }
        finally
        {
            Logger.Default = previousLogger;
        }
    }

    [Fact]
    public async Task MemoryBudgetTracker_SupportsSeparateCpuIoLanesAboveEightAndPrioritizesInteractiveBeforeBatch()
    {
        var policy = MemoryBudgetPolicy.Default.With(
            maxCpuConcurrency: 12,
            maxIoConcurrency: 12,
            interactiveBurstFairnessLimit: 2);
        using var tracker = new MemoryBudgetTracker(policy);

        // Verify both CPU and IO lanes independently grant 12 concurrent leases without capping at 8.
        var cpuLeases = new List<ConcurrencyLease>(12);
        var ioLeases = new List<ConcurrencyLease>(12);
        try
        {
            for (var i = 0; i < 12; i++)
            {
                cpuLeases.Add(await tracker.AcquireCpuSlotAsync(WorkPriority.Batch));
                ioLeases.Add(await tracker.AcquireIoSlotAsync(WorkPriority.Batch));
            }

            var snap = tracker.GetSnapshot();
            Assert.Equal(12, snap.ActiveCpuWork);
            Assert.Equal(12, snap.ActiveIoWork);
        }
        finally
        {
            foreach (var lease in cpuLeases)
            {
                lease.Dispose();
            }
            foreach (var lease in ioLeases)
            {
                lease.Dispose();
            }
        }

        // Verify Interactive waiters preempt Batch waiters, while fairness limit admits Batch after burst limit.
        var schedulingPolicy = MemoryBudgetPolicy.Default.With(
            maxCpuConcurrency: 1,
            maxIoConcurrency: 2,
            interactiveBurstFairnessLimit: 2);
        using var scheduler = new MemoryBudgetTracker(schedulingPolicy);
        var held = await scheduler.AcquireCpuSlotAsync(WorkPriority.Batch);

        var grantOrder = new ConcurrentQueue<string>();
        var batchWaiters = new[]
        {
            scheduler.AcquireCpuSlotAsync(WorkPriority.Batch).AsTask(),
            scheduler.AcquireCpuSlotAsync(WorkPriority.Batch).AsTask()
        };
        var interactiveWaiters = new[]
        {
            scheduler.AcquireCpuSlotAsync(WorkPriority.Interactive).AsTask(),
            scheduler.AcquireCpuSlotAsync(WorkPriority.Interactive).AsTask(),
            scheduler.AcquireCpuSlotAsync(WorkPriority.Interactive).AsTask()
        };

        var monitors = new List<Task>
        {
            ObserveGrant(interactiveWaiters[0], "I1", grantOrder),
            ObserveGrant(interactiveWaiters[1], "I2", grantOrder),
            ObserveGrant(interactiveWaiters[2], "I3", grantOrder),
            ObserveGrant(batchWaiters[0], "B1", grantOrder),
            ObserveGrant(batchWaiters[1], "B2", grantOrder)
        };

        held.Dispose();
        await Task.WhenAll(monitors);

        Assert.Equal(new[] { "I1", "I2", "B1", "I3", "B2" }, grantOrder.ToArray());

        // TaskCenterService integrates with BudgetTracker and executes >8 concurrent operations.
        using var taskService = new TaskCenterService(maxConcurrency: 12, budgetTracker: tracker);
        var activeCount = 0;
        var peakCount = 0;
        using var allEntered = new CountdownEvent(12);
        using var releaseAll = new ManualResetEventSlim(false);
        var workTasks = Enumerable.Range(0, 12).Select(i =>
            taskService.RunOperationAsync(
                new OperationDescriptor
                {
                    Category = TaskCenterCategory.Analysis,
                    Title = $"Concurrent {i}",
                    Lane = ConcurrencyLane.Cpu,
                    Priority = WorkPriority.Interactive
                },
                async (_, token) =>
                {
                    var current = Interlocked.Increment(ref activeCount);
                    UpdatePeak(ref peakCount, current);
                    allEntered.Signal();
                    await Task.Run(() => releaseAll.Wait(token), token);
                    Interlocked.Decrement(ref activeCount);
                })).ToArray();

        Assert.True(allEntered.Wait(TimeSpan.FromSeconds(10)), $"Expected 12 concurrent tasks, observed peak {peakCount}.");
        Assert.Equal(12, peakCount);
        releaseAll.Set();
        await Task.WhenAll(workTasks);
    }

    private static async Task ObserveGrant(Task<ConcurrencyLease> leaseTask, string label, ConcurrentQueue<string> order)
    {
        using var lease = await leaseTask;
        order.Enqueue(label);
    }

    private static void UpdatePeak(ref int peak, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref peak);
            if (candidate <= current || Interlocked.CompareExchange(ref peak, candidate, current) == current)
            {
                return;
            }
        }
    }
}
