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

internal interface ID3D11PreviewSurfaceBackend
{
    bool IsReady { get; }
    IImportedGpuResource ImportImage(IPlatformHandle handle, PlatformGraphicsExternalImageProperties properties);
    Task UpdateWithKeyedMutexAsync(IImportedGpuResource image, uint acquireIndex, uint releaseIndex);
    void SetVisualSize(double width, double height);
    void SetVisualBounds(double offsetX, double offsetY, double width, double height);
    void SetVisualOpacity(float opacity);
    void DisposeSurface();
}

internal sealed class AvaloniaImportedD3D11Image(ICompositionImportedGpuImage inner) : IImportedGpuResource
{
    public ICompositionImportedGpuImage Inner { get; } = inner;
    public Task ImportCompleted => Inner.ImportCompleted;
    public ValueTask DisposeAsync() => Inner.DisposeAsync();
}

internal sealed class AvaloniaD3D11PreviewSurfaceBackend(
    Control owner,
    ICompositionGpuInterop interop,
    CompositionDrawingSurface surface,
    CompositionSurfaceVisual visual) : ID3D11PreviewSurfaceBackend
{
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
                throw new ObjectDisposedException(nameof(PreviewGpuSurface));
            activeInterop = _interop;
        }
        return new AvaloniaImportedD3D11Image(activeInterop.ImportImage(handle, properties));
    }

    public Task UpdateWithKeyedMutexAsync(IImportedGpuResource image, uint acquireIndex, uint releaseIndex)
    {
        CompositionDrawingSurface activeSurface;
        lock (_gate)
        {
            if (_disposed || _surface == null)
                throw new ObjectDisposedException(nameof(PreviewGpuSurface));
            activeSurface = _surface;
            _inFlightUpdates++;
        }

        Task updateTask;
        try
        {
            updateTask = activeSurface.UpdateWithKeyedMutexAsync(
                ((AvaloniaImportedD3D11Image)image).Inner, acquireIndex, releaseIndex);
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
