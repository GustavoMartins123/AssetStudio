#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Performance;

namespace AssetStudio.Avalonia.Services;

internal enum Scene3DShaderPresentationPath
{
    Unspecified = 0,
    D3D11AngleZeroCopy = 1,
    VulkanZeroCopy = 2,
    CpuReadbackRingFallback = 3,
    OpenGlSharedTexture = 4,
    OpenGlReadback = 5,
    VulkanReadback = 6,
    Direct3D11Readback = 7,
    D3D11CompositionSharedHandle = 8,
    D3D12Readback = 9,
    D3D12CompositionCopy = 10
}

internal sealed record Scene3DShaderWorkerPresentationStats(
    Scene3DShaderPresentationPath Path,
    PreviewZeroCopyHandleType HandleType,
    bool UsesExternalSemaphores,
    string? FallbackReason,
    long ZeroCopyFrames,
    long FallbackFrames,
    long GpuToCpuBytesCopied,
    long ResizeCount,
    long RingBufferAllocations,
    VulkanZeroCopyHandleSnapshot Handles)
{
    public long CpuToGpuBytesCopied { get; init; }
    public long ReadbackFramesPresented { get; init; }
    public long CompositionCopyFrames { get; init; }
}

internal sealed class SceneViewportTransfers
{
    internal long PresentedSharedFrames;
    internal long PresentedReadbacks;
    internal long UploadedBytes;

    internal void RecordDraw(Scene3DShaderFrame frame)
    {
        if (frame.OpenGlPresentPacket != null)
            Interlocked.Increment(ref PresentedSharedFrames);
        else
        {
            Interlocked.Increment(ref PresentedReadbacks);
            Interlocked.Add(ref UploadedBytes, (long)frame.Width * frame.Height * 4);
        }
    }
}

/// <summary>
/// Single-threaded GPU worker for Scene 3D shader rendering that preserves
/// <see cref="IShaderPreviewDevice"/> thread affinity while separating work into:
/// (1) a budgeted asset-upload lane (draining up to ~10ms per burst between frames) and
/// (2) a latest-wins coalesced render slot where newer frames supersede pending older ones.
/// </summary>
internal sealed partial class Scene3DShaderViewWorker : IDisposable
{
    internal const double DefaultUploadBudgetMs = 10.0;
    internal const double InteractiveUploadBudgetMs = 1.0;
    internal const double InteractiveUploadYieldWindowMs = 100.0;

    private readonly object _sync = new();
    private readonly Queue<UploadWorkItem> _presentLifecycleQueue = new();
    private readonly Queue<UploadWorkItem> _interactiveQueue = new();
    private readonly Queue<UploadWorkItem> _uploadQueue = new();
    private readonly Queue<UploadWorkItem> _backgroundCompileQueue = new();
    private readonly Func<ShaderPreviewRenderer.SceneRenderer> _rendererFactory;
    private readonly double _uploadBudgetMs;
    private readonly Thread _thread;
    private readonly GraphicsRoute _graphicsRoute = GraphicsRouting.Current;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _exitCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ShaderPreviewRenderer.SceneRenderer? _renderer;
    private GpuMemoryTelemetryHub? _telemetryHub;
    private IDisposable? _telemetryLease;
    private VulkanPreviewDevice? _vulkanDevice;
    private VulkanZeroCopyPresentRing? _vulkanPresentRing;
    private object? _vulkanTargetProfileBox;
    private object? _openGlTargetProfileBox;
    private int _activeBackendKindValue = -1;
    private readonly bool _vulkanZeroCopyRequested;
    private readonly SceneViewportTransfers _viewportTransfers = new();
    private volatile Scene3DShaderPresentationPath _activePresentationPath;
    private long _viewportReadbackBytes;
    private long _compositionCopyFrames;
    private RenderWorkItem? _pendingRender;
    private DistantEvictionRequest? _pendingEviction;
    private CancellationTokenSource? _activeRenderCts;
    private long _workEpoch;
    private long _lastInteractiveInputTimestamp;
    private int _cacheFlushPending;
    private int _memoryRecoveryInFlight;
    private volatile bool _lastRenderHasUnconvergedTemporalState;
    private volatile bool _disposed;

