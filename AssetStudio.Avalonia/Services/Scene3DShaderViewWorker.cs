#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal enum Scene3DShaderPresentationPath
{
    Unspecified = 0,
    D3D11AngleZeroCopy = 1,
    VulkanZeroCopy = 2,
    CpuReadbackRingFallback = 3,
    OpenGlSharedTexture = 4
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
    VulkanZeroCopyHandleSnapshot Handles);

/// <summary>
/// Single-threaded GPU worker for Scene 3D shader rendering that preserves
/// <see cref="IShaderPreviewDevice"/> thread affinity while separating work into:
/// (1) a budgeted asset-upload lane (draining up to ~10ms per burst between frames) and
/// (2) a latest-wins coalesced render slot where newer frames supersede pending older ones.
/// </summary>
internal sealed class Scene3DShaderViewWorker : IDisposable
{
    internal const double DefaultUploadBudgetMs = 10.0;
    internal const double InteractiveUploadBudgetMs = 1.0;
    internal const double InteractiveUploadYieldWindowMs = 100.0;

    private readonly object _sync = new();
    private readonly Queue<UploadWorkItem> _presentLifecycleQueue = new();
    private readonly Queue<UploadWorkItem> _interactiveQueue = new();
    private readonly Queue<UploadWorkItem> _uploadQueue = new();
    private readonly Func<D3D11ShaderPreviewRenderer.SceneRenderer> _rendererFactory;
    private readonly double _uploadBudgetMs;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _exitCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private D3D11ShaderPreviewRenderer.SceneRenderer? _renderer;
    private VulkanPreviewDevice? _vulkanDevice;
    private VulkanZeroCopyPresentRing? _vulkanPresentRing;
    private readonly bool _vulkanZeroCopyRequested;
    private readonly bool _d3d11SharedPresentRequested;
    private volatile Scene3DShaderPresentationPath _activePresentationPath;
    private RenderWorkItem? _pendingRender;
    private CancellationTokenSource? _activeRenderCts;
    private long _workEpoch;
    private long _lastInteractiveInputTimestamp;
    private volatile bool _disposed;

