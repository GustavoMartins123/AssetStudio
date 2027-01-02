#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

internal sealed class PreviewGpuSurface : IAsyncDisposable
{
    private const string SharedTexture = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    private const int InitialSlotCapacity = 3;
    private static readonly TimeSpan CompositorOperationTimeout = TimeSpan.FromSeconds(2);


    private readonly Control? _owner;
    private readonly Func<(double Width, double Height)>? _boundsProvider;
    private readonly Func<double>? _renderScalingProvider;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _resetDrainTimeout;
    private ID3D11PreviewSurfaceBackend? _d3d11Backend;
    private (nint Handle, int Width, int Height, IImportedGpuResource? Image)[] _images =
        new (nint, int, int, IImportedGpuResource?)[InitialSlotCapacity];
    private VulkanCompositionSurface? _vulkan;
    private Task _update = Task.CompletedTask;
    private readonly SemaphoreSlim _presentGate = new(1, 1);
    private readonly CompositionResourceRetirement _retirement = new();
    private readonly object _initLock = new();
    private readonly Lock _timedOutLock = new();
    private readonly List<TimedOutOperationRecord> _timedOutOperations = new();
    private int _inFlightTimedOutOperations;
    private ShaderPreviewBackendKind? _backendKind;
    private bool _sizeHandlerAttached;
    private bool _disposed;
    private Task? _disposal;
    private Task? _initialization;
    private double _lastVisualOffsetX = double.NaN;
    private double _lastVisualOffsetY = double.NaN;
    private double _lastVisualWidth = -1;
    private double _lastVisualHeight = -1;
    private int _presentedPixelWidth;
    private int _presentedPixelHeight;
    private double _presentedRenderScaling = 1.0;
    private double _presentedSettledWidth;
    private double _presentedSettledHeight;
    private bool? _lastVisible;
    private long _visibilityEpoch;

    private sealed class TimedOutOperationRecord : IAsyncDisposable
    {
        private IImportedGpuResource? _resource;
        private readonly TaskCompletionSource _retirementQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TimedOutOperationRecord(Task operation, int slot, nint handle, IImportedGpuResource? resource)
        {
            Operation = operation;
            Slot = slot;
            Handle = handle;
            _resource = resource;
        }

        internal Task Operation { get; }
        internal Task RetirementQueued => _retirementQueued.Task;
        internal int Slot { get; }
        internal nint Handle { get; }
        internal int Completed;

        internal IImportedGpuResource? TakeResource() => Interlocked.Exchange(ref _resource, null);
        internal void MarkRetirementQueued() => _retirementQueued.TrySetResult();

        public ValueTask DisposeAsync() => TakeResource()?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    internal sealed class PreviewPresentDeferredTimeoutException : TimeoutException
    {
        internal PreviewPresentDeferredTimeoutException(string message, Task inFlightOperation, int slotIndex, Exception? inner = null)
            : base(message, inner)
        {
            InFlightOperation = inFlightOperation;
            SlotIndex = slotIndex;
        }

        internal Task InFlightOperation { get; }
        internal int SlotIndex { get; }
    }

    internal PreviewGpuSurface(Control owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _operationTimeout = CompositorOperationTimeout;
        _resetDrainTimeout = CompositorOperationTimeout;
    }

    internal PreviewGpuSurface(
        ID3D11PreviewSurfaceBackend backend,
        Func<(double Width, double Height)>? boundsProvider = null,
        Func<double>? renderScalingProvider = null,
        TimeSpan? operationTimeout = null,
        TimeSpan? resetDrainTimeout = null)
    {
        _d3d11Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _backendKind = ShaderPreviewBackendKind.Direct3D11;
        _boundsProvider = boundsProvider;
        _renderScalingProvider = renderScalingProvider;
        _operationTimeout = operationTimeout is { TotalMilliseconds: > 0 } custom ? custom : CompositorOperationTimeout;
        _resetDrainTimeout = resetDrainTimeout is { TotalMilliseconds: > 0 } customDrain
            ? customDrain
            : (_operationTimeout > CompositorOperationTimeout ? _operationTimeout : CompositorOperationTimeout);
    }

    internal long? AdapterLuid { get; private set; }
    internal ShaderPreviewBackendKind? BackendKind => _backendKind;
    internal bool Ready => !_disposed && (_d3d11Backend is { IsReady: true } || _vulkan is { IsReady: true });
    internal int SlotCapacity => _images.Length;
    internal int InFlightTimedOutOperationCount => Volatile.Read(ref _inFlightTimedOutOperations);
    internal bool HasInFlightTimedOutOperation => InFlightTimedOutOperationCount > 0;