    public Scene3DShaderViewWorker()
        : this(static () => new ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid: null, enableSharedPresent: false, singleThreaded: true), DefaultUploadBudgetMs, telemetryHub: null)
    {
    }

    public Scene3DShaderViewWorker(long? preferredAdapterLuid, bool enableSharedPresent, GpuMemoryTelemetryHub? telemetryHub = null)
        : this(() => new ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true), DefaultUploadBudgetMs, telemetryHub)
    {
        Volatile.Write(ref _activeBackendKindValue, (int)ShaderPreviewBackendKind.Direct3D11);
        _activePresentationPath = enableSharedPresent
            ? Scene3DShaderPresentationPath.D3D11AngleZeroCopy
            : Scene3DShaderPresentationPath.CpuReadbackRingFallback;
    }

    internal OpenGlOffscreenContext.Viewport? OpenGlViewport { get; }

    internal Scene3DShaderViewWorker(OpenGlOffscreenContext.Viewport? viewport, GpuMemoryTelemetryHub? telemetryHub = null)
    {
        if (viewport is { IsActive: false }) throw new ObjectDisposedException(nameof(viewport));
        OpenGlViewport = viewport;
        _telemetryHub = telemetryHub;
        _uploadBudgetMs = DefaultUploadBudgetMs;
        Volatile.Write(ref _activeBackendKindValue, (int)ShaderPreviewBackendKind.OpenGL);
        // An ANGLE compositor cannot share its ES objects with a desktop GL context.
        // Use the scene readback ring for that transport. Both cases execute the same desktop program.
        _activePresentationPath = viewport == null
            ? Scene3DShaderPresentationPath.OpenGlReadback
            : Scene3DShaderPresentationPath.OpenGlSharedTexture;
        _rendererFactory = () =>
        {
            var glDevice = viewport == null ? new OpenGlPreviewDevice() : new OpenGlPreviewDevice(viewport);
            try
            {
                Volatile.Write(ref _openGlTargetProfileBox, glDevice.TargetProfile);
                return new ShaderPreviewRenderer.SceneRenderer(glDevice, enableSharedPresent: viewport != null);
            }
            catch
            {
                Volatile.Write(ref _openGlTargetProfileBox, null);
                try { glDevice.Dispose(); } catch { }
                throw;
            }
        };
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D shader view" };
        _thread.Start();
    }

    internal static Scene3DShaderViewWorker CreateForVulkan(
        VulkanContextOptions? options = null,
        bool enableZeroCopyPresent = true,
        double uploadBudgetMs = DefaultUploadBudgetMs,
        GpuMemoryTelemetryHub? telemetryHub = null)
    {
        var effectiveOptions = options ?? new VulkanContextOptions(ForceSoftware: null);
        return new Scene3DShaderViewWorker(effectiveOptions, enableZeroCopyPresent, uploadBudgetMs, telemetryHub);
    }

    internal static Scene3DShaderViewWorker CreateForVulkanViewport(VulkanContextOptions options) =>
        new(options, false, DefaultUploadBudgetMs, viewportReadback: true);

    private Scene3DShaderViewWorker(
        VulkanContextOptions vulkanOptions,
        bool enableZeroCopyPresent,
        double uploadBudgetMs,
        GpuMemoryTelemetryHub? telemetryHub = null,
        bool viewportReadback = false)
    {
        if (!double.IsFinite(uploadBudgetMs) || uploadBudgetMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadBudgetMs), uploadBudgetMs, "Upload budget must be non-negative.");
        }

        _telemetryHub = telemetryHub;
        _vulkanZeroCopyRequested = enableZeroCopyPresent;
        _vulkanViewportReadback = viewportReadback;
        if (viewportReadback) _activePresentationPath = Scene3DShaderPresentationPath.VulkanReadback;
        _rendererFactory = () =>
        {
            var vkDevice = new VulkanPreviewDevice(vulkanOptions);
            if (enableZeroCopyPresent && !vkDevice.Capabilities.SupportsZeroCopyPresentation)
            {
                string? reason = vkDevice.ZeroCopyCapabilities.UnavailableReason;
                vkDevice.Dispose();
                throw new PlatformNotSupportedException(reason ?? "Vulkan cannot export the viewport texture.");
            }
            Volatile.Write(ref _vulkanDevice, vkDevice);
            Volatile.Write(ref _vulkanTargetProfileBox, vkDevice.ShaderTargetProfile);
            Volatile.Write(ref _activeBackendKindValue, (int)ShaderPreviewBackendKind.Vulkan);
            VulkanZeroCopyPresentRing? ring = null;
            try
            {
                if (viewportReadback)
                {
                    return new ShaderPreviewRenderer.SceneRenderer(vkDevice, enableSharedPresent: false);
                }
                ring = new VulkanZeroCopyPresentRing(vkDevice);
                Volatile.Write(ref _vulkanPresentRing, ring);
                _activePresentationPath = enableZeroCopyPresent
                    ? Scene3DShaderPresentationPath.VulkanZeroCopy
                    : Scene3DShaderPresentationPath.CpuReadbackRingFallback;
                return new ShaderPreviewRenderer.SceneRenderer(vkDevice, enableSharedPresent: enableZeroCopyPresent);
            }
            catch
            {
                Volatile.Write(ref _vulkanPresentRing, null);
                Volatile.Write(ref _vulkanTargetProfileBox, null);
                Volatile.Write(ref _vulkanDevice, null);
                if (ring != null)
                {
                    try
                    {
                        using (vkDevice.EnterContextScope())
                        {
                            ring.Dispose();
                        }
                    }
                    catch
                    {
                    }
                }
                try { vkDevice.Dispose(); } catch { }
                throw;
            }
        };
        _uploadBudgetMs = uploadBudgetMs;
        Volatile.Write(ref _activeBackendKindValue, (int)ShaderPreviewBackendKind.Vulkan);
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D Vulkan shader view" };
        _thread.Start();
    }

    internal Scene3DShaderViewWorker(
        Func<ShaderPreviewRenderer.SceneRenderer> rendererFactory,
        double uploadBudgetMs = DefaultUploadBudgetMs,
        GpuMemoryTelemetryHub? telemetryHub = null)
    {
        ArgumentNullException.ThrowIfNull(rendererFactory);
        if (!double.IsFinite(uploadBudgetMs) || uploadBudgetMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadBudgetMs), uploadBudgetMs, "Upload budget must be non-negative.");
        }

        _telemetryHub = telemetryHub;
        _rendererFactory = rendererFactory;
        _uploadBudgetMs = uploadBudgetMs;
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D shader view" };
        _thread.Start();
    }

    internal void AttachMemoryTelemetryHub(GpuMemoryTelemetryHub? telemetryHub)
    {
        ShaderPreviewRenderer.SceneRenderer? renderer;
        lock (_sync)
        {
            if (_disposed)
            {
                Volatile.Write(ref _telemetryHub, null);
                Interlocked.Exchange(ref _telemetryLease, null)?.Dispose();
                return;
            }

            Volatile.Write(ref _telemetryHub, telemetryHub);
            renderer = Volatile.Read(ref _renderer);
        }

        if (renderer == null)
        {
            Interlocked.Exchange(ref _telemetryLease, null)?.Dispose();
            return;
        }

        var nextLease = telemetryHub != null
            ? renderer.RegisterWithTelemetryHub(telemetryHub, BuildTelemetryDeviceId(renderer))
            : null;
        var previous = Interlocked.Exchange(ref _telemetryLease, nextLease);
        previous?.Dispose();

        bool disposedNow;
        lock (_sync)
        {
            disposedNow = _disposed;
        }
        if (disposedNow && nextLease != null)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _telemetryLease, null, nextLease), nextLease))
            {
                nextLease.Dispose();
            }
        }
    }

    internal IMemoryRecoveryParticipant CreateMemoryRecoveryParticipant() =>
        new WorkerMemoryRecoveryParticipant(this);

    private string BuildTelemetryDeviceId(ShaderPreviewRenderer.SceneRenderer renderer) =>
        $"Scene3DWorker:{renderer.BackendKind}:{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this):x}";

    public int PendingUploadCount
    {
        get
        {
            lock (_sync)
            {
                return _uploadQueue.Count;
            }
        }
    }

    public bool HasPendingRender
    {
        get
        {
            lock (_sync)
            {
                return _pendingRender != null;
            }
        }
    }

    public bool IsRenderBusy
    {
        get
        {
            lock (_sync)
            {
                return _pendingRender != null || _activeRenderCts != null || TransferRingFull;
            }
        }
    }

    internal void NotifyInteractiveMotion()
    {
        Volatile.Write(ref _lastInteractiveInputTimestamp, Stopwatch.GetTimestamp());
    }

    internal bool IsInteractiveMotionActive =>
        IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp));

    private static bool IsWithinInteractiveWindow(long lastTimestamp) =>
        lastTimestamp > 0 && ElapsedMilliseconds(lastTimestamp) < InteractiveUploadYieldWindowMs;

    internal bool LastRenderHasUnconvergedTemporalState => _lastRenderHasUnconvergedTemporalState;

    internal Task Completion => _exitCompletion.Task;

    internal Scene3DShaderPresentationPath ActivePresentationPath => _activePresentationPath;

    internal ShaderPreviewBackendKind? ActiveBackendKind
    {
        get
        {
            int raw = Volatile.Read(ref _activeBackendKindValue);
            return raw >= 0 ? (ShaderPreviewBackendKind)raw : null;
        }
    }

    internal VulkanShaderTargetProfile? VulkanTargetProfile =>
        Volatile.Read(ref _vulkanTargetProfileBox) is VulkanShaderTargetProfile profile ? profile : null;

    internal Services.Dxbc.GlslTargetProfile? OpenGlTargetProfile =>
        Volatile.Read(ref _openGlTargetProfileBox) is Services.Dxbc.GlslTargetProfile profile ? profile : null;

    internal OpenGlContextCapabilities? OpenGlCapabilities => Volatile.Read(ref _renderer)?.OpenGlCapabilities;
    internal string? Direct3D12Diagnostics => Volatile.Read(ref _renderer)?.Direct3D12Diagnostics;
    internal Guid? CompositionGeneration => Volatile.Read(ref _renderer)?.FrameReadback.CompositionGeneration;
    internal D3D12BridgeSlotTelemetry[] CaptureD3D12BridgeSlotTelemetry() =>
        Volatile.Read(ref _renderer)?.FrameReadback.CaptureBridgeSlotTelemetry() ?? Array.Empty<D3D12BridgeSlotTelemetry>();
    internal D3D12CpuWaitSummary? CaptureD3D12WaitDiagnostics() =>
        Volatile.Read(ref _renderer)?.FrameReadback.CaptureD3D12WaitDiagnostics();
    internal (long StartTimestamp, long EndTimestamp, ulong Submission) CaptureLastComposeDiagnostics()
    {
        var readback = Volatile.Read(ref _renderer)?.FrameReadback;
        return readback == null
            ? default
            : (readback.LastComposeStartTimestamp, readback.LastComposeEndTimestamp, readback.LastGpuSubmission);
    }

    internal long? DeviceAdapterLuid
    {
        get
        {
            var renderer = Volatile.Read(ref _renderer);
            return renderer?.DeviceAdapterLuid is { } luid and not 0 ? luid : null;
        }
    }

    internal int VulkanPendingPresentFrameCount =>
        Volatile.Read(ref _vulkanPresentRing)?.PendingFrameCount ?? 0;

    internal VulkanZeroCopyCapabilities? VulkanZeroCopyCapabilities =>
        Volatile.Read(ref _vulkanDevice)?.ZeroCopyCapabilities;

    internal Scene3DShaderWorkerPresentationStats CapturePresentationStats()
    {
        var ring = Volatile.Read(ref _vulkanPresentRing);
        if (ring != null)
        {
            var telemetry = ring.CaptureTelemetry();
            var path = telemetry.IsZeroCopyActive
                ? Scene3DShaderPresentationPath.VulkanZeroCopy
                : Scene3DShaderPresentationPath.CpuReadbackRingFallback;
            return new Scene3DShaderWorkerPresentationStats(
                Path: path,
                HandleType: telemetry.HandleType,
                UsesExternalSemaphores: telemetry.UsesExternalSemaphores,
                FallbackReason: telemetry.FallbackReason,
                ZeroCopyFrames: telemetry.ZeroCopyFramesPresented,
                FallbackFrames: telemetry.FallbackReadbackFramesPresented,
                GpuToCpuBytesCopied: telemetry.TotalGpuToCpuBytesCopied,
                ResizeCount: telemetry.ResizeReallocations,
                RingBufferAllocations: telemetry.RingBufferAllocations,
                Handles: telemetry.Handles);
        }

        return new Scene3DShaderWorkerPresentationStats(
            Path: _activePresentationPath,
            HandleType: _activePresentationPath is Scene3DShaderPresentationPath.D3D11AngleZeroCopy
                or Scene3DShaderPresentationPath.D3D11CompositionSharedHandle
                or Scene3DShaderPresentationPath.D3D12CompositionCopy
                ? PreviewZeroCopyHandleType.D3D11SharedHandle : PreviewZeroCopyHandleType.None,
            UsesExternalSemaphores: false,
            FallbackReason: null,
            ZeroCopyFrames: Interlocked.Read(ref _viewportTransfers.PresentedSharedFrames),
            FallbackFrames: 0L,
            GpuToCpuBytesCopied: Interlocked.Read(ref _viewportReadbackBytes),
            ResizeCount: 0L,
            RingBufferAllocations: 0L,
            Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot())
        {
            CpuToGpuBytesCopied = Interlocked.Read(ref _viewportTransfers.UploadedBytes),
            ReadbackFramesPresented = Interlocked.Read(ref _viewportTransfers.PresentedReadbacks),
            CompositionCopyFrames = Interlocked.Read(ref _compositionCopyFrames)
        };
    }

    internal void ConfirmD3D11SurfaceUpdate()
    {
        if (ActiveBackendKind == ShaderPreviewBackendKind.Direct3D12)
        {
            _activePresentationPath = Scene3DShaderPresentationPath.D3D12CompositionCopy;
            Interlocked.Increment(ref _compositionCopyFrames);
            return;
        }
        _activePresentationPath = Scene3DShaderPresentationPath.D3D11CompositionSharedHandle;
        Interlocked.Increment(ref _viewportTransfers.PresentedSharedFrames);
    }

    internal void RecordViewportReadback(Scene3DShaderFrame frame)
    {
        if (frame.SharedPresentHandle != 0 || frame.VulkanPresentPacket is { IsZeroCopy: true }) return;
        if (frame.OpenGlPresentPacket != null)
        {
            _activePresentationPath = Scene3DShaderPresentationPath.OpenGlSharedTexture;
            frame.TrackViewportTransfer(_viewportTransfers);
            return;
        }
        if (frame.RgbaPixels is not { Length: > 0 }) return;
        _activePresentationPath = ActiveBackendKind switch
        {
            ShaderPreviewBackendKind.Direct3D11 => Scene3DShaderPresentationPath.Direct3D11Readback,
            ShaderPreviewBackendKind.Direct3D12 => Scene3DShaderPresentationPath.D3D12Readback,
            ShaderPreviewBackendKind.Vulkan => Scene3DShaderPresentationPath.VulkanReadback,
            ShaderPreviewBackendKind.OpenGL => Scene3DShaderPresentationPath.OpenGlReadback,
            _ => _activePresentationPath
        };
        frame.TrackViewportTransfer(_viewportTransfers);
        Interlocked.Add(ref _viewportReadbackBytes, frame.RgbaPixels.LongLength);
    }

    internal Task<VulkanZeroCopyFramePacket> ScheduleVulkanPresentRenderAsync(
        int width,
        int height,
        Action<VulkanPreviewDevice, GpuTextureHandle, int, int, CancellationToken> renderIntoSlot,
        bool forceFallbackReadback = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(renderIntoSlot);
        return ScheduleRender((renderer, token) =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice)
                ?? throw new InvalidOperationException("Worker was not created with a Vulkan device.");
            var ring = Volatile.Read(ref _vulkanPresentRing)
                ?? throw new InvalidOperationException("Vulkan zero-copy present ring is not initialized.");

            bool readback = forceFallbackReadback || !_vulkanZeroCopyRequested;
            using (vkDevice.EnterContextScope())
            {
                ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: readback);
                _activePresentationPath = ring.IsZeroCopyActive
                    ? Scene3DShaderPresentationPath.VulkanZeroCopy
                    : Scene3DShaderPresentationPath.CpuReadbackRingFallback;

                GpuTextureHandle targetSlot = ring.AcquireNextWriteSlot(out int slotIndex);
                renderIntoSlot(vkDevice, targetSlot, width, height, token);
                return ring.EndFrameAndBuildPacket(slotIndex);
            }
        }, cancellationToken);
    }

    internal Task<Scene3DShaderRenderOutcome> ScheduleVulkanSceneRenderAsync(
        int width,
        int height,
        Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, Scene3DShaderRenderOutcome> render,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(render);
        return ScheduleRender((renderer, token) =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice)
                ?? throw new InvalidOperationException("Worker was not created with a Vulkan device.");
            var ring = Volatile.Read(ref _vulkanPresentRing)
                ?? throw new InvalidOperationException("Vulkan zero-copy present ring is not initialized.");

            using (vkDevice.EnterContextScope())
            {
                if (!_vulkanZeroCopyRequested)
                {
                    throw new PlatformNotSupportedException(
                        vkDevice.ZeroCopyCapabilities.UnavailableReason
                        ?? "Vulkan zero-copy presentation is unavailable for the explicitly selected backend.");
                }

                ring.EnsureSize(width, height, PreviewTextureFormat.Rgba8Unorm, forceFallbackReadback: false);
                var target = ring.AcquireNextWriteSlot(out int slotIndex);
                renderer.SetExternalPresentTarget(target);
                try
                {
                    var outcome = render(renderer, token);
                    bool unconverged = outcome.HasUnconvergedTemporalState || renderer.HasUnconvergedTemporalState;
                    _lastRenderHasUnconvergedTemporalState = unconverged;
                    if (outcome.Skipped || outcome.Frame is not { } frame)
                    {
                        return outcome.HasUnconvergedTemporalState == unconverged
                            ? outcome
                            : outcome with { HasUnconvergedTemporalState = unconverged };
                    }
                    // Never acquire/submit a Vulkan present-ring packet if this render was canceled
                    // while drawing (e.g. scene switch); otherwise no consumer would ever signal or discard it.
                    token.ThrowIfCancellationRequested();
                    var packet = ring.EndFrameAndBuildPacket(slotIndex);
                    _activePresentationPath = Scene3DShaderPresentationPath.VulkanZeroCopy;
                    return outcome with
                    {
                        Frame = frame with { VulkanPresentPacket = packet },
                        HasUnconvergedTemporalState = unconverged
                    };
                }
                finally
                {
                    renderer.ClearExternalPresentTarget();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Exports OS handles ONCE for a Vulkan present ring slot on the worker thread so the OpenGL
    /// presentation thread can import the GPU texture &amp; semaphores without per-frame allocations.
    /// </summary>
    internal Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)> TryExportVulkanPresentSlotAsync(
        VulkanZeroCopyFramePacket packet,
        CancellationToken cancellationToken = default) =>
        SchedulePresentLifecycleAsync(() =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice);
            var ring = Volatile.Read(ref _vulkanPresentRing);
            if (vkDevice == null || ring == null)
            {
                return (false, default(PreviewZeroCopyExportInfo));
            }
            using (vkDevice.EnterContextScope())
            {
                bool ok = ring.TryExportSlot(packet, out var info);
                return (ok, info);
            }
        }, cancellationToken);

    internal Task SetVulkanConsumerExternalSemaphoreSupportAsync(
        bool supported,
        CancellationToken cancellationToken = default) =>
        SchedulePresentLifecycleAsync(() =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice);
            var ring = Volatile.Read(ref _vulkanPresentRing);
            if (vkDevice != null && ring != null)
            {
                using (vkDevice.EnterContextScope())
                {
                    ring.SetConsumerExternalSemaphoreSupport(supported);
                }
            }
            return true;
        }, cancellationToken);

    internal Task<bool> FlushVulkanPresentSlotForFenceConsumerAsync(
        VulkanZeroCopyFramePacket packet,
        CancellationToken cancellationToken = default) =>
        SchedulePresentLifecycleAsync(() =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice);
            var ring = Volatile.Read(ref _vulkanPresentRing);
            if (vkDevice != null && ring != null)
            {
                using (vkDevice.EnterContextScope())
                {
                    return ring.FlushSlotForNonSemaphoreConsumer(packet);
                }
            }
            return false;
        }, cancellationToken);

    internal Task<bool> NotifyVulkanPresentConsumerCompletedAsync(
        VulkanZeroCopyFramePacket packet,
        bool consumerSignaledExternalSemaphore,
        CancellationToken cancellationToken = default) =>
        SchedulePresentLifecycleAsync(() =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice);
            var ring = Volatile.Read(ref _vulkanPresentRing);
            if (vkDevice != null && ring != null)
            {
                using (vkDevice.EnterContextScope())
                {
                    return ring.NotifyConsumerCompleted(packet, consumerSignaledExternalSemaphore);
                }
            }
            return false;
        }, cancellationToken);

    internal Task<bool> DiscardVulkanPresentFrameAsync(
        VulkanZeroCopyFramePacket packet,
        CancellationToken cancellationToken = default) =>
        SchedulePresentLifecycleAsync(() =>
        {
            var vkDevice = Volatile.Read(ref _vulkanDevice);
            var ring = Volatile.Read(ref _vulkanPresentRing);
            if (vkDevice == null || ring == null) return false;
            using (vkDevice.EnterContextScope())
            {
                return ring.DiscardFrame(packet);
            }
        }, cancellationToken);

    /// <summary>
    /// Schedules non-cancelable GPU present-ring lifecycle maintenance (slot export, consumer
    /// completion, frame discard, semaphore sync negotiation) at highest priority so
    /// <see cref="ClearPendingWork"/> during scene transitions can never drop pending slot releases
    /// or corrupt binary semaphore state on a recycled worker.
    /// </summary>
    private Task<T> SchedulePresentLifecycleAsync<T>(
        Func<T> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromCanceled<T>(cancellationToken.CanBeCanceled ? cancellationToken : new CancellationToken(canceled: true));
            }

            var item = new PresentLifecycleWorkItem<T>(work, cancellationToken);
            _presentLifecycleQueue.Enqueue(item);
            Monitor.Pulse(_sync);
            return item.Task;
        }
    }

    public ShaderPreviewTexture? TryGetUploadedTextureStub(
        string assetCacheKey,
        bool srgb,
        ShaderPreviewTextureDimension? dimension)
    {
        if (_disposed || string.IsNullOrEmpty(assetCacheKey))
        {
            return null;
        }

        var renderer = Volatile.Read(ref _renderer);
        if (renderer == null || _disposed)
        {
            return null;
        }

        return renderer.TryGetUploadedTextureStub(assetCacheKey, srgb, dimension);
    }

    public Task<T> InvokeAsync<T>(Func<ShaderPreviewRenderer.SceneRenderer, T> work) =>
        EnqueueUploadAsync(work, CancellationToken.None);

    public Task<T> InvokeAsync<T>(Func<ShaderPreviewRenderer.SceneRenderer, T> work, CancellationToken cancellationToken) =>
        EnqueueUploadAsync(work, cancellationToken);

    /// <summary>
    /// Schedules high-priority interactive work (such as GPU pixel picking on click) ahead of
    /// background streaming uploads and queued renders so UI interactions stay sub-millisecond.
    /// </summary>
    public Task<T> ScheduleInteractiveAsync<T>(
        Func<ShaderPreviewRenderer.SceneRenderer, T> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromCanceled<T>(cancellationToken.CanBeCanceled ? cancellationToken : new CancellationToken(canceled: true));
            }

            var item = new UploadWorkItem<T>(work, cancellationToken, _workEpoch);
            _interactiveQueue.Enqueue(item);
            Monitor.Pulse(_sync);
            return item.Task;
        }
    }

    public Task<T> EnqueueUploadAsync<T>(
        Func<ShaderPreviewRenderer.SceneRenderer, T> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromCanceled<T>(cancellationToken.CanBeCanceled ? cancellationToken : new CancellationToken(canceled: true));
            }

            var item = new UploadWorkItem<T>(work, cancellationToken, _workEpoch);
            _uploadQueue.Enqueue(item);
            Monitor.Pulse(_sync);
            return item.Task;
        }
    }

    public Task EnqueueUploadAsync(
        Action<ShaderPreviewRenderer.SceneRenderer> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueUploadAsync(renderer =>
        {
            work(renderer);
            return true;
        }, cancellationToken);
    }

    internal void EnqueueBackgroundCompile(
        Action<ShaderPreviewRenderer.SceneRenderer> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _backgroundCompileQueue.Enqueue(new BackgroundCompileWorkItem(work, cancellationToken, _workEpoch));
            Monitor.Pulse(_sync);
        }
    }

    internal void EnqueuePreemptibleBackgroundCompile(
        Func<ShaderPreviewRenderer.SceneRenderer, int, Func<bool>, int> stepRunner,
        CancellationToken cancellationToken = default,
        int startStep = 0)
    {
        ArgumentNullException.ThrowIfNull(stepRunner);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            long epoch = _workEpoch;
            _backgroundCompileQueue.Enqueue(new BackgroundCompileWorkItem(
                renderer =>
                {
                    int nextStep = stepRunner(renderer, startStep, () => ShouldYieldBackgroundCompile(epoch, cancellationToken));
                    if (nextStep >= 0 && !cancellationToken.IsCancellationRequested)
                    {
                        lock (_sync)
                        {
                            if (!_disposed && epoch == _workEpoch)
                            {
                                _backgroundCompileQueue.Enqueue(new BackgroundCompileWorkItem(
                                    r => RequeuePreemptible(r, stepRunner, nextStep, epoch, cancellationToken),
                                    cancellationToken,
                                    epoch));
                                Monitor.Pulse(_sync);
                            }
                        }
                    }
                },
                cancellationToken,
                epoch));
            Monitor.Pulse(_sync);
        }
    }

    private void RequeuePreemptible(
        ShaderPreviewRenderer.SceneRenderer renderer,
        Func<ShaderPreviewRenderer.SceneRenderer, int, Func<bool>, int> stepRunner,
        int startStep,
        long epoch,
        CancellationToken cancellationToken)
    {
        int nextStep = stepRunner(renderer, startStep, () => ShouldYieldBackgroundCompile(epoch, cancellationToken));
        if (nextStep >= 0 && !cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                if (!_disposed && epoch == _workEpoch)
                {
                    _backgroundCompileQueue.Enqueue(new BackgroundCompileWorkItem(
                        r => RequeuePreemptible(r, stepRunner, nextStep, epoch, cancellationToken),
                        cancellationToken,
                        epoch));
                    Monitor.Pulse(_sync);
                }
            }
        }
    }

    private bool ShouldYieldBackgroundCompile(long epoch, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp)))
        {
            return true;
        }

        lock (_sync)
        {
            return _disposed
                || epoch != _workEpoch
                || _presentLifecycleQueue.Count > 0
                || _interactiveQueue.Count > 0
                || _pendingRender != null
                || _pendingEviction != null
                || _uploadQueue.Count > 0;
        }
    }

    internal void RequestDeferredCacheFlush()
    {
        Interlocked.Exchange(ref _cacheFlushPending, 1);
        lock (_sync)
        {
            if (!_disposed)
            {
                Monitor.Pulse(_sync);
            }
        }
    }

    public Task<T> ScheduleRender<T>(
        Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, T> work,
        CancellationToken cancellationToken = default) => ScheduleRenderCore(work, cancellationToken, null);

    private Task<T> ScheduleRenderCore<T>(Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, T> work,
        CancellationToken cancellationToken, ViewportTransferId? viewport)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        RenderWorkItem? superseded;
        RenderWorkItem<T> next;
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromCanceled<T>(cancellationToken.CanBeCanceled ? cancellationToken : new CancellationToken(canceled: true));
            }

            superseded = _pendingRender;
            next = new RenderWorkItem<T>(work, cancellationToken, _workEpoch)
            {
                Viewport = viewport,
                ViewportEpoch = RegisterViewport(viewport)
            };
            _pendingRender = next;
            Monitor.Pulse(_sync);
        }

        superseded?.Cancel();
        return next.Task;
    }

    internal void ScheduleDistantResourceEviction(
        IReadOnlySet<int> keepMeshKeys,
        IReadOnlySet<int> keepTextureKeys,
        long targetBytesToFree = 0,
        Action<int[]>? onMeshesEvicted = null,
        Action<int[]>? onMaterialsEvicted = null)
    {
        ArgumentNullException.ThrowIfNull(keepMeshKeys);
        ArgumentNullException.ThrowIfNull(keepTextureKeys);

        var meshSnapshot = new HashSet<int>(keepMeshKeys);
        var textureSnapshot = new HashSet<int>(keepTextureKeys);
        long clampedTarget = targetBytesToFree > 0L ? targetBytesToFree : 0L;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var effectiveMeshCallback = onMeshesEvicted ?? _pendingEviction?.OnMeshesEvicted;
            var effectiveMaterialCallback = onMaterialsEvicted ?? _pendingEviction?.OnMaterialsEvicted;
            _pendingEviction = new DistantEvictionRequest(
                meshSnapshot,
                textureSnapshot,
                clampedTarget,
                _workEpoch,
                effectiveMeshCallback,
                effectiveMaterialCallback);
            Monitor.Pulse(_sync);
        }
    }

    /// <summary>
    /// Cancels pending uploads/renders for the outgoing scene and schedules an in-place GPU scene
    /// reset on the worker thread, keeping the graphics device, pipeline cache, builtin pipelines,
    /// viewport targets, and present ring alive for instant scene-to-scene switching.
    /// </summary>
    private int _pendingCameraCut;

    public void NotifyCameraCut() => Interlocked.Exchange(ref _pendingCameraCut, 1);

    internal Task ResetSceneAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        ClearPendingWork();
        return ScheduleInteractiveAsync(static renderer =>
        {
            renderer.ResetScene();
            return true;
        }, cancellationToken);
    }

    public void ClearPendingWork()
    {
        List<UploadWorkItem>? canceledUploads = null;
        RenderWorkItem? canceledRender;

        lock (_sync)
        {
            _workEpoch++;

            if (_interactiveQueue.Count > 0 || _uploadQueue.Count > 0 || _backgroundCompileQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_interactiveQueue.Count + _uploadQueue.Count + _backgroundCompileQueue.Count);
                while (_interactiveQueue.Count > 0)
                {
                    canceledUploads.Add(_interactiveQueue.Dequeue());
                }
                while (_uploadQueue.Count > 0)
                {
                    canceledUploads.Add(_uploadQueue.Dequeue());
                }
                while (_backgroundCompileQueue.Count > 0)
                {
                    canceledUploads.Add(_backgroundCompileQueue.Dequeue());
                }
            }

            canceledRender = _pendingRender;
            _pendingRender = null;
            _pendingEviction = null;

            CancelActiveRenderLocked();
        }

        CancelItems(canceledUploads, canceledRender);
    }

    public void Dispose()
    {
        List<UploadWorkItem>? canceledUploads = null;
        RenderWorkItem? canceledRender;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_exitCompletion.Task.IsCompleted) _shutdown.Cancel();
            _workEpoch++;

            // The compositor may have consumed a binary semaphore already. Its acknowledgement
            // must reach the ring before the worker releases pending slots.
            if (_interactiveQueue.Count > 0 || _uploadQueue.Count > 0 || _backgroundCompileQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_interactiveQueue.Count + _uploadQueue.Count + _backgroundCompileQueue.Count);
                while (_interactiveQueue.Count > 0)
                {
                    canceledUploads.Add(_interactiveQueue.Dequeue());
                }
                while (_uploadQueue.Count > 0)
                {
                    canceledUploads.Add(_uploadQueue.Dequeue());
                }
                while (_backgroundCompileQueue.Count > 0)
                {
                    canceledUploads.Add(_backgroundCompileQueue.Dequeue());
                }
            }

            canceledRender = _pendingRender;
            _pendingRender = null;
            _pendingEviction = null;

            CancelActiveRenderLocked();
            Monitor.PulseAll(_sync);
        }

        CancelItems(canceledUploads, canceledRender);

        if (Thread.CurrentThread != _thread && _thread.IsAlive)
        {
            _thread.Join();
        }
    }

    private void Run()
    {
        using var graphicsScope = GraphicsRouting.Push(_graphicsRoute);
        try
        {
            while (true)
            {
                PumpTransfers();
                bool retirementPending = PollOpenGlRetirements();
                RenderWorkItem? renderItem = null;
                UploadWorkItem? interactiveItem = null;
                DistantEvictionRequest? evictionItem = null;
                UploadWorkItem? uploadItem = null;
                UploadWorkItem? backgroundCompileItem = null;
                bool flushCachesNow = false;

                lock (_sync)
                {
                    while (!_disposed
                        && _presentLifecycleQueue.Count == 0
                        && _interactiveQueue.Count == 0
                        && (_pendingRender == null || TransferRingFull)
                        && _pendingEviction == null
                        && _uploadQueue.Count == 0
                        && _backgroundCompileQueue.Count == 0
                        && Volatile.Read(ref _cacheFlushPending) == 0)
                    {
                        if (_pendingCopies != 0 || retirementPending)
                        {
                            // GPU fences cannot pulse this monitor. Wait for work or the
                            // smallest monitor timer tick, then poll without a redraw.
                            Monitor.Wait(_sync, 1);
                            break;
                        }
                        Monitor.Wait(_sync);
                    }

                    if (_disposed && _presentLifecycleQueue.Count == 0)
                    {
                        break;
                    }

                    if (_presentLifecycleQueue.Count > 0)
                    {
                        interactiveItem = _presentLifecycleQueue.Dequeue();
                    }
                    else if (_interactiveQueue.Count > 0)
                    {
                        interactiveItem = _interactiveQueue.Dequeue();
                    }
                    else if (_pendingRender != null && !TransferRingFull)
                    {
                        renderItem = _pendingRender;
                        _pendingRender = null;
                    }
                    else if (_pendingEviction != null)
                    {
                        evictionItem = _pendingEviction;
                        _pendingEviction = null;
                    }
                    else if (_uploadQueue.Count > 0)
                    {
                        uploadItem = _uploadQueue.Dequeue();
                    }
                    else if (_backgroundCompileQueue.Count > 0
                        && !IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp)))
                    {
                        backgroundCompileItem = _backgroundCompileQueue.Dequeue();
                    }
                    else if (Interlocked.Exchange(ref _cacheFlushPending, 0) != 0)
                    {
                        flushCachesNow = true;
                    }
                    else if (_backgroundCompileQueue.Count > 0)
                    {
                        Monitor.Wait(_sync, 20);
                    }
                }

                if (interactiveItem != null)
                {
                    ExecuteUpload(interactiveItem);
                }
                else if (renderItem != null)
                {
                    ExecuteRender(renderItem);

                    // Continuous redraw must not starve uploads (including exact captures).
                    // Presentation and interactive work still preempt the next upload.
                    DrainUploadBurst(firstItem: null);
                }
                else if (evictionItem != null)
                {
                    ExecuteDistantEviction(evictionItem);
                }
                else if (uploadItem != null)
                {
                    DrainUploadBurst(firstItem: uploadItem);
                }
                else if (backgroundCompileItem != null)
                {
                    ExecuteUpload(backgroundCompileItem);
                    bool drainedEmpty;
                    lock (_sync)
                    {
                        drainedEmpty = _backgroundCompileQueue.Count == 0;
                    }
                    if (drainedEmpty)
                    {
                        Interlocked.Exchange(ref _cacheFlushPending, 1);
                    }
                }
                else if (flushCachesNow)
                {
                    SaveVulkanPipelineCacheIfDirty(Volatile.Read(ref _vulkanDevice));
                    _ = ShaderArtifactShareHub.Default.FlushDiskCacheAsync();
                }
            }
        }
        finally
        {
            CancelTransfers();
            var vulkanRing = Interlocked.Exchange(ref _vulkanPresentRing, null);
            var vulkanDevice = Volatile.Read(ref _vulkanDevice);
            SaveVulkanPipelineCacheIfDirty(vulkanDevice);
            try
            {
                ShaderArtifactShareHub.Default.FlushDiskCache();
            }
            catch
            {
            }
            try
            {
                if (vulkanRing != null)
                {
                    if (vulkanDevice != null)
                    {
                        using (vulkanDevice.EnterContextScope())
                        {
                            vulkanRing.Dispose();
                        }
                    }
                    else
                    {
                        vulkanRing.Dispose();
                    }
                }
            }
            catch
            {
            }

            Volatile.Write(ref _vulkanDevice, null);
            var telemetryLease = Interlocked.Exchange(ref _telemetryLease, null);
            try
            {
                telemetryLease?.Dispose();
            }
            catch
            {
            }
            var renderer = Interlocked.Exchange(ref _renderer, null);
            try
            {
                renderer?.Dispose();
            }
            catch
            {
            }
            finally
            {
                CancelRemainingItemsOnExit();
                lock (_sync)
                {
                    _shutdown.Dispose();
                    _exitCompletion.TrySetResult();
                }
            }
        }
    }

    private void DrainUploadBurst(UploadWorkItem? firstItem)
    {
        long burstStart = Stopwatch.GetTimestamp();
        UploadWorkItem? current = firstItem;
        bool executedAny = false;

        while (true)
        {
            if (current == null)
            {
                lock (_sync)
                {
                    if (_disposed || _uploadQueue.Count == 0 || _presentLifecycleQueue.Count > 0 || _interactiveQueue.Count > 0 || _pendingEviction != null)
                    {
                        return;
                    }

                    if (executedAny && _pendingRender != null)
                    {
                        return;
                    }

                    double effectiveBudgetMs = IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp))
                        ? Math.Min(_uploadBudgetMs, InteractiveUploadBudgetMs)
                        : _uploadBudgetMs;
                    if (executedAny && ElapsedMilliseconds(burstStart) >= effectiveBudgetMs)
                    {
                        return;
                    }

                    current = _uploadQueue.Dequeue();
                }
            }

            ExecuteUpload(current);
            executedAny = true;
            current = null;
        }
    }

    private static void SaveVulkanPipelineCacheIfDirty(VulkanPreviewDevice? vulkanDevice)
    {
        if (vulkanDevice == null || !vulkanDevice.IsPipelineCacheDirty)
        {
            return;
        }

        try
        {
            using (vulkanDevice.EnterContextScope())
            {
                _ = vulkanDevice.TrySavePipelineCacheIfDirty();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Vulkan pipeline cache save failed: {ex.Message}");
        }
    }

    private void ExecuteDistantEviction(DistantEvictionRequest request)
    {
        lock (_sync)
        {
            if (_disposed || request.Epoch != _workEpoch)
            {
                return;
            }
        }

        var renderer = Volatile.Read(ref _renderer);
        if (renderer == null)
        {
            return;
        }

        List<int>? evictedMeshKeys = request.OnMeshesEvicted != null ? new List<int>() : null;
        List<int>? evictedMaterialKeys = request.OnMaterialsEvicted != null ? new List<int>() : null;
        try
        {
            var result = renderer.EvictDistantResources(
                request.KeepMeshKeys,
                request.KeepTextureKeys,
                request.TargetBytesToFree,
                evictedMeshKeys,
                evictedMaterialKeys);
            if (result.EvictedMeshes > 0 && evictedMeshKeys is { Count: > 0 } && request.OnMeshesEvicted != null)
            {
                request.OnMeshesEvicted(evictedMeshKeys.ToArray());
            }
            if (result.EvictedTextures > 0 && evictedMaterialKeys is { Count: > 0 } && request.OnMaterialsEvicted != null)
            {
                request.OnMaterialsEvicted(evictedMaterialKeys.ToArray());
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Scene3D distant resource eviction failed: {ex.Message}");
        }
    }

    private sealed class DistantEvictionRequest(
        IReadOnlySet<int> keepMeshKeys,
        IReadOnlySet<int> keepTextureKeys,
        long targetBytesToFree,
        long epoch,
        Action<int[]>? onMeshesEvicted,
        Action<int[]>? onMaterialsEvicted)
    {
        public IReadOnlySet<int> KeepMeshKeys { get; } = keepMeshKeys;
        public IReadOnlySet<int> KeepTextureKeys { get; } = keepTextureKeys;
        public long TargetBytesToFree { get; } = targetBytesToFree;
        public long Epoch { get; } = epoch;
        public Action<int[]>? OnMeshesEvicted { get; } = onMeshesEvicted;
        public Action<int[]>? OnMaterialsEvicted { get; } = onMaterialsEvicted;
    }

    private void ExecuteUpload(UploadWorkItem item)
    {
        bool canceled;
        lock (_sync)
        {
            canceled = (item.CancelableByClearPending && (_disposed || item.Epoch != _workEpoch))
                || item.CallerToken.IsCancellationRequested;
        }

        if (canceled)
        {
            item.Cancel();
            return;
        }

        try
        {
            using var linked = _graphicsRoute.RequestsSource && item.CallerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, item.CallerToken) : null;
            using var scope = _graphicsRoute.RequestsSource
                ? GraphicsRouting.Push(_graphicsRoute with { Token = linked?.Token ?? _shutdown.Token }) : null;
            if (item.RequiresRenderer)
            {
                var renderer = GetOrCreateRenderer();
                item.Execute(renderer);
            }
            else
            {
                item.Execute(Volatile.Read(ref _renderer));
            }
        }
        catch (OperationCanceledException)
        {
            item.Cancel();
        }
        catch (Exception ex)
        {
            item.Fail(ex);
        }
    }

    private void ExecuteRender(RenderWorkItem item)
    {
        CancellationTokenSource? renderCts;
        lock (_sync)
        {
            if (_disposed || item.Epoch != _workEpoch || item.CallerToken.IsCancellationRequested)
            {
                item.Cancel();
                return;
            }

            renderCts = item.CallerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(item.CallerToken)
                : new CancellationTokenSource();
            _activeRenderCts = renderCts;
        }

        bool canceled = false;
        bool deferred = false;
        Exception? failure = null;
        var perfHub = PerformanceMetricsHub.Default;
        using var perfOpScope = perfHub.IsDetailedCollectionEnabled
            ? perfHub.BeginOperationScope(PerformanceOperationKind.Preview)
            : null;
        try
        {
            using var request = _graphicsRoute.RequestsSource
                ? GraphicsRouting.Push(_graphicsRoute with { Token = renderCts.Token }) : null;
            var renderer = GetOrCreateRenderer();
            if (Interlocked.Exchange(ref _pendingCameraCut, 0) != 0)
            {
                renderer.NotifyCameraCut();
            }
            if (item.Viewport is { } id)
            {
                var readback = renderer.FrameReadback;
                _copies ??= new(readback.TransferCapacity);
                readback.BeginViewportTransfer(id);
                bool drawn = false;
                try
                {
                    item.Execute(renderer, renderCts.Token);
                    readback.AttachComposition(TransferFrame(item));
                    drawn = true;
                }
                finally
                {
                    if (readback.EndViewportTransfer() is { } pixels)
                    {
                        deferred = drawn && TransferFrame(item) is { } frame &&
                            ReferenceEquals(frame.RgbaPixels, pixels) && frame.Width == id.Width && frame.Height == id.Height;
                        _copies.Enqueue(new(item, id, pixels, Stopwatch.GetTimestamp(), !deferred));
                        Volatile.Write(ref _pendingCopies, _copies.Count);
                        if (drawn && !deferred)
                            throw new InvalidOperationException("Viewport readback lost its owning scene frame.");
                    }
                }
            }
            else
            {
                item.Execute(renderer, renderCts.Token);
            }
            _lastRenderHasUnconvergedTemporalState = renderer?.HasUnconvergedTemporalState ?? false;
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeRenderCts, renderCts))
                {
                    _activeRenderCts = null;
                }
            }

            renderCts.Dispose();
        }

        // Publish task completion only after _activeRenderCts is cleared so continuations
        // observe worker.IsRenderBusy == false and can immediately dispatch the latest coalesced frame.
        if (canceled)
        {
            item.Cancel();
        }
        else if (failure != null)
        {
            item.Fail(failure);
        }
        else if (!deferred)
        {
            item.PublishResult();
        }
    }

    private ShaderPreviewRenderer.SceneRenderer GetOrCreateRenderer()
    {
        var existing = Volatile.Read(ref _renderer);
        if (existing != null)
        {
            return existing;
        }

        var created = _rendererFactory();
        Volatile.Write(ref _renderer, created);
        if (created != null)
        {
            Volatile.Write(ref _activeBackendKindValue, (int)created.BackendKind);
            var hub = Volatile.Read(ref _telemetryHub);
            if (hub != null)
            {
                var nextLease = created.RegisterWithTelemetryHub(hub, BuildTelemetryDeviceId(created));
                var previous = Interlocked.Exchange(ref _telemetryLease, nextLease);
                previous?.Dispose();
            }
        }
        return created!;
    }

    private sealed class WorkerMemoryRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly WeakReference<Scene3DShaderViewWorker> _workerRef;

        public WorkerMemoryRecoveryParticipant(Scene3DShaderViewWorker worker)
        {
            _workerRef = new WeakReference<Scene3DShaderViewWorker>(worker);
        }

        public string Name => "Scene3DShaderViewWorker";
        public MemoryBudgetCategory Category => MemoryBudgetCategory.GraphicsResources;
        public ResourcePriority Priority => ResourcePriority.ForegroundPreview;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.RemoveUnreferencedGraphicsResources
            | MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.UnloadInactivePreviews;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.CancellationToken.IsCancellationRequested
                || !_workerRef.TryGetTarget(out var worker)
                || worker._disposed)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            var trimLevel = context.PressureLevel switch
            {
                MemoryPressureLevel.Normal => (GpuMemoryTrimLevel?)null,
                MemoryPressureLevel.Moderate => GpuMemoryTrimLevel.Idle,
                MemoryPressureLevel.Elevated => GpuMemoryTrimLevel.Moderate,
                MemoryPressureLevel.Critical => GpuMemoryTrimLevel.Aggressive,
                MemoryPressureLevel.Recovery => GpuMemoryTrimLevel.Idle,
                _ => GpuMemoryTrimLevel.Idle
            };

            if (!trimLevel.HasValue)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            var existingRenderer = Volatile.Read(ref worker._renderer);
            if (existingRenderer == null)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            long targetBytes = context.TargetBytesToReclaim > 0L
                ? context.TargetBytesToReclaim
                : long.MaxValue;

            // Lossless eviction only: explicit user preview quality settings are never modified here.
            if (Thread.CurrentThread == worker._thread)
            {
                var result = existingRenderer.EvictInactiveResourcesProgressively(targetBytes, trimLevel.Value);
                return new MemoryRecoveryResult(
                    result.ReclaimedBytes,
                    result.EvictedCount,
                    result.SkippedProtectedCount,
                    SpilledToDisk: false);
            }

            if (Interlocked.CompareExchange(ref worker._memoryRecoveryInFlight, 1, 0) != 0)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            Task<GpuEvictionResult> task;
            try
            {
                task = worker.ScheduleInteractiveAsync(
                    renderer => renderer.EvictInactiveResourcesProgressively(targetBytes, trimLevel.Value),
                    context.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref worker._memoryRecoveryInFlight, 0);
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Interlocked.Exchange(ref worker._memoryRecoveryInFlight, 0);
                Logger.Warning($"Scene3D worker memory recovery scheduling failed: {ex.Message}");
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            _ = task.ContinueWith(
                static (completed, state) =>
                {
                    var w = (Scene3DShaderViewWorker)state!;
                    Interlocked.Exchange(ref w._memoryRecoveryInFlight, 0);
                    if (completed.IsFaulted && completed.Exception != null)
                    {
                        var ex = completed.Exception.GetBaseException();
                        if (ex is not OperationCanceledException)
                        {
                            Logger.Warning($"Scene3D worker memory recovery failed: {ex.Message}");
                        }
                    }
                },
                worker,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            bool isUiOrStaThread = SynchronizationContext.Current != null
                || (OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA);
            if (isUiOrStaThread)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            try
            {
                if (!task.Wait(TimeSpan.FromMilliseconds(250), context.CancellationToken))
                {
                    return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
                }

                var result = task.GetAwaiter().GetResult();
                return new MemoryRecoveryResult(
                    result.ReclaimedBytes,
                    result.EvictedCount,
                    result.SkippedProtectedCount,
                    SpilledToDisk: false);
            }
            catch (OperationCanceledException)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"Scene3D worker memory recovery failed: {ex.Message}");
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }
        }
    }

    private void CancelActiveRenderLocked()
    {
        if (_activeRenderCts == null)
        {
            return;
        }

        try
        {
            _activeRenderCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CancelRemainingItemsOnExit()
    {
        List<UploadWorkItem>? canceledUploads = null;
        RenderWorkItem? canceledRender;

        lock (_sync)
        {
            if (_presentLifecycleQueue.Count > 0 || _interactiveQueue.Count > 0 || _uploadQueue.Count > 0 || _backgroundCompileQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_presentLifecycleQueue.Count + _interactiveQueue.Count + _uploadQueue.Count + _backgroundCompileQueue.Count);
                while (_presentLifecycleQueue.Count > 0)
                {
                    canceledUploads.Add(_presentLifecycleQueue.Dequeue());
                }
                while (_interactiveQueue.Count > 0)
                {
                    canceledUploads.Add(_interactiveQueue.Dequeue());
                }
                while (_uploadQueue.Count > 0)
                {
                    canceledUploads.Add(_uploadQueue.Dequeue());
                }
                while (_backgroundCompileQueue.Count > 0)
                {
                    canceledUploads.Add(_backgroundCompileQueue.Dequeue());
                }
            }

            canceledRender = _pendingRender;
            _pendingRender = null;
            _pendingEviction = null;
        }

        CancelItems(canceledUploads, canceledRender);
    }

    private static void CancelItems(List<UploadWorkItem>? uploads, RenderWorkItem? render)
    {
        if (uploads != null)
        {
            for (int i = 0; i < uploads.Count; i++)
            {
                uploads[i].Cancel();
            }
        }

        render?.Cancel();
    }

    private static double ElapsedMilliseconds(long startTimestamp) =>
        (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    private abstract class UploadWorkItem(
        CancellationToken callerToken,
        long epoch,
        bool cancelableByClearPending = true,
        bool requiresRenderer = true)
    {
        public CancellationToken CallerToken { get; } = callerToken;
        public long Epoch { get; } = epoch;
        public bool CancelableByClearPending { get; } = cancelableByClearPending;
        public bool RequiresRenderer { get; } = requiresRenderer;

        public abstract void Execute(ShaderPreviewRenderer.SceneRenderer? renderer);
        public abstract void Cancel();
        public abstract void Fail(Exception ex);
    }

    private sealed class UploadWorkItem<T>(
        Func<ShaderPreviewRenderer.SceneRenderer, T> work,
        CancellationToken callerToken,
        long epoch,
        bool cancelableByClearPending = true)
        : UploadWorkItem(callerToken, epoch, cancelableByClearPending, requiresRenderer: true)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _completion.Task;

        public override void Execute(ShaderPreviewRenderer.SceneRenderer? renderer) =>
            _completion.TrySetResult(work(renderer!));

        public override void Cancel()
        {
            if (CallerToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(CallerToken);
            }
            else
            {
                _completion.TrySetCanceled();
            }
        }

        public override void Fail(Exception ex) => _completion.TrySetException(ex);
    }

    private sealed class BackgroundCompileWorkItem(
        Action<ShaderPreviewRenderer.SceneRenderer> work,
        CancellationToken callerToken,
        long epoch)
        : UploadWorkItem(callerToken, epoch, cancelableByClearPending: true, requiresRenderer: true)
    {
        public override void Execute(ShaderPreviewRenderer.SceneRenderer? renderer)
        {
            if (renderer == null)
            {
                return;
            }
            try
            {
                work(renderer);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Warning($"Background shader precompile failed: {ex.Message}");
            }
        }

        public override void Cancel()
        {
        }

        public override void Fail(Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                Logger.Warning($"Background shader precompile failed: {ex.Message}");
            }
        }
    }

    private sealed class PresentLifecycleWorkItem<T>(
        Func<T> work,
        CancellationToken callerToken)
        : UploadWorkItem(callerToken, epoch: 0, cancelableByClearPending: false, requiresRenderer: false)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _completion.Task;

        public override void Execute(ShaderPreviewRenderer.SceneRenderer? renderer) =>
            _completion.TrySetResult(work());

        public override void Cancel()
        {
            if (CallerToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(CallerToken);
            }
            else
            {
                _completion.TrySetCanceled();
            }
        }

        public override void Fail(Exception ex) => _completion.TrySetException(ex);
    }

    private abstract class RenderWorkItem(CancellationToken callerToken, long epoch)
    {
        public ViewportTransferId? Viewport { get; init; }
        public long ViewportEpoch { get; init; }
        public CancellationToken CallerToken { get; } = callerToken;
        public long Epoch { get; } = epoch;

        public abstract void Execute(ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token);
        public abstract void PublishResult();
        public abstract void Cancel();
        public abstract void Fail(Exception ex);
    }

    private sealed class RenderWorkItem<T>(
        Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, T> work,
        CancellationToken callerToken,
        long epoch)
        : RenderWorkItem(callerToken, epoch)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T? _result;
        internal T? Result => _result;

        public Task<T> Task => _completion.Task;

        public override void Execute(ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token) =>
            _result = work(renderer, token);

        public override void PublishResult()
        {
            var result = _result!;
            _result = default;
            _completion.TrySetResult(result);
        }

        public override void Cancel()
        {
            if (CallerToken.IsCancellationRequested)
            {
                _completion.TrySetCanceled(CallerToken);
            }
            else
            {
                _completion.TrySetCanceled();
            }
        }

        public override void Fail(Exception ex) => _completion.TrySetException(ex);
    }
}
