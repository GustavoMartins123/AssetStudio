#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;

namespace AssetStudio.Avalonia.ViewModels;

public sealed class ShaderPreviewViewModel : ViewModelBase, IDisposable
{
    private readonly Action<Action> _dispatchToUi;
    private IShaderPreviewRendererFactory _rendererFactory;
    private readonly AsyncPreviewRequestCoordinator _requests = new();
    private SharedPreviewDevicePool? _devicePool;
    private bool _ownsDevicePool;
    private ShaderPreviewSceneCache? _sceneCache;
    private Func<CancellationToken, ShaderPreviewScene>? _prepare;
    private ShaderPreviewScene? _scene;
    private ShaderPreviewScene? _baseScene;
    private IShaderPreviewRenderer? _renderer;
    private ShaderPreviewCamera _camera;
    private float _time, _deltaTime;
    private bool _active, _isAnimated, _busy, _suspended, _pending;
    private bool _resetMotionHistory;
    private ShaderPreviewFrame? _frame;
    private string? _status, _error, _passDetails, _backendName;
    private ShaderPreviewBackendKind? _backendKind;
    private MaterialLivePreviewOverride? _pendingLiveMaterialOverride;
    private int _disposed;

    internal ShaderPreviewViewModel(
        Action<Action> dispatchToUi,
        IShaderPreviewRendererFactory? rendererFactory = null,
        SharedPreviewDevicePool? devicePool = null,
        ShaderPreviewSceneCache? sceneCache = null)
    {
        _dispatchToUi = dispatchToUi ?? throw new ArgumentNullException(nameof(dispatchToUi));
        _sceneCache = sceneCache;

        if (rendererFactory != null)
        {
            _rendererFactory = rendererFactory;
            _devicePool = devicePool;
            _ownsDevicePool = false;
        }
        else if (devicePool != null)
        {
            _devicePool = devicePool;
            _ownsDevicePool = false;
            _rendererFactory = devicePool.CreateRendererFactory();
        }
        else
        {
            _devicePool = new SharedPreviewDevicePool();
            _ownsDevicePool = true;
            _rendererFactory = _devicePool.CreateRendererFactory();
        }
    }

    internal ShaderPreviewViewModel(
        Action<Action> dispatchToUi,
        Func<IShaderPreviewDevice> deviceFactory,
        ShaderPreviewSceneCache? sceneCache = null)
    {
        _dispatchToUi = dispatchToUi ?? throw new ArgumentNullException(nameof(dispatchToUi));
        ArgumentNullException.ThrowIfNull(deviceFactory);

        _sceneCache = sceneCache;
        _devicePool = new SharedPreviewDevicePool(deviceFactory);
        _ownsDevicePool = true;
        _rendererFactory = _devicePool.CreateRendererFactory();
    }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool IsActive
    {
        get => _active;
        private set => SetProperty(ref _active, value);
    }

    public ShaderPreviewFrame? Frame
    {
        get => _frame;
        private set => SetProperty(ref _frame, value);
    }

    internal bool IsAnimated => _isAnimated;
    internal string? Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    internal string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    internal string? PassDetails => _passDetails;
    internal ShaderPreviewBackendKind? BackendKind => _backendKind;
    internal string? BackendName => _backendName;
    internal MaterialPbrSurface? HdrpLitSurface => _scene?.HdrpLitPreview?.Payload.Surface;
    internal SharedPreviewDevicePool? DevicePool => _devicePool;
    internal ShaderPreviewSceneCache SceneCache => _sceneCache ?? ShaderPreviewSceneCache.Shared;

    internal void SetSceneCache(ShaderPreviewSceneCache? sceneCache)
    {
        _sceneCache = sceneCache;
    }

