#nullable enable
using System;
using System.Linq;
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

internal sealed class PreviewGpuSurface(Decorator owner) : IAsyncDisposable
{
    private const string SharedTexture = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    private ICompositionGpuInterop? _interop;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private readonly (nint Handle, int Width, int Height, ICompositionImportedGpuImage? Image)[] _images = new (nint, int, int, ICompositionImportedGpuImage?)[2];
    private VulkanPreviewSurface? _vulkan;
    private Task _update = Task.CompletedTask;
    private bool _disposed;

    internal long? AdapterLuid { get; private set; }
    internal bool Ready => !_disposed && (_interop is { IsLost: false } || _vulkan != null);

    internal async Task InitializeAsync(ShaderPreviewBackendKind backend)
    {
        if (!owner.IsAttachedToVisualTree()) throw new InvalidOperationException("The GPU preview is detached.");
        if (backend == ShaderPreviewBackendKind.Vulkan)
        {
            _vulkan = new VulkanPreviewSurface { IsHitTestVisible = false };
            return;
        }
        if (backend != ShaderPreviewBackendKind.Direct3D11)
            throw new NotSupportedException($"No shared preview surface for {backend}.");

        var compositor = ElementComposition.GetElementVisual(owner)?.Compositor
            ?? throw new InvalidOperationException("The preview has no compositor.");
        var interop = await compositor.TryGetCompositionGpuInterop();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (interop == null || !interop.SupportedImageHandleTypes.Contains(SharedTexture) ||
            !interop.GetSynchronizationCapabilities(SharedTexture).HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex))
            throw new NotSupportedException("The compositor cannot import a synchronized Direct3D 11 texture.");

        if (interop.DeviceLuid is { Length: 8 } luid && BitConverter.ToInt64(luid) is not 0)
            AdapterLuid = BitConverter.ToInt64(luid);
        _interop = interop;
        _surface = compositor.CreateDrawingSurface();
        _visual = compositor.CreateSurfaceVisual();
        _visual.Surface = _surface;
        Resize();
        ElementComposition.SetElementChildVisual(owner, _visual);
    }

    internal void Resize()
    {
        if (_visual != null) _visual.Size = new Vector(owner.Bounds.Width, owner.Bounds.Height);
    }

    internal void SetVisible(bool visible)
    {
        if (!visible) _vulkan?.CancelPending();
        if (_visual != null) _visual.Opacity = visible ? 1 : 0;
    }

    internal Task PresentAsync(IShaderPreviewDevice device, GpuTextureHandle handle, int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (device is VulkanPreviewDevice vk && _vulkan != null)
        {
            if (owner.Child != _vulkan) owner.Child = _vulkan;
            return _vulkan.PresentAsync(vk, handle, width, height);
        }
        if (device is not D3D11PreviewDevice dx || !dx.HasKeyedMutex(handle))
            throw new InvalidOperationException("A shared Direct3D 11 texture with a keyed mutex is required.");
        return PresentAsync(dx.GetTextureSharedHandle(handle), width, height, 0);
    }

    internal async Task PresentAsync(nint handle, int width, int height, int slot)
    {
        if (_interop is not { IsLost: false } || _surface == null || _disposed)
            throw new InvalidOperationException("The Direct3D 11 preview surface is unavailable.");
        if (handle == 0 || width < 1 || height < 1 || (uint)slot >= _images.Length)
            throw new ArgumentException("Invalid shared preview texture.");
        var image = _images[slot];
        if (image.Handle != handle || image.Width != width || image.Height != height)
        {
            if (image.Image != null)
            {
                _images[slot] = default;
                await image.Image.DisposeAsync();
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
            var properties = new PlatformGraphicsExternalImageProperties
            {
                Width = width, Height = height, TopLeftOrigin = true,
                Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm
            };
            var imported = _interop.ImportImage(new PlatformHandle(handle, SharedTexture), properties);
            _images[slot] = image = (handle, width, height, imported);
        }
        Resize();
        _update = _surface.UpdateWithKeyedMutexAsync(image.Image!, 0, 0);
        await _update;
        SetVisible(true);
    }

    internal async Task ResetAsync()
    {
        SetVisible(false);
        if (_vulkan != null && owner.Child == _vulkan)
            owner.Child = null;
        if (!_update.IsCompleted) await _update;
        for (int slot = 0; slot < _images.Length; slot++)
        {
            var image = _images[slot].Image;
            _images[slot] = default;
            if (image != null) await image.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_visual != null && ElementComposition.GetElementChildVisual(owner) == _visual)
            ElementComposition.SetElementChildVisual(owner, null);
        try { await ResetAsync(); }
        finally
        {
            if (_visual != null) _visual.Surface = null;
            _surface?.Dispose();
            _visual = null;
            _surface = null;
            _interop = null;
            _vulkan = null;
        }
    }
}
