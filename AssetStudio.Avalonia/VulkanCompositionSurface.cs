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
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

internal sealed class VulkanCompositionSurface : IAsyncDisposable
{
    internal sealed class VulkanPresentDeferredTimeoutException(string message, Exception innerException)
        : TimeoutException(message, innerException);

    private static readonly TimeSpan CompositorOperationTimeout = TimeSpan.FromSeconds(2);

    private readonly Control? _owner;
    private readonly Func<(double Width, double Height)>? _boundsProvider;
    private readonly Func<double>? _renderScalingProvider;
    private IVulkanCompositionBackend? _backend;
    private readonly VulkanCompositionImports _imports = new();
    private readonly SemaphoreSlim _presentGate = new(1, 1);
    private readonly object _gateSync = new();
    private readonly Dictionary<int, Task> _timedOutSlotImports = new();
    private int _gateUsers;
    private bool _gateDisposed;
    private Task? _disposal;
    private Task? _initialization;
    private bool _disposed;
    private bool _sizeHandlerAttached;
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

    internal VulkanCompositionSurface(Control owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    internal VulkanCompositionSurface(
        IVulkanCompositionBackend backend,
        Func<(double Width, double Height)>? boundsProvider = null,
        Func<double>? renderScalingProvider = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _boundsProvider = boundsProvider;
        _renderScalingProvider = renderScalingProvider;
    }

    internal bool IsReady => !_disposed && _backend is { IsReady: true };
    internal long? AdapterLuid { get; private set; }

    internal int CachedSlotCount => _imports.CachedSlotCount;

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

    internal void Resize()
    {
        if (_disposed || _backend == null)
            return;

        double rawWidth;
        double rawHeight;
        if (_owner != null)
        {
            rawWidth = _owner.Bounds.Width;
            rawHeight = _owner.Bounds.Height;
            if (!double.IsFinite(rawWidth) || !double.IsFinite(rawHeight) || rawWidth <= 0 || rawHeight <= 0)
            {
                return;
            }
        }
        else if (_boundsProvider != null)
        {
            (rawWidth, rawHeight) = _boundsProvider();
        }
        else
        {
            return;
        }

        var (offsetX, offsetY, width, height, matchedHost) = PreviewGpuSurface.ComputeAspectPreservingVisualBounds(
            rawWidth,
            rawHeight,
            GetCurrentRenderScaling(),
            _presentedPixelWidth,
            _presentedPixelHeight,
            _presentedRenderScaling,
            _presentedSettledWidth,
            _presentedSettledHeight,
            minDimension: 1.0);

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
        _backend.SetVisualBounds(offsetX, offsetY, width, height);
    }

    internal Task InitializeAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _initialization ??= InitializeCoreAsync();
    }