    internal void SetDevicePool(SharedPreviewDevicePool? devicePool)
    {
        if (IsDisposed)
        {
            return;
        }

        if (ReferenceEquals(_devicePool, devicePool))
        {
            return;
        }

        var oldPool = _ownsDevicePool ? _devicePool : null;
        _renderer?.Dispose();
        _renderer = null;

        if (devicePool != null)
        {
            _devicePool = devicePool;
            _ownsDevicePool = false;
            _rendererFactory = devicePool.CreateRendererFactory();
        }
        else
        {
            _devicePool = new SharedPreviewDevicePool();
            _ownsDevicePool = true;
            _rendererFactory = _devicePool.CreateRendererFactory();
        }

        oldPool?.Dispose();
    }

    internal void Open(Func<CancellationToken, ShaderPreviewScene> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        if (IsDisposed)
        {
            return;
        }

        Clear();
        _prepare = prepare;
        _baseScene = null;
        _pendingLiveMaterialOverride = null;
        _camera = ShaderPreviewCamera.Default;
        IsActive = true;
        QueueFrame();
    }

    internal void UpdateCamera(ShaderPreviewCamera camera)
    {
        if (IsDisposed)
        {
            return;
        }

        if (camera != _camera)
        {
            _camera = camera;
            QueueFrame();
        }
    }

    internal void UpdateTime(int frame, float framesPerSecond)
    {
        if (IsDisposed)
        {
            return;
        }

        _time = frame / framesPerSecond;
        _deltaTime = 1 / framesPerSecond;
        _resetMotionHistory |= frame == 0;
        QueueFrame();
    }

    private void QueueFrame()
    {
        if (IsDisposed)
        {
            return;
        }

        _pending = true;
        RenderPendingFrame();
    }

