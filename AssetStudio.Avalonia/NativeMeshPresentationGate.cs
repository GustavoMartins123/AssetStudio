#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

// The UI owns this gate. A render holds it from acquisition through its last
// compositor callback. Closing must yield to that callback on the same UI thread.
internal sealed class NativeMeshPresentationGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private Task? _close;
    private int _isClosed;
    private bool _disposeRequested;
    private bool _disposed;
    private int _activeUsers;

    internal bool IsClosed => Volatile.Read(ref _isClosed) != 0;

    internal Task WaitAsync()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(NativeMeshPresentationGate)));
            }
            _activeUsers++;
        }

        try
        {
            return _gate.WaitAsync();
        }
        catch
        {
            ReleaseUserAndMaybeDispose();
            throw;
        }
    }

    internal void Release()
    {
        try
        {
            _gate.Release();
        }
        finally
        {
            ReleaseUserAndMaybeDispose();
        }
    }

    internal Task CloseAsync(Action releaseResources)
    {
        TaskCompletionSource completion;
        lock (_sync)
        {
            Volatile.Write(ref _isClosed, 1);
            if (_close != null)
            {
                return _close;
            }
            if (_disposed)
            {
                _close = Task.CompletedTask;
                return _close;
            }
            _activeUsers++;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _close = completion.Task;
        }

        _ = CloseCoreAsync(releaseResources, completion);
        return completion.Task;
    }

    internal async Task ResetAsync(Action releaseResources)
    {
        Task? pendingClose = null;
        bool acquiredUser = false;
        lock (_sync)
        {
            if (Volatile.Read(ref _isClosed) != 0)
            {
                pendingClose = _close;
            }
            else if (!_disposed)
            {
                _activeUsers++;
                acquiredUser = true;
            }
        }

        if (!acquiredUser)
        {
            if (pendingClose != null)
            {
                await pendingClose.ConfigureAwait(true);
            }
            return;
        }

        bool gateAcquired = false;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(true);
            gateAcquired = true;
            if (Volatile.Read(ref _isClosed) == 0)
            {
                releaseResources();
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _gate.Release();
            }
            ReleaseUserAndMaybeDispose();
        }
    }

    public void Dispose()
    {
        bool disposeNow = false;
        lock (_sync)
        {
            Volatile.Write(ref _isClosed, 1);
            _disposeRequested = true;
            if (!_disposed && _activeUsers == 0)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            _gate.Dispose();
        }
    }

    private async Task CloseCoreAsync(Action releaseResources, TaskCompletionSource completion)
    {
        bool gateAcquired = false;
        Exception? error = null;
        try
        {
            await _gate.WaitAsync().ConfigureAwait(true);
            gateAcquired = true;
            releaseResources();
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            if (gateAcquired)
            {
                _gate.Release();
            }
            ReleaseUserAndMaybeDispose();

            if (error is OperationCanceledException oce)
            {
                completion.TrySetCanceled(oce.CancellationToken);
            }
            else if (error != null)
            {
                completion.TrySetException(error);
            }
            else
            {
                completion.TrySetResult();
            }
        }
    }

    private void ReleaseUserAndMaybeDispose()
    {
        bool disposeNow = false;
        lock (_sync)
        {
            if (_activeUsers > 0)
            {
                _activeUsers--;
            }
            if (_disposeRequested && !_disposed && _activeUsers == 0)
            {
                _disposed = true;
                disposeNow = true;
            }
        }

        if (disposeNow)
        {
            _gate.Dispose();
        }
    }
}
