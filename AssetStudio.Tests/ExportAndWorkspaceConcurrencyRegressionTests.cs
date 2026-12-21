#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ExportAndWorkspaceConcurrencyRegressionTests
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

    private static AssetSelectionCoordinator CreateSelectionCoordinator(AssetListViewModel assetList)
    {
        var context = new AssetSelectionHostContext
        {
            GetAssetsManager = static () => new AssetsManager(),
            GetAssetListViewModel = () => assetList,
            IsClosingOrClosed = static () => false,
            GetPrimarySelectedAsset = static () => null,
            GetGalleryAvailableWidth = static () => AssetSelectionCoordinator.DefaultGalleryAvailableWidth,
            PrioritizeUserInteraction = static () => { },
            UpdateStatus = static _ => { },
            LogError = static (_, _) => { },
            EnsureAssetListItemsSource = static () => { },
            SyncFilterInputsToViewModel = static () => { },
            CaptureSelectionToViewModel = static () => { },
            RestoreSelectionFromViewModel = static () => { },
            UpdateSortHeaderIndicators = static () => { },
            CopyTextToClipboardAsync = static _ => Task.FromResult(true),
            ShowOriginalFile = static _ => { }
        };
        return new AssetSelectionCoordinator(context);
    }

    [Fact]
    public void ExportViewModel_IsBusyAndIsExportingReflectStateSynchronouslyBeforeAsyncDispatchDrains()
    {
        var queuedUiActions = new ConcurrentQueue<Action>();
        using var exportVm = new ExportViewModel(dispatchToUi: action => queuedUiActions.Enqueue(action));

        var acquiredFirst = exportVm.TryBeginExport(
            ExportOperationMode.Convert,
            totalCount: 10,
            targetFolder: null,
            initialStatusText: "Exporting first batch...",
            suppressTaskCenterMirror: true,
            out var firstToken,
            out var firstGeneration);

        Assert.True(acquiredFirst);
        Assert.True(exportVm.IsBusy);
        Assert.True(exportVm.IsExporting);
        Assert.False(exportVm.IsExtracting);
        Assert.True(exportVm.IsTaskCenterHandledExternally);
        Assert.Equal(firstGeneration, exportVm.ActiveOperationGeneration);

        var acquiredSecond = exportVm.TryBeginExport(
            ExportOperationMode.Raw,
            totalCount: 5,
            targetFolder: null,
            initialStatusText: "Should not clobber",
            suppressTaskCenterMirror: false,
            out _,
            out var secondGeneration);

        Assert.False(acquiredSecond);
        Assert.Equal(0, secondGeneration);
        Assert.False(firstToken.IsCancellationRequested);
        Assert.Equal(firstGeneration, exportVm.ActiveOperationGeneration);
        Assert.True(exportVm.IsTaskCenterHandledExternally);

        // Stale generation completion must not clear the active slot.
        exportVm.CompleteForGeneration(firstGeneration + 99, succeeded: 1);
        Assert.True(exportVm.IsBusy);

        // Completing the active generation keeps ActiveOperationGeneration stable for Task Center cleanup.
        exportVm.CompleteForGeneration(firstGeneration, succeeded: 10, statusText: "Done.");
        Assert.False(exportVm.IsBusy);
        Assert.False(exportVm.IsExporting);
        Assert.Equal(firstGeneration, exportVm.ActiveOperationGeneration);

        while (queuedUiActions.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal(ExportOperationStatus.Completed, exportVm.Status);
        Assert.False(exportVm.IsBusy);
    }

    [Fact]
    public void ExportViewModel_ExternalTaskCenterScopeDoesNotSuppressUnrelatedGeneration()
    {
        using var exportVm = new ExportViewModel();

        Assert.True(exportVm.TryBeginExport(
            ExportOperationMode.Convert,
            totalCount: 4,
            targetFolder: null,
            initialStatusText: "Scoped export",
            suppressTaskCenterMirror: true,
            out _,
            out var scopedGeneration));
        Assert.True(exportVm.IsTaskCenterHandledExternally);
        Assert.True(exportVm.IsGenerationTaskCenterHandledExternally(scopedGeneration));

        // Even if an external lease taken during the scoped generation outlives it,
        // a subsequent non-scoped generation must not be suppressed.
        using var lingeringLease = exportVm.EnterExternalTaskCenterScope();
        exportVm.CompleteForGeneration(scopedGeneration, succeeded: 4);

        Assert.True(exportVm.TryBeginExport(
            ExportOperationMode.Raw,
            totalCount: 2,
            targetFolder: null,
            initialStatusText: "Unscoped export",
            suppressTaskCenterMirror: false,
            out _,
            out var unscopedGeneration));
        Assert.NotEqual(scopedGeneration, unscopedGeneration);
        Assert.False(exportVm.IsTaskCenterHandledExternally);
        Assert.False(exportVm.IsGenerationTaskCenterHandledExternally(unscopedGeneration));

        exportVm.CompleteForGeneration(unscopedGeneration, succeeded: 2);
        Assert.False(exportVm.IsBusy);
    }

    [Fact]
    public async Task AsyncRelayCommand_ConcurrentExecutions_NeverLeaveIsRunningStuckTrue()
    {
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var bothEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredCount = 0;

            var command = new AsyncRelayCommand(async ct =>
            {
                if (Interlocked.Increment(ref enteredCount) == 2)
                {
                    bothEntered.TrySetResult(true);
                }

                await release.Task.WaitAsync(ct);
            }, allowConcurrentExecutions: true);

            var t1 = Task.Run(() => command.ExecuteAsync());
            var t2 = Task.Run(() => command.ExecuteAsync());

            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(command.IsRunning);

            release.TrySetResult(true);
            await Task.WhenAll(t1, t2);
            Assert.False(command.IsRunning);
        }

        for (var iteration = 0; iteration < 100; iteration++)
        {
            var bothEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredCount = 0;

            var command = new AsyncRelayCommand<int>(async (_, ct) =>
            {
                if (Interlocked.Increment(ref enteredCount) == 2)
                {
                    bothEntered.TrySetResult(true);
                }

                await release.Task.WaitAsync(ct);
            }, allowConcurrentExecutions: true);

            var t1 = Task.Run(() => command.ExecuteAsync(1));
            var t2 = Task.Run(() => command.ExecuteAsync(2));

            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(command.IsRunning);

            release.TrySetResult(true);
            await Task.WhenAll(t1, t2);
            Assert.False(command.IsRunning);
        }
    }

    [Fact]
    public async Task AssetSelectionCoordinator_RapidSearchDebounceReplace_DoesNotThrowObjectDisposedException()
    {
        var assetList = new AssetListViewModel();
        using var coordinator = CreateSelectionCoordinator(assetList);
        var enteredFilter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRegister = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceptions = new ConcurrentQueue<Exception>();

        var firstDebounce = coordinator.ScheduleSearchDebounceAsync(async token =>
        {
            enteredFilter.TrySetResult(true);
            await allowRegister.Task;
            try
            {
                using var registration = token.Register(static () => { });
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        }, delayMilliseconds: 1);

        await enteredFilter.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Cancel and replace while the first filter callback is active.
        var secondDebounce = coordinator.ScheduleSearchDebounceAsync(_ => Task.CompletedTask, delayMilliseconds: 1);
        coordinator.CancelAndDisposeSearchDebounce();
        allowRegister.TrySetResult(true);

        await Task.WhenAll(firstDebounce, secondDebounce);
        Assert.Empty(exceptions);
    }

    [Fact]
    public async Task AssetListViewModel_ConcurrentCoalescedArenaSortAndCancel_DoesNotThrowObjectDisposedException()
    {
        var arena = new AssetIndexArena();
        var count = AssetListViewModel.ArenaInlineSortedMergeThreshold + 2;
        var initialIndices = new int[count];
        for (var i = 0; i < count; i++)
        {
            initialIndices[i] = arena.AddRecord(
                "cab-0",
                @"C:\Game\data.bundle",
                i + 1,
                $"Asset_{count - i}",
                ClassIDType.TextAsset,
                $"assets/item_{i}.txt",
                0,
                64);
        }

        var vm = new AssetListViewModel();
        vm.BeginArenaMode(arena: arena);
        vm.SortColumn = "Name";
        vm.ApplyVisibleArenaIndices(initialIndices, initialIndices.Length, isStrictlyIncreasing: true, isIdentity: true);

        var extraIndex = arena.AddRecord(
            "cab-0",
            @"C:\Game\data.bundle",
            count + 100,
            "Asset_Extra",
            ClassIDType.TextAsset,
            "assets/extra.txt",
            0,
            64);

        var errors = new ConcurrentQueue<Exception>();
        var queueTask = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 60; i++)
                {
                    vm.AppendFilteredArenaIndicesToVisible(new[] { extraIndex });
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        });

        var cancelTask = Task.Run(() =>
        {
            try
            {
                for (var i = 0; i < 60; i++)
                {
                    vm.CancelPendingOperations();
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        });

        await Task.WhenAll(queueTask, cancelTask);
        Assert.Empty(errors);
        Assert.DoesNotContain(errors, static ex => ex is ObjectDisposedException);
    }

    [Fact]
    public void WorkspaceTabPersistenceService_DisposeRejectsNewSchedulesAndFlushesPriorPendingSave()
    {
        using var temp = new TempTestDir("ws-tab-dispose");
        var storePath = Path.Combine(temp.Root, "workspace-productivity.json");
        var store = new WorkspaceProductivityStore(storePath);
        var service = new WorkspaceTabPersistenceService(store)
        {
            SaveDebounceDelay = TimeSpan.FromSeconds(10)
        };

        var beforeDisposeTab = new WorkspaceTabContext
        {
            TabId = "tab-before",
            Title = "Before Dispose",
            ActiveRightTab = WorkspaceRightTab.Preview,
            ActiveLeftTab = WorkspaceLeftTab.AssetList
        };
        service.ScheduleSave("proj-a", new List<WorkspaceTabContext> { beforeDisposeTab }, beforeDisposeTab.TabId, shouldPersistState: true);

        service.Dispose();

        var afterDisposeTab = new WorkspaceTabContext
        {
            TabId = "tab-after",
            Title = "After Dispose",
            ActiveRightTab = WorkspaceRightTab.Dump,
            ActiveLeftTab = WorkspaceLeftTab.AssetList
        };
        service.ScheduleSave("proj-b", new List<WorkspaceTabContext> { afterDisposeTab }, afterDisposeTab.TabId, shouldPersistState: true);
        Assert.False(service.HasPendingBackgroundSave);

        var persistedA = store.GetProjectWorkspaceTabsState("proj-a");
        Assert.Single(persistedA.Tabs);
        Assert.Equal("tab-before", persistedA.ActiveTabId);

        var persistedB = store.GetProjectWorkspaceTabsState("proj-b");
        Assert.Empty(persistedB.Tabs);
    }
}
