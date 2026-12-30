#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

// Owned by one viewport, accessed only on its UI thread. A superseded initializer
// must never dispose a replacement installed while it awaited the compositor.
internal sealed class SceneSurfaceOwner
{
    private Task? _initialization;
    private readonly SceneSurfaceTransition _transition = new();
    public PreviewGpuSurface? Current { get; private set; }

    public bool IsReady(ShaderPreviewBackendKind backend) =>
        Current is { Ready: true } current && current.BackendKind == backend &&
        _initialization is { IsCompletedSuccessfully: true };

    internal async Task PrepareGraphicsChangeAsync(MeshPreviewControl? viewport, Scene3DShaderViewWorker? worker,
        CancellationToken token)
    {
        var surface = Current;
        if (surface != null) await surface.WaitForPresentationAsync(token).ConfigureAwait(true);
        else await _transition.Retirement.WaitAsync(token).ConfigureAwait(true);
        if (!ReferenceEquals(surface, Current))
            throw new OperationCanceledException("The scene surface changed during presentation.");
        if (worker?.OpenGlViewport != null && viewport != null)
            await viewport.DetachSharedSceneFrameAsync(worker, token).ConfigureAwait(true);
    }

    public async Task<PreviewGpuSurface> AcquireAsync(Control host, ShaderPreviewBackendKind backend)
    {
        if (IsReady(backend)) return Current!;
        if (Current is { } previous && (previous.BackendKind != backend ||
            _initialization is { IsCompleted: true }))
        {
            _ = RetireAsync(previous);
        }

        await _transition.WaitAsync(backend).ConfigureAwait(true);

        var surface = Current;
        if (surface == null)
        {
            Current = surface = new PreviewGpuSurface(host);
            _initialization = surface.InitializeAsync(backend);
        }
        else if (surface.BackendKind != backend)
        {
            throw new OperationCanceledException("The requested backend was superseded.");
        }

        try
        {
            await _initialization!.ConfigureAwait(true);
            if (!ReferenceEquals(Current, surface) || !surface.Ready)
                throw new InvalidOperationException("The native preview surface was reset during initialization.");
            return surface;
        }
        catch
        {
            await RetireAsync(surface).ConfigureAwait(true);
            throw;
        }
    }

    public Task RetireAsync(PreviewGpuSurface? expected = null)
    {
        if (expected != null && !ReferenceEquals(Current, expected)) return Task.CompletedTask;
        var surface = Current;
        Current = null;
        _initialization = null;
        return _transition.Retire(surface?.DisposeAsync().AsTask());
    }

    public async Task ResetImportsAsync(bool keepLastFrame = false)
    {
        // Even a surface with no cached slots can have an import in flight.
        if (Current is not { } surface)
        {
            // A backend change can detach the old surface before the worker starts retiring.
            await _transition.Retirement.ConfigureAwait(true);
            return;
        }
        try { await surface.ResetAsync(keepLastFrame).ConfigureAwait(true); }
        catch (ObjectDisposedException) when (!ReferenceEquals(surface, Current)) { }
    }
}

// One UI thread serializes requests, but continuations of an earlier request
// can resume after another backend has already been selected.
internal sealed class SceneSurfaceTransition
{
    private Task _retirement = Task.CompletedTask;
    internal Task Retirement => _retirement;
    private ShaderPreviewBackendKind? _requested;
    private long _revision;

    public Task Retire(Task? retirement)
    {
        _revision++;
        _requested = null;
        if (retirement != null) _retirement = retirement;
        return _retirement;
    }

    public async ValueTask WaitAsync(ShaderPreviewBackendKind backend)
    {
        if (_requested != backend)
        {
            _requested = backend;
            _revision++;
        }
        long revision = _revision;
        var retirement = _retirement;
        try { await retirement.ConfigureAwait(true); }
        finally
        {
            if (ReferenceEquals(retirement, _retirement)) _retirement = Task.CompletedTask;
        }
        if (revision != _revision)
            throw new OperationCanceledException("The requested backend was superseded.");
    }
}
