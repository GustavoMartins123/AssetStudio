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

internal sealed class PreviewGpuSurface : IAsyncDisposable
{
    private const string SharedTexture = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;
    private const int InitialSlotCapacity = 3;

    private sealed class AvaloniaImportedD3D11Image(ICompositionImportedGpuImage inner) : IImportedGpuResource
    {
        public ICompositionImportedGpuImage Inner { get; } = inner;
        public Task ImportCompleted => Inner.ImportCompleted;
        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private sealed class AvaloniaD3D11PreviewSurfaceBackend(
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

    private readonly Control? _owner;
    private readonly Func<(double Width, double Height)>? _boundsProvider;
    private readonly Func<double>? _renderScalingProvider;
    private ID3D11PreviewSurfaceBackend? _d3d11Backend;
    private (nint Handle, int Width, int Height, IImportedGpuResource? Image)[] _images =
        new (nint, int, int, IImportedGpuResource?)[InitialSlotCapacity];
    private VulkanCompositionSurface? _vulkan;
    private Task _update = Task.CompletedTask;
    private readonly SemaphoreSlim _presentGate = new(1, 1);
    private readonly object _staleDisposalSync = new();
    private readonly List<Task> _pendingStaleDisposals = new();
    private ShaderPreviewBackendKind? _backendKind;
    private bool _sizeHandlerAttached;
    private bool _disposed;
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

    internal PreviewGpuSurface(Control owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    internal PreviewGpuSurface(
        ID3D11PreviewSurfaceBackend backend,
        Func<(double Width, double Height)>? boundsProvider = null,
        Func<double>? renderScalingProvider = null)
    {
        _d3d11Backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _backendKind = ShaderPreviewBackendKind.Direct3D11;
        _boundsProvider = boundsProvider;
        _renderScalingProvider = renderScalingProvider;
    }

    internal long? AdapterLuid { get; private set; }
    internal ShaderPreviewBackendKind? BackendKind => _backendKind;
    internal bool Ready => !_disposed && (_d3d11Backend is { IsReady: true } || _vulkan is { IsReady: true });
    internal int SlotCapacity => _images.Length;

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

    internal async Task InitializeAsync(ShaderPreviewBackendKind backend)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owner == null || !_owner.IsAttachedToVisualTree()) throw new InvalidOperationException("The GPU preview is detached.");
        if (backend == ShaderPreviewBackendKind.Vulkan)
        {
            var vulkan = new VulkanCompositionSurface(_owner);
            _vulkan = vulkan;
            _backendKind = backend;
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
                    _backendKind = null;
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
        if (interop == null || !interop.SupportedImageHandleTypes.Contains(SharedTexture) ||
            !interop.GetSynchronizationCapabilities(SharedTexture).HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex))
            throw new NotSupportedException("The compositor cannot import a synchronized Direct3D 11 texture.");

        if (interop.DeviceLuid is { Length: 8 } luid && BitConverter.ToInt64(luid) is not 0)
            AdapterLuid = BitConverter.ToInt64(luid);
        _backendKind = backend;
        var surface = compositor.CreateDrawingSurface();
        var visual = compositor.CreateSurfaceVisual();
        visual.Surface = surface;
        _d3d11Backend = new AvaloniaD3D11PreviewSurfaceBackend(_owner, interop, surface, visual);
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
        Func<bool>? isSuperseded = null) =>
        PresentAsync(handle, width, height, slot, isCurrent, isSuperseded);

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
        Func<bool>? isSuperseded = null)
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
                try
                {
                    await imported.ImportCompleted.ConfigureAwait(true);
                }
                catch
                {
                    try { await imported.DisposeAsync().ConfigureAwait(true); } catch { }
                    throw;
                }
                ObjectDisposedException.ThrowIf(_disposed, this);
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
            _update = backend.UpdateWithKeyedMutexAsync(image.Image!, 0, 0);
            try
            {
                await _update.ConfigureAwait(true);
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

            bool stillCurrent = startEpoch == _visibilityEpoch && (isCurrent == null || isCurrent());
            if (stillCurrent)
            {
                SetVisible(true);
                return true;
            }
            return false;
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

    private void ScheduleStaleDisposals(List<IImportedGpuResource> staleResources)
    {
        List<Task>? asyncTasks = null;
        for (int i = 0; i < staleResources.Count; i++)
        {
            try
            {
                var vt = staleResources[i].DisposeAsync();
                if (!vt.IsCompletedSuccessfully)
                {
                    asyncTasks ??= new List<Task>(staleResources.Count);
                    asyncTasks.Add(vt.AsTask());
                }
            }
            catch
            {
            }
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
                var self = (PreviewGpuSurface)state!;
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

    internal async Task ResetAsync()
    {
        SetVisible(false);
        if (_vulkan != null)
        {
            await _vulkan.ResetAsync().ConfigureAwait(true);
            return;
        }
        await _presentGate.WaitAsync().ConfigureAwait(true);
        try
        {
            _presentedPixelWidth = 0;
            _presentedPixelHeight = 0;
            _presentedSettledWidth = 0;
            _presentedSettledHeight = 0;
            if (!_update.IsCompleted)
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
            for (int slot = 0; slot < _images.Length; slot++)
            {
                var image = _images[slot].Image;
                _images[slot] = default;
                if (image != null) await image.DisposeAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            _presentGate.Release();
        }

        await DrainPendingStaleDisposalsAsync().ConfigureAwait(true);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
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
            _backendKind = null;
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
