#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;

namespace AssetStudio.Avalonia.ViewModels;

public sealed partial class ShaderPreviewViewModel : ViewModelBase, IDisposable
{
    private sealed class OwnedPoolRef : IDisposable
    {
        private readonly SharedPreviewDevicePool _pool;
        private int _refs = 1;

        public OwnedPoolRef(SharedPreviewDevicePool pool) => _pool = pool;
        public SharedPreviewDevicePool Pool => _pool;

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refs);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _refs) == 0)
            {
                _pool.Dispose();
            }
        }
    }

    private sealed class PendingRendererHandoff(IShaderPreviewRenderer? renderer, OwnedPoolRef? poolRef)
    {
        private IShaderPreviewRenderer? _renderer = renderer;
        private OwnedPoolRef? _poolRef = poolRef;
        public IShaderPreviewRenderer? Take() => Interlocked.Exchange(ref _renderer, null);
        public void ReleasePoolRef() => Interlocked.Exchange(ref _poolRef, null)?.Dispose();
    }

    private readonly Action<Action> _dispatchToUi;
    private IShaderPreviewRendererFactory _rendererFactory;
    private readonly AsyncPreviewRequestCoordinator _requests = new();
    private readonly object _handoffLock = new();
    private readonly System.Collections.Generic.HashSet<PendingRendererHandoff> _pendingHandoffs = new();
    private SharedPreviewDevicePool? _devicePool;
    private OwnedPoolRef? _ownedPoolRef;
    private bool _ownsDevicePool;
    private ShaderPreviewSceneCache? _sceneCache;
    private Func<CancellationToken, ShaderPreviewScene>? _prepare, _failedGraphics;
    private ShaderPreviewScene? _scene;
    private ShaderPreviewScene? _baseScene;
    private IShaderPreviewRenderer? _renderer;
    private ShaderPreviewCamera _camera;
    private float _time, _deltaTime;
    private bool _active, _isAnimated, _busy, _suspended, _pending;
    internal TimeSpan? FirstFrameTimeout { get; set; }
    private bool _resetMotionHistory;
    private ShaderPreviewFrame? _frame;
    private string? _status, _error, _passDetails, _backendName;
    private ShaderPreviewBackendKind? _backendKind;
    private MaterialLivePreviewOverride? _pendingLiveMaterialOverride;
    private long _liveOverrideVersion;
    private long _patchedSceneVersion;
    private long _appliedLiveOverrideVersion;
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
            _ownedPoolRef = new OwnedPoolRef(_devicePool);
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
        _ownedPoolRef = new OwnedPoolRef(_devicePool);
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
    internal ShaderExecutionMode? ExecutionMode => _scene?.ExecutionMode;
    internal ShaderPreviewFallbackKind? FallbackKind => _scene?.FallbackKind;
    internal string? FallbackReason => _scene?.FallbackReason;
    internal IReadOnlyList<ShaderVariantDiagnosticReport>? VariantDiagnostics => _scene?.VariantDiagnostics;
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

        var oldOwnedPoolRef = _ownsDevicePool ? _ownedPoolRef : null;
        _ownedPoolRef = null;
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
            _ownedPoolRef = new OwnedPoolRef(_devicePool);
            _ownsDevicePool = true;
            _rendererFactory = _devicePool.CreateRendererFactory();
        }

        oldOwnedPoolRef?.Dispose();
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
        _liveOverrideVersion = 0;
        _patchedSceneVersion = 0;
        _appliedLiveOverrideVersion = 0;
        _camera = ShaderPreviewCamera.Default;
        IsActive = true;
        QueueFrame();
    }

    internal Task ValidateConfigurationAsync(GraphicsRoute route, CancellationToken token)
    {
        if (IsDisposed || !IsActive || _prepare is not { } prepare || _scene == null ||
            _scene.Operations.Any(o => o is ShaderPreviewDispatch)) return Task.CompletedTask;
        var camera = _camera;
        float time = _time;
        var material = _pendingLiveMaterialOverride;
        return Task.Run(() =>
        {
            using var scope = GraphicsRouting.Push(route with { Token = token });
            var scene = prepare(token);
            if (scene.Operations.Any(o => o is ShaderPreviewDispatch))
                throw new NotSupportedException("A compute dispatch requires an explicit preview request.");
            if (material != null) scene = ShaderPreviewLiveMaterialPatch.Apply(scene, material);
            using var renderer = ShaderPreviewRendererFactory.Default.Create(scene);
            var frame = renderer.Render(camera, token, time);
            if (frame.RgbaPixels.Length != checked(frame.Width * frame.Height * 4))
                throw new InvalidOperationException("Incomplete material preview.");
        }, token);
    }

    internal void ChangeConfiguration()
    {
        if (IsDisposed || !IsActive) return;
        _prepare ??= _failedGraphics;
        _failedGraphics = null;
        if (_prepare == null) return;
        Status = Error = _passDetails = null;
        bool compute = _scene?.Operations.Any(o => o is ShaderPreviewDispatch) == true;
        _requests.CancelCurrent();
        _renderer?.Dispose();
        _renderer = null;
        _scene = _baseScene = null;
        _busy = _pending = false;
        _resetMotionHistory = true;
        if (compute)
        {
            _prepare = null;
            _isAnimated = false;
            Frame = null;
            Status = "Run the kernel explicitly on the selected device.";
            return;
        }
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
        long capturedOverrideVersion = _liveOverrideVersion;
        bool sceneAlreadyPatched = _patchedSceneVersion == capturedOverrideVersion && initialScene != null;
        bool needsOverrideApply = capturedOverrideVersion != _appliedLiveOverrideVersion;
        var route = GraphicsRouting.Current;
        var rendererFactory = _rendererFactory;
        var capturedPoolRef = _ownedPoolRef is { } owned && owned.TryAddRef() ? owned : null;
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
            string? details = null;
            ShaderPreviewScene scene = initialScene!;
            ShaderPreviewScene? localBaseScene = initialBaseScene;
            bool poolReleased = false;
            void ReleasePoolRef()
            {
                if (!poolReleased)
                {
                    poolReleased = true;
                    capturedPoolRef?.Dispose();
                }
            }
            try
            {
                using var deadline = initialScene == null ? WatchFirstFrame(request) : null;
                frame = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var scope = GraphicsRouting.Push(route with { Token = token });
                    scene ??= prepare(token);
                    token.ThrowIfCancellationRequested();

                    localBaseScene ??= scene;
                    if (!sceneAlreadyPatched && (needsOverrideApply || (renderer == null && pendingOverride != null)))
                    {
                        if (pendingOverride != null)
                        {
                            if (renderer != null && renderer.BackendKind != ShaderPreviewBackendKind.Direct3D11 && localBaseScene.HdrpLitPreview == null)
                            {
                                throw new InvalidOperationException(
                                    "DXBC live material preview requires the Direct3D11 backend.");
                            }
                            scene = ShaderPreviewLiveMaterialPatch.Apply(localBaseScene, pendingOverride);
                        }
                        else
                        {
                            scene = localBaseScene;
                        }
                    }

                    if (renderer == null)
                    {
                        renderer = rendererFactory.Create(scene);
                        if (pendingOverride != null && renderer.BackendKind != ShaderPreviewBackendKind.Direct3D11 && localBaseScene.HdrpLitPreview == null)
                        {
                            throw new InvalidOperationException(
                                "DXBC live material preview requires the Direct3D11 backend.");
                        }
                    }
                    else if (needsOverrideApply)
                    {
                        if (renderer is not ShaderPreviewRenderer previewRenderer || !previewRenderer.TryUpdateSceneInPlace(scene))
                        {
                            renderer.Dispose();
                            renderer = null;
                            token.ThrowIfCancellationRequested();
                            ShaderArtifactShareHub.Default.Telemetry.RecordRecompile();
                            renderer = rendererFactory.Create(scene);
                        }
                    }

                    var rendered = renderer.Render(camera, token, time, deltaTime, resetMotionHistory);
                    token.ThrowIfCancellationRequested();
                    if (initialScene == null) details = DescribePasses(scene, renderer.BackendKind, route);
                    return rendered;
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || IsDisposed)
            {
                renderer?.Dispose();
                ReleasePoolRef();
                return;
            }
            catch (Exception error)
            {
                renderer?.Dispose();
                ReleasePoolRef();
                if (IsDisposed)
                {
                    return;
                }

                try
                {
                    _dispatchToUi(() =>
                    {
                        if (IsDisposed || !_requests.IsCurrent(request))
                        {
                            return;
                        }

                        // Changing graphics settings can repeat a draw, never a dispatch.
                        if (scene != null && !scene.Operations.Any(o => o is ShaderPreviewDispatch))
                            _failedGraphics = prepare;
                        _prepare = null;
                        _pending = false;
                        _busy = false;
                        Frame = null;
                        Error = $"Shader preview unavailable. {error.Message}";
                    });
                }
                catch
                {
                }
                return;
            }

            PendingRendererHandoff? handoff = null;
            if (renderer != null)
            {
                handoff = new PendingRendererHandoff(renderer, poolReleased ? null : capturedPoolRef);
                poolReleased = true;
                lock (_handoffLock)
                {
                    if (IsDisposed)
                    {
                        handoff.Take()?.Dispose();
                        handoff.ReleasePoolRef();
                        return;
                    }
                    _pendingHandoffs.Add(handoff);
                }
            }
            else if (IsDisposed)
            {
                ReleasePoolRef();
                return;
            }

            bool callbackEntered = false;
            try
            {
                _dispatchToUi(() =>
                {
                    callbackEntered = true;
                    IShaderPreviewRenderer? claimed = null;
                    if (handoff != null)
                    {
                        lock (_handoffLock)
                        {
                            _pendingHandoffs.Remove(handoff);
                        }
                        claimed = handoff.Take();
                        if (claimed == null)
                        {
                            handoff.ReleasePoolRef();
                            ReleasePoolRef();
                            return;
                        }
                    }

                    try
                    {
                        if (IsDisposed || !_requests.IsCurrent(request))
                        {
                            claimed?.Dispose();
                            return;
                        }

                        _renderer = claimed;
                        _backendKind = claimed?.BackendKind;
                        _backendName = claimed?.BackendName;
                        bool first = _scene == null;
                        _baseScene ??= localBaseScene;
                        _scene = scene;
                        _appliedLiveOverrideVersion = capturedOverrideVersion;
                        if (first)
                        {
                            _isAnimated = scene!.IsAnimated;
                            _passDetails = details;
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
                    }
                    finally
                    {
                        handoff?.ReleasePoolRef();
                        ReleasePoolRef();
                    }
                });
            }
            catch (Exception ex)
            {
                if (!callbackEntered)
                {
                    if (handoff != null)
                    {
                        lock (_handoffLock)
                        {
                            _pendingHandoffs.Remove(handoff);
                        }
                        handoff.Take()?.Dispose();
                        handoff.ReleasePoolRef();
                    }
                    ReleasePoolRef();
                    if (!IsDisposed && ex is not (OperationCanceledException or ObjectDisposedException or InvalidOperationException))
                    {
                        throw;
                    }
                }
                else
                {
                    throw;
                }
            }
        }
    }

    private static string DescribePasses(ShaderPreviewScene scene, ShaderPreviewBackendKind backend, GraphicsRoute route)
    {
        var details = string.Join(Environment.NewLine, scene.Operations.Select(operation => operation switch
        {
            ShaderPreviewDraw draw => $"{draw.Pass.ShaderName} · {draw.Pass.PassName} {draw.Pass.LightMode} [{string.Join(", ", draw.Pass.Keywords)}]",
            ShaderPreviewGrab grab => $"GrabPass · {grab.TextureName}",
            ShaderPreviewDispatch dispatch => $"Compute · {dispatch.Kernel.ShaderName}/{dispatch.Kernel.Name}",
            ShaderPreviewCopyMip copy => $"Copy mip {copy.Mip} · {copy.Destination.Name}",
            ShaderPreviewPresentSlice present => $"Display slice {present.Slice} · {present.Source.Name}",
            _ => throw new InvalidOperationException("Unknown shader preview operation.")
        }));
        foreach (var draw in scene.Operations.OfType<ShaderPreviewDraw>())
        {
            var pass = draw.Pass;
            var desc = new PreviewGraphicsPipelineDesc(pass.Vertex, pass.Fragment, pass.State, [], 0,
                pass.Geometry, pass.Hull, pass.Domain, SpecializationConstants:
                    ReferenceEquals(scene.OverridePass, pass) ? scene.PreviewOverrides : null);
            var id = DevicePipelineRoute.Graphics(route, backend, desc);
            if (route.Executions.Find(backend, id.Program, id.Stage) is { } execution)
                details += Environment.NewLine + $"{pass.PassName} · {execution.Backend} · {execution.Origin} → {execution.Profile} {execution.Reason}";
        }
        if (scene.UnusedMaterialKeywords.Count > 0)
        {
            details += Environment.NewLine + $"Keywords unused by this shader: {string.Join(", ", scene.UnusedMaterialKeywords)}";
        }
        if (scene.SampleFontName is { } fontName)
        {
            details += Environment.NewLine + $"Glyph sample generated from embedded font '{fontName}'.";
        }
        return details;
    }

    // A driver call cannot safely be interrupted in-process. Invalidate this
    // request on the UI dispatcher. Only its worker may release GPU resources
    // when control returns from the driver.
    private Timer? WatchFirstFrame(long request)
    {
        var timeout = FirstFrameTimeout;
        if (timeout == null)
        {
            string? setting = Environment.GetEnvironmentVariable("ASSETSTUDIO_SHADER_FIRST_FRAME_MS");
            if (string.IsNullOrEmpty(setting)) return null;
            if (!uint.TryParse(setting, out var milliseconds) || milliseconds is 0 or uint.MaxValue)
                throw new ArgumentException("Invalid ASSETSTUDIO_SHADER_FIRST_FRAME_MS.");
            timeout = TimeSpan.FromMilliseconds(milliseconds);
        }
        return new Timer(_ =>
        {
            if (IsDisposed || !_requests.IsCurrent(request)) return;
            _dispatchToUi(() =>
            {
                if (IsDisposed || !_busy || !_requests.IsCurrent(request)) return;
                _requests.CancelCurrent();
                _prepare = null;
                _pending = _busy = false;
                Frame = null;
                Error = $"Shader preview exceeded the configured first frame time of {timeout.Value.TotalMilliseconds} ms.";
            });
        }, null, timeout.Value, Timeout.InfiniteTimeSpan);
    }

    internal bool ApplyLiveMaterialOverride(MaterialLivePreviewOverride liveOverride)
    {
        ArgumentNullException.ThrowIfNull(liveOverride);
        if (IsDisposed || !IsActive)
        {
            return false;
        }

        if (_scene != null && _backendKind != ShaderPreviewBackendKind.Direct3D11 && _scene.HdrpLitPreview == null)
        {
            return false;
        }

        _pendingLiveMaterialOverride = liveOverride;
        _liveOverrideVersion++;
        if (_scene == null)
        {
            QueueFrame();
            return true;
        }

        _scene = ShaderPreviewLiveMaterialPatch.Apply(_baseScene ?? _scene, liveOverride);
        _patchedSceneVersion = _liveOverrideVersion;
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

        _liveOverrideVersion++;
        _scene = _baseScene;
        _patchedSceneVersion = _liveOverrideVersion;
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

        _prepare = _failedGraphics = null;
        TestedFrame = null;
        _scene = null;
        _baseScene = null;
        _pendingLiveMaterialOverride = null;
        _liveOverrideVersion = 0;
        _patchedSceneVersion = 0;
        _appliedLiveOverrideVersion = 0;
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
        PendingRendererHandoff[]? pendingToDispose = null;
        lock (_handoffLock)
        {
            if (_pendingHandoffs.Count > 0)
            {
                pendingToDispose = _pendingHandoffs.ToArray();
                _pendingHandoffs.Clear();
            }
        }
        if (pendingToDispose != null)
        {
            for (int i = 0; i < pendingToDispose.Length; i++)
            {
                pendingToDispose[i].Take()?.Dispose();
                pendingToDispose[i].ReleasePoolRef();
            }
        }
        _requests.Dispose();
        if (_ownsDevicePool)
        {
            _ownedPoolRef?.Dispose();
        }
        _ownedPoolRef = null;
    }
}
