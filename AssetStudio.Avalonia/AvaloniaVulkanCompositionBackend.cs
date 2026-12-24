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

    private readonly object _gate = new();
    private ICompositionGpuInterop? _interop = interop;
    private CompositionDrawingSurface? _surface = surface;
    private CompositionSurfaceVisual? _visual = visual;
    private CompositionDrawingSurface? _pendingSurfaceDispose;
    private int _inFlightUpdates;
    private bool _disposed;

    public bool IsReady
    {
        get
        {
            lock (_gate)
                return !_disposed && _interop is { IsLost: false } && _surface != null;
        }
    }

    public IImportedGpuResource ImportImage(
        IPlatformHandle handle,
        PlatformGraphicsExternalImageProperties properties)
    {
        ICompositionGpuInterop activeInterop;
        lock (_gate)
        {
            if (_disposed || _interop == null)
                throw new ObjectDisposedException(nameof(VulkanCompositionSurface));
            activeInterop = _interop;
        }
        return new AvaloniaImportedImage(activeInterop.ImportImage(handle, properties));
    }

    public IImportedGpuResource ImportSemaphore(IPlatformHandle handle)
    {
        ICompositionGpuInterop activeInterop;
        lock (_gate)
        {
            if (_disposed || _interop == null)
                throw new ObjectDisposedException(nameof(VulkanCompositionSurface));
            activeInterop = _interop;
        }
        return new AvaloniaImportedSemaphore(activeInterop.ImportSemaphore(handle));
    }

    public Task UpdateWithSemaphoresAsync(
        IImportedGpuResource image,
        IImportedGpuResource waitForImageSubmittedSemaphore,
        IImportedGpuResource signalImagePresentedSemaphore)
    {
        CompositionDrawingSurface activeSurface;
        lock (_gate)
        {
            if (_disposed || _surface == null)
                throw new ObjectDisposedException(nameof(VulkanCompositionSurface));
            activeSurface = _surface;
            _inFlightUpdates++;
        }

        Task updateTask;
        try
        {
            updateTask = activeSurface.UpdateWithSemaphoresAsync(
                ((AvaloniaImportedImage)image).Inner,
                ((AvaloniaImportedSemaphore)waitForImageSubmittedSemaphore).Inner,
                ((AvaloniaImportedSemaphore)signalImagePresentedSemaphore).Inner);
        }
        catch
        {
            CompleteInFlightUpdate();
            throw;
        }
        return TrackUpdateAsync(updateTask);
    }

    private async Task TrackUpdateAsync(Task updateTask)
    {
        try
        {
            await updateTask.ConfigureAwait(true);
        }
        finally
        {
            CompleteInFlightUpdate();
        }
    }

    private void CompleteInFlightUpdate()
    {
        CompositionDrawingSurface? toDispose = null;
        lock (_gate)
        {
            _inFlightUpdates--;
            if (_disposed && _inFlightUpdates == 0)
            {
                toDispose = _pendingSurfaceDispose;
                _pendingSurfaceDispose = null;
            }
        }
        toDispose?.Dispose();
    }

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
        _visual = null;

        CompositionDrawingSurface? disposeNow = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _interop = null;
            if (_inFlightUpdates == 0)
            {
                disposeNow = _surface;
            }
            else
            {
                _pendingSurfaceDispose = _surface;
            }
            _surface = null;
        }
        disposeNow?.Dispose();
    }
}