    public Scene3DShaderViewWorker()
        : this(static () => new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid: null, enableSharedPresent: false, singleThreaded: true), DefaultUploadBudgetMs)
    {
    }

    public Scene3DShaderViewWorker(long? preferredAdapterLuid, bool enableSharedPresent)
        : this(() => new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true), DefaultUploadBudgetMs)
    {
        _d3d11SharedPresentRequested = enableSharedPresent;
        _activePresentationPath = enableSharedPresent
            ? Scene3DShaderPresentationPath.D3D11AngleZeroCopy
            : Scene3DShaderPresentationPath.CpuReadbackRingFallback;
    }

    internal OpenGlOffscreenContext.Viewport? OpenGlViewport { get; }

    internal Scene3DShaderViewWorker(OpenGlOffscreenContext.Viewport viewport)
        : this(() =>
        {
            var glDevice = new OpenGlPreviewDevice(viewport);
            try
            {
                return new D3D11ShaderPreviewRenderer.SceneRenderer(glDevice, enableSharedPresent: true);
            }
            catch
            {
                try { glDevice.Dispose(); } catch { }
                throw;
            }
        })
    {
        OpenGlViewport = viewport;
        _activePresentationPath = Scene3DShaderPresentationPath.OpenGlSharedTexture;
    }

    internal static Scene3DShaderViewWorker CreateForVulkan(
        VulkanContextOptions? options = null,
        bool enableZeroCopyPresent = true,
        double uploadBudgetMs = DefaultUploadBudgetMs)
    {
        var effectiveOptions = options ?? new VulkanContextOptions(ForceSoftware: null);
        return new Scene3DShaderViewWorker(effectiveOptions, enableZeroCopyPresent, uploadBudgetMs);
    }

    private Scene3DShaderViewWorker(
        VulkanContextOptions vulkanOptions,
        bool enableZeroCopyPresent,
        double uploadBudgetMs)
    {
        if (!double.IsFinite(uploadBudgetMs) || uploadBudgetMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadBudgetMs), uploadBudgetMs, "Upload budget must be non-negative.");
        }

        _vulkanZeroCopyRequested = enableZeroCopyPresent;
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
            VulkanZeroCopyPresentRing? ring = null;
            try
            {
                ring = new VulkanZeroCopyPresentRing(vkDevice);
                Volatile.Write(ref _vulkanPresentRing, ring);
                _activePresentationPath = enableZeroCopyPresent
                    ? Scene3DShaderPresentationPath.VulkanZeroCopy
                    : Scene3DShaderPresentationPath.CpuReadbackRingFallback;
                return new D3D11ShaderPreviewRenderer.SceneRenderer(vkDevice, enableSharedPresent: enableZeroCopyPresent);
            }
            catch
            {
                Volatile.Write(ref _vulkanPresentRing, null);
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
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D Vulkan shader view" };
        _thread.Start();
    }

    internal Scene3DShaderViewWorker(
        Func<D3D11ShaderPreviewRenderer.SceneRenderer> rendererFactory,
        double uploadBudgetMs = DefaultUploadBudgetMs)
    {
        ArgumentNullException.ThrowIfNull(rendererFactory);
        if (!double.IsFinite(uploadBudgetMs) || uploadBudgetMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(uploadBudgetMs), uploadBudgetMs, "Upload budget must be non-negative.");
        }

        _rendererFactory = rendererFactory;
        _uploadBudgetMs = uploadBudgetMs;
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D shader view" };
        _thread.Start();
    }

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
                return _pendingRender != null || _activeRenderCts != null;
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

    internal Task Completion => _exitCompletion.Task;

    internal Scene3DShaderPresentationPath ActivePresentationPath => _activePresentationPath;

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
            HandleType: _d3d11SharedPresentRequested ? PreviewZeroCopyHandleType.D3D11SharedHandle : PreviewZeroCopyHandleType.None,
            UsesExternalSemaphores: false,
            FallbackReason: null,
            ZeroCopyFrames: 0L,
            FallbackFrames: 0L,
            GpuToCpuBytesCopied: 0L,
            ResizeCount: 0L,
            RingBufferAllocations: 0L,
            Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot());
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
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, CancellationToken, Scene3DShaderRenderOutcome> render,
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
                    if (outcome.Skipped || outcome.Frame is not { } frame)
                        return outcome;
                    // Never acquire/submit a Vulkan present-ring packet if this render was canceled
                    // while drawing (e.g. scene switch); otherwise no consumer would ever signal or discard it.
                    token.ThrowIfCancellationRequested();
                    var packet = ring.EndFrameAndBuildPacket(slotIndex);
                    _activePresentationPath = Scene3DShaderPresentationPath.VulkanZeroCopy;
                    return outcome with { Frame = frame with { VulkanPresentPacket = packet } };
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

    public Task<T> InvokeAsync<T>(Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work) =>
        EnqueueUploadAsync(work, CancellationToken.None);

    public Task<T> InvokeAsync<T>(Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work, CancellationToken cancellationToken) =>
        EnqueueUploadAsync(work, cancellationToken);

    /// <summary>
    /// Schedules high-priority interactive work (such as GPU pixel picking on click) ahead of
    /// background streaming uploads and queued renders so UI interactions stay sub-millisecond.
    /// </summary>
    public Task<T> ScheduleInteractiveAsync<T>(
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work,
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
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work,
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
        Action<D3D11ShaderPreviewRenderer.SceneRenderer> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueUploadAsync(renderer =>
        {
            work(renderer);
            return true;
        }, cancellationToken);
    }

    public Task<T> ScheduleRender<T>(
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, CancellationToken, T> work,
        CancellationToken cancellationToken = default)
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
            next = new RenderWorkItem<T>(work, cancellationToken, _workEpoch);
            _pendingRender = next;
            Monitor.Pulse(_sync);
        }

        superseded?.Cancel();
        return next.Task;
    }

    /// <summary>
    /// Cancels pending uploads/renders for the outgoing scene and schedules an in-place GPU scene
    /// reset on the worker thread, keeping the graphics device, pipeline cache, builtin pipelines,
    /// viewport targets, and present ring alive for instant scene-to-scene switching.
    /// </summary>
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

            if (_interactiveQueue.Count > 0 || _uploadQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_interactiveQueue.Count + _uploadQueue.Count);
                while (_interactiveQueue.Count > 0)
                {
                    canceledUploads.Add(_interactiveQueue.Dequeue());
                }
                while (_uploadQueue.Count > 0)
                {
                    canceledUploads.Add(_uploadQueue.Dequeue());
                }
            }

            canceledRender = _pendingRender;
            _pendingRender = null;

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
            _workEpoch++;

            // The compositor may have consumed a binary semaphore already. Its acknowledgement
            // must reach the ring before the worker releases pending slots.
            if (_interactiveQueue.Count > 0 || _uploadQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_interactiveQueue.Count + _uploadQueue.Count);
                while (_interactiveQueue.Count > 0)
                {
                    canceledUploads.Add(_interactiveQueue.Dequeue());
                }
                while (_uploadQueue.Count > 0)
                {
                    canceledUploads.Add(_uploadQueue.Dequeue());
                }
            }

            canceledRender = _pendingRender;
            _pendingRender = null;

            CancelActiveRenderLocked();
            Monitor.PulseAll(_sync);
        }

        CancelItems(canceledUploads, canceledRender);

        if (Thread.CurrentThread != _thread && _thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromMilliseconds(1500));
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                RenderWorkItem? renderItem = null;
                UploadWorkItem? interactiveItem = null;
                UploadWorkItem? uploadItem = null;

                lock (_sync)
                {
                    while (!_disposed && _presentLifecycleQueue.Count == 0 && _interactiveQueue.Count == 0 && _pendingRender == null && _uploadQueue.Count == 0)
                    {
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
                    else if (_pendingRender != null)
                    {
                        renderItem = _pendingRender;
                        _pendingRender = null;
                    }
                    else if (_uploadQueue.Count > 0)
                    {
                        uploadItem = _uploadQueue.Dequeue();
                    }
                }

                if (interactiveItem != null)
                {
                    ExecuteUpload(interactiveItem);
                }
                else if (renderItem != null)
                {
                    ExecuteRender(renderItem);

                    // Drain one bounded burst of queued uploads between frames unless a newer
                    // render or interactive task is already queued, so streaming makes steady
                    // progress without stalling interactive walk/camera frame pacing.
                    DrainUploadBurst(firstItem: null);
                }
                else if (uploadItem != null)
                {
                    DrainUploadBurst(firstItem: uploadItem);
                }
            }
        }
        finally
        {
            var vulkanRing = Interlocked.Exchange(ref _vulkanPresentRing, null);
            var vulkanDevice = Volatile.Read(ref _vulkanDevice);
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
                _exitCompletion.TrySetResult();
            }
        }
    }

    private void DrainUploadBurst(UploadWorkItem? firstItem)
    {
        long burstStart = Stopwatch.GetTimestamp();
        UploadWorkItem? current = firstItem;
        bool startedIdle = firstItem != null;

        while (true)
        {
            if (current == null)
            {
                lock (_sync)
                {
                    if (_disposed || _uploadQueue.Count == 0 || _presentLifecycleQueue.Count > 0 || _interactiveQueue.Count > 0)
                    {
                        return;
                    }

                    if (_pendingRender != null)
                    {
                        // Yield immediately to pending interactive renders when called after a render
                        // or during active interactive walk/camera motion; otherwise honor the upload budget.
                        if (!startedIdle || IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp))
                            || ElapsedMilliseconds(burstStart) >= _uploadBudgetMs)
                        {
                            return;
                        }
                    }
                    else if (IsWithinInteractiveWindow(Volatile.Read(ref _lastInteractiveInputTimestamp))
                        && ElapsedMilliseconds(burstStart) >= Math.Min(_uploadBudgetMs, InteractiveUploadBudgetMs))
                    {
                        return;
                    }

                    current = _uploadQueue.Dequeue();
                }
            }

            ExecuteUpload(current);
            current = null;
        }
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
        Exception? failure = null;
        try
        {
            var renderer = GetOrCreateRenderer();
            item.Execute(renderer, renderCts.Token);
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
        else
        {
            item.PublishResult();
        }
    }

    private D3D11ShaderPreviewRenderer.SceneRenderer GetOrCreateRenderer()
    {
        var existing = Volatile.Read(ref _renderer);
        if (existing != null)
        {
            return existing;
        }

        var created = _rendererFactory();
        Volatile.Write(ref _renderer, created);
        return created;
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
            if (_presentLifecycleQueue.Count > 0 || _interactiveQueue.Count > 0 || _uploadQueue.Count > 0)
            {
                canceledUploads = new List<UploadWorkItem>(_presentLifecycleQueue.Count + _interactiveQueue.Count + _uploadQueue.Count);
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
            }

            canceledRender = _pendingRender;
            _pendingRender = null;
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

        public abstract void Execute(D3D11ShaderPreviewRenderer.SceneRenderer? renderer);
        public abstract void Cancel();
        public abstract void Fail(Exception ex);
    }

    private sealed class UploadWorkItem<T>(
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work,
        CancellationToken callerToken,
        long epoch,
        bool cancelableByClearPending = true)
        : UploadWorkItem(callerToken, epoch, cancelableByClearPending, requiresRenderer: true)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _completion.Task;

        public override void Execute(D3D11ShaderPreviewRenderer.SceneRenderer? renderer) =>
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

    private sealed class PresentLifecycleWorkItem<T>(
        Func<T> work,
        CancellationToken callerToken)
        : UploadWorkItem(callerToken, epoch: 0, cancelableByClearPending: false, requiresRenderer: false)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<T> Task => _completion.Task;

        public override void Execute(D3D11ShaderPreviewRenderer.SceneRenderer? renderer) =>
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
        public CancellationToken CallerToken { get; } = callerToken;
        public long Epoch { get; } = epoch;

        public abstract void Execute(D3D11ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token);
        public abstract void PublishResult();
        public abstract void Cancel();
        public abstract void Fail(Exception ex);
    }

    private sealed class RenderWorkItem<T>(
        Func<D3D11ShaderPreviewRenderer.SceneRenderer, CancellationToken, T> work,
        CancellationToken callerToken,
        long epoch)
        : RenderWorkItem(callerToken, epoch)
    {
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T? _result;

        public Task<T> Task => _completion.Task;

        public override void Execute(D3D11ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token) =>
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
