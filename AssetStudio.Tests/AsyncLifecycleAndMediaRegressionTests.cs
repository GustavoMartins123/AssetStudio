#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AsyncLifecycleAndMediaRegressionTests
{
    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; }

        public TempDirectory(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class FakeBackgroundUiDispatcher : IUiDispatcher
    {
        private readonly Func<Func<Task<bool>>, Task<bool>>? _asyncBoolInvoker;

        public FakeBackgroundUiDispatcher(Func<Func<Task<bool>>, Task<bool>>? asyncBoolInvoker = null)
        {
            _asyncBoolInvoker = asyncBoolInvoker;
        }

        public bool CheckAccess() => false;

        public void Post(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => _ = Task.Run(action);

        public Task InvokeAsync(Action action, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => Task.Run(action);

        public Task<T> InvokeAsync<T>(Func<T> func, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => Task.Run(func);

        public Task InvokeAsync(Func<Task> asyncAction, UiDispatchPriority priority = UiDispatchPriority.Normal)
            => Task.Run(asyncAction);

        public Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc, UiDispatchPriority priority = UiDispatchPriority.Normal)
        {
            if (typeof(T) == typeof(bool) && _asyncBoolInvoker != null)
            {
                return (Task<T>)(object)_asyncBoolInvoker((Func<Task<bool>>)(object)asyncFunc);
            }

            return Task.Run(asyncFunc);
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        private readonly Func<string, string, Task<bool>> _confirm;

        public StubDialogService(Func<string, string, Task<bool>> confirm)
        {
            _confirm = confirm;
        }

        public int ConfirmCallCount => Volatile.Read(ref _confirmCallCount);
        private int _confirmCallCount;

        public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        public Task<string?> PickOpenFolderAsync(FolderPickerRequest request) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request) => Task.FromResult<string?>(null);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message) => Task.FromResult(RiskyLoadChoice.Cancel);
        public Task<bool> ShowExportOptionsAsync(AppSettings settings) => Task.FromResult(false);
        public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath) => Task.FromResult<ProjectManagerDialogResult?>(null);
        public Task<bool> CopyTextToClipboardAsync(string text) => Task.FromResult(true);
        public Task<bool> OpenPathInExplorerAsync(string path) => Task.FromResult(false);
        public Task<bool> OpenUrlAsync(string url) => Task.FromResult(false);

        public Task<bool> ConfirmAsync(string title, string message)
        {
            Interlocked.Increment(ref _confirmCallCount);
            return _confirm(title, message);
        }
    }

    private static object GetIoLock(SessionRecoveryService service)
    {
        var field = typeof(SessionRecoveryService).GetField("_ioLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var ioLock = field!.GetValue(service);
        Assert.NotNull(ioLock);
        return ioLock!;
    }

    private static SessionRecoveryState ReadCheckpoint(string path)
    {
        var json = File.ReadAllText(path);
        var state = JsonSerializer.Deserialize<SessionRecoveryState>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        Assert.NotNull(state);
        return state!;
    }

    [Fact]
    public async Task SessionRecoveryService_StaleDirtyWriteCannotOverwriteCleanShutdown()
    {
        using var temp = new TempDirectory("recovery-clean");
        var checkpointPath = Path.Combine(temp.Path, "session-recovery.json");
        using var service = new SessionRecoveryService(checkpointPath);

        service.BeginSession(projectKey: "proj-a", projectId: "p1", projectName: "Alpha");
        var ioLock = GetIoLock(service);

        Task dirtyWriteTask = null!;
        Task cleanShutdownTask = null!;
        lock (ioLock)
        {
            dirtyWriteTask = Task.Run(() => service.UpdateCheckpoint(s => s.ProjectName = "DirtySnapshot"));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (service.CurrentSessionSnapshot?.ProjectName != "DirtySnapshot" && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal("DirtySnapshot", service.CurrentSessionSnapshot?.ProjectName);

            cleanShutdownTask = Task.Run(service.MarkCleanShutdown);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (service.CurrentSessionSnapshot?.IsCleanShutdown != true && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.True(service.CurrentSessionSnapshot?.IsCleanShutdown);
        }

        await Task.WhenAll(dirtyWriteTask, cleanShutdownTask).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(service.DetectPendingRecovery());
        var persisted = ReadCheckpoint(checkpointPath);
        Assert.True(persisted.IsCleanShutdown);
    }

    [Fact]
    public async Task SessionRecoveryService_StaleDirtyWriteCannotOverwriteNewBeginSession()
    {
        using var temp = new TempDirectory("recovery-begin");
        var checkpointPath = Path.Combine(temp.Path, "session-recovery.json");
        using var service = new SessionRecoveryService(checkpointPath);

        service.BeginSession(projectKey: "proj-a", projectId: "p1", projectName: "Alpha");
        var ioLock = GetIoLock(service);

        Task staleDirtyTask = null!;
        Task newSessionTask = null!;
        lock (ioLock)
        {
            staleDirtyTask = Task.Run(() => service.UpdateCheckpoint(s => s.ProjectName = "StaleDirty"));
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (service.CurrentSessionSnapshot?.ProjectName != "StaleDirty" && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal("StaleDirty", service.CurrentSessionSnapshot?.ProjectName);

            newSessionTask = Task.Run(() => service.BeginSession(projectKey: "proj-b", projectId: "p2", projectName: "Beta"));
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (service.CurrentSessionSnapshot?.ProjectId != "p2" && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5);
            }
            Assert.Equal("p2", service.CurrentSessionSnapshot?.ProjectId);
        }

        await Task.WhenAll(staleDirtyTask, newSessionTask).WaitAsync(TimeSpan.FromSeconds(5));

        var persisted = ReadCheckpoint(checkpointPath);
        Assert.Equal("p2", persisted.ProjectId);
        Assert.Equal("Beta", persisted.ProjectName);
        Assert.False(persisted.IsCleanShutdown);
    }

    [Fact]
    public void SessionRecoveryService_ScheduleCheckpointAfterDisposeDoesNotWrite()
    {
        using var temp = new TempDirectory("recovery-disposed");
        var checkpointPath = Path.Combine(temp.Path, "session-recovery.json");
        var service = new SessionRecoveryService(checkpointPath);
        service.Dispose();

        service.ScheduleCheckpoint(s => s.ProjectName = "ShouldNotPersist", debounceMilliseconds: 0);
        service.FlushPendingCheckpoint();

        Assert.False(File.Exists(checkpointPath));
    }

    [Fact]
    public void OperationCoordinator_DescriptorFactoryPreservesAllMetadataAndRedactorAndCancelCallback()
    {
        using var temp = new TempDirectory("op-coord-desc");
        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            TaskCenterService = taskCenter
        });
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-desc",
            ProjectRootPath = temp.Path,
            IndexCacheDirectory = Path.Combine(temp.Path, "index"),
            IsLazyMode = true
        });

        using var coordinator = new OperationCoordinator(
            uiDispatcher: ImmediateUiDispatcher.Instance,
            clock: root.Clock,
            fileSystem: root.FileSystem,
            operationScopeFactory: (category, title, detail, canCancel, ct) =>
                session.CreateOperationScope(category, title, detail, canCancel, ct))
        {
            ProjectSessionScope = session,
            DescriptorOperationScopeFactory = (descriptor, ct) => session.CreateOperationScope(descriptor, ct)
        };

        var cancelCallbackInvoked = 0;
        const string secret = "TOP_SECRET_VALUE_42";
        var resourceKey = ResourceAccessCoordinator.ExportFileKey(Path.Combine(temp.Path, "report.json"));
        var descriptor = new OperationDescriptor
        {
            Category = TaskCenterCategory.Export,
            Title = "Sanitized Diagnostic Export",
            Detail = "Initial detail",
            OperationKind = "export.diagnostics-report",
            ProjectRootPath = temp.Path,
            TabId = "tab-1",
            TabGeneration = 5,
            RequestGeneration = 9,
            CompletionStrategy = OperationCompletionStrategy.PreservePartialOnCancel,
            ResourceKeys = new[] { resourceKey },
            CanCancel = true,
            Lane = ConcurrencyLane.Io,
            Priority = WorkPriority.Interactive,
            Stage = "Collecting",
            TotalUnits = 123,
            DiagnosticRedactor = text => text.Replace(secret, "[REDACTED]", StringComparison.Ordinal),
            OnCancelRequested = () => Interlocked.Increment(ref cancelCallbackInvoked)
        };

        using var scope = coordinator.BeginOperationScope(descriptor);
        Assert.NotNull(scope);
        Assert.Equal(OperationCompletionStrategy.PreservePartialOnCancel, scope!.CompletionStrategy);
        Assert.Equal(new[] { resourceKey }, scope.ResourceKeys);

        var entry = taskCenter.GetTask(scope.OperationId);
        Assert.NotNull(entry);
        Assert.Equal("export.diagnostics-report", entry!.OperationKind);
        Assert.Equal(OperationCompletionStrategy.PreservePartialOnCancel, entry.CompletionStrategy);
        Assert.Equal(ConcurrencyLane.Io, entry.Lane);
        Assert.Equal(WorkPriority.Interactive, entry.Priority);
        Assert.Equal("Collecting", entry.Stage);
        Assert.Equal(123, entry.TotalUnits);
        Assert.Equal("tab-1", entry.TabId);
        Assert.Equal(5, entry.TabGeneration);
        Assert.Equal(9, entry.RequestGeneration);

        scope.Cancel();
        Assert.Equal(1, Volatile.Read(ref cancelCallbackInvoked));

        using var redactionScope = coordinator.BeginOperationScope(descriptor);
        Assert.NotNull(redactionScope);
        redactionScope!.Fail(new InvalidOperationException($"Failure leaked {secret}"));
        var failedEntry = taskCenter.GetTask(redactionScope.OperationId);
        Assert.NotNull(failedEntry);
        Assert.DoesNotContain(secret, failedEntry!.ErrorSummary, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", failedEntry.ErrorSummary, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, failedEntry.DiagnosticDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskCenterService_IoSaturationDoesNotStarveQueuedCpuTasks()
    {
        var policy = MemoryBudgetPolicy.Default.With(maxIoConcurrency: 1, maxCpuConcurrency: 2);
        using var tracker = new MemoryBudgetTracker(policy);
        using var service = new TaskCenterService(maxConcurrency: 2, budgetTracker: tracker);

        using var externalIoSlot = await tracker.AcquireIoSlotAsync(WorkPriority.Interactive);

        var ioTasks = new List<Task<int>>();
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var prio = i % 2 == 0 ? WorkPriority.Interactive : WorkPriority.Batch;
            ioTasks.Add(service.EnqueueOperationAsync(
                new OperationDescriptor
                {
                    Category = TaskCenterCategory.Export,
                    Title = $"IO-{idx}",
                    Lane = ConcurrencyLane.Io,
                    Priority = prio
                },
                async (_, ct) =>
                {
                    await Task.Delay(5, ct);
                    return idx;
                }));
        }

        var cpuTasks = new List<Task<int>>();
        for (var i = 0; i < 2; i++)
        {
            var idx = i;
            cpuTasks.Add(service.EnqueueOperationAsync(
                new OperationDescriptor
                {
                    Category = TaskCenterCategory.Analysis,
                    Title = $"CPU-{idx}",
                    Lane = ConcurrencyLane.Cpu,
                    Priority = WorkPriority.Batch
                },
                (_, _) => Task.FromResult(100 + idx)));
        }

        var cpuResults = await Task.WhenAll(cpuTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 100, 101 }, cpuResults);
        Assert.All(ioTasks, t => Assert.False(t.IsCompleted));

        externalIoSlot.Dispose();

        var ioResults = await Task.WhenAll(ioTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 0, 1, 2, 3 }, ioResults);
    }

    [Fact]
    public async Task TaskCenterService_ConcurrentDisposeThrowsCleanObjectDisposedException()
    {
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var service = new TaskCenterService(maxConcurrency: 2);
            var unexpectedErrors = new ConcurrentQueue<Exception>();
            var startGate = new ManualResetEventSlim(false);
            var workers = new List<Task>();

            for (var i = 0; i < 4; i++)
            {
                workers.Add(Task.Run(async () =>
                {
                    startGate.Wait();
                    for (var j = 0; j < 20; j++)
                    {
                        try
                        {
                            using var handle = service.BeginOperation(new OperationDescriptor
                            {
                                Category = TaskCenterCategory.General,
                                Title = $"op-{j}"
                            });
                            handle.Complete();
                        }
                        catch (ObjectDisposedException ode)
                        {
                            if (!string.Equals(ode.ObjectName, nameof(TaskCenterService), StringComparison.Ordinal))
                            {
                                unexpectedErrors.Enqueue(ode);
                            }
                        }
                        catch (Exception ex)
                        {
                            unexpectedErrors.Enqueue(ex);
                        }

                        try
                        {
                            await service.EnqueueOperationAsync(
                                new OperationDescriptor
                                {
                                    Category = TaskCenterCategory.General,
                                    Title = $"enq-{j}"
                                },
                                (_, _) => Task.CompletedTask);
                        }
                        catch (ObjectDisposedException ode)
                        {
                            if (!string.Equals(ode.ObjectName, nameof(TaskCenterService), StringComparison.Ordinal))
                            {
                                unexpectedErrors.Enqueue(ode);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (Exception ex)
                        {
                            unexpectedErrors.Enqueue(ex);
                        }
                    }
                }));
            }

            var disposeTask = Task.Run(() =>
            {
                startGate.Wait();
                Thread.SpinWait(50);
                service.Dispose();
            });

            startGate.Set();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Empty(unexpectedErrors);

            var beginEx = Assert.Throws<ObjectDisposedException>(() =>
                service.BeginOperation(new OperationDescriptor { Category = TaskCenterCategory.General, Title = "after" }));
            Assert.Equal(nameof(TaskCenterService), beginEx.ObjectName);

            var enqueueEx = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                service.EnqueueOperationAsync(
                    new OperationDescriptor { Category = TaskCenterCategory.General, Title = "after" },
                    (_, _) => Task.CompletedTask));
            Assert.Equal(nameof(TaskCenterService), enqueueEx.ObjectName);

            var runEx = await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                service.RunOperationAsync(
                    new OperationDescriptor { Category = TaskCenterCategory.General, Title = "after" },
                    (_, _) => Task.CompletedTask));
            Assert.Equal(nameof(TaskCenterService), runEx.ObjectName);
        }
    }

    [Fact]
    public async Task ApplicationLifecycleCoordinator_AbortedNavigationRecreatesPromptCts()
    {
        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = new FakeBackgroundUiDispatcher(),
            TaskCenterService = taskCenter
        });
        using var coordinator = new ApplicationLifecycleCoordinator(root.Scope);
        var dialog = new StubDialogService((_, _) => Task.FromResult(true));

        var navigatedFalse = await coordinator.ExecuteReturnToProjectManagerAsync(
            isWindowClosingOrClosed: () => false,
            confirmLeaveScene3DSessionAsync: () => Task.FromResult(true),
            stopBackgroundWorkForNavigationAsync: () => Task.CompletedTask,
            resolveCurrentProjectId: () => "p1",
            navigateToProjectManager: _ => false);

        Assert.False(navigatedFalse);
        Assert.False(coordinator.IsReturningToProjectManager);
        Assert.True(coordinator.PromptConfirmExternalCascade(dialog, () => false, 10, 5));
        Assert.Equal(1, dialog.ConfirmCallCount);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ExecuteReturnToProjectManagerAsync(
                isWindowClosingOrClosed: () => false,
                confirmLeaveScene3DSessionAsync: () => Task.FromResult(true),
                stopBackgroundWorkForNavigationAsync: () => Task.FromException(new InvalidOperationException("boom")),
                resolveCurrentProjectId: () => "p1",
                navigateToProjectManager: _ => true));

        Assert.False(coordinator.IsReturningToProjectManager);
        Assert.True(coordinator.PromptConfirmExternalCascade(dialog, () => false, 10, 5));
        Assert.Equal(2, dialog.ConfirmCallCount);
    }

    [Fact]
    public async Task ApplicationLifecycleCoordinator_PromptCancellationReturnsPromptlyWithoutDisposedCapture()
    {
        var allowUiLambda = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedLambdaTask = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new FakeBackgroundUiDispatcher(asyncFunc =>
        {
            var run = Task.Run(async () =>
            {
                await allowUiLambda.Task.ConfigureAwait(false);
                return await asyncFunc().ConfigureAwait(false);
            });
            queuedLambdaTask.TrySetResult(run);
            return run;
        });

        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = dispatcher,
            TaskCenterService = taskCenter
        });
        using var coordinator = new ApplicationLifecycleCoordinator(root.Scope);
        using var cancelCts = new CancellationTokenSource();
        var dialog = new StubDialogService((_, _) => Task.FromResult(true));

        var promptTask = Task.Run(() =>
            coordinator.PromptConfirmExternalCascade(dialog, () => false, 10, 5, cancelCts.Token));

        var uiRun = await queuedLambdaTask.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var sw = Stopwatch.StartNew();
        cancelCts.Cancel();
        var result = await promptTask.WaitAsync(TimeSpan.FromSeconds(5));
        sw.Stop();

        Assert.False(result);
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(500));

        allowUiLambda.TrySetResult(true);
        var lateResult = await uiRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(lateResult);
        Assert.Equal(0, dialog.ConfirmCallCount);
    }

    [Fact]
    public void ResourceLifetimeCoordinator_ResetPendingPromptsRestoresMemoryPressureDialog()
    {
        var dispatcher = new FakeBackgroundUiDispatcher();
        using var coordinator = new ResourceLifetimeCoordinator(dispatcher);
        var calls = 0;

        coordinator.CancelPendingPrompts();
        var canceledResult = coordinator.HandleMemoryPressureCallback(
            () => false,
            _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(MemoryPressureResult.Continue);
            },
            "load",
            90,
            85);
        Assert.Equal(MemoryPressureResult.StopAndKeep, canceledResult);
        Assert.Equal(0, Volatile.Read(ref calls));

        coordinator.ResetPendingPrompts();
        var restoredResult = coordinator.HandleMemoryPressureCallback(
            () => false,
            _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(MemoryPressureResult.Continue);
            },
            "load",
            90,
            85);
        Assert.Equal(MemoryPressureResult.Continue, restoredResult);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task WorkspaceTabScope_ConcurrentSuspendAndResumeMaintainValidTransitionOrder()
    {
        using var tab = new WorkspaceTabScope("tab-concurrency", generationId: 1);
        var transitions = new List<(TabLifecycleState From, TabLifecycleState To)>();
        var transitionsLock = new object();

        tab.LifecycleStateChanged += (from, to) =>
        {
            lock (transitionsLock)
            {
                transitions.Add((from, to));
            }
        };

        var workers = new Task[8];
        for (var i = 0; i < workers.Length; i++)
        {
            var workerIndex = i;
            workers[i] = Task.Run(() =>
            {
                for (var iter = 0; iter < 200; iter++)
                {
                    if ((workerIndex + iter) % 2 == 0)
                    {
                        tab.Suspend();
                    }
                    else
                    {
                        tab.Resume();
                    }
                }
            });
        }

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));

        lock (transitionsLock)
        {
            Assert.NotEmpty(transitions);
            for (var i = 0; i < transitions.Count; i++)
            {
                var (from, to) = transitions[i];
                var validPair = (from, to) is
                    (TabLifecycleState.Active, TabLifecycleState.Suspending)
                    or (TabLifecycleState.Suspending, TabLifecycleState.Suspended)
                    or (TabLifecycleState.Suspended, TabLifecycleState.Resuming)
                    or (TabLifecycleState.Resuming, TabLifecycleState.Active);
                Assert.True(validPair, $"Unexpected transition {from} -> {to} at index {i}.");

                if (i > 0)
                {
                    Assert.Equal(transitions[i - 1].To, from);
                }
            }

            Assert.Equal(transitions[^1].To, tab.LifecycleState);
        }
    }

    [Fact]
    public void OperationScope_LinksBothDescriptorAndCallerExternalCancellationTokens()
    {
        using var temp = new TempDirectory("op-dual-ct");
        using var taskCenter = new TaskCenterService(maxConcurrency: 2);
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            TaskCenterService = taskCenter
        });
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "proj-dual-ct",
            ProjectRootPath = temp.Path,
            IndexCacheDirectory = Path.Combine(temp.Path, "index"),
            IsLazyMode = true
        });

        using var descriptorCts1 = new CancellationTokenSource();
        using var callerCts1 = new CancellationTokenSource();
        using var scope1 = session.CreateOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = "Dual Token Descriptor Cancel",
                ExternalCancellationToken = descriptorCts1.Token
            },
            callerCts1.Token);

        Assert.False(scope1.CancellationToken.IsCancellationRequested);
        Assert.False(scope1.TaskHandle.Token.IsCancellationRequested);
        descriptorCts1.Cancel();
        Assert.True(scope1.CancellationToken.IsCancellationRequested);
        Assert.True(scope1.TaskHandle.Token.IsCancellationRequested);

        using var descriptorCts2 = new CancellationTokenSource();
        using var callerCts2 = new CancellationTokenSource();
        using var scope2 = session.CreateOperationScope(
            new OperationDescriptor
            {
                Category = TaskCenterCategory.Analysis,
                Title = "Dual Token Caller Cancel",
                ExternalCancellationToken = descriptorCts2.Token
            },
            callerCts2.Token);

        Assert.False(scope2.CancellationToken.IsCancellationRequested);
        Assert.False(scope2.TaskHandle.Token.IsCancellationRequested);
        callerCts2.Cancel();
        Assert.True(scope2.CancellationToken.IsCancellationRequested);
        Assert.True(scope2.TaskHandle.Token.IsCancellationRequested);
    }
}