    private async Task InitializeCoreAsync()
    {
        if (_disposed || _owner == null || !_owner.IsAttachedToVisualTree())
            throw new InvalidOperationException("The Vulkan composition surface is detached.");
        var visual = ElementComposition.GetElementVisual(_owner)
            ?? throw new InvalidOperationException("The Vulkan composition surface has no compositor.");
        var compositor = visual.Compositor;
        var interop = await compositor.TryGetCompositionGpuInterop();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_owner.IsAttachedToVisualTree() || ElementComposition.GetElementVisual(_owner)?.Compositor != compositor)
            throw new InvalidOperationException("The Vulkan composition owner changed during initialization.");
        if (interop == null || interop.IsLost)
            throw new PlatformNotSupportedException("The compositor has no Vulkan GPU interop.");
        if (interop.DeviceLuid is { Length: 8 } luid && BitConverter.ToInt64(luid) is not 0)
            AdapterLuid = BitConverter.ToInt64(luid);
        if (!interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle)
            && !interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor))
            throw new PlatformNotSupportedException("The compositor cannot import Vulkan external images.");
        if (!interop.SupportedSemaphoreTypes.Contains(KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaqueNtHandle)
            && !interop.SupportedSemaphoreTypes.Contains(KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaquePosixFileDescriptor))
            throw new PlatformNotSupportedException("The compositor cannot import Vulkan external semaphores.");
        var surfaceVisual = compositor.CreateSurfaceVisual();
        var surface = compositor.CreateDrawingSurface();
        _backend = new AvaloniaVulkanCompositionBackend(_owner, interop, surface, surfaceVisual);
        try
        {
            surfaceVisual.Surface = surface;
            _owner.SizeChanged += Owner_SizeChanged;
            _sizeHandlerAttached = true;
            Resize();
            ElementComposition.SetElementChildVisual(_owner, surfaceVisual);
        }
        catch
        {
            DetachBackend();
            throw;
        }
    }

    private void Owner_SizeChanged(object? sender, SizeChangedEventArgs e) => Resize();

    internal void SetVisible(bool visible)
    {
        if (!visible)
        {
            _visibilityEpoch++;
        }
        if (_backend == null || _lastVisible == visible)
            return;
        _lastVisible = visible;
        _backend.SetVisualOpacity(visible ? 1f : 0f);
    }

    internal void InvalidatePendingPresents() => SetVisible(false);

    internal Task<bool> PresentAsync(
        VulkanZeroCopyFramePacket packet,
        Func<VulkanZeroCopyFramePacket, Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)>> export,
        Func<VulkanZeroCopyFramePacket, bool, Task> complete,
        Func<bool>? isCurrent = null,
        Func<bool>? isSuperseded = null) =>
        PresentCoreAsync(packet, new VulkanPresentationSource(export, complete), isCurrent, isSuperseded);

    internal Task<bool> PresentMeshAsync(
        VulkanZeroCopyFramePacket packet, VulkanPreviewDevice device, VulkanZeroCopyPresentRing ring) =>
        PresentCoreAsync(packet, new VulkanPresentationSource(device, ring));

    private async Task<bool> PresentCoreAsync(
        VulkanZeroCopyFramePacket packet, VulkanPresentationSource source,
        Func<bool>? isCurrent = null, Func<bool>? isSuperseded = null)
    {
        long startEpoch = _visibilityEpoch;
        bool signaled = false;
        bool deferCompletion = false;
        bool entered = false;
        bool gateAcquired = false;
        List<VulkanCompositionImports.SlotImportCache>? detachedStale = null;
        try
        {
            if (IsStale(startEpoch, isCurrent, isSuperseded)) return false;
            if (HasTimedOutSlotImport(packet.SlotIndex)) return false;
            if (!TryAcquireGateUser()) return false;
            gateAcquired = true;
            await _presentGate.WaitAsync().ConfigureAwait(true);
            entered = true;
            if (IsStale(startEpoch, isCurrent, isSuperseded) || HasTimedOutSlotImport(packet.SlotIndex)) return false;

            if (!IsReady || packet is not { IsZeroCopy: true, UsesExternalSemaphores: true } || packet.GenerationId == 0)
                throw new InvalidOperationException("The Vulkan composition surface is unavailable.");

            var backend = _backend!;
            var entry = _imports.Lookup(packet);
            if (!entry.Matches(packet.GenerationId, packet.Width, packet.Height))
            {
                detachedStale = _imports.DetachStale(packet);
                var importValueTask = _imports.ImportAsync(backend, packet, source);
                if (importValueTask.IsCompletedSuccessfully)
                {
                    entry = importValueTask.Result;
                }
                else
                {
                    var importTask = importValueTask.AsTask();
                    try
                    {
                        entry = await importTask.WaitAsync(CompositorOperationTimeout).ConfigureAwait(true);
                    }
                    catch (TimeoutException ex)
                    {
                        deferCompletion = true;
                        SetTimedOutSlotImport(packet.SlotIndex, importTask);
                        AsyncTaskObserver.Observe(
                            RetireTimedOutImportAsync(importTask, packet, source),
                            "RetireTimedOutVulkanImport");
                        string msg = $"VulkanCompositionSurface import timed out after {CompositorOperationTimeout.TotalSeconds:F1}s: {ex.Message}";
                        Logger.Warning(msg);
                        throw new VulkanPresentDeferredTimeoutException(msg, ex);
                    }
                }
                if (IsStale(startEpoch, isCurrent, isSuperseded)) return false;
            }

            if (_presentedPixelWidth != packet.Width || _presentedPixelHeight != packet.Height)
            {
                _presentedPixelWidth = packet.Width;
                _presentedPixelHeight = packet.Height;
                _presentedSettledWidth = 0;
                _presentedSettledHeight = 0;
            }
            _presentedRenderScaling = GetCurrentRenderScaling();
            Resize();
            Task updateTask = Task.CompletedTask;
            try
            {
                updateTask = backend.UpdateWithSemaphoresAsync(entry.Image!, entry.Ready!, entry.Complete!);
                await updateTask.WaitAsync(CompositorOperationTimeout).ConfigureAwait(true);
                signaled = true;
            }
            catch (TimeoutException ex)
            {
                deferCompletion = true;
                var detachedTimedOut = DetachMatchingSlot(packet, entry, ref detachedStale);
                AsyncTaskObserver.Observe(
                    RetireTimedOutUpdateAsync(updateTask, detachedTimedOut, packet, source),
                    "RetireTimedOutVulkanUpdate");
                string msg = $"VulkanCompositionSurface semaphore update timed out after {CompositorOperationTimeout.TotalSeconds:F1}s: {ex.Message}";
                Logger.Warning(msg);
                throw new VulkanPresentDeferredTimeoutException(msg, ex);
            }
            catch
            {
                var releaseTask = _imports.ReleaseSlotAsync(packet.SlotIndex);
                try
                {
                    await releaseTask.WaitAsync(CompositorOperationTimeout).ConfigureAwait(true);
                }
                catch (TimeoutException)
                {
                    AsyncTaskObserver.Observe(releaseTask, "TimedOutVulkanReleaseSlot");
                }
                throw;
            }

            // An update already accepted by the compositor consumed the binary semaphore,
            // even when the user changed scenes or backends while it was in flight.
            if (IsStale(startEpoch, isCurrent, null)) return false;
            SetVisible(true);
            return true;
        }
        finally
        {
            try
            {
                if (!deferCompletion)
                {
                    await source.CompleteAsync(packet, signaled).ConfigureAwait(true);
                }
            }
            finally
            {
                // Publish pending disposals before ResetAsync can acquire the gate and drain them.
                try
                {
                    if (detachedStale is { Count: > 0 }) _imports.ScheduleStaleDisposals(detachedStale);
                }
                finally
                {
                    if (entered) _presentGate.Release();
                    if (gateAcquired) ReleaseGateUser();
                }
            }
        }
    }

    private List<VulkanCompositionImports.SlotImportCache>? DetachMatchingSlot(
        in VulkanZeroCopyFramePacket packet,
        in VulkanCompositionImports.SlotImportCache entry,
        ref List<VulkanCompositionImports.SlotImportCache>? otherStale)
    {
        var detached = _imports.DetachStale(packet);
        if (detached == null)
        {
            return null;
        }

        List<VulkanCompositionImports.SlotImportCache>? matching = null;
        for (int i = 0; i < detached.Count; i++)
        {
            var slot = detached[i];
            if (slot.GenerationId == entry.GenerationId && slot.Width == entry.Width && slot.Height == entry.Height)
            {
                matching ??= new List<VulkanCompositionImports.SlotImportCache>(1);
                matching.Add(slot);
            }
            else
            {
                otherStale ??= new List<VulkanCompositionImports.SlotImportCache>(2);
                otherStale.Add(slot);
            }
        }
        return matching;
    }

    private async Task RetireTimedOutUpdateAsync(
        Task updateTask,
        List<VulkanCompositionImports.SlotImportCache>? timedOutEntries,
        VulkanZeroCopyFramePacket packet,
        VulkanPresentationSource source)
    {
        bool completedSuccessfully = false;
        try
        {
            await updateTask.ConfigureAwait(true);
            completedSuccessfully = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Timed-out VulkanCompositionSurface semaphore update later faulted: {ex.Message}");
        }
        finally
        {
            try
            {
                if (timedOutEntries is { Count: > 0 })
                {
                    _imports.ScheduleStaleDisposals(timedOutEntries);
                }
            }
            finally
            {
                await source.CompleteAsync(packet, completedSuccessfully).ConfigureAwait(true);
            }
        }
    }

    private async Task RetireTimedOutImportAsync(
        Task<VulkanCompositionImports.SlotImportCache> importTask,
        VulkanZeroCopyFramePacket packet,
        VulkanPresentationSource source)
    {
        VulkanCompositionImports.SlotImportCache orphaned = default;
        bool importSucceeded = false;
        try
        {
            orphaned = await importTask.ConfigureAwait(true);
            importSucceeded = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Timed-out VulkanCompositionSurface import later faulted: {ex.Message}");
        }
        finally
        {
            try
            {
                if (importSucceeded && orphaned.HasAny)
                {
                    if (TryAcquireGateUser(allowDisposed: true))
                    {
                        bool entered = false;
                        try
                        {
                            await _presentGate.WaitAsync().ConfigureAwait(true);
                            entered = true;
                            var current = _imports.Lookup(packet);
                            if (current.Matches(orphaned.GenerationId, orphaned.Width, orphaned.Height))
                            {
                                List<VulkanCompositionImports.SlotImportCache>? otherStale = null;
                                var matching = DetachMatchingSlot(packet, orphaned, ref otherStale);
                                if (matching is { Count: > 0 }) _imports.ScheduleStaleDisposals(matching);
                                if (otherStale is { Count: > 0 }) _imports.ScheduleStaleDisposals(otherStale);
                            }
                        }
                        finally
                        {
                            if (entered) _presentGate.Release();
                            ReleaseGateUser();
                        }
                    }
                    else
                    {
                        _imports.ScheduleStaleDisposals([orphaned]);
                    }
                }
            }
            finally
            {
                try
                {
                    await source.CompleteAsync(packet, signaled: false).ConfigureAwait(true);
                }
                finally
                {
                    RemoveTimedOutSlotImport(packet.SlotIndex, importTask);
                }
            }
        }
    }

    private bool HasTimedOutSlotImport(int slotIndex)
    {
        lock (_gateSync)
        {
            return _timedOutSlotImports.ContainsKey(slotIndex);
        }
    }

    private void SetTimedOutSlotImport(int slotIndex, Task importTask)
    {
        lock (_gateSync)
        {
            _timedOutSlotImports[slotIndex] = importTask;
        }
    }

    private void RemoveTimedOutSlotImport(int slotIndex, Task importTask)
    {
        lock (_gateSync)
        {
            if (_timedOutSlotImports.TryGetValue(slotIndex, out var active) && ReferenceEquals(active, importTask))
            {
                _timedOutSlotImports.Remove(slotIndex);
            }
        }
    }

    private bool IsStale(long startEpoch, Func<bool>? isCurrent, Func<bool>? isSuperseded) =>
        _disposed || startEpoch != _visibilityEpoch || isCurrent?.Invoke() == false || isSuperseded?.Invoke() == true;

    internal async Task PresentTextureAsync(VulkanPreviewDevice device, GpuTextureHandle texture,
        int width, int height)
    {
        if (!IsReady || !texture.IsValid || width < 1 || height < 1)
            throw new InvalidOperationException("The Vulkan texture surface is unavailable.");
        bool submitted;
        long generation;
        using (device.EnterPresentationScope())
        {
            submitted = device.SubmitSharedTextureForPresent(texture);
            generation = device.GetZeroCopyGenerationId(texture);
            if (!submitted || generation == 0)
            {
                device.DiscardSharedTexturePresentation(texture);
                throw new InvalidOperationException("Vulkan texture export requires external semaphores.");
            }
        }
        var packet = new VulkanZeroCopyFramePacket(
            GenerationId: generation,
            SlotIndex: -1,
            Width: width,
            Height: height,
            Format: PreviewTextureFormat.Rgba8Unorm,
            IsZeroCopy: true,
            UsesExternalSemaphores: true,
            VulkanTexture: texture,
            FallbackRgbaPixels: null,
            FallbackReason: null,
            GpuToCpuBytesCopiedThisFrame: 0,
            FrameSequence: 0);
        await PresentCoreAsync(packet, new VulkanPresentationSource(device)).ConfigureAwait(true);
    }

    internal async Task ResetAsync()
    {
        InvalidatePendingPresents();
        if (!TryAcquireGateUser())
        {
            return;
        }
        bool entered = false;
        try
        {
            await _presentGate.WaitAsync().ConfigureAwait(true);
            entered = true;
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            await _imports.ReleaseAllImportedSlotsAsync().ConfigureAwait(true);
        }
        finally
        {
            if (entered) _presentGate.Release();
            ReleaseGateUser();
        }
    }

    public ValueTask DisposeAsync() => new(_disposal ??= DisposeCoreAsync());

    private async Task DisposeCoreAsync()
    {
        _disposed = true;
        try
        {
            InvalidatePendingPresents();
            if (TryAcquireGateUser(allowDisposed: true))
            {
                bool entered = false;
                try
                {
                    await _presentGate.WaitAsync().ConfigureAwait(true);
                    entered = true;
                    _presentedPixelWidth = 0;
                    _presentedPixelHeight = 0;
                    _presentedSettledWidth = 0;
                    _presentedSettledHeight = 0;
                    await _imports.ReleaseAllImportedSlotsAsync().ConfigureAwait(true);
                }
                finally
                {
                    if (entered) _presentGate.Release();
                    ReleaseGateUser();
                }
            }
        }
        finally
        {
            // Initialization observes _disposed after the compositor await. Settle it before
            // releasing the owner, without reporting its exception twice to the caller.
            if (_initialization is { IsCompleted: false } initializing)
                await initializing.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            DetachBackend();
            TryDisposeGate();
        }
    }

    private bool TryAcquireGateUser(bool allowDisposed = false)
    {
        lock (_gateSync)
        {
            if (_gateDisposed || (!allowDisposed && _disposed))
            {
                return false;
            }
            _gateUsers++;
            return true;
        }
    }

    private void ReleaseGateUser()
    {
        bool disposeNow = false;
        lock (_gateSync)
        {
            _gateUsers--;
            if (_disposed && !_gateDisposed && _gateUsers == 0)
            {
                _gateDisposed = true;
                disposeNow = true;
            }
        }
        if (disposeNow)
        {
            _presentGate.Dispose();
        }
    }

    private void TryDisposeGate()
    {
        bool disposeNow = false;
        lock (_gateSync)
        {
            if (_disposed && !_gateDisposed && _gateUsers == 0)
            {
                _gateDisposed = true;
                disposeNow = true;
            }
        }
        if (disposeNow)
        {
            _presentGate.Dispose();
        }
    }

    private void DetachBackend()
    {
        if (_sizeHandlerAttached && _owner != null)
        {
            _owner.SizeChanged -= Owner_SizeChanged;
            _sizeHandlerAttached = false;
        }
        var backend = _backend;
        _backend = null;
        backend?.DisposeSurface();
    }
}
