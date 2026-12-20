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

internal interface IImportedGpuResource : IAsyncDisposable
{
    Task ImportCompleted { get; }
}

internal interface IVulkanCompositionBackend
{
    bool IsReady { get; }
    IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties);
    IImportedGpuResource ImportSemaphore(IPlatformHandle handle);
    Task UpdateWithSemaphoresAsync(
        IImportedGpuResource image,
        IImportedGpuResource waitForImageSubmittedSemaphore,
        IImportedGpuResource signalImagePresentedSemaphore);
    void SetVisualSize(double width, double height);
    void SetVisualBounds(double offsetX, double offsetY, double width, double height);
    void SetVisualOpacity(float opacity);
    void DisposeSurface();
}

internal sealed class VulkanCompositionSurface : IAsyncDisposable
{
    private const int InitialSlotCapacity = 3;

    private struct SlotImportCache
    {
        public long GenerationId;
        public int Width;
        public int Height;
        public IImportedGpuResource? Image;
        public IImportedGpuResource? Ready;
        public IImportedGpuResource? Complete;

        public readonly bool Matches(long generationId, int width, int height) =>
            Image != null
            && Ready != null
            && Complete != null
            && GenerationId == generationId
            && Width == width
            && Height == height;

        public readonly bool HasAny => Image != null || Ready != null || Complete != null;
    }

