#nullable enable
using System;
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

internal sealed class VulkanCompositionSurface(Control owner) : IAsyncDisposable
{
    private ICompositionGpuInterop? _interop;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private ICompositionImportedGpuImage? _image;
    private ICompositionImportedGpuSemaphore? _ready;
    private ICompositionImportedGpuSemaphore? _complete;
    private Task _update = Task.CompletedTask;
    private readonly SemaphoreSlim _presentGate = new(1, 1);
    private bool _disposed;
    private int _slotIndex = -1;
    private long _generation;
    private int _imageWidth;
    private int _imageHeight;
    private bool _sizeHandlerAttached;

    internal bool IsReady => !_disposed && _interop is { IsLost: false } && _surface != null;
    internal long? AdapterLuid { get; private set; }

    internal void Resize()
    {
        if (_visual != null)
            _visual.Size = new Vector(Math.Max(1, owner.Bounds.Width), Math.Max(1, owner.Bounds.Height));
    }

    internal async Task InitializeAsync()
    {
        if (_disposed || !owner.IsAttachedToVisualTree())
            throw new InvalidOperationException("The Vulkan composition surface is detached.");
        var visual = ElementComposition.GetElementVisual(owner)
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
        _interop = interop;
        _surface = compositor.CreateDrawingSurface();
        _visual = compositor.CreateSurfaceVisual();
        _visual.Surface = _surface;
        owner.SizeChanged += Owner_SizeChanged;
        _sizeHandlerAttached = true;
        Resize();
        ElementComposition.SetElementChildVisual(owner, _visual);
    }

    private void Owner_SizeChanged(object? sender, SizeChangedEventArgs e) => Resize();

    internal void SetVisible(bool visible)
    {
        if (_visual != null)
            _visual.Opacity = visible ? 1 : 0;
    }

    internal async Task PresentAsync(
        VulkanZeroCopyFramePacket packet,
        Func<VulkanZeroCopyFramePacket, Task<(bool Success, PreviewZeroCopyExportInfo ExportInfo)>> export,
        Func<VulkanZeroCopyFramePacket, bool, Task> complete)
    {
        await _presentGate.WaitAsync().ConfigureAwait(true);
        try
        {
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
                    await ReleaseImportedObjectsAsync(releaseImage: true).ConfigureAwait(true);
                    throw;
                }
            }
            ObjectDisposedException.ThrowIf(_disposed, this);
            bool reuseImage = _image != null && _slotIndex == packet.SlotIndex &&
                _generation == packet.GenerationId && _imageWidth == packet.Width &&
                _imageHeight == packet.Height;
            await ReleaseImportedObjectsAsync(releaseImage: !reuseImage).ConfigureAwait(true);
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
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                string semaphoreType = GetSemaphoreHandleType(info.HandleType);
                if (!reuseImage)
                {
                    string imageType = GetImageHandleType(info.HandleType);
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
                    _image = _interop!.ImportImage(new PlatformHandle(info.MemoryHandle, imageType), properties);
                    await _image.ImportCompleted.ConfigureAwait(true);
                    memoryTransferred = true;
                }
                else
                {
                    VulkanZeroCopyHandleTracker.CloseNativeHandle(info.HandleType, info.MemoryHandle);
                    info = info with
                    {
                        MemoryHandle = info.HandleType is PreviewZeroCopyHandleType.VulkanOpaqueFd
                            or PreviewZeroCopyHandleType.VulkanDmaBufFd ? -1 : 0
                    };
                }
                _ready = _interop!.ImportSemaphore(new PlatformHandle(info.ReadySemaphoreHandle, semaphoreType));
                await _ready!.ImportCompleted.ConfigureAwait(true);
                readyTransferred = true;
                _complete = _interop!.ImportSemaphore(new PlatformHandle(info.CompleteSemaphoreHandle, semaphoreType));
                await _complete!.ImportCompleted.ConfigureAwait(true);
                completeTransferred = true;
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                    ref info, memoryTransferred, readyTransferred, completeTransferred);
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
            catch
            {
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(
                    ref info, memoryTransferred, readyTransferred, completeTransferred);
                await ReleaseImportedObjectsAsync(releaseImage: true).ConfigureAwait(true);
                throw;
            }
            _slotIndex = packet.SlotIndex;
            _generation = packet.GenerationId;
            _imageWidth = info.Width;
            _imageHeight = info.Height;
            Resize();
            if (_surface == null || _image == null || _ready == null || _complete == null)
                throw new InvalidOperationException("Vulkan presentation semaphores were not imported.");
            _update = _surface.UpdateWithSemaphoresAsync(_image, _ready, _complete);
            try
            {
                await _update.ConfigureAwait(true);
                SetVisible(true);
                await complete(packet, true).ConfigureAwait(true);
            }
            catch
            {
                await complete(packet, false).ConfigureAwait(true);
                throw;
            }
        }
        finally
        {
            _presentGate.Release();
        }
    }

    internal async Task PresentTextureAsync(VulkanPreviewDevice device, GpuTextureHandle texture,
        int width, int height)
    {
        if (!IsReady || !texture.IsValid || width < 1 || height < 1)
            throw new InvalidOperationException("The Vulkan texture surface is unavailable.");
        PreviewZeroCopyExportInfo info;
        bool submitted;
        long generation;
        using (device.EnterContextScope())
        {
            submitted = device.SubmitSharedTextureForPresent(texture);
            generation = device.GetZeroCopyGenerationId(texture);
            if (!submitted || generation == 0 || !device.TryExportTextureZeroCopy(texture, out info))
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
                _ => Task.FromResult((true, info)),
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
            if (!_update.IsCompletedSuccessfully)
                await _update.ConfigureAwait(true);
        }
        finally
        {
            SetVisible(false);
            _slotIndex = -1;
            _generation = 0;
            _imageWidth = 0;
            _imageHeight = 0;
            try
            {
                await ReleaseImportedObjectsAsync(releaseImage: true).ConfigureAwait(true);
            }
            finally
            {
                _presentGate.Release();
            }
        }
    }

    private async Task ReleaseImportedObjectsAsync(bool releaseImage)
    {
        var image = _image;
        var ready = _ready;
        var complete = _complete;
        if (releaseImage)
            _image = null;
        _ready = null;
        _complete = null;
        if (releaseImage && image != null) await image.DisposeAsync();
        if (ready != null) await ready.DisposeAsync();
        if (complete != null) await complete.DisposeAsync();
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
        try { await ResetAsync(); }
        finally
        {
            if (_sizeHandlerAttached)
            {
                owner.SizeChanged -= Owner_SizeChanged;
                _sizeHandlerAttached = false;
            }
            if (_visual != null && ElementComposition.GetElementChildVisual(owner) == _visual)
                ElementComposition.SetElementChildVisual(owner, null);
            if (_visual != null) _visual.Surface = null;
            _surface?.Dispose();
            _visual = null;
            _surface = null;
            _interop = null;
        }
    }
}
