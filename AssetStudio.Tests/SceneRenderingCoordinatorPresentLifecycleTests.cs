#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed class SceneRenderingCoordinatorPresentLifecycleTests
{
    private sealed class FakeMonotonicClock
    {
        public const long Frequency = 1_000_000;
        private long _ticks = 10_000;

        public long Now() => Volatile.Read(ref _ticks);

        public void AdvanceMilliseconds(double milliseconds)
        {
            long delta = (long)Math.Round(milliseconds * Frequency / 1000.0);
            Interlocked.Add(ref _ticks, delta);
        }
    }

    private sealed class FakeSceneRenderingHost : ISceneRenderingHost
    {
        private readonly Queue<Action> _uiQueue = new();

        public bool IsClosingOrClosed { get; set; }
        public bool IsWindowMinimized { get; set; }
        public bool IsRenderingPaused { get; set; }
        public bool IsViewportAvailable { get; set; } = true;
        public bool IsSceneModeActive { get; set; } = true;
        public bool IsShaderViewEnabled { get; set; } = true;
        public bool IsShaderViewAvailable { get; set; } = true;
        public bool IsMeshDebugModeActive { get; set; }
        public bool ShowInactiveObjects { get; set; }
        public bool Uses2DRenderer { get; set; }
        public bool EnableShadows { get; set; } = true;
        public bool EnableSkybox { get; set; } = true;
        public bool EnableSceneFog { get; set; } = true;
        public bool IsWalkModeActive { get; set; }
        public bool IsAssetStreamingActive { get; set; }
        public bool IsMeshStreamingActive { get; set; }
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; } = new();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop { get; set; } = true;
        public long? PreferredD3D11AdapterLuid { get; set; } = 0x1234L;
        public (int Width, int Height) PendingTargetSize { get; set; } = (640, 480);
        public long DirtyVersion { get; set; }

        public int ResetSurfaceCalls { get; private set; }
        public int ResetSurfaceImportsCalls { get; private set; }
        public int ScheduledRetryCount { get; private set; }
        public int CancelDeferredPresentRetryCalls { get; private set; }
        public int LastRetryDelayMs { get; private set; }
        public int OverlaySyncCalls { get; private set; }
        public int OverlayInvalidateTrueCalls { get; private set; }
        public int OverlayInvalidateFalseCalls { get; private set; }
        public Func<Scene3DShaderFrame, long?, int, long, Task>? OnPresentD3D11Async { get; set; }
        public Action? OnCaptureViewRequest { get; set; }

        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => DirtyVersion;
        public (int Width, int Height) GetPendingTargetPixelSize() => PendingTargetSize;
        public Scene3DShaderViewRequest? CaptureViewRequest() { OnCaptureViewRequest?.Invoke(); return null; }
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => true;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;

        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal)
        {
            lock (_uiQueue)
            {
                _uiQueue.Enqueue(action);
            }
        }

        public int DrainUiQueue()
        {
            int executed = 0;
            while (true)
            {
                Action? next;
                lock (_uiQueue)
                {
                    if (_uiQueue.Count == 0) break;
                    next = _uiQueue.Dequeue();
                }
                next();
                executed++;
            }
            return executed;
        }

        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() { }
        public void ScheduleDeferredPresentRetry(int generation, int delayMs = 8)
        {
            ScheduledRetryCount++;
            LastRetryDelayMs = delayMs;
        }
        public void CancelDeferredPresentRetry() => CancelDeferredPresentRetryCalls++;
        public void SetShaderFrame(Scene3DShaderFrame? frame, Matrix4x4? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true)
        {
            OverlaySyncCalls++;
            if (invalidate) OverlayInvalidateTrueCalls++;
            else OverlayInvalidateFalseCalls++;
        }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync()
        {
            ResetSurfaceImportsCalls++;
            return Task.CompletedTask;
        }
        public Task ResetGpuSurfaceAsync()
        {
            ResetSurfaceCalls++;
            return Task.CompletedTask;
        }
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) =>
            OnPresentD3D11Async?.Invoke(frame, rendererAdapterLuid, generation, presentSeq) ?? Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) =>
            Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(
            Scene3DPreviewSnapshot snapshot,
            Func<bool> shouldCancel,
            Func<int, bool> textureIndexFilter,
            Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
            Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
            CancellationToken cancellationToken) { }
    }

    private static Scene3DShaderFrame SharedFrame(nint handle, int slot = 0, int width = 640, int height = 480) =>
        new(width, height, Array.Empty<byte>(), Array.Empty<float>(), new HashSet<int> { 0 }, IsUnifiedSceneFrame: true)
        {
            SharedPresentHandle = handle,
            PresentSlotIndex = slot
        };

    [Fact]
    public void ResolvePreInitSurfaceBackend_PreInitializesD3D11SurfaceForDirect3D12WhenBridgeIsActive()
    {
        bool ShareD3D11Only(ShaderPreviewBackendKind? b) => b == ShaderPreviewBackendKind.Direct3D11;
        bool ShareVulkanOnly(ShaderPreviewBackendKind? b) => b == ShaderPreviewBackendKind.Vulkan;
        bool ShareNone(ShaderPreviewBackendKind? _) => false;

        Assert.Equal(
            ShaderPreviewBackendKind.Direct3D11,
            SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Direct3D11, ShareD3D11Only, _ => null));
        Assert.Equal(
            ShaderPreviewBackendKind.Vulkan,
            SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Vulkan, ShareVulkanOnly, _ => null));
        Assert.Null(
            SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.OpenGL, ShareD3D11Only, _ => null));

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(
                ShaderPreviewBackendKind.Direct3D11,
                SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Direct3D12, ShareD3D11Only, _ => null));
            Assert.Equal(
                ShaderPreviewBackendKind.Direct3D11,
                SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Direct3D12, ShareD3D11Only, _ => "dxgi"));
            Assert.Null(
                SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Direct3D12, ShareD3D11Only, _ => "readback"));
            Assert.Null(
                SceneRenderingCoordinator.ResolvePreInitSurfaceBackend(ShaderPreviewBackendKind.Direct3D12, ShareNone, _ => null));
        }
    }

    [Fact]
    public void PrepareNativeHostVisibility_AvoidsDuplicateOverlayInvalidationBeforePresentConfirmation()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 3, PresentedGeneration = 3 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        var presentGate = new TaskCompletionSource();
        host.OnPresentD3D11Async = (_, _, _, _) => presentGate.Task;

        coordinator.FrameTimeline.BeginFrame(3, 1, 1, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x101, 0), worker: null, generation: 3, renderSequence: 1, cameraRevision: 1, Matrix4x4.Identity);

        Assert.Equal(1, host.OverlaySyncCalls);
        Assert.Equal(0, host.OverlayInvalidateTrueCalls);
        Assert.Equal(1, host.OverlayInvalidateFalseCalls);

        presentGate.SetResult();
        host.DrainUiQueue();
    }

    [Fact]
    public void WatchdogRecovery_ClearsStalledTokenWithoutClearingNewerPresentToken()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 1 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        var present1Gate = new TaskCompletionSource();
        var present2Gate = new TaskCompletionSource();
        int call = 0;
        host.OnPresentD3D11Async = (_, _, _, _) => ++call == 1 ? present1Gate.Task : present2Gate.Task;

        coordinator.FrameTimeline.BeginFrame(1, 1, 1, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x201, 0), worker: null, generation: 1, renderSequence: 1, cameraRevision: 1, Matrix4x4.Identity);
        long token1 = Volatile.Read(ref state.ActivePresentToken);
        Assert.True(token1 > 0);
        Assert.True(coordinator.HasActivePresent);

        // Before watchdog deadline: token must remain intact.
        clock.AdvanceMilliseconds(490.0);
        Assert.False(coordinator.TryRecoverStalledActivePresent());
        Assert.Equal(token1, Volatile.Read(ref state.ActivePresentToken));

        // Past watchdog deadline: token 1 is recovered and refresh is scheduled.
        clock.AdvanceMilliseconds(20.0);
        Assert.True(coordinator.TryRecoverStalledActivePresent());
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.False(coordinator.HasActivePresent);
        Assert.Equal(1L, coordinator.RecoveredStalledPresentCount);
        Assert.True(state.NeedsFrameRefresh);

        // Launch newer presentation (token 2) while token 1's task is still pending.
        clock.AdvanceMilliseconds(10.0);
        coordinator.FrameTimeline.BeginFrame(1, 2, 2, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x202, 1), worker: null, generation: 1, renderSequence: 2, cameraRevision: 2, Matrix4x4.Identity);
        long token2 = Volatile.Read(ref state.ActivePresentToken);
        Assert.True(token2 > token1);

        // Delayed token 1 now finishes: it MUST NEVER clear token 2!
        present1Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(token2, Volatile.Read(ref state.ActivePresentToken));
        Assert.True(coordinator.HasActivePresent);

        // Now token 2 finishes cleanly with explicit host confirmation.
        clock.AdvanceMilliseconds(8.0);
        coordinator.ConfirmNativePresentation(generation: 1, presentSequence: state.LatestD3D11PresentSeq);
        present2Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.False(coordinator.HasActivePresent);
        Assert.Equal(2L, coordinator.LastPresentedCameraRevision);

        var snapshot = coordinator.FrameTimeline.CaptureSnapshot();
        Assert.Equal(1L, snapshot.TotalTimeouts);
        Assert.Equal(1L, snapshot.TotalPresented);
    }

    [Fact]
    public void SynchronousPresentExceptionAndGenerationSwitch_NeverLeakOrClobberActivePresentToken()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 1 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        // Synchronous exception must immediately clear the token.
        host.OnPresentD3D11Async = (_, _, _, _) => throw new InvalidOperationException("sync failure");
        coordinator.FrameTimeline.BeginFrame(1, 1, 1, 640, 480, clock.Now(), clock.Now());
        Assert.Throws<InvalidOperationException>(() =>
            coordinator.PresentRenderedFrame(SharedFrame((nint)0x301, 0), worker: null, generation: 1, renderSequence: 1, cameraRevision: 1, Matrix4x4.Identity));
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.False(coordinator.HasActivePresent);

        // Generation switch during an in-flight present must never allow the old generation to clear the new generation's token.
        var gen1Gate = new TaskCompletionSource();
        var gen2Gate = new TaskCompletionSource();
        host.OnPresentD3D11Async = (_, _, gen, _) => gen == 1 ? gen1Gate.Task : gen2Gate.Task;

        coordinator.FrameTimeline.BeginFrame(1, 2, 2, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x302, 0), worker: null, generation: 1, renderSequence: 2, cameraRevision: 2, Matrix4x4.Identity);
        Assert.True(coordinator.HasActivePresent);

        coordinator.SuspendForHiddenTab();
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.Equal(2, state.Generation);
        state.IsSuspendedForHiddenTab = false;

        coordinator.FrameTimeline.BeginFrame(2, 3, 3, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x303, 1), worker: null, generation: 2, renderSequence: 3, cameraRevision: 3, Matrix4x4.Identity);
        long gen2Token = Volatile.Read(ref state.ActivePresentToken);
        Assert.True(gen2Token > 0);

        gen1Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(gen2Token, Volatile.Read(ref state.ActivePresentToken));

        gen2Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
    }

    [Fact]
    public void TransientPresentTimeout_AvoidsSurfaceResetAndWakesWhenCompositorFinishes()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 5, LastAppliedRenderSequence = 9 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        var compositorTask = new TaskCompletionSource();
        coordinator.FrameTimeline.BeginFrame(5, 9, 4, 640, 480, clock.Now(), clock.Now());
        coordinator.ReportTransientPresentTimeout(
            generation: 5,
            presentSequence: 1,
            inFlightCompositorTask: compositorTask.Task,
            timeoutException: new TimeoutException("delayed compositor"));

        Assert.Equal(0, host.ResetSurfaceCalls);
        Assert.Equal(1L, coordinator.TransientPresentTimeoutCount);
        Assert.True(state.DeferredPresentRetry);
        Assert.True(state.NeedsFrameRefresh);
        Assert.Equal(1, host.ScheduledRetryCount);
        Assert.InRange(host.LastRetryDelayMs, 8, 64);

        // When the delayed compositor operation finishes, a UI wake callback is posted cleanly.
        compositorTask.SetResult();
        int drained = host.DrainUiQueue();
        Assert.True(drained >= 1);
        Assert.False(state.DeferredPresentRetry);
        Assert.Equal(0, host.ResetSurfaceCalls);
    }

    [Fact]
    public void FrameTimelineRing_ComputesNonOverlappingUnionDurationAndIndependentStallMonitorThresholds()
    {
        var clock = new FakeMonotonicClock();
        const long freq = FakeMonotonicClock.Frequency;
        const long ticksPerMs = freq / 1000;

        // Overlapping intervals: [10ms, 20ms], [15ms, 25ms], [30ms, 35ms] -> union is 15ms + 5ms = 20ms (not 25ms).
        double unionMs = SceneFrameTimelineRing.ComputeMergedIntervalMilliseconds(
            [
                (10 * ticksPerMs, 20 * ticksPerMs),
                (15 * ticksPerMs, 25 * ticksPerMs),
                (30 * ticksPerMs, 35 * ticksPerMs)
            ],
            freq);
        Assert.Equal(20.0, unionMs, precision: 6);

        var ring = new SceneFrameTimelineRing(capacity: 16, timestampProvider: clock.Now, timestampFrequency: freq);
        long t0 = clock.Now();
        ring.BeginFrame(generation: 4, renderSequence: 7, cameraRevision: 12, width: 1280, height: 720, inputTimestamp: t0, enqueueTimestamp: t0);
        clock.AdvanceMilliseconds(2.0);
        long tWorkerStart = clock.Now();
        ring.MarkWorkerStart(4, 7, tWorkerStart);
        clock.AdvanceMilliseconds(5.0);
        long tRenderEnd = clock.Now();
        // GPU overlaps CPU render [tWorkerStart + 1ms .. tRenderEnd + 2ms], copy overlaps [tRenderEnd .. tRenderEnd + 1ms].
        ring.MarkRenderCompleted(
            generation: 4,
            renderSequence: 7,
            renderStartTimestamp: tWorkerStart,
            renderEndTimestamp: tRenderEnd,
            gpuFrameId: 99,
            gpuSubmission: 42,
            gpuStartTimestamp: tWorkerStart + ticksPerMs,
            gpuEndTimestamp: tRenderEnd + 2 * ticksPerMs,
            copyComposeStartTimestamp: tRenderEnd,
            copyComposeEndTimestamp: tRenderEnd + ticksPerMs,
            bridgeReadyFence: 17,
            presentSlot: 2);
        clock.AdvanceMilliseconds(3.0);
        long tPresentSubmit = clock.Now();
        ring.MarkPresentSubmitted(4, 7, presentSequence: 11, presentSlot: 2, bridgeReadyFence: 17, timestamp: tPresentSubmit);
        clock.AdvanceMilliseconds(4.0);
        long tPresentDone = clock.Now();
        ring.MarkPresentCompleted(4, 7, tPresentDone);

        var timeline = ring.CaptureSnapshot();
        Assert.Equal(1L, timeline.TotalSubmitted);
        Assert.Equal(1L, timeline.TotalPresented);
        var rec = Assert.Single(timeline.Entries);
        Assert.Equal(4, rec.Correlation.Generation);
        Assert.Equal(7L, rec.Correlation.RenderSequence);
        Assert.Equal(12L, rec.Correlation.CameraRevision);
        Assert.Equal(11L, rec.Correlation.PresentSequence);
        Assert.Equal(99UL, rec.Correlation.GpuFrameId);
        Assert.Equal(42UL, rec.Correlation.GpuSubmission);
        Assert.Equal(17UL, rec.Correlation.BridgeReadyFence);
        Assert.Equal(2, rec.Correlation.PresentSlot);
        Assert.Equal(SceneFrameOutcomeKind.Presented, rec.Outcome);
        // Active stages: [0,2] queue + [2,7] render + [3,9] gpu + [7,8] compose + [10,14] present -> union = 9 + 4 = 13ms!
        Assert.Equal(13.0, rec.UnionActiveStageMilliseconds, precision: 3);
        Assert.Equal(14.0, rec.WallTotalMilliseconds, precision: 3);

        // Independent stall monitor transitions cleanly at 250ms, 1000ms, 2000ms without Render returning.
        var snapshots = new List<SceneStallSnapshot>();
        using var monitor = new ScenePresentStallMonitor(
            ring,
            probeProvider: () => new SceneStallProbeState(4, 55, 4, 11, 250.0, true, true, 0, 0, Array.Empty<D3D12BridgeSlotTelemetry>(), null),
            timestampProvider: clock.Now,
            timestampFrequency: freq,
            enableBackgroundTimer: false,
            onSnapshot: snap => snapshots.Add(snap));

        monitor.NotifyPendingInput(generation: 4, cameraRevision: 13, timestamp: clock.Now());
        clock.AdvanceMilliseconds(200.0);
        Assert.Null(monitor.EvaluateNow());

        clock.AdvanceMilliseconds(50.0);
        var s250 = monitor.EvaluateNow();
        Assert.NotNull(s250);
        Assert.Equal(SceneStallLevel.Warning250Ms, s250!.Value.Level);
        Assert.Equal(13L, s250.Value.PendingCameraRevision);

        // Duplicate evaluation before 1000ms must not emit another snapshot.
        clock.AdvanceMilliseconds(250.0);
        Assert.Null(monitor.EvaluateNow());

        clock.AdvanceMilliseconds(500.0);
        var s1000 = monitor.EvaluateNow();
        Assert.NotNull(s1000);
        Assert.Equal(SceneStallLevel.Stalled1000Ms, s1000!.Value.Level);

        clock.AdvanceMilliseconds(1000.0);
        var s2000 = monitor.EvaluateNow();
        Assert.NotNull(s2000);
        Assert.Equal(SceneStallLevel.Critical2000Ms, s2000!.Value.Level);
        Assert.Contains("Scene3D presentation stall", s2000.Value.FormatCompactSummary());
        Assert.Equal(3, snapshots.Count);

        // Progress clears pending stall state.
        monitor.NotifyProgress(generation: 4, presentedCameraRevision: 13, stillHasPendingPresent: false, timestamp: clock.Now());
        Assert.Equal(SceneStallLevel.None, monitor.CurrentReportedLevel);
        clock.AdvanceMilliseconds(3000.0);
        Assert.Null(monitor.EvaluateNow());
    }

    [Fact]
    public void IsPreInitSurfaceRequired_AllowsDirect3D12AutoFallbackAndRequiresDxgiWhenForced()
    {
        Assert.False(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Direct3D12, _ => null));
        Assert.False(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Direct3D12, _ => "auto"));
        Assert.False(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Direct3D12, _ => "readback"));
        Assert.True(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Direct3D12, _ => "dxgi"));
        Assert.True(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Direct3D11, _ => null));
        Assert.True(SceneRenderingCoordinator.IsPreInitSurfaceRequired(ShaderPreviewBackendKind.Vulkan, _ => null));
    }

    [Fact]
    public void SwallowedPresentTimeoutFailureAndDrop_DoNotConfirmProgressOrDefeatDeferredRetryBackoff()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 7 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        // Deferred timeout caught inside host PresentD3D11FrameAsync (so returned task completes normally):
        // must NOT confirm presentation, must NOT silence StallMonitor, and must preserve deferred retry backoff.
        var compositorGate = new TaskCompletionSource();
        var present1Gate = new TaskCompletionSource();
        host.OnPresentD3D11Async = async (_, _, gen, seq) =>
        {
            await present1Gate.Task;
            coordinator.ReportTransientPresentTimeout(gen, seq, compositorGate.Task, new TimeoutException("stalled compositor"));
        };

        coordinator.FrameTimeline.BeginFrame(7, 1, 5, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x401, 0), worker: null, generation: 7, renderSequence: 1, cameraRevision: 5, Matrix4x4.Identity);
        present1Gate.SetResult();
        host.DrainUiQueue();

        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));
        Assert.Equal(0L, coordinator.LastPresentedCameraRevision);
        Assert.True(state.DeferredPresentRetry);
        Assert.Equal(1, host.ScheduledRetryCount);
        Assert.Equal(0, host.CancelDeferredPresentRetryCalls);

        // Stall monitor must still advance because no frame was actually presented.
        clock.AdvanceMilliseconds(260.0);
        var stall = coordinator.StallMonitor.EvaluateNow();
        Assert.NotNull(stall);
        Assert.Equal(SceneStallLevel.Warning250Ms, stall!.Value.Level);

        // Completing the real compositor task wakes the deferred retry.
        compositorGate.SetResult();
        host.DrainUiQueue();
        Assert.False(state.DeferredPresentRetry);
        Assert.Equal(1, host.CancelDeferredPresentRetryCalls);

        // Caught exception inside host PresentD3D11FrameAsync must record Faulted and never confirm progress.
        var present2Gate = new TaskCompletionSource();
        host.OnPresentD3D11Async = async (_, _, gen, seq) =>
        {
            await present2Gate.Task;
            coordinator.ReportPresentationFailure(new InvalidOperationException("bad handle"), "d3d11-present", "bad-handle", "failed", gen, seq);
        };
        coordinator.FrameTimeline.BeginFrame(7, 2, 6, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x402, 0), worker: null, generation: 7, renderSequence: 2, cameraRevision: 6, Matrix4x4.Identity);
        present2Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(0L, coordinator.LastPresentedCameraRevision);

        // Early return without ConfirmNativePresentation (e.g., presented == false) must record Superseded, not Presented.
        var present3Gate = new TaskCompletionSource();
        host.OnPresentD3D11Async = (_, _, _, _) => present3Gate.Task;
        coordinator.FrameTimeline.BeginFrame(7, 3, 7, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x403, 0), worker: null, generation: 7, renderSequence: 3, cameraRevision: 7, Matrix4x4.Identity);
        present3Gate.SetResult();
        host.DrainUiQueue();
        Assert.Equal(0L, coordinator.LastPresentedCameraRevision);

        var timeline = coordinator.FrameTimeline.CaptureSnapshot();
        Assert.Equal(0L, timeline.TotalPresented);
        Assert.Equal(1L, timeline.TotalTimeouts);
        Assert.Equal(1L, timeline.TotalFaults);
        Assert.Equal(1L, timeline.TotalSuperseded);
    }

    [Fact]
    public void TryRecoverStalledActivePresent_CompletedTaskRace_UnifiesTimelineAndStallProgressIdempotently()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 2 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        // RunContinuationsAsynchronously ensures TryRecoverStalledActivePresent can observe IsCompleted
        // before CompleteInFlightPresent runs, exercising the unified idempotent completion path.
        var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnPresentD3D11Async = (_, _, _, _) => presentGate.Task;

        coordinator.FrameTimeline.BeginFrame(2, 1, 7, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x501, 0), worker: null, generation: 2, renderSequence: 1, cameraRevision: 7, Matrix4x4.Identity);

        coordinator.ConfirmNativePresentation(generation: 2, presentSequence: state.LatestD3D11PresentSeq);
        clock.AdvanceMilliseconds(12.0);
        presentGate.SetResult();

        // Call TryRecoverStalledActivePresent immediately; whether it or the continuation wins the lock,
        // completion must be recorded exactly once and StallMonitor must not emit false stall alerts.
        _ = coordinator.TryRecoverStalledActivePresent();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref state.ActivePresentToken) == 0L, TimeSpan.FromSeconds(2)));
        host.DrainUiQueue();

        Assert.Equal(7L, coordinator.LastPresentedCameraRevision);
        var timeline = coordinator.FrameTimeline.CaptureSnapshot();
        Assert.Equal(1L, timeline.TotalPresented);
        var entry = Assert.Single(timeline.Entries);
        Assert.Equal(SceneFrameOutcomeKind.Presented, entry.Outcome);

        clock.AdvanceMilliseconds(3000.0);
        Assert.Null(coordinator.StallMonitor.EvaluateNow());
    }

    [Fact]
    public async Task StallMonitor_DisarmsBackgroundTimerAtCritical2000MsAndSynchronizesDisposeWithInFlightProbe()
    {
        var clock = new FakeMonotonicClock();
        const long freq = FakeMonotonicClock.Frequency;
        var ring = new SceneFrameTimelineRing(capacity: 8, timestampProvider: clock.Now, timestampFrequency: freq);

        using var monitor = new ScenePresentStallMonitor(
            ring,
            probeProvider: () => new SceneStallProbeState(1, 0, 0, 0, 0.0, false, false, 0, 0, Array.Empty<D3D12BridgeSlotTelemetry>(), null),
            timestampProvider: clock.Now,
            timestampFrequency: freq,
            enableBackgroundTimer: true);

        Assert.False(monitor.IsTimerArmed);
        monitor.NotifyPendingInput(generation: 1, cameraRevision: 1, timestamp: clock.Now());
        Assert.True(monitor.IsTimerArmed);

        clock.AdvanceMilliseconds(2100.0);
        var critical = monitor.EvaluateNow();
        Assert.NotNull(critical);
        Assert.Equal(SceneStallLevel.Critical2000Ms, critical!.Value.Level);
        Assert.False(monitor.IsTimerArmed);

        // Dispose must synchronize against an in-flight probe callback before returning.
        using var probeEntered = new ManualResetEventSlim(false);
        using var allowProbeExit = new ManualResetEventSlim(false);
        var syncedMonitor = new ScenePresentStallMonitor(
            ring,
            probeProvider: () =>
            {
                probeEntered.Set();
                allowProbeExit.Wait(TimeSpan.FromSeconds(5));
                return new SceneStallProbeState(1, 0, 0, 0, 0.0, false, false, 0, 0, Array.Empty<D3D12BridgeSlotTelemetry>(), null);
            },
            timestampProvider: clock.Now,
            timestampFrequency: freq,
            enableBackgroundTimer: false);

        syncedMonitor.NotifyPendingInput(generation: 1, cameraRevision: 2, timestamp: clock.Now());
        clock.AdvanceMilliseconds(300.0);

        Task<SceneStallSnapshot?> evalTask = Task.Run(() => syncedMonitor.EvaluateNow());
        Assert.True(probeEntered.Wait(TimeSpan.FromSeconds(2)));

        Task disposeTask = Task.Run(() => syncedMonitor.Dispose());
        await Task.Delay(40);
        Assert.False(disposeTask.IsCompleted);

        allowProbeExit.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
        await evalTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void DeferredPresentRetry_BlocksRetriggerIfDirtyAndIdle_WhenSyncPresentTimesOut()
    {
        var clock = new FakeMonotonicClock();
        int captureCalls = 0;
        var host = new FakeSceneRenderingHost { DirtyVersion = 1, OnCaptureViewRequest = () => captureCalls++ };
        using var idleWorker = new Scene3DShaderViewWorker(static () => throw new InvalidOperationException("renderer should not be constructed"));
        using var state = new Scene3DShaderViewSessionState
        {
            Generation = 1,
            Worker = idleWorker,
            NeedsFrameRefresh = true,
            DeferredPresentRetry = true
        };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);

        var retrigger = typeof(SceneRenderingCoordinator).GetMethod(
            "RetriggerIfDirtyAndIdle",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // While DeferredPresentRetry is active, RetriggerIfDirtyAndIdle must NOT immediately invoke Tick().
        retrigger.Invoke(coordinator, [idleWorker]);
        Assert.Equal(0, captureCalls);

        // Clearing DeferredPresentRetry unblocks RetriggerIfDirtyAndIdle and invokes Tick().
        state.DeferredPresentRetry = false;
        retrigger.Invoke(coordinator, [idleWorker]);
        Assert.Equal(1, captureCalls);
        state.Worker = null;

        // Synchronous transient timeout during PresentRenderedFrame must keep DeferredPresentRetry set
        // and schedule backoff rather than triggering an immediate retry.
        var host2 = new FakeSceneRenderingHost();
        var compositorGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var state2 = new Scene3DShaderViewSessionState { Generation = 4 };
        using var coordinator2 = new SceneRenderingCoordinator(
            state2,
            host2,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 500.0,
            enableBackgroundStallMonitor: false);
        host2.OnPresentD3D11Async = (_, _, gen, seq) =>
        {
            coordinator2.ReportTransientPresentTimeout(gen, seq, compositorGate.Task, new TimeoutException("sync slot busy"));
            return Task.CompletedTask;
        };
        coordinator2.FrameTimeline.BeginFrame(4, 1, 1, 640, 480, clock.Now(), clock.Now());
        coordinator2.PresentRenderedFrame(SharedFrame((nint)0x601, 0), worker: null, generation: 4, renderSequence: 1, cameraRevision: 1, Matrix4x4.Identity);
        Assert.True(state2.DeferredPresentRetry);
        Assert.Equal(0L, Volatile.Read(ref state2.ActivePresentToken));
        Assert.Equal(1, host2.ScheduledRetryCount);

        compositorGate.SetResult();
    }

    [Fact]
    public void StaleClearedPresentTokenCompletion_DoesNotPostWakeOrCancelNewerBackoff()
    {
        var clock = new FakeMonotonicClock();
        var host = new FakeSceneRenderingHost();
        using var state = new Scene3DShaderViewSessionState { Generation = 5 };
        using var coordinator = new SceneRenderingCoordinator(
            state,
            host,
            shaderSceneCache: null,
            executionTokenProvider: null,
            timestampProvider: clock.Now,
            timestampFrequency: FakeMonotonicClock.Frequency,
            activePresentWatchdogTimeoutMs: 250.0,
            enableBackgroundStallMonitor: false);

        var staleToken1Gate = new TaskCompletionSource();
        var token2CompositorGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;
        host.OnPresentD3D11Async = (_, _, gen, seq) =>
        {
            if (++call == 1)
            {
                return staleToken1Gate.Task;
            }
            coordinator.ReportTransientPresentTimeout(gen, seq, token2CompositorGate.Task, new TimeoutException("deferred"));
            return Task.CompletedTask;
        };

        coordinator.FrameTimeline.BeginFrame(5, 1, 1, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x701, 0), worker: null, generation: 5, renderSequence: 1, cameraRevision: 1, Matrix4x4.Identity);

        // Watchdog clears stale token 1.
        clock.AdvanceMilliseconds(300.0);
        Assert.True(coordinator.TryRecoverStalledActivePresent());
        Assert.Equal(0L, Volatile.Read(ref state.ActivePresentToken));

        // Newer token 2 enters deferred backoff, overwriting _lastNonSuccessPresentToken.
        coordinator.FrameTimeline.BeginFrame(5, 2, 2, 640, 480, clock.Now(), clock.Now());
        coordinator.PresentRenderedFrame(SharedFrame((nint)0x702, 1), worker: null, generation: 5, renderSequence: 2, cameraRevision: 2, Matrix4x4.Identity);
        Assert.True(state.DeferredPresentRetry);
        int cancelsBefore = host.CancelDeferredPresentRetryCalls;

        // Stale token 1 now finishes: must NOT post a UI wake or cancel token 2's backoff.
        staleToken1Gate.SetResult();
        int uiCallbacks = host.DrainUiQueue();
        Assert.Equal(0, uiCallbacks);
        Assert.True(state.DeferredPresentRetry);
        Assert.Equal(cancelsBefore, host.CancelDeferredPresentRetryCalls);

        token2CompositorGate.SetResult();
        host.DrainUiQueue();
    }
}