    private void RenderPendingFrame()
    {
        if (IsDisposed || _busy || _suspended || !_pending || _prepare is not { } prepare)
        {
            return;
        }

        CancellationToken token;
        long request;
        try
        {
            token = _requests.BeginNewRequest(out request);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _busy = true;
        _pending = false;
        var initialScene = _scene;
        var initialBaseScene = _baseScene;
        var pendingOverride = _pendingLiveMaterialOverride;
        var rendererFactory = _rendererFactory;
        var renderer = _renderer;
        _renderer = null; // The request owns the renderer until its UI continuation completes.
        var camera = _camera;
        float time = _time, deltaTime = _deltaTime;
        bool resetMotionHistory = _resetMotionHistory;
        _resetMotionHistory = false;
        _ = RenderAsync();

        async Task RenderAsync()
        {
            ShaderPreviewFrame frame;
            ShaderPreviewScene scene = initialScene!;
            ShaderPreviewScene? localBaseScene = initialBaseScene;
            try
            {
                frame = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    scene ??= prepare(token);
                    token.ThrowIfCancellationRequested();

                    localBaseScene ??= scene;
                    renderer ??= rendererFactory.Create(scene);
                    if (pendingOverride != null)
                    {
                        if (renderer.BackendKind != ShaderPreviewBackendKind.Direct3D11 && scene.HdrpLitPreview == null)
                        {
                            throw new InvalidOperationException(
                                "DXBC live material preview requires the Direct3D11 backend.");
                        }

                        scene = ShaderPreviewLiveMaterialPatch.Apply(localBaseScene, pendingOverride);
                        renderer.Dispose();
                        renderer = null;
                        token.ThrowIfCancellationRequested();
                        renderer = rendererFactory.Create(scene);
                    }

                    return renderer.Render(camera, token, time, deltaTime, resetMotionHistory);
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
            {
                renderer?.Dispose();
                return;
            }
            catch (Exception error)
            {
                renderer?.Dispose();
                if (IsDisposed)
                {
                    return;
                }

                _dispatchToUi(() =>
                {
                    if (IsDisposed || !_requests.IsCurrent(request))
                    {
                        return;
                    }

                    _prepare = null;
                    _pending = false;
                    _busy = false;
                    Frame = null;
                    Error = $"Shader preview unavailable. {error.Message}";
                });
                return;
            }

            if (IsDisposed)
            {
                renderer?.Dispose();
                return;
            }

            _dispatchToUi(() =>
            {
                if (IsDisposed || !_requests.IsCurrent(request))
                {
                    renderer?.Dispose();
                    return;
                }

                _renderer = renderer;
                _backendKind = renderer?.BackendKind;
                _backendName = renderer?.BackendName;
                bool first = _scene == null;
                _baseScene ??= localBaseScene;
                _scene = scene;
                if (first)
                {
                    _isAnimated = scene!.IsAnimated;
                    _passDetails = string.Join(Environment.NewLine, scene.Operations.Select(operation => operation switch
                    {
                        ShaderPreviewDraw draw => $"{draw.Pass.ShaderName} · {draw.Pass.PassName} {draw.Pass.LightMode} [{string.Join(", ", draw.Pass.Keywords)}]",
                        ShaderPreviewGrab grab => $"GrabPass · {grab.TextureName}",
                        ShaderPreviewDispatch dispatch => $"Compute · {dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}",
                        ShaderPreviewCopyMip copy => $"Copy mip {copy.Mip} · {copy.Destination.Name}",
                        ShaderPreviewPresentSlice present => $"Display slice {present.Slice} · {present.Source.Name}",
                        _ => throw new InvalidOperationException("Unknown shader preview operation.")
                    }));
                    if (scene.UnusedMaterialKeywords.Count > 0)
                    {
                        _passDetails += Environment.NewLine + $"Keywords unused by this shader: {string.Join(", ", scene.UnusedMaterialKeywords)}";
                    }
                    if (scene.SampleFontName is { } fontName)
                    {
                        _passDetails += Environment.NewLine + $"Glyph sample generated from embedded font '{fontName}'.";
                    }
                }

                _busy = false;
                Frame = frame;
                if (first)
                {
                    Status = scene!.ShaderName;
                }

                if (!IsDisposed && _requests.IsCurrent(request))
                {
                    RenderPendingFrame();
                }
            });
        }
    }

    internal bool ApplyLiveMaterialOverride(MaterialLivePreviewOverride liveOverride)
    {
        ArgumentNullException.ThrowIfNull(liveOverride);
        if (IsDisposed || !IsActive)
        {
            return false;
        }

        _pendingLiveMaterialOverride = liveOverride;
        if (_scene == null)
        {
            QueueFrame();
            return true;
        }

        if (_backendKind != ShaderPreviewBackendKind.Direct3D11 && _scene.HdrpLitPreview == null)
        {
            return false;
        }

        _scene = ShaderPreviewLiveMaterialPatch.Apply(_baseScene ?? _scene, liveOverride);
        _renderer?.Dispose();
        _renderer = null;
        QueueFrame();
        return true;
    }

    internal bool ClearLiveMaterialOverride()
    {
        _pendingLiveMaterialOverride = null;
        if (IsDisposed || _baseScene == null || !IsActive)
        {
            return false;
        }

        _scene = _baseScene;
        _renderer?.Dispose();
        _renderer = null;
        QueueFrame();
        return true;
    }

    internal void SetSuspended(bool suspended, bool cancelInFlight = false)
    {
        if (IsDisposed)
        {
            return;
        }

        _suspended = suspended;
        if (suspended)
        {
            if (cancelInFlight)
            {
                bool hadInFlight = _busy;
                try
                {
                    _requests.CancelCurrent();
                }
                catch (ObjectDisposedException)
                {
                }

                _busy = false;
                if (hadInFlight && _prepare != null)
                {
                    _pending = true;
                }
            }

            return;
        }

        RenderPendingFrame();
    }

    internal void Clear()
    {
        if (!IsDisposed)
        {
            try
            {
                _requests.CancelCurrent();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _prepare = null;
        _scene = null;
        _baseScene = null;
        _pendingLiveMaterialOverride = null;
        _renderer?.Dispose();
        _renderer = null;
        _time = _deltaTime = 0;
        _resetMotionHistory = false;
        _isAnimated = _pending = _busy = false;
        Frame = null;
        Status = Error = _passDetails = _backendName = null;
        _backendKind = null;
        IsActive = false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Clear();
        _requests.Dispose();
        if (_ownsDevicePool)
        {
            _devicePool?.Dispose();
        }
    }
}
