#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class WorkspaceProductivityTaskCenterAndI18nTests
{
    private static readonly Regex AxamlClickAttributeRegex = new(
        @"\bClick\s*=",
        RegexOptions.CultureInvariant);

    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"assetstudio-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    #region 1. Activity-Based Workspace Layouts Persisted Per Project

    [Fact]
    public void WorkspaceLayouts_AllFourActivitiesPersistPerProjectWithIsolationAndAtomicReload()
    {
        var tempDir = CreateTempDirectory("layouts");
        try
        {
            var storePath = Path.Combine(tempDir, "workspace-productivity.json");
            var store = new WorkspaceProductivityStore(storePath);

            // Customize all 4 activities on project-alpha
            store.SaveWorkspaceLayoutPreset("project-alpha", new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Inspection,
                LeftTab = WorkspaceLeftTab.AssetList,
                RightTab = WorkspaceRightTab.Preview,
                ShowLeftPane = true,
                ShowPreviewInfoBar = false,
                ShowTaskCenterPanel = true,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = 0.62,
                RightSplitRatio = 0.55,
                DisplayAll = false,
                DisplayInfo = true,
                EnablePreview = true,
                PreferredSearchFilter = "hero",
                PreferredTypeFilter = "Texture2D"
            }, setAsActive: true);

            store.SaveWorkspaceLayoutPreset("project-alpha", new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Editing,
                LeftTab = WorkspaceLeftTab.AssetList,
                RightTab = WorkspaceRightTab.Dump,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = false,
                LeftPaneWidthRatio = 0.38,
                RightSplitRatio = 0.72,
                DisplayAll = true,
                DisplayInfo = false,
                EnablePreview = true,
                PreferredSearchFilter = "config",
                PreferredTypeFilter = "MonoBehaviour"
            });

            store.SaveWorkspaceLayoutPreset("project-alpha", new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Comparison,
                LeftTab = WorkspaceLeftTab.AssetClasses,
                RightTab = WorkspaceRightTab.References,
                ShowLeftPane = true,
                ShowPreviewInfoBar = true,
                ShowTaskCenterPanel = true,
                ShowAssemblyExplorer = false,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = 0.52,
                RightSplitRatio = 0.48,
                DisplayAll = true,
                DisplayInfo = true,
                EnablePreview = false,
                PreferredSearchFilter = "diff"
            });

            store.SaveWorkspaceLayoutPreset("project-alpha", new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Reconstruction,
                LeftTab = WorkspaceLeftTab.SceneHierarchy,
                RightTab = WorkspaceRightTab.Script,
                ShowLeftPane = false,
                ShowPreviewInfoBar = false,
                ShowTaskCenterPanel = false,
                ShowAssemblyExplorer = true,
                ShowReferencesSummary = true,
                LeftPaneWidthRatio = double.NaN, // must safely clamp/fallback
                RightSplitRatio = 5.0,           // must safely clamp to MaxSplitRatio
                DisplayAll = true,
                DisplayInfo = true,
                EnablePreview = true
            }, setAsActive: true);

            // Customize project-beta independently
            store.SaveWorkspaceLayoutPreset("project-beta", new WorkspaceLayoutPreset
            {
                Activity = WorkspaceActivityKind.Editing,
                LeftTab = WorkspaceLeftTab.SceneHierarchy,
                RightTab = WorkspaceRightTab.Script,
                LeftPaneWidthRatio = 0.30,
                RightSplitRatio = 0.80,
                ShowTaskCenterPanel = true
            }, setAsActive: true);

            // Reload fresh store from disk to prove atomic JSON persistence
            var reloaded = new WorkspaceProductivityStore(storePath);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            Assert.Equal(WorkspaceActivityKind.Reconstruction, reloaded.GetActiveWorkspaceActivity("project-alpha"));
            Assert.Equal(WorkspaceActivityKind.Editing, reloaded.GetActiveWorkspaceActivity("project-beta"));

            var alphaInspection = reloaded.GetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Inspection);
            Assert.Equal(0.62, alphaInspection.LeftPaneWidthRatio, 3);
            Assert.False(alphaInspection.ShowPreviewInfoBar);
            Assert.True(alphaInspection.ShowTaskCenterPanel);
            Assert.Equal("hero", alphaInspection.PreferredSearchFilter);
            Assert.Equal("Texture2D", alphaInspection.PreferredTypeFilter);

            var alphaEditing = reloaded.GetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Editing);
            Assert.Equal(0.38, alphaEditing.LeftPaneWidthRatio, 3);
            Assert.Equal(0.72, alphaEditing.RightSplitRatio, 3);
            Assert.Equal(WorkspaceRightTab.Dump, alphaEditing.RightTab);

            var alphaComparison = reloaded.GetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Comparison);
            Assert.Equal(WorkspaceLeftTab.AssetClasses, alphaComparison.LeftTab);
            Assert.Equal(WorkspaceRightTab.References, alphaComparison.RightTab);
            Assert.False(alphaComparison.EnablePreview);

            var alphaReconstruction = reloaded.GetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Reconstruction);
            Assert.False(alphaReconstruction.ShowLeftPane);
            Assert.True(alphaReconstruction.ShowAssemblyExplorer);
            Assert.InRange(alphaReconstruction.LeftPaneWidthRatio, WorkspaceLayoutPreset.MinSplitRatio, WorkspaceLayoutPreset.MaxSplitRatio);
            Assert.Equal(WorkspaceLayoutPreset.MaxSplitRatio, alphaReconstruction.RightSplitRatio, 3);

            // Project-beta remains isolated
            var betaEditing = reloaded.GetWorkspaceLayoutPreset("project-beta", WorkspaceActivityKind.Editing);
            Assert.Equal(0.30, betaEditing.LeftPaneWidthRatio, 3);
            Assert.Equal(WorkspaceLeftTab.SceneHierarchy, betaEditing.LeftTab);
            Assert.True(betaEditing.ShowTaskCenterPanel);

            // Reset ONLY Editing on project-alpha; alpha Inspection & project-beta Editing remain untouched
            var resetEditing = reloaded.ResetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Editing);
            var defaultEditing = WorkspaceLayoutPreset.CreateDefault(WorkspaceActivityKind.Editing);
            Assert.Equal(defaultEditing.LeftPaneWidthRatio, resetEditing.LeftPaneWidthRatio, 3);
            Assert.Equal(defaultEditing.RightSplitRatio, resetEditing.RightSplitRatio, 3);

            Assert.Equal(0.62, reloaded.GetWorkspaceLayoutPreset("project-alpha", WorkspaceActivityKind.Inspection).LeftPaneWidthRatio, 3);
            Assert.Equal(0.30, reloaded.GetWorkspaceLayoutPreset("project-beta", WorkspaceActivityKind.Editing).LeftPaneWidthRatio, 3);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void WorkspaceLayoutViewModel_SwitchesActivitiesSyncsMainWindowAndResetsCurrentOnly()
    {
        var tempDir = CreateTempDirectory("layout-vm");
        try
        {
            var store = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            using var mainVm = new MainWindowViewModel(productivityStore: store);

            mainVm.WorkspaceLayout.LoadForProject("studio-project-1");
            Assert.Equal(WorkspaceActivityKind.Inspection, mainVm.WorkspaceLayout.ActiveActivity);
            Assert.True(mainVm.WorkspaceLayout.IsInspectionActive);

            // Switch to Editing via command
            mainVm.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Editing);
            Assert.Equal(WorkspaceActivityKind.Editing, mainVm.WorkspaceLayout.ActiveActivity);
            Assert.True(mainVm.WorkspaceLayout.IsEditingActive);
            Assert.False(mainVm.WorkspaceLayout.IsInspectionActive);
            Assert.Equal(RightPanelTab.Dump, mainVm.PreviewSession.ActiveRightTab);

            // Mutate current Editing layout and verify persistence across activity switch
            mainVm.WorkspaceLayout.LeftPaneWidthRatio = 0.35;
            mainVm.WorkspaceLayout.ShowLeftPane = false;
            mainVm.WorkspaceLayout.PreferredSearchFilter = "materials";

            mainVm.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Reconstruction);
            Assert.Equal(WorkspaceActivityKind.Reconstruction, mainVm.WorkspaceLayout.ActiveActivity);
            Assert.Equal(RightPanelTab.Script, mainVm.PreviewSession.ActiveRightTab);
            Assert.True(mainVm.PreviewSession.IsAssemblyExplorerVisible);
            Assert.True(mainVm.WorkspaceLayout.ShowLeftPane);

            // Switch back to Editing: custom state is restored
            mainVm.SwitchWorkspaceActivityCommand.Execute(WorkspaceActivityKind.Editing);
            Assert.Equal(0.35, mainVm.WorkspaceLayout.LeftPaneWidthRatio, 3);
            Assert.False(mainVm.WorkspaceLayout.ShowLeftPane);
            Assert.Equal("materials", mainVm.WorkspaceLayout.PreferredSearchFilter);

            // Reset current layout restores defaults for Editing without losing Reconstruction
            mainVm.WorkspaceLayout.SwitchActivity(WorkspaceActivityKind.Reconstruction);
            mainVm.WorkspaceLayout.LeftPaneWidthRatio = 0.41;
            mainVm.WorkspaceLayout.SwitchActivity(WorkspaceActivityKind.Editing);
            mainVm.ResetWorkspaceLayoutCommand.Execute();

            var editingDefaults = WorkspaceLayoutPreset.CreateDefault(WorkspaceActivityKind.Editing);
            Assert.Equal(editingDefaults.LeftPaneWidthRatio, mainVm.WorkspaceLayout.LeftPaneWidthRatio, 3);
            Assert.True(mainVm.WorkspaceLayout.ShowLeftPane);
            Assert.Equal(string.Empty, mainVm.WorkspaceLayout.PreferredSearchFilter);

            mainVm.WorkspaceLayout.SwitchActivity(WorkspaceActivityKind.Reconstruction);
            Assert.Equal(0.41, mainVm.WorkspaceLayout.LeftPaneWidthRatio, 3);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    #endregion

    #region 2. Unified Task Center (Queue, Live Progress, Cancellation, Diagnostics, History & Bridges)

    [Fact]
    public async Task TaskCenter_SupportsOverOneThousandQueuedTasksWithZeroArtificialCapsAndHistoryRetention()
    {
        const int totalTasks = 1200;
        using var service = new TaskCenterService(maxConcurrency: 4);
        using var vm = new TaskCenterViewModel(service, throttleMs: 0);

        var tasks = new Task<int>[totalTasks];
        for (var i = 0; i < totalTasks; i++)
        {
            var captured = i;
            tasks[i] = service.EnqueueAsync(
                TaskCenterCategory.Analysis,
                $"Analyze Asset #{captured}",
                (handle, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    handle.ReportProgress(50.0, $"Inspecting {captured}");
                    return Task.FromResult(captured * 2);
                });
        }

        var results = await Task.WhenAll(tasks);
        vm.FlushPendingUpdates();

        Assert.Equal(totalTasks, results.Length);
        Assert.Equal(totalTasks, service.GetSnapshot().Count);
        Assert.Equal(totalTasks, vm.TotalTaskCount);
        Assert.Equal(totalTasks, vm.CompletedTaskCount);
        Assert.Equal(0, vm.ActiveTaskCount);
        Assert.Equal(totalTasks, vm.HistoryTasks.Count);
        Assert.True(vm.ClearCompletedHistoryCommand.CanExecute());

        vm.ClearCompletedHistoryCommand.Execute();
        Assert.Equal(0, vm.TotalTaskCount);
        Assert.Empty(vm.Tasks);
        Assert.Empty(vm.HistoryTasks);
    }

    [Fact]
    public async Task TaskCenter_RealMidTaskCancellationErrorDiagnosticsAndThrottledProgressWorkConcurrently()
    {
        long fakeClockMs = 0;
        using var service = new TaskCenterService(maxConcurrency: 2);
        using var vm = new TaskCenterViewModel(
            service,
            throttleMs: 50,
            clockTicksProvider: () => Volatile.Read(ref fakeClockMs));

        string? copiedDiagnostics = null;
        vm.CopyToClipboardAsync = text =>
        {
            copiedDiagnostics = text;
            return Task.FromResult(true);
        };

        // 1. Mid-task cancellation via real CancellationToken wired to CancelTaskCommand
        var startedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledTask = service.EnqueueAsync(
            TaskCenterCategory.Export,
            "Long Export Job",
            async (handle, token) =>
            {
                startedTcs.TrySetResult(handle.TaskId);
                for (var step = 0; step < 1000; step++)
                {
                    token.ThrowIfCancellationRequested();
                    handle.ReportProgress(step * 0.1, $"Item {step}");
                    await Task.Delay(5, token);
                }
            });

        var taskId = await startedTcs.Task;
        Assert.True(vm.ActiveTaskCount >= 1);

        vm.CancelTaskCommand.Execute(taskId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledTask);
        vm.FlushPendingUpdates();

        var cancelledEntry = service.GetTask(taskId);
        Assert.NotNull(cancelledEntry);
        Assert.Equal(TaskCenterState.Cancelled, cancelledEntry!.State);

        // 2. Failed task records structured error summary & diagnostic detail
        var failedTask = service.EnqueueAsync(
            TaskCenterCategory.Patching,
            "Repack Corrupted Bundle",
            (_, _) => Task.FromException(new InvalidDataException("Invalid LZ4 block checksum at offset 0x400")));

        await Assert.ThrowsAsync<InvalidDataException>(() => failedTask);
        vm.FlushPendingUpdates();

        Assert.Equal(1, vm.FailedTaskCount);
        Assert.True(vm.HasFailedTasks);
        var failedItem = vm.Tasks.First(t => t.IsFailed);
        Assert.Contains("LZ4 block checksum", failedItem.ErrorSummary, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidDataException), failedItem.DiagnosticDetail, StringComparison.Ordinal);

        await vm.CopyDiagnosticsCommand.ExecuteAsync();
        Assert.NotNull(copiedDiagnostics);
        Assert.Contains("Repack Corrupted Bundle", copiedDiagnostics!, StringComparison.Ordinal);
        Assert.Contains("LZ4 block checksum", copiedDiagnostics!, StringComparison.Ordinal);

        // 3. Concurrent progress updates are thread-safe and UI-throttled
        var handle = service.BeginTrackedTask(TaskCenterCategory.Indexing, "Concurrent Stress Task");
        var refreshesBefore = vm.UiRefreshCount;

        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 1; i <= 500; i++)
            {
                handle.ReportProgress((i / 500.0) * 100.0, $"Worker {worker} item {i}");
            }
        })));

        // Because fakeClockMs stayed inside a single throttle window, almost all progress ticks were coalesced
        var refreshesDuringBurst = vm.UiRefreshCount - refreshesBefore;
        Assert.True(refreshesDuringBurst <= 5, $"Expected throttled UI refreshes <= 5, observed {refreshesDuringBurst}.");

        Interlocked.Add(ref fakeClockMs, 100);
        handle.Complete("Done");
        vm.FlushPendingUpdates();

        var completedEntry = service.GetTask(handle.TaskId);
        Assert.NotNull(completedEntry);
        Assert.Equal(TaskCenterState.Completed, completedEntry!.State);
        Assert.Equal(100.0, completedEntry.ProgressPercent);
    }

    [Fact]
    public void MainWindowViewModel_BridgesIndexingProgressAndExportIntoTaskCenterWithLiveCancellation()
    {
        var tempDir = CreateTempDirectory("bridge-vm");
        try
        {
            var store = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            var recovery = new SessionRecoveryService(Path.Combine(tempDir, "session-recovery.json"));
            using var mainVm = new MainWindowViewModel(productivityStore: store, sessionRecoveryService: recovery);

            // Indexing lifecycle bridge
            mainVm.IsIndexingActive = true;
            mainVm.IndexingProgress.BeginIndexing(totalFiles: 20, currentFile: "level0.assets");
            mainVm.TaskCenter.FlushPendingUpdates();

            Assert.Equal(1, mainVm.TaskCenter.ActiveTaskCount);
            var indexingTask = Assert.Single(mainVm.TaskCenter.ActiveTasks);
            Assert.Equal(TaskCenterCategory.Indexing, indexingTask.Category);

            mainVm.IndexingProgress.UpdateIndexingProgress(processedFiles: 10, totalFiles: 20, currentFile: "level10.assets");
            mainVm.TaskCenter.FlushPendingUpdates();
            Assert.Equal(50.0, indexingTask.ProgressPercent, 1);

            mainVm.IndexingProgress.MarkCompleted(processedFiles: 20, totalFiles: 20, detail: "Indexed 20 files");
            mainVm.TaskCenter.FlushPendingUpdates();
            Assert.Equal(0, mainVm.TaskCenter.ActiveTaskCount);
            Assert.Equal(TaskCenterState.Completed, indexingTask.State);

            // Export lifecycle bridge + live cancellation routed from Task Center to ExportViewModel!
            var exportToken = mainVm.Export.BeginExport(ExportOperationMode.Convert, totalCount: 100, targetFolder: "out");
            mainVm.Export.ReportProgress(completed: 25, total: 100, currentItem: "HeroTexture", force: true);
            mainVm.TaskCenter.FlushPendingUpdates();

            Assert.Equal(1, mainVm.TaskCenter.ActiveTaskCount);
            var exportTask = Assert.Single(mainVm.TaskCenter.ActiveTasks);
            Assert.Equal(TaskCenterCategory.Export, exportTask.Category);
            Assert.Equal(25.0, exportTask.ProgressPercent, 1);

            // Cancelling from Task Center cancels the real ExportViewModel CancellationToken!
            Assert.True(exportTask.CancelCommand.CanExecute());
            exportTask.CancelCommand.Execute();
            Assert.True(exportToken.IsCancellationRequested);
            Assert.Equal(ExportOperationStatus.Cancelling, mainVm.Export.Status);

            mainVm.Export.Complete(succeeded: 25, wasCancelled: true);
            mainVm.TaskCenter.FlushPendingUpdates();
            Assert.Equal(TaskCenterState.Cancelled, exportTask.State);
            Assert.Equal(0, mainVm.TaskCenter.ActiveTaskCount);

            // Export failure bridge records diagnostic error
            mainVm.Export.BeginExport(ExportOperationMode.Raw, totalCount: 5);
            mainVm.Export.Fail("Disk full while writing output.", errorLogPath: "export-errors.log");
            mainVm.TaskCenter.FlushPendingUpdates();
            Assert.Equal(1, mainVm.TaskCenter.FailedTaskCount);
            var failedExport = mainVm.TaskCenter.Tasks.First(t => t.IsFailed);
            Assert.Contains("Disk full", failedExport.ErrorSummary, StringComparison.Ordinal);
            Assert.Equal("export-errors.log", failedExport.DiagnosticDetail);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    #endregion

    #region 3. Crash / Unexpected-Exit Session Recovery (Safe, Never Re-Applies Uncommitted Edits)

    [Fact]
    public void SessionRecovery_CleanShutdownProducesNoPrompt()
    {
        var tempDir = CreateTempDirectory("recovery-clean");
        try
        {
            var checkpointPath = Path.Combine(tempDir, "session-recovery.json");
            var service = new SessionRecoveryService(checkpointPath);

            service.BeginSession(
                projectKey: "proj-clean",
                projectId: "p-100",
                projectName: "SampleProject",
                projectRootPath: Path.Combine(tempDir, "project-root"),
                activity: WorkspaceActivityKind.Editing);

            service.UpdateCheckpoint(s =>
            {
                s.SelectedLeftTab = WorkspaceLeftTab.AssetList;
                s.SelectedRightTab = WorkspaceRightTab.Dump;
                s.SelectedAssetUniqueId = "sharedassets0.assets#42";
                s.SelectedAssetPathId = 42;
                s.SelectedAssetName = "PlayerConfig";
            });

            service.MarkCleanShutdown();

            // Fresh instance on next startup sees clean shutdown -> no recovery prompt
            var nextStartupService = new SessionRecoveryService(checkpointPath);
            using var vm = new SessionRecoveryViewModel(nextStartupService);
            Assert.False(vm.CheckForPendingRecovery());
            Assert.False(vm.HasPendingRecovery);
            Assert.False(vm.IsBannerVisible);
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SessionRecovery_SimulatedCrashRestoresWorkspaceOnlyAndNeverSilentlyAppliesUncommittedEdits()
    {
        var tempDir = CreateTempDirectory("recovery-crash");
        try
        {
            var checkpointPath = Path.Combine(tempDir, "session-recovery.json");
            var sourceAssetFile = Path.Combine(tempDir, "original.assets");
            var originalBytes = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };
            await File.WriteAllBytesAsync(sourceAssetFile, originalBytes);

            // Simulate active session with uncommitted draft metadata, then abrupt process exit (NO MarkCleanShutdown!)
            var crashedSessionService = new SessionRecoveryService(checkpointPath);
            crashedSessionService.BeginSession(
                projectKey: "proj-crashed",
                projectId: "p-999",
                projectName: "SandboxWorkspace",
                projectRootPath: tempDir,
                activity: WorkspaceActivityKind.Comparison,
                leftTab: WorkspaceLeftTab.AssetClasses,
                rightTab: WorkspaceRightTab.References);

            crashedSessionService.UpdateCheckpoint(s =>
            {
                s.OpenLoadPaths.Add(sourceAssetFile);
                s.SelectedAssetUniqueId = "original.assets#777";
                s.SelectedAssetPathId = 777;
                s.SelectedAssetName = "WeaponStats";
                s.ActiveSearchQuery = "type:MonoBehaviour weapon";
            });

            crashedSessionService.UpdateUncommittedEdits(new[]
            {
                new UncommittedDraftDescriptor
                {
                    AssetUniqueId = "original.assets#777",
                    AssetName = "WeaponStats",
                    AssetType = "MonoBehaviour",
                    SourceFile = "original.assets",
                    PathId = 777,
                    Summary = "Unsaved damage field adjustment"
                },
                new UncommittedDraftDescriptor
                {
                    AssetUniqueId = "original.assets#778",
                    AssetName = "ShieldStats",
                    AssetType = "MonoBehaviour",
                    SourceFile = "original.assets",
                    PathId = 778,
                    Summary = "Unsaved capacity adjustment"
                }
            });

            // Next startup detects unexpected shutdown
            var nextStartupService = new SessionRecoveryService(checkpointPath);
            using var recoveryVm = new SessionRecoveryViewModel(nextStartupService);

            Assert.True(recoveryVm.CheckForPendingRecovery());
            Assert.True(recoveryVm.HasPendingRecovery);
            Assert.True(recoveryVm.IsBannerVisible);
            Assert.True(recoveryVm.HasUncommittedEdits);
            Assert.Equal(2, recoveryVm.UncommittedDraftCount);
            Assert.Equal(2, recoveryVm.UncommittedDrafts.Count);
            Assert.Contains("NOT re-applied automatically", recoveryVm.UncommittedEditsWarningText, StringComparison.Ordinal);

            SessionRestorePlan? capturedPlan = null;
            var uncommittedApplyAttempted = false;
            recoveryVm.RestoreWorkspaceHandlerAsync = plan =>
            {
                capturedPlan = plan;
                if (plan.UncommittedEditsApplied)
                {
                    uncommittedApplyAttempted = true;
                }

                return Task.CompletedTask;
            };

            await recoveryVm.RestoreWorkspaceSessionCommand.ExecuteAsync();

            Assert.True(recoveryVm.LastRestoreSucceeded);
            Assert.False(recoveryVm.LastRestoreAppliedUncommittedEdits);
            Assert.False(uncommittedApplyAttempted);
            Assert.False(recoveryVm.HasPendingRecovery);
            Assert.False(recoveryVm.IsBannerVisible);

            Assert.NotNull(capturedPlan);
            Assert.False(capturedPlan!.UncommittedEditsApplied);
            Assert.Equal("proj-crashed", capturedPlan.ProjectKey);
            Assert.Equal(WorkspaceActivityKind.Comparison, capturedPlan.ActiveActivity);
            Assert.Equal(WorkspaceLeftTab.AssetClasses, capturedPlan.SelectedLeftTab);
            Assert.Equal(WorkspaceRightTab.References, capturedPlan.SelectedRightTab);
            Assert.Equal("original.assets#777", capturedPlan.SelectedAssetUniqueId);
            Assert.Equal(777, capturedPlan.SelectedAssetPathId);
            Assert.Equal("type:MonoBehaviour weapon", capturedPlan.ActiveSearchQuery);
            Assert.Equal(2, capturedPlan.SkippedUncommittedDraftCount);

            // Original asset bytes on disk were strictly untouched
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(sourceAssetFile));

            // Test DiscardPendingDraftsCommand and DismissRecoveryCommand explicitly on a second simulated crash
            var secondCrash = new SessionRecoveryService(checkpointPath);
            secondCrash.BeginSession(projectKey: "proj-2", projectName: "SecondProject");
            secondCrash.UpdateUncommittedEdits(new[]
            {
                new UncommittedDraftDescriptor { AssetUniqueId = "a#1", AssetName = "DraftA", PathId = 1 }
            });

            using var secondVm = new SessionRecoveryViewModel(new SessionRecoveryService(checkpointPath));
            Assert.True(secondVm.CheckForPendingRecovery());
            Assert.True(secondVm.HasUncommittedEdits);
            secondVm.DiscardPendingDraftsCommand.Execute();
            Assert.False(secondVm.HasUncommittedEdits);
            Assert.Empty(secondVm.UncommittedDrafts);
            Assert.True(secondVm.IsBannerVisible);

            secondVm.DismissRecoveryCommand.Execute();
            Assert.False(secondVm.IsBannerVisible);
            Assert.Null(new SessionRecoveryService(checkpointPath).DetectPendingRecovery());
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    #endregion

    #region 4. Localization (i18n): Parity, Fallback Chain, Pluralization, Formatting & Runtime Switching

    [Fact]
    public void Localization_EnUsAndPtBrHaveExactKeyParityAndDeterministicFallbackChain()
    {
        var service = new LocalizationService(LocalizationService.DefaultCultureName);

        var enKeys = new HashSet<string>(service.GetRegisteredKeys("en-US"), StringComparer.Ordinal);
        var ptKeys = new HashSet<string>(service.GetRegisteredKeys("pt-BR"), StringComparer.Ordinal);

        Assert.NotEmpty(enKeys);
        Assert.True(enKeys.SetEquals(ptKeys),
            $"Key mismatch between en-US and pt-BR. Missing in pt-BR: [{string.Join(", ", enKeys.Except(ptKeys))}]; Extra in pt-BR: [{string.Join(", ", ptKeys.Except(enKeys))}]");

        foreach (var key in enKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(service.GetString(key, "en-US")), $"en-US value empty for '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(service.GetString(key, "pt-BR")), $"pt-BR value empty for '{key}'.");
        }

        // Deterministic fallback chain: exact culture (pt-PT) -> neutral parent (pt) -> default fallback (en-US) -> explicit key fallback
        service.RegisterOverride("en-US", "Test.OnlyInDefault", "English Fallback Value");
        service.RegisterOverride("pt", "Test.NeutralParent", "Portuguese Neutral Value");
        service.RegisterOverride("pt-PT", "Test.ExactRegional", "Portugal Exact Value");

        service.SetCulture("pt-PT");
        Assert.Equal("Portugal Exact Value", service.GetString("Test.ExactRegional"));
        Assert.Equal("Portuguese Neutral Value", service.GetString("Test.NeutralParent"));
        Assert.Equal("Central de Tarefas", service.GetString("TaskCenter.Title")); // resolved via neutral parent 'pt'
        Assert.Equal("English Fallback Value", service.GetString("Test.OnlyInDefault")); // missed pt-PT & pt -> en-US
        Assert.Equal("NonExistent.Missing.Key", service.GetString("NonExistent.Missing.Key")); // explicit key fallback
    }

    [Fact]
    public void Localization_PluralizationCultureFormattingAndLiveRuntimeSwitchingWorkCleanly()
    {
        var service = new LocalizationService("en-US");
        using var vm = new LocalizationViewModel(service);

        // Pluralization in en-US (0, 1, 2, 42)
        Assert.Equal("0 items", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 0));
        Assert.Equal("1 item", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 1));
        Assert.Equal("2 items", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 2));
        Assert.Equal("42 items", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 42));

        // Culture-specific formatting in en-US
        Assert.Equal("1,234,567", vm.FormatNumber(1_234_567));
        Assert.Equal("1.50 MB", vm.FormatByteSize(1_572_864));
        var sampleDate = new DateTime(2026, 5, 19, 14, 30, 0, DateTimeKind.Local);
        var enDate = vm.FormatDateTime(sampleDate, "d");
        Assert.Equal(sampleDate.ToString("d", CultureInfo.GetCultureInfo("en-US")), enDate);

        // Live runtime switch raises PropertyChanged for culture, indexer, and strongly typed properties
        var changedProperties = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        vm.SelectPortugueseBrazilCommand.Execute();

        Assert.Equal("pt-BR", vm.CurrentCultureName);
        Assert.True(vm.IsPortugueseBrazilSelected);
        Assert.False(vm.IsEnglishSelected);
        Assert.Contains(nameof(LocalizationViewModel.CurrentCultureName), changedProperties);
        Assert.Contains("Item[]", changedProperties);
        Assert.Equal("Central de Tarefas", vm["TaskCenter.Title"]);
        Assert.Equal("Central de Tarefas", vm.TaskCenterTitle);
        Assert.Equal("_Arquivo", vm.MenuFile);

        // Pluralization in pt-BR (0, 1, 2, 42)
        Assert.Equal("0 itens", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 0));
        Assert.Equal("1 item", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 1));
        Assert.Equal("2 itens", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 2));
        Assert.Equal("42 itens", vm.FormatPlural("Status.ItemCount.Singular", "Status.ItemCount.Plural", 42));

        // Culture-specific formatting in pt-BR ('.' thousands, ',' decimal)
        Assert.Equal("1.234.567", vm.FormatNumber(1_234_567));
        Assert.Equal("1,50 MB", vm.FormatByteSize(1_572_864));
        var ptDate = vm.FormatDateTime(sampleDate, "d");
        Assert.Equal(sampleDate.ToString("d", CultureInfo.GetCultureInfo("pt-BR")), ptDate);

        // Persistence round-trip via MainWindowViewModel & AppSettings (isolated store)
        var tempDir = CreateTempDirectory("i18n-vm");
        try
        {
            var isolatedStore = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            var isolatedRecovery = new SessionRecoveryService(Path.Combine(tempDir, "session-recovery.json"));
            using var mainVm = new MainWindowViewModel(productivityStore: isolatedStore, sessionRecoveryService: isolatedRecovery);
            mainVm.Localization.SelectPortugueseBrazilCommand.Execute();
            Assert.Equal("pt-BR", mainVm.Options.PreferredCulture);
            Assert.Equal("Inspeção", mainVm.WorkspaceLayout.ActiveActivityDisplayName);
            Assert.Equal("Tarefas", mainVm.TaskCenter.StatusBadgeText);

            var settings = new AppSettings();
            mainVm.Options.ApplyToSettings(settings);
            Assert.Equal("pt-BR", settings.PreferredCulture);

            using var secondMainVm = new MainWindowViewModel(productivityStore: isolatedStore, sessionRecoveryService: isolatedRecovery);
            secondMainVm.Options.LoadFromSettings(settings);
            Assert.Equal("pt-BR", secondMainVm.Localization.CurrentCultureName);
            Assert.True(secondMainVm.Localization.IsPortugueseBrazilSelected);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    #endregion

    #region 5. Configurable Keyboard Shortcuts, Command Palette Sync & Accessibility

    [Fact]
    public async Task KeyboardShortcutRegistry_PersistsOverridesDetectsConflictsResetsAndSyncsCommandPalette()
    {
        var registry = new KeyboardShortcutRegistry();

        // Default gestures have zero conflicts
        Assert.Empty(registry.FindConflicts());
        Assert.Equal("Ctrl+1", registry.GetGesture(KeyboardShortcutActions.SwitchWorkspaceInspection));
        Assert.Equal("Ctrl+Shift+T", registry.GetGesture(KeyboardShortcutActions.ToggleTaskCenter));
        Assert.Equal("F6", registry.GetGesture(KeyboardShortcutActions.CycleLandmarkForward));
        Assert.Equal("Shift+F6", registry.GetGesture(KeyboardShortcutActions.CycleLandmarkBackward));

        // Gesture normalization
        Assert.Equal("Ctrl+Shift+F", KeyboardShortcutRegistry.NormalizeGesture("shift+control+f"));
        Assert.Equal("Ctrl+1", MainWindow.FormatKeyEventGesture(Key.D1, KeyModifiers.Control));
        Assert.Equal("Ctrl+Shift+T", MainWindow.FormatKeyEventGesture(Key.T, KeyModifiers.Control | KeyModifiers.Shift));
        Assert.Equal("Shift+F6", MainWindow.FormatKeyEventGesture(Key.F6, KeyModifiers.Shift));

        // Override & conflict detection
        Assert.True(registry.SetOverride(KeyboardShortcutActions.ToggleTaskCenter, "Ctrl+Alt+T"));
        Assert.Equal("Ctrl+Alt+T", registry.GetGesture(KeyboardShortcutActions.ToggleTaskCenter));
        Assert.Equal(KeyboardShortcutActions.ToggleTaskCenter, registry.ResolvePrimaryActionForGesture("ctrl+alt+t"));

        // Introduce deliberate conflict
        Assert.True(registry.SetOverride(KeyboardShortcutActions.GlobalSearch, "Ctrl+Alt+T"));
        var conflicts = registry.FindConflicts();
        var conflict = Assert.Single(conflicts);
        Assert.Equal("Ctrl+Alt+T", conflict.NormalizedGesture);
        Assert.Contains(KeyboardShortcutActions.ToggleTaskCenter, conflict.ActionIds);
        Assert.Contains(KeyboardShortcutActions.GlobalSearch, conflict.ActionIds);

        // Persist overrides into AppSettings and reload into a fresh registry
        var settings = new AppSettings();
        registry.ApplyToSettings(settings);
        Assert.Equal("Ctrl+Alt+T", settings.CustomKeyboardShortcuts[KeyboardShortcutActions.ToggleTaskCenter]);
        Assert.Equal("Ctrl+Alt+T", settings.CustomKeyboardShortcuts[KeyboardShortcutActions.GlobalSearch]);
        Assert.DoesNotContain(KeyboardShortcutActions.SwitchWorkspaceInspection, settings.CustomKeyboardShortcuts.Keys);

        var reloaded = new KeyboardShortcutRegistry();
        reloaded.LoadFromSettings(settings);
        Assert.Equal("Ctrl+Alt+T", reloaded.GetGesture(KeyboardShortcutActions.ToggleTaskCenter));
        Assert.Single(reloaded.FindConflicts());

        // Command Palette sync reflects custom shortcuts and exposes workspace/task/language commands
        var tempDir = CreateTempDirectory("shortcuts-vm");
        try
        {
            var isolatedStore = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            var isolatedRecovery = new SessionRecoveryService(Path.Combine(tempDir, "session-recovery.json"));
            using var mainVm = new MainWindowViewModel(
                productivityStore: isolatedStore,
                sessionRecoveryService: isolatedRecovery,
                keyboardShortcuts: reloaded);
            var commands = CommandPaletteViewModel.BuildWorkspaceCommands(
                mainVm.WorkspaceLayout,
                mainVm.TaskCenter,
                mainVm.SessionRecovery,
                mainVm.Localization,
                reloaded);

            var palette = new CommandPaletteViewModel(
                commands: commands,
                shortcutRegistry: reloaded,
                localization: mainVm.LocalizationService,
                initialQuery: ">Task Center");

            var toggleTaskItem = palette.Results.FirstOrDefault(r => r.CommandDescriptor?.Id == KeyboardShortcutActions.ToggleTaskCenter);
            Assert.NotNull(toggleTaskItem);
            Assert.Equal("Ctrl+Alt+T", toggleTaskItem!.RightHintText);

            // Executing workspace command via Command Palette switches activity cleanly
            var editingCmd = commands.First(c => c.Id == KeyboardShortcutActions.SwitchWorkspaceEditing);
            Assert.NotNull(editingCmd.ExecuteAsync);
            await editingCmd.ExecuteAsync!();
            Assert.Equal(WorkspaceActivityKind.Editing, mainVm.WorkspaceLayout.ActiveActivity);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }

        // ResetToDefaults clears overrides and conflicts
        reloaded.ResetToDefaults();
        Assert.Empty(reloaded.FindConflicts());
        Assert.Equal("Ctrl+Shift+T", reloaded.GetGesture(KeyboardShortcutActions.ToggleTaskCenter));
    }

    [Fact]
    public void MainWindowAxamlAndNewPureServices_MaintainPureMvvmAccessibilityAndLongStringResilience()
    {
        var repoRoot = LocateRepositoryRoot();
        var axamlPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml");
        var axaml = File.ReadAllText(axamlPath);

        // Pure MVVM & Compiled bindings invariants
        Assert.Contains("x:CompileBindings=\"True\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:DataType=\"vm:MainWindowViewModel\"", axaml, StringComparison.Ordinal);
        Assert.False(AxamlClickAttributeRegex.IsMatch(axaml), "MainWindow.axaml must contain zero Click= attributes.");

        // Required UI landmarks and AutomationProperties.Name presence
        var requiredLandmarks = new[]
        {
            "x:Name=\"MainApplicationMenu\"",
            "x:Name=\"workspaceMenu\"",
            "x:Name=\"workspaceInspectionMenuItem\"",
            "x:Name=\"SessionRecoveryBanner\"",
            "x:Name=\"LeftNavigationPane\"",
            "x:Name=\"RightWorkspacePane\"",
            "x:Name=\"TaskCenterPanel\"",
            "x:Name=\"TaskCenterStatusButton\"",
            "x:Name=\"StatusBarGrid\"",
            "x:Name=\"languageMenu\"",
            "x:Name=\"languageEnglishMenuItem\"",
            "x:Name=\"languagePortugueseBrazilMenuItem\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yMainMenu}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yRecoveryBanner}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yLeftNavigationPane}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yRightWorkspacePane}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yTaskCenterPanel}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yTaskCenterToggle}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yStatusBar}\"",
            "KeyboardNavigation.TabNavigation=\"Continue\""
        };

        foreach (var marker in requiredLandmarks)
        {
            Assert.Contains(marker, axaml, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("x:Name=\"WorkspaceActivityBar\"", axaml, StringComparison.Ordinal);

        // Long-string resilience checks: banners & workspace descriptions use Wrap or CharacterEllipsis
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", axaml, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"Wrap\"", axaml, StringComparison.Ordinal);

        // Verify zero Avalonia imports in all newly created pure services & ViewModels
        var pureFiles = new[]
        {
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "WorkspaceLayoutModels.cs"),
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "SessionRecoveryModels.cs"),
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "KeyboardShortcutModels.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "LocalizationService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "TaskCenterService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "SessionRecoveryService.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "KeyboardShortcutRegistry.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "LocalizationViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "WorkspaceLayoutViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "TaskCenterViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "SessionRecoveryViewModel.cs")
        };

        foreach (var file in pureFiles)
        {
            Assert.True(File.Exists(file), $"Expected file missing: {file}");
            var content = File.ReadAllText(file);
            Assert.False(AvaloniaUsingRegex.IsMatch(content), $"Pure file must not import Avalonia: {Path.GetFileName(file)}");
        }
    }

    #endregion

    #region 6. Real Benchmarks (Written Only Under Gitignored scratch/benchmarks/gui-ux-productivity/)

    [Fact]
    public void Benchmarks_HotPaths_RecordRealTimingsAndVerifyThroughput()
    {
        var tempDir = CreateTempDirectory("ux-bench");
        try
        {
            // 1. 10,000 Task Center progress updates: unthrottled baseline vs throttled UI dispatch
            const int progressUpdateIterations = 10_000;
            double unthrottledMs;
            int unthrottledRefreshes;
            using (var baselineService = new TaskCenterService())
            using (var baselineVm = new TaskCenterViewModel(baselineService, throttleMs: 0))
            {
                var handle = baselineService.BeginTrackedTask(TaskCenterCategory.Indexing, "Baseline");
                var startRefresh = baselineVm.UiRefreshCount;
                var sw = Stopwatch.StartNew();
                for (var i = 1; i <= progressUpdateIterations; i++)
                {
                    handle.ReportProgress((i * 100.0) / progressUpdateIterations, $"Item {i}");
                }

                sw.Stop();
                unthrottledMs = sw.Elapsed.TotalMilliseconds;
                unthrottledRefreshes = baselineVm.UiRefreshCount - startRefresh;
                handle.Complete();
            }

            double throttledMs;
            int throttledRefreshes;
            long benchClock = 0;
            using (var throttledService = new TaskCenterService())
            using (var throttledVm = new TaskCenterViewModel(throttledService, throttleMs: 50, clockTicksProvider: () => benchClock))
            {
                var handle = throttledService.BeginTrackedTask(TaskCenterCategory.Indexing, "Throttled");
                var startRefresh = throttledVm.UiRefreshCount;
                var sw = Stopwatch.StartNew();
                for (var i = 1; i <= progressUpdateIterations; i++)
                {
                    if (i % 500 == 0)
                    {
                        benchClock += 50;
                    }

                    handle.ReportProgress((i * 100.0) / progressUpdateIterations, $"Item {i}");
                }

                throttledVm.FlushPendingUpdates();
                sw.Stop();
                throttledMs = sw.Elapsed.TotalMilliseconds;
                throttledRefreshes = throttledVm.UiRefreshCount - startRefresh;
                handle.Complete();
            }

            Assert.True(throttledRefreshes < unthrottledRefreshes,
                $"Expected throttled refreshes ({throttledRefreshes}) < unthrottled refreshes ({unthrottledRefreshes}).");

            // 2. 1,000 workspace layout save/load cycles
            const int layoutCycles = 1_000;
            var storePath = Path.Combine(tempDir, "bench-layouts.json");
            var store = new WorkspaceProductivityStore(storePath);
            // Warmup
            store.SaveWorkspaceLayoutPreset("bench-proj", WorkspaceLayoutPreset.CreateDefault(WorkspaceActivityKind.Inspection), setAsActive: true);
            _ = store.GetWorkspaceLayoutPreset("bench-proj", WorkspaceActivityKind.Inspection);

            var layoutSw = Stopwatch.StartNew();
            for (var i = 0; i < layoutCycles; i++)
            {
                var activity = (WorkspaceActivityKind)(i % 4);
                var preset = WorkspaceLayoutPreset.CreateDefault(activity);
                preset.LeftPaneWidthRatio = 0.25 + (i % 50) * 0.01;
                store.SaveWorkspaceLayoutPreset("bench-proj", preset, setAsActive: true);
                var loaded = store.GetWorkspaceLayoutPreset("bench-proj", activity);
                Assert.Equal(activity, loaded.Activity);
            }

            layoutSw.Stop();
            var layoutSaveLoadMs = layoutSw.Elapsed.TotalMilliseconds;

            // 3. 50,000 localization lookups + 1,000 runtime culture switches
            const int localizationLookupCount = 50_000;
            const int cultureSwitchCount = 1_000;
            var localization = new LocalizationService("en-US");
            var sampleKeys = new[]
            {
                "Menu.File",
                "Workspace.Inspection",
                "TaskCenter.Title",
                "Recovery.BannerTitle",
                "A11y.MainMenu"
            };
            // Warmup
            _ = localization.GetString("TaskCenter.Title");

            var locLookupSw = Stopwatch.StartNew();
            var totalChars = 0;
            for (var i = 0; i < localizationLookupCount; i++)
            {
                totalChars += localization.GetString(sampleKeys[i % sampleKeys.Length]).Length;
            }

            locLookupSw.Stop();
            Assert.True(totalChars > 0);
            var locLookupMs = locLookupSw.Elapsed.TotalMilliseconds;

            var locSwitchSw = Stopwatch.StartNew();
            for (var i = 0; i < cultureSwitchCount; i++)
            {
                localization.SetCulture((i & 1) == 0 ? "pt-BR" : "en-US");
            }

            locSwitchSw.Stop();
            var locSwitchMs = locSwitchSw.Elapsed.TotalMilliseconds;

            // 4. 10,000 keyboard shortcut dispatch lookups
            const int shortcutLookupCount = 10_000;
            var shortcuts = new KeyboardShortcutRegistry();
            var sampleGestures = new[] { "Ctrl+1", "Ctrl+2", "Ctrl+Shift+T", "F6", "Shift+F6", "Ctrl+K", "Alt+Left", "Ctrl+Shift+F" };
            // Warmup
            _ = shortcuts.ResolvePrimaryActionForGesture("Ctrl+1");

            var shortcutSw = Stopwatch.StartNew();
            var resolvedHits = 0;
            for (var i = 0; i < shortcutLookupCount; i++)
            {
                if (!string.IsNullOrEmpty(shortcuts.ResolvePrimaryActionForGesture(sampleGestures[i % sampleGestures.Length])))
                {
                    resolvedHits++;
                }
            }

            shortcutSw.Stop();
            Assert.Equal(shortcutLookupCount, resolvedHits);
            var shortcutLookupMs = shortcutSw.Elapsed.TotalMilliseconds;

            // Persist real benchmark results ONLY under gitignored scratch/benchmarks/gui-ux-productivity/benchmarks.json
            var repoRoot = LocateRepositoryRoot();
            var benchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "gui-ux-productivity");
            Directory.CreateDirectory(benchDir);
            var benchPath = Path.Combine(benchDir, "benchmarks.json");

            var payload = new
            {
                generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                benchmarks = new
                {
                    taskCenterProgressUpdates = new
                    {
                        iterations = progressUpdateIterations,
                        unthrottledElapsedMs = Math.Round(unthrottledMs, 3),
                        unthrottledUiRefreshes = unthrottledRefreshes,
                        throttledElapsedMs = Math.Round(throttledMs, 3),
                        throttledUiRefreshes = throttledRefreshes,
                        uiRefreshReductionFactor = throttledRefreshes > 0
                            ? Math.Round((double)unthrottledRefreshes / throttledRefreshes, 2)
                            : 0.0
                    },
                    workspaceLayoutSaveLoadCycles = new
                    {
                        cycles = layoutCycles,
                        totalElapsedMs = Math.Round(layoutSaveLoadMs, 3),
                        avgCycleMs = Math.Round(layoutSaveLoadMs / layoutCycles, 4)
                    },
                    localizationLookups = new
                    {
                        lookups = localizationLookupCount,
                        totalElapsedMs = Math.Round(locLookupMs, 3),
                        lookupsPerSecond = locLookupMs > 0
                            ? Math.Round(localizationLookupCount / (locLookupMs / 1000.0), 0)
                            : 0.0
                    },
                    localizationCultureSwitches = new
                    {
                        switches = cultureSwitchCount,
                        totalElapsedMs = Math.Round(locSwitchMs, 3),
                        avgSwitchMs = Math.Round(locSwitchMs / cultureSwitchCount, 4)
                    },
                    keyboardShortcutDispatch = new
                    {
                        lookups = shortcutLookupCount,
                        totalElapsedMs = Math.Round(shortcutLookupMs, 3),
                        lookupsPerSecond = shortcutLookupMs > 0
                            ? Math.Round(shortcutLookupCount / (shortcutLookupMs / 1000.0), 0)
                            : 0.0
                    }
                }
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(benchPath, json);
            Assert.True(File.Exists(benchPath));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    #endregion
}
