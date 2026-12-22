#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Export;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Extensions;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class DeterministicSessionShutdownTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly TeardownStage[] ExpectedTeardownStages =
    [
        TeardownStage.BlockNewOperations,
        TeardownStage.RequestCancellation,
        TeardownStage.AwaitInFlightOperations,
        TeardownStage.StopStreaming,
        TeardownStage.SuspendRendering,
        TeardownStage.SynchronizeGraphics,
        TeardownStage.ReleasePreviews,
        TeardownStage.UnregisterEvents,
        TeardownStage.ReleaseNativeResources,
        TeardownStage.ReleaseSessionCaches,
        TeardownStage.CloseConnections,
        TeardownStage.ReleaseFiles,
        TeardownStage.DisposeProjectContext
    ];

    private static readonly string[] ExpectedLegacyStages =
    [
        "block-new-ops",
        "cancel",
        "await",
        "dispose-previews",
        "clear-caches",
        "release-handles"
    ];

    private static readonly byte[] MinimalPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");

    [Fact]
    public async Task ExecuteUnifiedTeardownAsync_RunsAllThirteenStagesInStrictOrderAndAwaitsInFlightOperation()
    {
        using var temp = new TempTestDir("teardown-order");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var orderedLog = new OrderedEventLog();
        var reachedStages = new List<TeardownStage>();
        var coordinatorLegacyStages = new List<string>();
        var sessionLegacyStages = new List<string>();
        var stageLock = new object();
        var awaitStageReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var sessionScope = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "deterministic-teardown-order",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx"),
            OnTeardownStage = stage =>
            {
                lock (stageLock)
                {
                    sessionLegacyStages.Add(stage);
                }
            },
            OnAfterTeardown = () => orderedLog.Add("session:after-teardown")
        });

        var workspaceScope = root.CreateWorkspaceScope(projectSession: sessionScope);
        var sessionResource = new CountingDisposable(() => orderedLog.Add("session:owned-resource-dispose"));
        sessionScope.TrackResource(sessionResource);
        var workspaceResource = new CountingDisposable(() => orderedLog.Add("workspace:owned-resource-dispose"));
        workspaceScope.TrackResource(workspaceResource);

        var renderDeviceScope = root.RenderDeviceScopeFactory.Create("teardown-order");
        var renderDevice = new CountingDisposable(() => orderedLog.Add("render-device:dispose"));
        renderDeviceScope.AttachDevice(renderDevice, ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");

        var coordinatorResource = new CountingDisposable(() => orderedLog.Add("coordinator:owned-resource-dispose"));

        var inFlightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelRegistration = sessionScope.CancellationToken.Register(() =>
        {
            orderedLog.Add("in-flight:cancelled");
            cancellationObserved.TrySetResult();
        });

        var inFlightTask = Task.Run(async () =>
        {
            inFlightEntered.TrySetResult();
            await inFlightRelease.Task.ConfigureAwait(false);
            orderedLog.Add("in-flight:completed");
        });
        sessionScope.RegisterInFlightTask(inFlightTask);
        await inFlightEntered.Task.WaitAsync(WaitTimeout);

        using var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: root.ProductivityStore,
            sessionRecoveryService: root.SessionRecovery);

        var host = new InstrumentedTeardownHost(
            orderedLog,
            sessionScope.AssetLoadingService,
            vm,
            sessionScope.AssetsManager,
            sessionScope.SqliteIndexCache,
            sessionScope,
            workspaceScope,
            renderDeviceScope,
            synchronizeGraphicsResult: true);

        using var coordinator = new ResourceLifetimeCoordinator(
            ImmediateUiDispatcher.Instance,
            onTeardownStage: stage =>
            {
                lock (stageLock)
                {
                    coordinatorLegacyStages.Add(stage);
                }
            },
            onStageReached: stage =>
            {
                lock (stageLock)
                {
                    reachedStages.Add(stage);
                }

                orderedLog.Add($"stage:{stage}");
                if (stage == TeardownStage.AwaitInFlightOperations)
                {
                    awaitStageReached.TrySetResult();
                }
            });
        coordinator.TrackResource(coordinatorResource);

        try
        {
            var teardownTask = coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout);

            await cancellationObserved.Task.WaitAsync(WaitTimeout);
            await awaitStageReached.Task.WaitAsync(WaitTimeout);

            Assert.False(teardownTask.IsCompleted);
            Assert.Equal(0, renderDevice.DisposeCount);

            TeardownStage[] stagesWhileBlocked;
            lock (stageLock)
            {
                stagesWhileBlocked = reachedStages.ToArray();
            }

            Assert.Equal(
                [
                    TeardownStage.BlockNewOperations,
                    TeardownStage.RequestCancellation,
                    TeardownStage.AwaitInFlightOperations
                ],
                stagesWhileBlocked);

            Assert.DoesNotContain("cb:StopStreamingForTeardown", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:SuspendRenderingForTeardown", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:SynchronizeGraphicsAsync", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:ReleasePreviewsForTeardownAsync", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:CloseConnectionsForTeardown", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:ReleaseFilesForTeardown", orderedLog.Snapshot());
            Assert.DoesNotContain("cb:DisposeProjectContextForTeardown", orderedLog.Snapshot());

            inFlightRelease.TrySetResult();
            Assert.True(await teardownTask.WaitAsync(WaitTimeout));

            TeardownStage[] finalStages;
            string[] finalCoordinatorLegacy;
            string[] finalSessionLegacy;
            lock (stageLock)
            {
                finalStages = reachedStages.ToArray();
                finalCoordinatorLegacy = coordinatorLegacyStages.ToArray();
                finalSessionLegacy = sessionLegacyStages.ToArray();
            }

            Assert.Equal(ExpectedTeardownStages, finalStages);
            Assert.Equal(ExpectedTeardownStages, coordinator.RecordedTeardownStages);
            Assert.Equal(ExpectedLegacyStages, finalCoordinatorLegacy);
            Assert.Equal(1, finalCoordinatorLegacy.Count(static s => s == "cancel"));
            Assert.Equal(ExpectedLegacyStages, finalSessionLegacy);
            Assert.Equal(1, finalSessionLegacy.Count(static s => s == "cancel"));

            var entries = orderedLog.Snapshot();
            int IndexOf(string entry)
            {
                int index = Array.IndexOf(entries, entry);
                Assert.True(index >= 0, $"Expected log entry '{entry}' was not recorded.");
                return index;
            }

            int inFlightCancelledIdx = IndexOf("in-flight:cancelled");
            int inFlightCompletedIdx = IndexOf("in-flight:completed");
            int requestCancelStageIdx = IndexOf($"stage:{TeardownStage.RequestCancellation}");
            int awaitStageIdx = IndexOf($"stage:{TeardownStage.AwaitInFlightOperations}");
            int stopStreamingIdx = IndexOf($"stage:{TeardownStage.StopStreaming}");
            int suspendRenderingIdx = IndexOf($"stage:{TeardownStage.SuspendRendering}");
            int syncGraphicsIdx = IndexOf($"stage:{TeardownStage.SynchronizeGraphics}");
            int syncGraphicsCbIdx = IndexOf("cb:SynchronizeGraphicsAsync");
            int releasePreviewsIdx = IndexOf($"stage:{TeardownStage.ReleasePreviews}");
            int unregisterEventsIdx = IndexOf($"stage:{TeardownStage.UnregisterEvents}");
            int releaseNativeIdx = IndexOf($"stage:{TeardownStage.ReleaseNativeResources}");
            int releaseCachesIdx = IndexOf($"stage:{TeardownStage.ReleaseSessionCaches}");
            int closeConnectionsIdx = IndexOf($"stage:{TeardownStage.CloseConnections}");
            int releaseFilesIdx = IndexOf($"stage:{TeardownStage.ReleaseFiles}");
            int disposeContextIdx = IndexOf($"stage:{TeardownStage.DisposeProjectContext}");
            int disposeContextCbIdx = IndexOf("cb:DisposeProjectContextForTeardown");
            int renderDeviceDisposeIdx = IndexOf("render-device:dispose");

            Assert.InRange(inFlightCancelledIdx, requestCancelStageIdx + 1, awaitStageIdx - 1);
            Assert.InRange(inFlightCompletedIdx, awaitStageIdx + 1, stopStreamingIdx - 1);
            Assert.True(inFlightCompletedIdx < suspendRenderingIdx);
            Assert.True(inFlightCompletedIdx < syncGraphicsIdx);
            Assert.True(inFlightCompletedIdx < releasePreviewsIdx);
            Assert.True(inFlightCompletedIdx < closeConnectionsIdx);
            Assert.True(inFlightCompletedIdx < releaseFilesIdx);
            Assert.True(inFlightCompletedIdx < disposeContextIdx);

            Assert.InRange(IndexOf("cb:SnapshotAndSaveWorkspaceTabsIfReady"), requestCancelStageIdx + 1, awaitStageIdx - 1);
            Assert.InRange(IndexOf("cb:CancelRequestCoordinators"), requestCancelStageIdx + 1, awaitStageIdx - 1);
            Assert.InRange(IndexOf("cb:StopStreamingForTeardown"), stopStreamingIdx + 1, suspendRenderingIdx - 1);
            Assert.InRange(IndexOf("cb:DrainStreamingForTeardownAsync"), stopStreamingIdx + 1, suspendRenderingIdx - 1);
            Assert.InRange(IndexOf("cb:FlushAvatarPreviewSettingsSave"), suspendRenderingIdx + 1, syncGraphicsIdx - 1);
            Assert.InRange(IndexOf("cb:SuspendRenderingForTeardown"), suspendRenderingIdx + 1, syncGraphicsIdx - 1);
            Assert.InRange(syncGraphicsCbIdx, syncGraphicsIdx + 1, releasePreviewsIdx - 1);
            Assert.InRange(IndexOf("cb:ClearPreviewAndAnimationCaches"), releasePreviewsIdx + 1, unregisterEventsIdx - 1);
            Assert.InRange(IndexOf("cb:ReleasePreviewsForTeardownAsync"), releasePreviewsIdx + 1, unregisterEventsIdx - 1);
            Assert.InRange(IndexOf("cb:UnregisterEventsForTeardown"), unregisterEventsIdx + 1, releaseNativeIdx - 1);
            Assert.InRange(IndexOf("cb:ReleaseNativeResourcesForTeardown:True"), releaseNativeIdx + 1, releaseCachesIdx - 1);
            Assert.InRange(IndexOf("cb:ClearUiCollectionsAndSessionState"), releaseCachesIdx + 1, closeConnectionsIdx - 1);
            Assert.InRange(IndexOf("cb:DisposeAuxiliaryRuntimes"), releaseCachesIdx + 1, closeConnectionsIdx - 1);
            Assert.InRange(IndexOf("cb:CloseConnectionsForTeardown"), closeConnectionsIdx + 1, releaseFilesIdx - 1);
            Assert.InRange(IndexOf("cb:ReleaseFilesForTeardown"), releaseFilesIdx + 1, disposeContextIdx - 1);
            Assert.InRange(IndexOf("cb:ReleaseFilesForTeardownAsync"), releaseFilesIdx + 1, disposeContextIdx - 1);
            Assert.True(disposeContextCbIdx > disposeContextIdx);

            Assert.True(renderDeviceDisposeIdx > syncGraphicsCbIdx);
            Assert.True(renderDeviceDisposeIdx > disposeContextCbIdx);
            Assert.Equal(1, renderDevice.DisposeCount);
            Assert.Equal(1, sessionResource.DisposeCount);
            Assert.Equal(1, workspaceResource.DisposeCount);
            Assert.Equal(1, coordinatorResource.DisposeCount);
            Assert.True(renderDeviceScope.IsDisposed);
            Assert.True(workspaceScope.IsDisposed);
            Assert.True(sessionScope.IsDisposed);
            Assert.True(coordinator.IsTornDown);
            Assert.True(host.LastGraphicsSynchronized);
        }
        finally
        {
            inFlightRelease.TrySetResult();
            await inFlightTask.WaitAsync(WaitTimeout);
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task ExecuteUnifiedTeardownAsync_SkipsRenderDeviceDisposeWhenSynchronizeGraphicsReturnsFalse()
    {
        using var temp = new TempTestDir("teardown-sync-false");
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        var orderedLog = new OrderedEventLog();

        var sessionScope = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "teardown-sync-false",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx")
        });
        using var renderDeviceScope = root.RenderDeviceScopeFactory.Create("sync-false");
        var renderDevice = new CountingDisposable(() => orderedLog.Add("render-device:dispose"));
        renderDeviceScope.AttachDevice(renderDevice, ShaderPreviewBackendKind.Vulkan, "Fake Vulkan");

        using var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: root.ProductivityStore,
            sessionRecoveryService: root.SessionRecovery);

        var host = new InstrumentedTeardownHost(
            orderedLog,
            sessionScope.AssetLoadingService,
            vm,
            sessionScope.AssetsManager,
            sessionScope.SqliteIndexCache,
            sessionScope,
            workspaceScope: null,
            renderDeviceScope,
            synchronizeGraphicsResult: false);

        using var coordinator = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);
        try
        {
            Assert.True(await coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout).WaitAsync(WaitTimeout));

            Assert.False(host.LastGraphicsSynchronized);
            Assert.Contains("cb:ReleaseNativeResourcesForTeardown:False", orderedLog.Snapshot());
            Assert.False(renderDeviceScope.IsDisposed);
            Assert.Equal(0, renderDevice.DisposeCount);
            Assert.True(sessionScope.IsDisposed);

            renderDeviceScope.Dispose();
            Assert.True(renderDeviceScope.IsDisposed);
            Assert.Equal(1, renderDevice.DisposeCount);
        }
        finally
        {
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task ExecuteUnifiedTeardownAsync_IsIdempotentAndPartialSessionDisposeAvoidsDoubleDispose()
    {
        using var temp = new TempTestDir("teardown-idempotent");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var orderedLog = new OrderedEventLog();
        var sessionScope = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "idempotent-teardown",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx-a")
        });
        var workspaceScope = root.CreateWorkspaceScope(projectSession: sessionScope);
        var renderDeviceScope = root.RenderDeviceScopeFactory.Create("idempotent");
        var renderDevice = new CountingDisposable();
        renderDeviceScope.AttachDevice(renderDevice, ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
        var ownedResource = new CountingDisposable();

        using var vm = new MainWindowViewModel(
            dialogService: HeadlessDialogService.Instance,
            dispatchToUi: static a => a(),
            productivityStore: root.ProductivityStore,
            sessionRecoveryService: root.SessionRecovery);

        var host = new InstrumentedTeardownHost(
            orderedLog,
            sessionScope.AssetLoadingService,
            vm,
            sessionScope.AssetsManager,
            sessionScope.SqliteIndexCache,
            sessionScope,
            workspaceScope,
            renderDeviceScope,
            synchronizeGraphicsResult: true);

        using var coordinator = new ResourceLifetimeCoordinator(ImmediateUiDispatcher.Instance);
        coordinator.TrackResource(ownedResource);

        try
        {
            var firstTask = coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout);
            var secondTask = coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout);
            Assert.Same(firstTask, secondTask);
            Assert.True(await firstTask.WaitAsync(WaitTimeout));

            var thirdTask = coordinator.ExecuteUnifiedTeardownAsync(host, WaitTimeout);
            Assert.Same(firstTask, thirdTask);

            Assert.Equal(1, orderedLog.CountOf("cb:SynchronizeGraphicsAsync"));
            Assert.Equal(1, orderedLog.CountOf("cb:DisposeProjectContextForTeardown"));
            Assert.Equal(1, renderDevice.DisposeCount);
            Assert.Equal(1, ownedResource.DisposeCount);

            await using var partialSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = "partial-dispose",
                ProjectRootPath = temp.Root,
                IndexCacheDirectory = Path.Combine(temp.Root, "idx-b")
            });
            var partialWorkspace = root.CreateWorkspaceScope(projectSession: partialSession);
            var partialSessionResource = new CountingDisposable();
            var partialWorkspaceResource = new CountingDisposable();
            partialSession.TrackResource(partialSessionResource);
            partialWorkspace.TrackResource(partialWorkspaceResource);

            partialSession.BlockNewOperationsForTeardown();
            partialSession.CancelPendingOperationsForTeardown();
            await partialSession.AwaitInFlightTasksForTeardownAsync(WaitTimeout).WaitAsync(WaitTimeout);
            await partialSession.DisposePreviewsAndOperationsForTeardownAsync(disposeWorkspaces: false);

            Assert.False(partialWorkspace.IsDisposed);
            Assert.Equal(0, partialSessionResource.DisposeCount);
            Assert.Equal(0, partialWorkspaceResource.DisposeCount);

            await partialSession.DisposeAsync();
            await partialSession.DisposeAsync();

            Assert.True(partialSession.IsDisposed);
            Assert.True(partialWorkspace.IsDisposed);
            Assert.Equal(1, partialSessionResource.DisposeCount);
            Assert.Equal(1, partialWorkspaceResource.DisposeCount);
        }
        finally
        {
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task ProjectSessionMemoryReclaimer_CancelPendingReclaimAndNewSession_PreventSharedCacheWipeAndTrim()
    {
        using var temp = new TempTestDir("memory-reclaimer");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var cacheKey = new ShaderPreviewSceneCache.TextureCacheKey($"synthetic-{Guid.NewGuid():N}.assets", 101, LinearColorSpace: false);
        ShaderPreviewSceneCache.Shared.GetOrAddTexture(
            cacheKey,
            static () => new ShaderPreviewTexture(
                Width: 2,
                Height: 2,
                MipCount: 1,
                Format: PreviewTextureFormat.Rgba8Unorm,
                BytesPerBlock: 4,
                BlockCompressed: false,
                Pixels: new byte[16],
                Filter: 1,
                Wrap: 1,
                Anisotropy: 1,
                MipBias: 0f));

        try
        {
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
            Assert.True(ShaderPreviewSceneCache.Shared.TextureCount > 0);

            var pendingCancelTask = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                delayMs: 30_000,
                clearSharedCaches: true,
                trimOsWorkingSet: true);
            Assert.False(pendingCancelTask.IsCompleted);

            ProjectSessionMemoryReclaimer.CancelPendingReclaim();
            var cancelledResult = await pendingCancelTask.WaitAsync(WaitTimeout);
            Assert.False(cancelledResult.TrimmedOsWorkingSet);
            Assert.True(ShaderPreviewSceneCache.Shared.TextureCount > 0);

            var pendingSessionTask = ProjectSessionMemoryReclaimer.SchedulePostCloseReclaimAsync(
                delayMs: 30_000,
                clearSharedCaches: true,
                trimOsWorkingSet: true);
            Assert.False(pendingSessionTask.IsCompleted);

            using (var activeSession = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectKey = "active-during-reclaim",
                ProjectRootPath = temp.Root,
                IndexCacheDirectory = Path.Combine(temp.Root, "idx")
            }))
            {
                var sessionCancelResult = await pendingSessionTask.WaitAsync(WaitTimeout);
                Assert.False(sessionCancelResult.TrimmedOsWorkingSet);
                Assert.True(ShaderPreviewSceneCache.Shared.TextureCount > 0);

                var immediateWhileActive = ProjectSessionMemoryReclaimer.ReclaimAfterProjectClose(
                    clearSharedCaches: true,
                    trimOsWorkingSet: true);
                Assert.False(immediateWhileActive.TrimmedOsWorkingSet);
                Assert.True(ShaderPreviewSceneCache.Shared.TextureCount > 0);
                Assert.False(activeSession.IsDisposed);
            }
        }
        finally
        {
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
            ShaderPreviewSceneCache.Shared.Clear(clearSharedSegmentCache: false);
        }
    }

    [Fact]
    public async Task AssetSelectionCoordinator_OverlappingSearchDebounceAndExternalReplacement_AvoidsDoubleDispose()
    {
        using var assetsManager = new AssetsManager();
        var assetList = new AssetListViewModel(static a => a());
        var host = new AssetSelectionHostContext
        {
            GetAssetsManager = () => assetsManager,
            GetAssetListViewModel = () => assetList,
            IsClosingOrClosed = static () => false,
            GetPrimarySelectedAsset = static () => null,
            GetGalleryAvailableWidth = static () => 640.0,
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

        using var coordinator = new AssetSelectionCoordinator(host, ImmediateUiDispatcher.Instance);
        int cancelledCallbackRuns = 0;

        var firstDebounce = coordinator.ScheduleSearchDebounceAsync(
            _ =>
            {
                Interlocked.Increment(ref cancelledCallbackRuns);
                return Task.CompletedTask;
            },
            delayMilliseconds: 30_000);

        var secondDebounce = coordinator.ScheduleSearchDebounceAsync(
            _ =>
            {
                Interlocked.Increment(ref cancelledCallbackRuns);
                return Task.CompletedTask;
            },
            delayMilliseconds: 30_000);

        using var externalFirst = new CancellationTokenSource();
        coordinator.ListSearchDebounce = externalFirst;
        Assert.False(externalFirst.IsCancellationRequested);

        using var externalSecond = new CancellationTokenSource();
        coordinator.ListSearchDebounce = externalSecond;
        Assert.True(externalFirst.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => _ = externalFirst.Token);
        Assert.False(externalSecond.IsCancellationRequested);

        var thirdDebounce = coordinator.ScheduleSearchDebounceAsync(
            _ =>
            {
                Interlocked.Increment(ref cancelledCallbackRuns);
                return Task.CompletedTask;
            },
            delayMilliseconds: 30_000);
        Assert.True(externalSecond.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => _ = externalSecond.Token);

        coordinator.CancelAndDisposeSearchDebounce();
        coordinator.CancelAndDisposeSearchDebounce();

        await Task.WhenAll(firstDebounce, secondDebounce, thirdDebounce).WaitAsync(WaitTimeout);
        Assert.Equal(0, cancelledCallbackRuns);
        Assert.Null(coordinator.ListSearchDebounce);

        int completedCallbackRuns = 0;
        await coordinator.ScheduleSearchDebounceAsync(
            _ =>
            {
                Interlocked.Increment(ref completedCallbackRuns);
                return Task.CompletedTask;
            },
            delayMilliseconds: 0).WaitAsync(WaitTimeout);

        Assert.Equal(1, completedCallbackRuns);
        Assert.Null(coordinator.ListSearchDebounce);
    }

    [Fact]
    public async Task SessionRecoveryService_ConcurrentScheduledWritesAndDispose_LeaveNoTempFilesAndAllowImmediateDelete()
    {
        using var temp = new TempTestDir("recovery-dispose");
        var recoveryDir = Path.Combine(temp.Root, "recovery");
        var checkpointPath = Path.Combine(recoveryDir, "session-recovery.json");

        using var service = new SessionRecoveryService(checkpointPath);
        service.BeginSession(projectKey: "proj-recovery", projectName: "Synthetic");

        using var startGate = new ManualResetEventSlim(false);
        var writers = Enumerable.Range(0, 12).Select(index => Task.Run(() =>
        {
            startGate.Wait();
            int delayMs = (index % 2 == 0) ? 0 : 5_000;
            service.ScheduleCheckpoint(state =>
            {
                state.ActiveSearchQuery = $"query-{index}";
            }, debounceMilliseconds: delayMs);
        })).ToArray();

        startGate.Set();
        await Task.WhenAll(writers).WaitAsync(WaitTimeout);
        await service.DrainActiveWritesAsync().WaitAsync(WaitTimeout);

        service.ScheduleCheckpoint(static state => state.ActiveSearchQuery = "pending-final", debounceMilliseconds: 5_000);
        service.Dispose();
        service.Dispose();

        Assert.True(Directory.Exists(recoveryDir));
        Assert.Empty(Directory.GetFiles(recoveryDir, "*.tmp"));

        Directory.Delete(recoveryDir, recursive: true);
        Assert.False(Directory.Exists(recoveryDir));
    }

    [Fact]
    public async Task WorkspaceTabPersistenceService_OverlappingDebounceSavesAndDispose_CancelCleanlyWithoutDoubleDispose()
    {
        using var temp = new TempTestDir("tab-persistence-dispose");
        var storePath = Path.Combine(temp.Root, "workspace-productivity.json");
        var store = new WorkspaceProductivityStore(storePath);
        using var service = new WorkspaceTabPersistenceService(store)
        {
            SaveDebounceDelay = TimeSpan.FromSeconds(10)
        };

        using var startGate = new ManualResetEventSlim(false);
        var savedTabs = new List<WorkspaceTabContext>();
        for (int i = 0; i < 8; i++)
        {
            savedTabs.Add(WorkspaceTabPersistenceService.CreateDefaultTabContext());
        }

        var saveTasks = savedTabs.Select((tab, index) => Task.Run(() =>
        {
            startGate.Wait();
            service.ScheduleSave(
                "proj-tabs",
                new List<WorkspaceTabContext> { tab },
                tab.TabId,
                shouldPersistState: true);
            if (index % 3 == 0)
            {
                service.FlushPendingSave();
            }
        })).ToArray();

        startGate.Set();
        await Task.WhenAll(saveTasks).WaitAsync(WaitTimeout);

        var trailingTab = WorkspaceTabPersistenceService.CreateDefaultTabContext();
        service.ScheduleSave(
            "proj-tabs",
            new List<WorkspaceTabContext> { trailingTab },
            trailingTab.TabId,
            shouldPersistState: true);
        Assert.True(service.HasPendingBackgroundSave);

        service.Dispose();
        service.Dispose();

        Assert.False(service.HasPendingBackgroundSave);
        var persisted = store.GetProjectWorkspaceTabsState("proj-tabs");
        Assert.NotEmpty(persisted.Tabs);
        Assert.Equal(trailingTab.TabId, persisted.ActiveTabId);

        service.ScheduleSave(
            "proj-tabs",
            new List<WorkspaceTabContext> { WorkspaceTabPersistenceService.CreateDefaultTabContext() },
            "ignored",
            shouldPersistState: true);
        Assert.Throws<ObjectDisposedException>(() => service.LoadForProject("proj-tabs"));

        Directory.Delete(temp.Root, recursive: true);
        Assert.False(Directory.Exists(temp.Root));
    }

    [Fact]
    public async Task SceneExportMemoryCleanupScope_AndSceneExportPlan_DoNotForceBlockingGen2GcBelowThreshold()
    {
        const string envName = "ASSETSTUDIO_MEMORY_LIMIT_PERCENT";
        string? previousLimit = Environment.GetEnvironmentVariable(envName);

        try
        {
            await ProjectSessionMemoryReclaimer.CancelAndDrainPendingReclaimAsync().WaitAsync(WaitTimeout);
            int gen2Before = GC.CollectionCount(2);
            long fullBlockingBefore = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;

            Environment.SetEnvironmentVariable(envName, "100");
            Assert.False(SceneExportPlan.TryRelieveMemoryPressureIfNeeded());

            using var assetsManager = new AssetsManager { LazyLoading = true };
            using (var scope = new SceneExportMemoryCleanupScope(
                assetsManager,
                static () => new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance)))
            {
                scope.Dispose();
                scope.Dispose();
            }

            Assert.Equal(gen2Before, GC.CollectionCount(2));
            Assert.Equal(fullBlockingBefore, GC.GetGCMemoryInfo(GCKind.FullBlocking).Index);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, previousLimit);
        }
    }

    [Fact]
    public async Task VideoPlayerTeardownQueue_DrainsAllCallbacksWaitsForWorkerAndHandlesPostDisposeSafely()
    {
        using var queue = new VideoPlayerTeardownQueue("DeterministicVideoTeardown");
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executed = new ConcurrentQueue<string>();
        var completed = new ConcurrentQueue<string>();

        try
        {
            var firstTask = queue.EnqueueTeardownAsync(
                () =>
                {
                    firstEntered.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                    executed.Enqueue("first");
                },
                onCompleted: () => completed.Enqueue("first"));

            var secondTask = queue.EnqueueTeardownAsync(
                () =>
                {
                    executed.Enqueue("second");
                    throw new InvalidOperationException("Simulated teardown fault.");
                },
                onCompleted: () => completed.Enqueue("second"));

            var thirdTask = queue.EnqueueTeardownAsync(
                () => executed.Enqueue("third"),
                onCompleted: () => completed.Enqueue("third"));

            await firstEntered.Task.WaitAsync(WaitTimeout);

            var drainTask = queue.DrainAndDisposeAsync();
            Assert.False(drainTask.IsCompleted);

            var concurrentPostDisposeTask = queue.EnqueueTeardownAsync(
                () => executed.Enqueue("post-concurrent"),
                onCompleted: () => completed.Enqueue("post-concurrent"));

            releaseFirst.TrySetResult();

            await Task.WhenAll(firstTask, secondTask, thirdTask, concurrentPostDisposeTask, drainTask)
                .WaitAsync(WaitTimeout);

            Assert.Equal(0, queue.PendingCount);
            Assert.Equal(3, queue.CompletedCount);

            var afterDrainTask = queue.EnqueueTeardownAsync(
                () => executed.Enqueue("post-after-drain"),
                onCompleted: () => completed.Enqueue("post-after-drain"));
            await afterDrainTask.WaitAsync(WaitTimeout);

            await queue.DrainAndDisposeAsync().WaitAsync(WaitTimeout);
            queue.Dispose();

            Assert.Contains("first", executed);
            Assert.Contains("second", executed);
            Assert.Contains("third", executed);
            Assert.Contains("post-concurrent", executed);
            Assert.Contains("post-after-drain", executed);
            Assert.Equal(5, completed.Count);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await queue.DrainAndDisposeAsync().WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public void BufferedPcmAudioPlayer_AndSinkStreamingAudioPlayer_DeterministicLifecycleAndIdempotentDispose()
    {
        var monoFormat = new PcmWaveFormat(SampleRate: 8000, Channels: 1, BitsPerSample: 16);
        var monoData = new PcmWaveData(monoFormat, new byte[1600]);
        using var createdSinks = new BlockingCollection<BarrierPcmStreamSink>();
        var allocatedSinks = new List<BarrierPcmStreamSink>();

        try
        {
            using (var bufferedPlayer = new BufferedPcmAudioPlayer(
                "Fake PCM",
                format =>
                {
                    var sink = new BarrierPcmStreamSink(format, blockWriteUntilFlush: true);
                    lock (allocatedSinks)
                    {
                        allocatedSinks.Add(sink);
                    }
                    createdSinks.Add(sink);
                    return sink;
                }))
            {
                Assert.True(bufferedPlayer.Load(monoData));
                bufferedPlayer.Play(0);

                Assert.True(createdSinks.TryTake(out var firstSink, WaitTimeout));
                Assert.True(firstSink!.FirstWriteEntered.Wait(WaitTimeout));

                bufferedPlayer.Pause();
                bufferedPlayer.Resume();
                bufferedPlayer.Stop();
                Assert.True(firstSink.DisposedGate.Wait(WaitTimeout));
                Assert.Equal(1, firstSink.DisposeCount);
                Assert.False(firstSink.UseAfterDisposeDetected);

                bufferedPlayer.Play(0);
                Assert.True(createdSinks.TryTake(out var secondSink, WaitTimeout));
                Assert.True(secondSink!.FirstWriteEntered.Wait(WaitTimeout));

                bufferedPlayer.Dispose();
                bufferedPlayer.Dispose();
                Assert.True(secondSink.DisposedGate.Wait(WaitTimeout));
                Assert.Equal(1, secondSink.DisposeCount);
                Assert.False(secondSink.UseAfterDisposeDetected);
            }
        }
        finally
        {
            lock (allocatedSinks)
            {
                foreach (var sink in allocatedSinks)
                {
                    if (sink.DisposedGate.IsSet)
                    {
                        sink.DisposeGates();
                    }
                }
            }
        }

        var stereoFormat = new PcmWaveFormat(SampleRate: 8000, Channels: 2, BitsPerSample: 16);
        var streamingSink = new BarrierPcmStreamSink(stereoFormat, blockWriteUntilFlush: true);
        try
        {
            using (var streamingPlayer = new SinkStreamingAudioPlayer(sampleRate: 8000, channels: 2, streamingSink))
            {
                streamingPlayer.QueueSamples(new float[160]);
                Assert.True(streamingSink.FirstWriteEntered.Wait(WaitTimeout));

                streamingPlayer.Pause();
                streamingPlayer.Resume();
                streamingPlayer.Stop();
                Assert.True(streamingSink.FirstWriteExited.Wait(WaitTimeout));

                streamingSink.ResetWriteBarrier();
                streamingPlayer.QueueSamples(new float[160]);
                Assert.True(streamingSink.FirstWriteEntered.Wait(WaitTimeout));

                streamingPlayer.Dispose();
                streamingPlayer.Dispose();
                Assert.True(streamingSink.DisposedGate.Wait(WaitTimeout));
                Assert.Equal(1, streamingSink.DisposeCount);
                Assert.False(streamingSink.UseAfterDisposeDetected);

                streamingPlayer.QueueSamples(new float[64]);
                streamingPlayer.Pause();
                streamingPlayer.Resume();
                streamingPlayer.Stop();
                Assert.Equal(0.0, streamingPlayer.GetPlaybackTime());
                Assert.Equal(1, streamingSink.DisposeCount);
                Assert.False(streamingSink.UseAfterDisposeDetected);
            }
        }
        finally
        {
            if (streamingSink.DisposedGate.IsSet)
            {
                streamingSink.DisposeGates();
            }
        }
    }

    [Fact]
    public void ShaderPreviewRenderer_DisposeClearsInternalResourceMapsAndIsIdempotent()
    {
        var scene = CreateMinimalShaderPreviewScene("Test/DisposeMaps", [new ShaderPreviewGrab("_GrabTex", Once: true)]);
        var device = new BarrierPreviewDevice(ShaderPreviewBackendKind.OpenGL, "Fake OpenGL");
        using var renderer = new ShaderPreviewRenderer(scene, device);

        var frame = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
        Assert.Equal(ShaderPreviewService.RenderSize, frame.Width);

        string[] mapFieldNames =
        [
            "_passes",
            "_textures",
            "_grabs",
            "_renderTargets",
            "_constantBuffers",
            "_computeShaders",
            "_computeBuffers",
            "_inlineSamplers",
            "_drawMeshes",
            "_scratchMrtTargets",
            "_stageStructuredDecls",
            "_namedStructuredBuffers",
            "_defaultStructuredBuffers"
        ];

        var grabsField = typeof(ShaderPreviewRenderer).GetField("_grabs", BindingFlags.Instance | BindingFlags.NonPublic);
        var grabSamplerField = typeof(ShaderPreviewRenderer).GetField("_grabSampler", BindingFlags.Instance | BindingFlags.NonPublic);
        var billboardField = typeof(ShaderPreviewRenderer).GetField("_billboardVertices", BindingFlags.Instance | BindingFlags.NonPublic);
        var histogramField = typeof(ShaderPreviewRenderer).GetField("_exposureHistogram", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(grabsField);
        Assert.NotNull(grabSamplerField);
        Assert.NotNull(billboardField);
        Assert.NotNull(histogramField);

        var grabsBefore = Assert.IsAssignableFrom<IDictionary>(grabsField!.GetValue(renderer));
        Assert.Single(grabsBefore);
        Assert.True(((GpuSamplerHandle)grabSamplerField!.GetValue(renderer)!).IsValid);

        renderer.Dispose();
        renderer.Dispose();

        Assert.Equal(1, device.DisposeCount);
        foreach (string fieldName in mapFieldNames)
        {
            var field = typeof(ShaderPreviewRenderer).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var dictionary = Assert.IsAssignableFrom<IDictionary>(field!.GetValue(renderer));
            Assert.Empty(dictionary);
        }

        Assert.False(((GpuSamplerHandle)grabSamplerField.GetValue(renderer)!).IsValid);
        Assert.False(((GpuBufferHandle)billboardField!.GetValue(renderer)!).IsValid);
        Assert.False(((GpuBufferHandle)histogramField!.GetValue(renderer)!).IsValid);
        Assert.Throws<ObjectDisposedException>(() => renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None));
    }

    [Fact]
    public async Task ShaderPreviewViewModel_DisposeWaitsForInFlightRenderBeforeDisposingOwnedPool()
    {
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deviceDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var device = new BarrierPreviewDevice(
            ShaderPreviewBackendKind.OpenGL,
            "Fake OpenGL",
            onReadPixels: () =>
            {
                readEntered.TrySetResult();
                releaseRead.Task.GetAwaiter().GetResult();
            },
            onDispose: () => deviceDisposed.TrySetResult());

        using var vm = new ShaderPreviewViewModel(
            dispatchToUi: static a => a(),
            deviceFactory: () => device);
        var ownedPool = vm.DevicePool;
        Assert.NotNull(ownedPool);

        try
        {
            vm.Open(_ => CreateMinimalShaderPreviewScene("Test/DisposeRace", []));
            await readEntered.Task.WaitAsync(WaitTimeout);

            vm.Dispose();
            Assert.True(vm.IsDisposed);
            Assert.False(ownedPool!.IsDisposed);
            Assert.Equal(0, device.DisposeCount);

            releaseRead.TrySetResult();
            await deviceDisposed.Task.WaitAsync(WaitTimeout);

            Assert.True(ownedPool.IsDisposed);
            Assert.Equal(1, device.DisposeCount);
        }
        finally
        {
            releaseRead.TrySetResult();
        }
    }

    [Fact]
    public async Task ShaderPreviewViewModel_SetDevicePoolWaitsForInFlightRenderBeforeDisposingPreviousOwnedPool()
    {
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDeviceDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstDevice = new BarrierPreviewDevice(
            ShaderPreviewBackendKind.OpenGL,
            "Fake Pool One",
            onReadPixels: () =>
            {
                readEntered.TrySetResult();
                releaseRead.Task.GetAwaiter().GetResult();
            },
            onDispose: () => firstDeviceDisposed.TrySetResult());

        var secondDevice = new BarrierPreviewDevice(ShaderPreviewBackendKind.Vulkan, "Fake Pool Two");
        using var externalPool = new SharedPreviewDevicePool(() => secondDevice);

        using var vm = new ShaderPreviewViewModel(
            dispatchToUi: action =>
            {
                action();
                dispatchCompleted.TrySetResult();
            },
            deviceFactory: () => firstDevice);
        var originalOwnedPool = vm.DevicePool;
        Assert.NotNull(originalOwnedPool);

        try
        {
            vm.Open(_ => CreateMinimalShaderPreviewScene("Test/PoolSwapRace", []));
            await readEntered.Task.WaitAsync(WaitTimeout);

            vm.SetDevicePool(externalPool);
            Assert.False(originalOwnedPool!.IsDisposed);
            Assert.Equal(0, firstDevice.DisposeCount);

            releaseRead.TrySetResult();
            await dispatchCompleted.Task.WaitAsync(WaitTimeout);

            Assert.True(originalOwnedPool.IsDisposed);
            Assert.False(externalPool.IsDisposed);

            vm.Dispose();
            await firstDeviceDisposed.Task.WaitAsync(WaitTimeout);
            Assert.Equal(1, firstDevice.DisposeCount);
            Assert.False(externalPool.IsDisposed);
        }
        finally
        {
            releaseRead.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShaderPreviewViewModel_DisposesLeasedRendererWhenUiDispatchThrows(bool cancelException)
    {
        var rendererDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renderer = new TrackingShaderPreviewRenderer(
            ShaderPreviewBackendKind.OpenGL,
            "Tracking Renderer",
            onDispose: () => rendererDisposed.TrySetResult());
        var factory = new TrackingRendererFactory(renderer);

        using var vm = new ShaderPreviewViewModel(
            dispatchToUi: _ => throw (cancelException
                ? new OperationCanceledException("Dispatcher shutting down.")
                : new InvalidOperationException("Dispatcher unavailable.")),
            rendererFactory: factory);

        vm.Open(_ => CreateMinimalShaderPreviewScene("Test/DispatchThrow", []));
        await rendererDisposed.Task.WaitAsync(WaitTimeout);

        Assert.Equal(1, renderer.DisposeCount);
        vm.Dispose();
        Assert.Equal(1, renderer.DisposeCount);
    }

    [Fact]
    public void BitmapAndThumbnailCaches_ClearDeterministicallyAndAreIdempotent()
    {
        var galleryBytes = (byte[])MinimalPngBytes.Clone();
        var materialBytes = (byte[])MinimalPngBytes.Clone();

        var galleryMapField = typeof(PngBytesToBitmapConverter).GetField("CacheMap", BindingFlags.Static | BindingFlags.NonPublic);
        var galleryOrderField = typeof(PngBytesToBitmapConverter).GetField("CacheOrder", BindingFlags.Static | BindingFlags.NonPublic);
        var materialMapField = typeof(MaterialEditorPanel).GetField("ThumbnailCacheMap", BindingFlags.Static | BindingFlags.NonPublic);
        var materialOrderField = typeof(MaterialEditorPanel).GetField("ThumbnailCacheOrder", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(galleryMapField);
        Assert.NotNull(galleryOrderField);
        Assert.NotNull(materialMapField);
        Assert.NotNull(materialOrderField);

        try
        {
            _ = PngBytesToBitmapConverter.Instance.Convert(galleryBytes, typeof(object), null, CultureInfo.InvariantCulture);
            var galleryMap = Assert.IsAssignableFrom<IDictionary>(galleryMapField!.GetValue(null));
            var galleryOrder = Assert.IsAssignableFrom<ICollection>(galleryOrderField!.GetValue(null));
            Assert.True(galleryMap.Contains(galleryBytes));

            PngBytesToBitmapConverter.ClearDecodedBitmapCache();
            PngBytesToBitmapConverter.ClearDecodedBitmapCache();
            Assert.False(galleryMap.Contains(galleryBytes));
            Assert.Empty(galleryOrder);

            _ = MaterialEditorPanel.PngBytesToBitmapConverter.Convert(materialBytes, typeof(object), null, CultureInfo.InvariantCulture);
            var materialMap = Assert.IsAssignableFrom<IDictionary>(materialMapField!.GetValue(null));
            var materialOrder = Assert.IsAssignableFrom<ICollection>(materialOrderField!.GetValue(null));
            Assert.True(materialMap.Contains(materialBytes));

            MaterialEditorPanel.ClearDecodedThumbnailCache();
            MaterialEditorPanel.ClearDecodedThumbnailCache();
            Assert.False(materialMap.Contains(materialBytes));
            Assert.Empty(materialOrder);
        }
        finally
        {
            PngBytesToBitmapConverter.ClearDecodedBitmapCache();
            MaterialEditorPanel.ClearDecodedThumbnailCache();
        }
    }

    [Fact]
    public async Task OperationCoordinator_DeferredPluginManagerWaitsForSiblingSessionAndDrainsOnLastSessionClose()
    {
        using var temp = new TempTestDir("deferred-plugin-drain");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        await using var sessionA = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "plugin-session-a",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx-a")
        });
        await using var sessionB = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "plugin-session-b",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "idx-b")
        });

        using var pluginManagerA = new PluginRuntimeManager(
            configurationPath: Path.Combine(temp.Root, "plugins-a.json"),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);

        using var coordinatorA = new OperationCoordinator
        {
            ProjectSessionScope = sessionA
        };

        var managerField = typeof(OperationCoordinator).GetField("_pluginRuntimeManager", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(managerField);
        managerField!.SetValue(coordinatorA, pluginManagerA);

        try
        {
            coordinatorA.DisposePluginRuntime();
            Assert.NotNull(pluginManagerA.Registry);

            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
            Assert.NotNull(pluginManagerA.Registry);

            await sessionA.DisposeAsync();
            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
            Assert.NotNull(pluginManagerA.Registry);

            await sessionB.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => _ = pluginManagerA.Registry);
        }
        finally
        {
            await sessionA.DisposeAsync();
            await sessionB.DisposeAsync();
            OperationCoordinator.DrainDeferredPluginManagersIfNoActiveSessions();
        }
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string rootPath)
        => new(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            ProjectManagerStore = new ProjectManagerStore(Path.Combine(rootPath, "projects.json")),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(rootPath, "workspace-productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(rootPath, "session-recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(rootPath, "mod-history.json")),
            ProjectAnalysis = new ProjectAnalysisService(Path.Combine(rootPath, "analysis"))
        });

    private static ShaderPreviewScene CreateMinimalShaderPreviewScene(
        string shaderName,
        IReadOnlyList<ShaderPreviewOperation> operations)
    {
        var light = new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One);
        return new ShaderPreviewScene(
            ShaderName: shaderName,
            Geometry: ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: operations,
            AmbientLinear: NumericsVector3.Zero,
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio-shutdown-{prefix}-{Guid.NewGuid():N}");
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

    private sealed class OrderedEventLog
    {
        private readonly object _gate = new();
        private readonly List<string> _entries = new();

        public void Add(string entry)
        {
            lock (_gate)
            {
                _entries.Add(entry);
            }
        }

        public string[] Snapshot()
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }

        public int CountOf(string entry)
        {
            lock (_gate)
            {
                int count = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (string.Equals(_entries[i], entry, StringComparison.Ordinal))
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    private sealed class CountingDisposable(Action? onDispose = null) : IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1)
            {
                onDispose?.Invoke();
            }
        }
    }

    private sealed class InstrumentedTeardownHost : IResourceLifetimeTeardownHost
    {
        private readonly OrderedEventLog _log;
        private readonly bool _synchronizeGraphicsResult;
        private bool? _lastGraphicsSynchronized;

        public InstrumentedTeardownHost(
            OrderedEventLog log,
            AssetLoadingService loadingService,
            MainWindowViewModel viewModel,
            AssetsManager assetsManager,
            SQLiteProjectIndexCache sqliteCache,
            ProjectSessionScope? projectSessionScope,
            WorkspaceScope? workspaceScope,
            RenderDeviceScope? renderDeviceScope,
            bool synchronizeGraphicsResult)
        {
            _log = log;
            _synchronizeGraphicsResult = synchronizeGraphicsResult;
            LoadingService = loadingService;
            ViewModel = viewModel;
            AssetsManager = assetsManager;
            SqliteCache = sqliteCache;
            ProjectSessionScope = projectSessionScope;
            WorkspaceScope = workspaceScope;
            RenderDeviceScope = renderDeviceScope;
            AssemblyLoader = new AssemblyLoader();
            ProjectSessionCoordinatorService = new ProjectSessionCoordinatorService();
            PreviewResolutionCoordinatorService = new PreviewResolutionCoordinatorService();
        }

        public AssetLoadingService LoadingService { get; }
        public MainWindowViewModel ViewModel { get; }
        public AssetsManager AssetsManager { get; }
        public AssemblyLoader AssemblyLoader { get; }
        public SQLiteProjectIndexCache SqliteCache { get; }
        public ProjectSessionCoordinatorService ProjectSessionCoordinatorService { get; }
        public PreviewResolutionCoordinatorService PreviewResolutionCoordinatorService { get; }
        public ProjectSessionScope? ProjectSessionScope { get; }
        public WorkspaceScope? WorkspaceScope { get; }
        public RenderDeviceScope? RenderDeviceScope { get; }
        public ApplicationCompositionRoot? OwnedCompositionRoot => null;
        public bool UsesExplicitTeardownStages => true;
        public bool? LastGraphicsSynchronized => _lastGraphicsSynchronized;

        public void SnapshotAndSaveWorkspaceTabsIfReady() => _log.Add("cb:SnapshotAndSaveWorkspaceTabsIfReady");
        public void TeardownActiveProjectSession() => _log.Add("cb:TeardownActiveProjectSession");
        public void CancelLazySceneHierarchyOperations() => _log.Add("cb:CancelLazySceneHierarchyOperations");
        public void CancelProgressiveScan() => _log.Add("cb:CancelProgressiveScan");
        public void CancelProjectAnalysis() => _log.Add("cb:CancelProjectAnalysis");
        public void CancelPendingArenaCoalescedSort() => _log.Add("cb:CancelPendingArenaCoalescedSort");
        public void CancelPendingPreview() => _log.Add("cb:CancelPendingPreview");
        public void CancelRequestCoordinators() => _log.Add("cb:CancelRequestCoordinators");
        public void CancelPreloader() => _log.Add("cb:CancelPreloader");
        public void StopMediaAndTimersForNavigation() => _log.Add("cb:StopMediaAndTimersForNavigation");
        public void FlushAvatarPreviewSettingsSave() => _log.Add("cb:FlushAvatarPreviewSettingsSave");

        public void StopStreamingForTeardown() => _log.Add("cb:StopStreamingForTeardown");

        public Task DrainStreamingForTeardownAsync(TimeSpan timeout)
        {
            _log.Add("cb:DrainStreamingForTeardownAsync");
            return Task.CompletedTask;
        }

        public void SuspendRenderingForTeardown() => _log.Add("cb:SuspendRenderingForTeardown");

        public Task<bool> SynchronizeGraphicsAsync(TimeSpan timeout)
        {
            _log.Add("cb:SynchronizeGraphicsAsync");
            return Task.FromResult(_synchronizeGraphicsResult);
        }

        public void SynchronizeGraphics() => _log.Add("cb:SynchronizeGraphics");

        public ValueTask ReleasePreviewsForTeardownAsync()
        {
            _log.Add("cb:ReleasePreviewsForTeardownAsync");
            return ValueTask.CompletedTask;
        }

        public void ReleasePreviewsForTeardown() => _log.Add("cb:ReleasePreviewsForTeardown");
        public void UnregisterEventsForTeardown() => _log.Add("cb:UnregisterEventsForTeardown");

        public void ReleaseNativeResourcesForTeardown(bool graphicsSynchronized)
        {
            _lastGraphicsSynchronized = graphicsSynchronized;
            _log.Add($"cb:ReleaseNativeResourcesForTeardown:{graphicsSynchronized}");
        }

        public void CloseConnectionsForTeardown() => _log.Add("cb:CloseConnectionsForTeardown");

        public Task ReleaseFilesForTeardownAsync()
        {
            _log.Add("cb:ReleaseFilesForTeardownAsync");
            return Task.CompletedTask;
        }

        public void ReleaseFilesForTeardown() => _log.Add("cb:ReleaseFilesForTeardown");
        public void DisposeProjectContextForTeardown() => _log.Add("cb:DisposeProjectContextForTeardown");

        public void CancelAdditionalTeardownWork() => _log.Add("cb:CancelAdditionalTeardownWork");
        public void ClearPreviewAndAnimationCaches() => _log.Add("cb:ClearPreviewAndAnimationCaches");
        public void TeardownWorkspaceAndPreviews() => _log.Add("cb:TeardownWorkspaceAndPreviews");
        public void DetachUiEventHandlersAndTimers() => _log.Add("cb:DetachUiEventHandlersAndTimers");
        public void DisposeMediaAndAudioServices() => _log.Add("cb:DisposeMediaAndAudioServices");
        public void ClearUiCollectionsAndSessionState() => _log.Add("cb:ClearUiCollectionsAndSessionState");
        public void RestoreStaticHooks() => _log.Add("cb:RestoreStaticHooks");
        public void ClearAuxiliaryStaticCaches() => _log.Add("cb:ClearAuxiliaryStaticCaches");
        public void DisposeAuxiliaryRuntimes() => _log.Add("cb:DisposeAuxiliaryRuntimes");
        public void DetachDataContext() => _log.Add("cb:DetachDataContext");
    }

    private sealed class BarrierPcmStreamSink : IPcmStreamSink
    {
        private readonly bool _blockWriteUntilFlush;
        private readonly ManualResetEventSlim _firstWriteEntered = new(false);
        private readonly ManualResetEventSlim _firstWriteExited = new(false);
        private readonly ManualResetEventSlim _allowWriteContinue;
        private readonly ManualResetEventSlim _disposedGate = new(false);
        private int _disposeCount;
        private int _useAfterDispose;

        public BarrierPcmStreamSink(PcmWaveFormat format, bool blockWriteUntilFlush)
        {
            Format = format;
            _blockWriteUntilFlush = blockWriteUntilFlush;
            _allowWriteContinue = new ManualResetEventSlim(!blockWriteUntilFlush);
        }

        public string SinkName => "BarrierSink";
        public PcmWaveFormat Format { get; }
        public bool SupportsNativeVolume => false;
        public bool SupportsNativePause => true;
        public ManualResetEventSlim FirstWriteEntered => _firstWriteEntered;
        public ManualResetEventSlim FirstWriteExited => _firstWriteExited;
        public ManualResetEventSlim DisposedGate => _disposedGate;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool UseAfterDisposeDetected => Volatile.Read(ref _useAfterDispose) != 0;

        public void ResetWriteBarrier()
        {
            _firstWriteEntered.Reset();
            _firstWriteExited.Reset();
            if (_blockWriteUntilFlush)
            {
                _allowWriteContinue.Reset();
            }
        }

        public void SetVolume(float volume) => RecordUsage();

        public bool Write(ReadOnlySpan<byte> pcmBytes)
        {
            RecordUsage();
            _firstWriteEntered.Set();
            try
            {
                if (_blockWriteUntilFlush)
                {
                    _allowWriteContinue.Wait(WaitTimeout);
                }

                return true;
            }
            finally
            {
                _firstWriteExited.Set();
            }
        }

        public void Pause() => RecordUsage();
        public void Resume() => RecordUsage();

        public void Flush()
        {
            RecordUsage();
            _allowWriteContinue.Set();
        }

        public void Drain() => RecordUsage();
        public long GetLatencyMs() => 0;

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            _allowWriteContinue.Set();
            _disposedGate.Set();
        }

        public void DisposeGates()
        {
            _firstWriteEntered.Dispose();
            _firstWriteExited.Dispose();
            _allowWriteContinue.Dispose();
            _disposedGate.Dispose();
        }

        private void RecordUsage()
        {
            if (Volatile.Read(ref _disposeCount) != 0)
            {
                Interlocked.Exchange(ref _useAfterDispose, 1);
            }
        }
    }

    private sealed class BarrierPreviewDevice : IShaderPreviewDevice
    {
        private readonly Action? _onReadPixels;
        private readonly Action? _onDispose;
        private int _nextId = 1;
        private int _disposeCount;

        public BarrierPreviewDevice(
            ShaderPreviewBackendKind kind,
            string name,
            Action? onReadPixels = null,
            Action? onDispose = null)
        {
            BackendKind = kind;
            BackendName = name;
            _onReadPixels = onReadPixels;
            _onDispose = onDispose;
        }

        public string BackendName { get; }
        public ShaderPreviewBackendKind BackendKind { get; }
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IDisposable EnterContextScope() => NoopScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(_nextId++);
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }

        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
        {
            _onReadPixels?.Invoke();
            return new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1)
            {
                _onDispose?.Invoke();
            }
        }

        private sealed class NoopScope : IDisposable
        {
            public static readonly NoopScope Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class TrackingShaderPreviewRenderer(
        ShaderPreviewBackendKind backendKind,
        string backendName,
        Action? onDispose = null) : IShaderPreviewRenderer
    {
        private int _disposeCount;

        public string BackendName => backendName;
        public ShaderPreviewBackendKind BackendKind => backendKind;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0, float deltaTime = 0, bool resetMotionHistory = false)
            => new(1, 1, [0, 0, 0, 255]);

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1)
            {
                onDispose?.Invoke();
            }
        }
    }

    private sealed class TrackingRendererFactory(IShaderPreviewRenderer renderer) : IShaderPreviewRendererFactory
    {
        public bool IsAvailable => true;
        public ShaderPreviewBackendKind? PreferredBackend => renderer.BackendKind;
        public string? PreferredBackendName => renderer.BackendName;
        public IShaderPreviewRenderer Create(ShaderPreviewScene scene) => renderer;
    }
}
