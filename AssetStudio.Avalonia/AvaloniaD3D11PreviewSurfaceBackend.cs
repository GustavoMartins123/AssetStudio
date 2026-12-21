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
    private ICompositionGpuInterop? _interop = interop;
    private CompositionDrawingSurface? _surface = surface;
    private CompositionSurfaceVisual? _visual = visual;

    public bool IsReady => _interop is { IsLost: false } && _surface != null;

    public IImportedGpuResource ImportImage(
        IPlatformHandle handle,
        PlatformGraphicsExternalImageProperties properties) =>
        new AvaloniaImportedD3D11Image(
            (_interop ?? throw new ObjectDisposedException(nameof(PreviewGpuSurface)))
                .ImportImage(handle, properties));

    public Task UpdateWithKeyedMutexAsync(IImportedGpuResource image, uint acquireIndex, uint releaseIndex) =>
        (_surface ?? throw new ObjectDisposedException(nameof(PreviewGpuSurface)))
            .UpdateWithKeyedMutexAsync(((AvaloniaImportedD3D11Image)image).Inner, acquireIndex, releaseIndex);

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
