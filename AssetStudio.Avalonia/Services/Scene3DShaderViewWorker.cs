#nullable enable
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia.Services;

internal sealed class Scene3DShaderViewWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private D3D11ShaderPreviewRenderer.SceneRenderer? _renderer;

    public Scene3DShaderViewWorker()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Scene 3D shader view" };
        _thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<D3D11ShaderPreviewRenderer.SceneRenderer, T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try
                {
                    _renderer ??= new D3D11ShaderPreviewRenderer.SceneRenderer();
                    completion.SetResult(work(_renderer));
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            completion.SetCanceled();
        }

        return completion.Task;
    }

    private void Run()
    {
        try
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                action();
            }
        }
        finally
        {
            _renderer?.Dispose();
            _renderer = null;
            _queue.Dispose();
        }
    }

    public void Dispose()
    {
        try
        {
            _queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
