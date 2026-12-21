#nullable enable
using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;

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

internal sealed class AvaloniaVulkanCompositionBackend(
    Control owner,
    ICompositionGpuInterop interop,
    CompositionDrawingSurface surface,
    CompositionSurfaceVisual visual) : IVulkanCompositionBackend
{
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