    internal int CachedSlotCount
    {
        get
        {
            if (_vulkan != null)
            {
                return _vulkan.CachedSlotCount;
            }

            int count = 0;
            for (int i = 0; i < _images.Length; i++)
            {
                if (_images[i].Image != null)
                    count++;
            }
            return count;
        }
    }

    internal Task InitializeAsync(ShaderPreviewBackendKind backend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_initLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialization != null)
            {
                if (_backendKind != backend)
                    throw new InvalidOperationException("A composition surface is bound to one graphics device.");
                return _initialization;
            }
            _backendKind = backend;
            Task? initTask = null;
            initTask = RunInitializeAsync(backend, () => initTask);
            if (!initTask.IsFaulted && !initTask.IsCanceled)
            {
                _initialization = initTask;
            }
            else
            {
                _initialization = null;
                _backendKind = null;
                AdapterLuid = null;
            }
            return initTask;
        }
    }

    private async Task RunInitializeAsync(ShaderPreviewBackendKind backend, Func<Task?> getSelf)
    {
        try
        {
            await InitializeCoreAsync(backend).ConfigureAwait(true);
        }
        catch
        {
            lock (_initLock)
            {
                var self = getSelf();
                if (self == null || ReferenceEquals(_initialization, self))
                {
                    _initialization = null;
                    _backendKind = null;
                    AdapterLuid = null;
                }
            }
            throw;
        }
    }

    private async Task InitializeCoreAsync(ShaderPreviewBackendKind backend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owner == null || !_owner.IsAttachedToVisualTree()) throw new InvalidOperationException("The GPU preview is detached.");
        if (backend == ShaderPreviewBackendKind.Vulkan)
        {
            var vulkan = new VulkanCompositionSurface(_owner);
            _vulkan = vulkan;
            try
            {
                await vulkan.InitializeAsync().ConfigureAwait(true);
                ObjectDisposedException.ThrowIf(_disposed, this);
                AdapterLuid = vulkan.AdapterLuid;
            }
            catch
            {
                if (ReferenceEquals(_vulkan, vulkan))
                {
                    _vulkan = null;
                    AdapterLuid = null;
                }
                await vulkan.DisposeAsync().ConfigureAwait(true);
                throw;
            }
            return;
        }
        if (backend != ShaderPreviewBackendKind.Direct3D11)
            throw new NotSupportedException($"No shared preview surface for {backend}.");

        var compositor = ElementComposition.GetElementVisual(_owner)?.Compositor
            ?? throw new InvalidOperationException("The preview has no compositor.");
        var interop = await compositor.TryGetCompositionGpuInterop();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_owner.IsAttachedToVisualTree() || ElementComposition.GetElementVisual(_owner)?.Compositor != compositor)
            throw new InvalidOperationException("The preview owner changed during initialization.");
        if (interop == null || interop.IsLost || !interop.SupportedImageHandleTypes.Contains(SharedTexture) ||
            !interop.GetSynchronizationCapabilities(SharedTexture).HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex))
            throw new NotSupportedException("The compositor cannot import a synchronized Direct3D 11 texture.");

        if (interop.DeviceLuid is { Length: 8 } luid && BitConverter.ToInt64(luid) is not 0)
            AdapterLuid = BitConverter.ToInt64(luid);
        var visual = compositor.CreateSurfaceVisual();
        var surface = compositor.CreateDrawingSurface();
        _d3d11Backend = new AvaloniaD3D11PreviewSurfaceBackend(_owner, interop, surface, visual);
        try
        {
            visual.Surface = surface;
            _lastVisualOffsetX = double.NaN;
            _lastVisualOffsetY = double.NaN;
            _lastVisualWidth = -1;
            _lastVisualHeight = -1;
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            _lastVisible = null;
            _owner.SizeChanged += Owner_SizeChanged;
            _sizeHandlerAttached = true;
            Resize();
            ElementComposition.SetElementChildVisual(_owner, visual);
        }
        catch
        {
            if (_sizeHandlerAttached) _owner.SizeChanged -= Owner_SizeChanged;
            _sizeHandlerAttached = false;
            _d3d11Backend.DisposeSurface();
            _d3d11Backend = null;
            AdapterLuid = null;
            throw;
        }
    }

    private void Owner_SizeChanged(object? sender, SizeChangedEventArgs e) => Resize();

    private double GetCurrentRenderScaling()
    {
        if (_owner != null)
        {
            double scale = TopLevel.GetTopLevel(_owner)?.RenderScaling ?? 1.0;
            return double.IsFinite(scale) && scale > 0.01 ? scale : 1.0;
        }
        if (_renderScalingProvider != null)
        {
            double scale = _renderScalingProvider();
            return double.IsFinite(scale) && scale > 0.01 ? scale : 1.0;
        }
        return 1.0;
    }

    internal static (double OffsetX, double OffsetY, double Width, double Height, bool MatchedHost) ComputeAspectPreservingVisualBounds(
        double hostWidth,
        double hostHeight,
        double currentRenderScaling,
        int presentedPixelWidth,
        int presentedPixelHeight,
        double presentedRenderScaling,
        double presentedSettledWidth,
        double presentedSettledHeight,
        double minDimension = 0.0)
    {
        _ = currentRenderScaling;
        _ = presentedRenderScaling;
        _ = presentedSettledWidth;
        _ = presentedSettledHeight;

        double safeHostW = double.IsFinite(hostWidth) && hostWidth > 0 ? Math.Max(minDimension, hostWidth) : minDimension;
        double safeHostH = double.IsFinite(hostHeight) && hostHeight > 0 ? Math.Max(minDimension, hostHeight) : minDimension;
        if (presentedPixelWidth <= 0 || presentedPixelHeight <= 0 || safeHostW <= 0 || safeHostH <= 0)
        {
            return (0.0, 0.0, safeHostW, safeHostH, true);
        }

        double presentedAspect = presentedPixelWidth / (double)presentedPixelHeight;
        double hostAspect = safeHostW / safeHostH;
        double aspectTolerance = (2.0 / Math.Max(1.0, Math.Min(safeHostW, safeHostH))) + 0.005;
        if (Math.Abs(presentedAspect - hostAspect) <= aspectTolerance)
        {
            return (0.0, 0.0, safeHostW, safeHostH, true);
        }

        double uniformScale = Math.Min(safeHostW / presentedPixelWidth, safeHostH / presentedPixelHeight);
        double fittedW = Math.Max(minDimension, presentedPixelWidth * uniformScale);
        double fittedH = Math.Max(minDimension, presentedPixelHeight * uniformScale);
        return (0.0, 0.0, fittedW, fittedH, false);
    }

    internal void Resize()
    {
        if (_d3d11Backend == null)
        {
            _vulkan?.Resize();
            return;
        }

        double hostWidth;
        double hostHeight;
        if (_owner != null)
        {
            hostWidth = _owner.Bounds.Width;
            hostHeight = _owner.Bounds.Height;
            if (!double.IsFinite(hostWidth) || !double.IsFinite(hostHeight) || hostWidth <= 0 || hostHeight <= 0)
            {
                return;
            }
        }
        else if (_boundsProvider != null)
        {
            (hostWidth, hostHeight) = _boundsProvider();
        }
        else
        {
            return;
        }

        var (offsetX, offsetY, width, height, matchedHost) = ComputeAspectPreservingVisualBounds(
            hostWidth,
            hostHeight,
            GetCurrentRenderScaling(),
            _presentedPixelWidth,
            _presentedPixelHeight,
            _presentedRenderScaling,
            _presentedSettledWidth,
            _presentedSettledHeight,
            minDimension: 0.0);

        if (matchedHost && _presentedPixelWidth > 0 && _presentedPixelHeight > 0)
        {
            _presentedSettledWidth = width;
            _presentedSettledHeight = height;
        }

        if (offsetX == _lastVisualOffsetX
            && offsetY == _lastVisualOffsetY
            && width == _lastVisualWidth
            && height == _lastVisualHeight)
        {
            return;
        }

        _lastVisualOffsetX = offsetX;
        _lastVisualOffsetY = offsetY;
        _lastVisualWidth = width;
        _lastVisualHeight = height;
        _d3d11Backend.SetVisualBounds(offsetX, offsetY, width, height);
    }

    internal void SetVisible(bool visible)
    {
        if (!visible)
        {
            _visibilityEpoch++;
        }
        _vulkan?.SetVisible(visible);
        if (_d3d11Backend == null || _lastVisible == visible)
            return;
        _lastVisible = visible;
        _d3d11Backend.SetVisualOpacity(visible ? 1f : 0f);
    }

    internal void InvalidatePendingPresents()
    {
        _visibilityEpoch++;
        _vulkan?.InvalidatePendingPresents();
        SetVisible(false);
    }

    internal Task<bool> PresentSharedHandleAsync(
        nint handle,
        int width,
        int height,
        int slot = 0,
        Func<bool>? isCurrent = null,
        Func<bool>? isSuperseded = null,
        D3D12PreviewDevice.CompositionPacket? composition = null) =>
        PresentAsync(handle, width, height, slot, isCurrent, isSuperseded, composition);

    internal VulkanCompositionSurface Vulkan => _vulkan ?? throw new InvalidOperationException("Vulkan surface is not initialized.");

    internal Task PresentAsync(IShaderPreviewDevice device, GpuTextureHandle handle, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (device is VulkanPreviewDevice vk && _vulkan != null)
            return _vulkan.PresentTextureAsync(vk, handle, width, height);
        if (device is not D3D11PreviewDevice dx || !dx.HasKeyedMutex(handle))
            throw new InvalidOperationException("A shared Direct3D 11 texture with a keyed mutex is required.");
        return PresentAsync(dx.GetTextureSharedHandle(handle), width, height, 0, isCurrent: null, isSuperseded: null);
    }

    internal async Task<bool> PresentAsync(
        nint handle,
        int width,
        int height,
        int slot,
        Func<bool>? isCurrent = null,
        Func<bool>? isSuperseded = null,
        D3D12PreviewDevice.CompositionPacket? composition = null)
    {
        if (_d3d11Backend is not { IsReady: true } || _disposed)
            throw new InvalidOperationException("The Direct3D 11 preview surface is unavailable.");
        if (handle == 0 || width < 1 || height < 1 || slot < 0)
            throw new ArgumentException("Invalid shared preview texture.");
        long startEpoch = _visibilityEpoch;
        if ((isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
        {
            return false;
        }
        List<IImportedGpuResource>? detachedStale = null;
        await _presentGate.WaitAsync().ConfigureAwait(true);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (startEpoch != _visibilityEpoch || (isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
            {
                return false;
            }
            if (TryGetInFlightTimedOutOperation(slot, handle, out var inFlightTimedOut))
            {
                string message = $"PreviewGpuSurface slot {slot} still has a timed-out compositor operation in flight.";
                throw new PreviewPresentDeferredTimeoutException(message, inFlightTimedOut, slot);
            }
            var backend = _d3d11Backend ?? throw new InvalidOperationException("The Direct3D 11 preview surface is unavailable.");
            if (slot >= _images.Length)
            {
                Array.Resize(ref _images, slot + 1);
            }

            var image = _images[slot];
            if (image.Image == null || image.Handle != handle || image.Width != width || image.Height != height)
            {
                // Detach stale slots first without awaiting disposal so the new frame imports & presents immediately.
                for (int i = 0; i < _images.Length; i++)
                {
                    if (_images[i].Image == null)
                        continue;
                    if (i == slot || _images[i].Width != width || _images[i].Height != height)
                    {
                        detachedStale ??= new List<IImportedGpuResource>(4);
                        detachedStale.Add(_images[i].Image!);
                        _images[i] = default;
                    }
                }

                var properties = new PlatformGraphicsExternalImageProperties
                {
                    Width = width, Height = height, TopLeftOrigin = true,
                    Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm
                };
                var imported = backend.ImportImage(new PlatformHandle(handle, SharedTexture), properties);
                composition?.HoldUntil(imported.ImportCompleted);
                try
                {
                    await imported.ImportCompleted.WaitAsync(_operationTimeout).ConfigureAwait(true);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                }
                catch (TimeoutException ex)
                {
                    TrackTimedOutOperation(imported.ImportCompleted, slot, handle, imported);
                    string message = $"PreviewGpuSurface image import timed out after {_operationTimeout.TotalSeconds:F1}s: {ex.Message}";
                    Logger.Warning(message);
                    throw new PreviewPresentDeferredTimeoutException(message, imported.ImportCompleted, slot, ex);
                }
                catch
                {
                    _retirement.Retire(imported);
                    throw;
                }
                _images[slot] = image = (handle, width, height, imported);
                if (startEpoch != _visibilityEpoch || (isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
                {
                    return false;
                }
            }

            if (_presentedPixelWidth != width || _presentedPixelHeight != height)
            {
                _presentedPixelWidth = width;
                _presentedPixelHeight = height;
                _presentedSettledWidth = 0;
                _presentedSettledHeight = 0;
            }
            _presentedRenderScaling = GetCurrentRenderScaling();
            Resize();
            Task updateTask = Task.CompletedTask;
            try
            {
                updateTask = backend.UpdateWithKeyedMutexAsync(image.Image!, 0, 0);
                composition?.HoldUntil(updateTask);
                _update = updateTask;
                await updateTask.WaitAsync(_operationTimeout).ConfigureAwait(true);
            }
            catch (TimeoutException ex)
            {
                _update = Task.CompletedTask;
                var stale = _images[slot].Image;
                _images[slot] = default;
                TrackTimedOutOperation(updateTask, slot, handle, stale);
                string message = $"PreviewGpuSurface keyed-mutex update timed out after {_operationTimeout.TotalSeconds:F1}s: {ex.Message}";
                Logger.Warning(message);
                throw new PreviewPresentDeferredTimeoutException(message, updateTask, slot, ex);
            }
            catch
            {
                _update = Task.CompletedTask;
                if (_images[slot].Image != null)
                {
                    detachedStale ??= new List<IImportedGpuResource>(1);
                    detachedStale.Add(_images[slot].Image!);
                    _images[slot] = default;
                }
                throw;
            }

            // Newer frames may be queued during the keyed-mutex update. Once submitted,
            // a frame stays valid until its scene or surface is retired.
            bool stillCurrent = !_disposed && startEpoch == _visibilityEpoch && (isCurrent == null || isCurrent());
            if (stillCurrent)
            {
                SetVisible(true);
                return true;
            }
            return false;
        }
        finally
        {
            try
            {
                if (detachedStale != null)
                    foreach (var stale in detachedStale) _retirement.Retire(stale);
            }
            finally
            {
                _presentGate.Release();
            }
        }
    }

    internal async Task WaitForPresentationAsync(CancellationToken token)
    {
        if (_vulkan != null)
        {
            await _vulkan.WaitForPresentationAsync(token).ConfigureAwait(false);
            return;
        }
        await _presentGate.WaitAsync(token).ConfigureAwait(false);
        _presentGate.Release();
    }

    internal async Task ResetAsync(bool keepLastFrame = false)
    {
        if (keepLastFrame) _visibilityEpoch++;
        else SetVisible(false);
        if (_vulkan != null)
        {
            await _vulkan.ResetAsync(keepLastFrame).ConfigureAwait(false);
            return;
        }
        await _presentGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!keepLastFrame)
            {
                _presentedPixelWidth = 0;
                _presentedPixelHeight = 0;
                _presentedSettledWidth = 0;
                _presentedSettledHeight = 0;
            }
            if (!_update.IsCompleted)
            {
                var pending = _update;
                try
                {
                    await pending.WaitAsync(_operationTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Logger.Warning($"Pending PreviewGpuSurface update timed out during reset after {_operationTimeout.TotalSeconds:F1}s.");
                    AsyncTaskObserver.Observe(pending, "TimedOutResetUpdate");
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Pending PreviewGpuSurface update faulted during reset: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
                _update = Task.CompletedTask;
            }
            TimedOutOperationRecord[] pendingTimedOut;
            lock (_timedOutLock)
            {
                pendingTimedOut = _timedOutOperations.Count == 0
                    ? Array.Empty<TimedOutOperationRecord>()
                    : _timedOutOperations.ToArray();
            }
            if (pendingTimedOut.Length > 0)
            {
                var pendingTasks = new Task[pendingTimedOut.Length];
                for (int i = 0; i < pendingTimedOut.Length; i++)
                {
                    pendingTasks[i] = pendingTimedOut[i].Operation;
                }
                var allPending = Task.WhenAll(pendingTasks);
                try
                {
                    await allPending.WaitAsync(_resetDrainTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    Logger.Warning($"Timed out after {_resetDrainTimeout.TotalSeconds:F1}s waiting for {pendingTimedOut.Length} in-flight PreviewGpuSurface operation(s) during reset; deferring their resource retirement until completion.");
                    AsyncTaskObserver.Observe(allPending, "TimedOutResetInFlightOperations");
                }
                catch
                {
                    // Individual operation faults are observed when each timed-out record completes.
                }

                List<Task>? retirementQueuedTasks = null;
                for (int i = 0; i < pendingTimedOut.Length; i++)
                {
                    var record = pendingTimedOut[i];
                    if (!record.Operation.IsCompleted)
                    {
                        continue;
                    }
                    CompleteTimedOutOperation(record);
                    retirementQueuedTasks ??= new List<Task>(pendingTimedOut.Length);
                    retirementQueuedTasks.Add(record.RetirementQueued);
                }
                if (retirementQueuedTasks is { Count: > 0 })
                {
                    var allRetirementQueued = Task.WhenAll(retirementQueuedTasks);
                    try
                    {
                        await allRetirementQueued.WaitAsync(_resetDrainTimeout).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        Logger.Warning($"Timed out after {_resetDrainTimeout.TotalSeconds:F1}s waiting for PreviewGpuSurface retirement queueing during reset.");
                        AsyncTaskObserver.Observe(allRetirementQueued, "TimedOutResetRetirementQueue");
                    }
                    catch
                    {
                    }
                }
            }
            for (int slot = 0; slot < _images.Length; slot++)
            {
                var image = _images[slot].Image;
                _images[slot] = default;
                _retirement.Retire(image);
            }
            var drainTask = _retirement.DrainAsync();
            try
            {
                await drainTask.WaitAsync(_resetDrainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Logger.Warning($"Timed out after {_resetDrainTimeout.TotalSeconds:F1}s draining PreviewGpuSurface resource retirement during reset.");
                AsyncTaskObserver.Observe(drainTask, "TimedOutResetRetirementDrain");
            }
        }
        finally
        {
            _presentGate.Release();
        }
    }

    private bool TryGetInFlightTimedOutOperation(int slot, nint handle, out Task blockingOperation)
    {
        blockingOperation = Task.CompletedTask;
        List<TimedOutOperationRecord>? completedRecords = null;
        Task? matched = null;
        lock (_timedOutLock)
        {
            for (int i = 0; i < _timedOutOperations.Count; i++)
            {
                var rec = _timedOutOperations[i];
                if (rec.Operation.IsCompleted)
                {
                    completedRecords ??= new List<TimedOutOperationRecord>(2);
                    completedRecords.Add(rec);
                    continue;
                }

                if (matched == null && (rec.Slot == slot || (handle != 0 && rec.Handle == handle)))
                {
                    matched = rec.Operation;
                }
            }
        }

        if (completedRecords != null)
        {
            for (int i = 0; i < completedRecords.Count; i++)
            {
                CompleteTimedOutOperation(completedRecords[i]);
            }
        }

        if (matched != null)
        {
            blockingOperation = matched;
            return true;
        }
        return false;
    }

    private void TrackTimedOutOperation(Task pendingOperation, int slot, nint handle, IImportedGpuResource? resource)
    {
        AsyncTaskObserver.Observe(pendingOperation, "TimedOutCompositorOperation");
        if (pendingOperation.IsCompleted)
        {
            if (resource != null) _retirement.Retire(resource);
            return;
        }

        var record = new TimedOutOperationRecord(pendingOperation, slot, handle, resource);
        lock (_timedOutLock)
        {
            _timedOutOperations.Add(record);
            Interlocked.Increment(ref _inFlightTimedOutOperations);
        }

        _ = pendingOperation.ContinueWith(
            static (_, state) =>
            {
                var (surface, rec) = ((PreviewGpuSurface, TimedOutOperationRecord))state!;
                surface.CompleteTimedOutOperation(rec);
            },
            (this, record),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void CompleteTimedOutOperation(TimedOutOperationRecord record)
    {
        if (Interlocked.Exchange(ref record.Completed, 1) != 0)
        {
            return;
        }

        try
        {
            var resource = record.TakeResource();
            if (resource != null)
            {
                _retirement.Retire(resource);
            }
        }
        finally
        {
            lock (_timedOutLock)
            {
                if (_timedOutOperations.Remove(record))
                {
                    Interlocked.Decrement(ref _inFlightTimedOutOperations);
                }
            }
            record.MarkRetirementQueued();
        }
    }

    public ValueTask DisposeAsync() => new(_disposal ??= DisposeCoreAsync());

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        if (_sizeHandlerAttached && _owner != null)
        {
            _owner.SizeChanged -= Owner_SizeChanged;
            _sizeHandlerAttached = false;
        }
        try { await ResetAsync().ConfigureAwait(true); }
        finally
        {
            _d3d11Backend?.DisposeSurface();
            _d3d11Backend = null;
            lock (_initLock)
            {
                _initialization = null;
                _backendKind = null;
            }
            _lastVisualOffsetX = double.NaN;
            _lastVisualOffsetY = double.NaN;
            _lastVisualWidth = -1;
            _lastVisualHeight = -1;
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            _lastVisible = null;
            if (_vulkan != null)
            {
                await _vulkan.DisposeAsync().ConfigureAwait(true);
                _vulkan = null;
            }
        }
    }
}