    private sealed class AvaloniaImportedImage(ICompositionImportedGpuImage inner) : IImportedGpuResource
    {
        public ICompositionImportedGpuImage Inner { get; } = inner;
        public Task ImportCompleted => Inner.ImportCompleted;
        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private sealed class AvaloniaImportedSemaphore(ICompositionImportedGpuSemaphore inner) : IImportedGpuResource
    {
        public ICompositionImportedGpuSemaphore Inner { get; } = inner;
        public Task ImportCompleted => Inner.ImportCompleted;
        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private sealed class AvaloniaVulkanCompositionBackend(
        Control owner,
        ICompositionGpuInterop interop,
        CompositionDrawingSurface surface,
        CompositionSurfaceVisual visual) : IVulkanCompositionBackend
    {
        private ICompositionGpuInterop? _interop = interop;
        private CompositionDrawingSurface? _surface = surface;
        private CompositionSurfaceVisual? _visual = visual;

        public bool IsReady => _interop is { IsLost: false } && _surface != null;

        public IImportedGpuResource ImportImage(
            IPlatformHandle handle,
            PlatformGraphicsExternalImageProperties properties) =>
            new AvaloniaImportedImage(
                (_interop ?? throw new ObjectDisposedException(nameof(VulkanCompositionSurface)))
                    .ImportImage(handle, properties));

        public IImportedGpuResource ImportSemaphore(IPlatformHandle handle) =>
            new AvaloniaImportedSemaphore(
                (_interop ?? throw new ObjectDisposedException(nameof(VulkanCompositionSurface)))
                    .ImportSemaphore(handle));

        public Task UpdateWithSemaphoresAsync(
            IImportedGpuResource image,
            IImportedGpuResource waitForImageSubmittedSemaphore,
            IImportedGpuResource signalImagePresentedSemaphore) =>
            (_surface ?? throw new ObjectDisposedException(nameof(VulkanCompositionSurface)))
                .UpdateWithSemaphoresAsync(
                    ((AvaloniaImportedImage)image).Inner,
                    ((AvaloniaImportedSemaphore)waitForImageSubmittedSemaphore).Inner,
                    ((AvaloniaImportedSemaphore)signalImagePresentedSemaphore).Inner);

        public void SetVisualSize(double width, double height) => SetVisualBounds(0, 0, width, height);

        public void SetVisualBounds(double offsetX, double offsetY, double width, double height)
        {
            if (_visual != null)
            {
                _visual.Offset = new Vector3D(offsetX, offsetY, 0);
                _visual.Size = new Vector(width, height);
            }
        }

        public void SetVisualOpacity(float opacity)
        {
            if (_visual != null)
                _visual.Opacity = opacity;
        }

        public void DisposeSurface()
        {
            if (_visual != null && ElementComposition.GetElementChildVisual(owner) == _visual)
                ElementComposition.SetElementChildVisual(owner, null);
            if (_visual != null)
                _visual.Surface = null;
            _surface?.Dispose();
            _visual = null;
            _surface = null;
            _interop = null;
        }
    }

    private readonly Control? _owner;
    private readonly Func<(double Width, double Height)>? _boundsProvider;
    private readonly Func<double>? _renderScalingProvider;
    private IVulkanCompositionBackend? _backend;
    private SlotImportCache[] _slots = new SlotImportCache[InitialSlotCapacity];
    private SlotImportCache _singleTextureSlot;
    private Task _update = Task.CompletedTask;
    private readonly SemaphoreSlim _presentGate = new(1, 1);
    private readonly object _staleDisposalSync = new();
    private readonly List<Task> _pendingStaleDisposals = new();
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

    internal int CachedSlotCount
    {
        get
        {
            int count = _singleTextureSlot.HasAny ? 1 : 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].HasAny)
                    count++;
            }
            return count;
        }
    }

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
        if (_backend == null)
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

    internal async Task InitializeAsync()
    {
        if (_disposed || _owner == null || !_owner.IsAttachedToVisualTree())
            throw new InvalidOperationException("The Vulkan composition surface is detached.");
        var visual = ElementComposition.GetElementVisual(_owner)
            ?? throw new InvalidOperationException("The Vulkan composition surface has no compositor.");
        var compositor = visual.Compositor;
        var interop = await compositor.TryGetCompositionGpuInterop();
        ObjectDisposedException.ThrowIf(_disposed, this);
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
        var surface = compositor.CreateDrawingSurface();
        var surfaceVisual = compositor.CreateSurfaceVisual();
        surfaceVisual.Surface = surface;
        _backend = new AvaloniaVulkanCompositionBackend(_owner, interop, surface, surfaceVisual);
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
        ElementComposition.SetElementChildVisual(_owner, surfaceVisual);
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

    internal void InvalidatePendingPresents()
    {
        _visibilityEpoch++;
        SetVisible(false);
    }

    internal async Task<bool> PresentAsync(
        VulkanZeroCopyFramePacket packet,
        Func<VulkanZeroCopyFramePacket, Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)>> export,
        Func<VulkanZeroCopyFramePacket, bool, Task> complete,
        Func<bool>? isCurrent = null,
        Func<bool>? isSuperseded = null)
    {
        long startEpoch = _visibilityEpoch;
        if ((isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
        {
            await complete(packet, false).ConfigureAwait(true);
            return false;
        }
        List<SlotImportCache>? detachedStale = null;
        await _presentGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (startEpoch != _visibilityEpoch || (isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
            {
                await complete(packet, false).ConfigureAwait(true);
                return false;
            }
            if (!IsReady || packet is not { IsZeroCopy: true, UsesExternalSemaphores: true } || packet.GenerationId == 0)
                throw new InvalidOperationException("The Vulkan composition surface is unavailable.");
            if (!_update.IsCompletedSuccessfully)
            {
                try
                {
                    await _update.ConfigureAwait(true);
                }
                catch
                {
                    await ReleaseAllImportedSlotsAsync().ConfigureAwait(true);
                    throw;
                }
            }
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (startEpoch != _visibilityEpoch || (isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
            {
                await complete(packet, false).ConfigureAwait(true);
                return false;
            }

            var backend = _backend ?? throw new InvalidOperationException("The Vulkan composition surface is unavailable.");
            int slotIndex = packet.SlotIndex;
            if (slotIndex >= _slots.Length)
            {
                Array.Resize(ref _slots, slotIndex + 1);
            }

            SlotImportCache cached = slotIndex >= 0 ? _slots[slotIndex] : _singleTextureSlot;
            IImportedGpuResource image;
            IImportedGpuResource ready;
            IImportedGpuResource completeSem;

            if (cached.Matches(packet.GenerationId, packet.Width, packet.Height))
            {
                image = cached.Image!;
                ready = cached.Ready!;
                completeSem = cached.Complete!;
            }
            else
            {
                // Detach stale slots immediately (without blocking on DisposeAsync) so the new frame imports & presents first.
                if (slotIndex >= 0)
                {
                    detachedStale = DetachMismatchedOrTargetSlots(slotIndex, packet.Width, packet.Height);
                }
                else if (_singleTextureSlot.HasAny)
                {
                    detachedStale = [_singleTextureSlot];
                    _singleTextureSlot = default;
                }

                ObjectDisposedException.ThrowIf(_disposed, this);
                var result = await export(packet).ConfigureAwait(true);
                var info = result.ExportInfo;
                if (!result.Success || !info.IsValid)
                {
                    VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref info);
                    throw new InvalidOperationException("Vulkan did not export a valid presentation image.");
                }
                if (!info.HasReadySemaphore || !info.HasCompleteSemaphore ||
                    !VulkanZeroCopyHandleTracker.IsValidHandle(info.HandleType, info.ReadySemaphoreHandle) ||
                    !VulkanZeroCopyHandleTracker.IsValidHandle(info.HandleType, info.CompleteSemaphoreHandle))
                {
                    VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref info);
                    throw new InvalidOperationException("Vulkan did not export the presentation semaphores.");
                }

                bool memoryTransferred = false;
                bool readyTransferred = false;
                bool completeTransferred = false;
                IImportedGpuResource? importedImage = null;
                IImportedGpuResource? importedReady = null;
                IImportedGpuResource? importedComplete = null;
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    string imageType = GetImageHandleType(info.HandleType);
                    string semaphoreType = GetSemaphoreHandleType(info.HandleType);
                    var properties = new PlatformGraphicsExternalImageProperties
                    {
                        Width = info.Width,
                        Height = info.Height,
                        Format = info.Format == PreviewTextureFormat.Bgra8Unorm
                            ? PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm
                            : PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                        MemorySize = info.AllocationSize,
                        MemoryOffset = info.MemoryOffset,
                        TopLeftOrigin = true
                    };
                    importedImage = backend.ImportImage(new PlatformHandle(info.MemoryHandle, imageType), properties);
                    await importedImage.ImportCompleted.ConfigureAwait(true);
                    memoryTransferred = true;

                    importedReady = backend.ImportSemaphore(new PlatformHandle(info.ReadySemaphoreHandle, semaphoreType));
                    await importedReady.ImportCompleted.ConfigureAwait(true);
                    readyTransferred = true;

                    importedComplete = backend.ImportSemaphore(new PlatformHandle(info.CompleteSemaphoreHandle, semaphoreType));
                    await importedComplete.ImportCompleted.ConfigureAwait(true);
                    completeTransferred = true;

                    VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                        ref info, memoryTransferred, readyTransferred, completeTransferred);
                    ObjectDisposedException.ThrowIf(_disposed, this);

                    var entry = new SlotImportCache
                    {
                        GenerationId = packet.GenerationId,
                        Width = info.Width,
                        Height = info.Height,
                        Image = importedImage,
                        Ready = importedReady,
                        Complete = importedComplete
                    };
                    if (slotIndex >= 0)
                    {
                        _slots[slotIndex] = entry;
                    }
                    else
                    {
                        _singleTextureSlot = entry;
                    }

                    image = importedImage;
                    ready = importedReady;
                    completeSem = importedComplete;
                }
                catch
                {
                    VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                        ref info, memoryTransferred, readyTransferred, completeTransferred);
                    await DisposeImportedTupleAsync(importedImage, importedReady, importedComplete).ConfigureAwait(true);
                    throw;
                }
            }

            if (startEpoch != _visibilityEpoch || (isCurrent != null && !isCurrent()) || (isSuperseded != null && isSuperseded()))
            {
                await complete(packet, false).ConfigureAwait(true);
                return false;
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
            _update = backend.UpdateWithSemaphoresAsync(image, ready, completeSem);
            try
            {
                await _update.ConfigureAwait(true);
                bool stillCurrent = startEpoch == _visibilityEpoch && (isCurrent == null || isCurrent());
                if (stillCurrent)
                {
                    SetVisible(true);
                }
                await complete(packet, true).ConfigureAwait(true);
                return stillCurrent;
            }
            catch
            {
                // If presentation failed or faulted, reset _update so subsequent frames can recover
                // cleanly, and dispose this slot so fresh handles are re-imported next time.
                _update = Task.CompletedTask;
                await ReleaseSlotAsync(slotIndex).ConfigureAwait(true);
                await complete(packet, false).ConfigureAwait(true);
                throw;
            }
        }
        finally
        {
            _presentGate.Release();
            if (detachedStale is { Count: > 0 })
            {
                ScheduleStaleDisposals(detachedStale);
            }
        }
    }

    internal async Task PresentTextureAsync(VulkanPreviewDevice device, GpuTextureHandle texture,
        int width, int height)
    {
        if (!IsReady || !texture.IsValid || width < 1 || height < 1)
            throw new InvalidOperationException("The Vulkan texture surface is unavailable.");
        bool submitted;
        long generation;
        using (device.EnterContextScope())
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
        try
        {
            await PresentAsync(
                packet,
                _ =>
                {
                    using var scope = device.EnterContextScope();
                    bool ok = device.TryExportTextureZeroCopy(texture, out var exported);
                    return Task.FromResult((ok, exported));
                },
                (_, signaled) =>
                {
                    using var scope = device.EnterContextScope();
                    if (signaled) device.CompleteSharedTexturePresent(texture, true);
                    else device.DiscardSharedTexturePresentation(texture);
                    return Task.CompletedTask;
                }).ConfigureAwait(true);
        }
        catch
        {
            using var scope = device.EnterContextScope();
            device.DiscardSharedTexturePresentation(texture);
            throw;
        }
    }

    internal async Task ResetAsync()
    {
        await _presentGate.WaitAsync().ConfigureAwait(true);
        try
        {
            SetVisible(false);
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            if (!_update.IsCompletedSuccessfully)
            {
                try
                {
                    await _update.ConfigureAwait(true);
                }
                catch
                {
                }
                _update = Task.CompletedTask;
            }
        }
        finally
        {
            SetVisible(false);
            try
            {
                await ReleaseAllImportedSlotsAsync().ConfigureAwait(true);
            }
            finally
            {
                _presentGate.Release();
            }
        }

        await DrainPendingStaleDisposalsAsync().ConfigureAwait(true);
    }

    private List<SlotImportCache>? DetachMismatchedOrTargetSlots(int targetSlotIndex, int width, int height)
    {
        List<SlotImportCache>? detached = null;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].HasAny)
                continue;
            if (i == targetSlotIndex || _slots[i].Width != width || _slots[i].Height != height)
            {
                detached ??= new List<SlotImportCache>(4);
                detached.Add(_slots[i]);
                _slots[i] = default;
            }
        }
        return detached;
    }

    private void ScheduleStaleDisposals(List<SlotImportCache> detachedSlots)
    {
        List<Task>? asyncTasks = null;
        for (int i = 0; i < detachedSlots.Count; i++)
        {
            var old = detachedSlots[i];
            TryStartDisposeResource(old.Image, ref asyncTasks);
            TryStartDisposeResource(old.Ready, ref asyncTasks);
            TryStartDisposeResource(old.Complete, ref asyncTasks);
        }

        if (asyncTasks is not { Count: > 0 })
        {
            return;
        }

        Task combined = Task.WhenAll(asyncTasks);
        lock (_staleDisposalSync)
        {
            _pendingStaleDisposals.Add(combined);
        }

        _ = combined.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                var self = (VulkanCompositionSurface)state!;
                lock (self._staleDisposalSync)
                {
                    self._pendingStaleDisposals.Remove(completed);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void TryStartDisposeResource(IImportedGpuResource? resource, ref List<Task>? asyncTasks)
    {
        if (resource == null)
        {
            return;
        }

        try
        {
            var vt = resource.DisposeAsync();
            if (!vt.IsCompletedSuccessfully)
            {
                asyncTasks ??= new List<Task>(6);
                asyncTasks.Add(vt.AsTask());
            }
        }
        catch
        {
        }
    }

    private async Task DrainPendingStaleDisposalsAsync()
    {
        Task[]? pending;
        lock (_staleDisposalSync)
        {
            if (_pendingStaleDisposals.Count == 0)
            {
                return;
            }
            pending = _pendingStaleDisposals.ToArray();
            _pendingStaleDisposals.Clear();
        }

        try
        {
            await Task.WhenAll(pending).ConfigureAwait(true);
        }
        catch
        {
        }
    }

    private async Task ReleaseSingleTextureSlotAsync()
    {
        if (!_singleTextureSlot.HasAny)
            return;
        var old = _singleTextureSlot;
        _singleTextureSlot = default;
        await DisposeImportedTupleAsync(old.Image, old.Ready, old.Complete).ConfigureAwait(true);
    }

    private async Task ReleaseSlotAsync(int slotIndex)
    {
        if (slotIndex < 0)
        {
            await ReleaseSingleTextureSlotAsync().ConfigureAwait(true);
            return;
        }

        if ((uint)slotIndex < (uint)_slots.Length && _slots[slotIndex].HasAny)
        {
            var old = _slots[slotIndex];
            _slots[slotIndex] = default;
            await DisposeImportedTupleAsync(old.Image, old.Ready, old.Complete).ConfigureAwait(true);
        }
    }

    private async Task ReleaseAllImportedSlotsAsync()
    {
        await ReleaseSingleTextureSlotAsync().ConfigureAwait(true);
        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].HasAny)
                continue;
            var old = _slots[i];
            _slots[i] = default;
            await DisposeImportedTupleAsync(old.Image, old.Ready, old.Complete).ConfigureAwait(true);
        }
    }

    private static async Task DisposeImportedTupleAsync(
        IImportedGpuResource? image,
        IImportedGpuResource? ready,
        IImportedGpuResource? complete)
    {
        if (image != null) await image.DisposeAsync().ConfigureAwait(true);
        if (ready != null) await ready.DisposeAsync().ConfigureAwait(true);
        if (complete != null) await complete.DisposeAsync().ConfigureAwait(true);
    }

    private static string GetImageHandleType(PreviewZeroCopyHandleType type) => type switch
    {
        PreviewZeroCopyHandleType.VulkanOpaqueWin32 => KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle,
        PreviewZeroCopyHandleType.VulkanOpaqueFd => KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaquePosixFileDescriptor,
        _ => throw new NotSupportedException($"Unsupported Vulkan handle type {type}.")
    };

    private static string GetSemaphoreHandleType(PreviewZeroCopyHandleType type) => type switch
    {
        PreviewZeroCopyHandleType.VulkanOpaqueWin32 => KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaqueNtHandle,
        PreviewZeroCopyHandleType.VulkanOpaqueFd => KnownPlatformGraphicsExternalSemaphoreHandleTypes.VulkanOpaquePosixFileDescriptor,
        _ => throw new NotSupportedException($"Unsupported Vulkan semaphore handle type {type}.")
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await ResetAsync().ConfigureAwait(true); }
        finally
        {
            if (_sizeHandlerAttached && _owner != null)
            {
                _owner.SizeChanged -= Owner_SizeChanged;
                _sizeHandlerAttached = false;
            }
            _backend?.DisposeSurface();
            _backend = null;
            _lastVisualOffsetX = double.NaN;
            _lastVisualOffsetY = double.NaN;
            _lastVisualWidth = -1;
            _lastVisualHeight = -1;
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            _lastVisible = null;
        }
    }
}
