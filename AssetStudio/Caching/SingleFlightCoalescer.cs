using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Caching;

public sealed class SingleFlightCoalescer<TKey, TValue> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, InFlightCall> _inFlight;
    private long _totalExecutions;
    private long _coalescedWaiters;
    private long _faults;

    public SingleFlightCoalescer(IEqualityComparer<TKey>? comparer = null)
    {
        _inFlight = new ConcurrentDictionary<TKey, InFlightCall>(comparer);
    }

    public long TotalExecutions => Interlocked.Read(ref _totalExecutions);
    public long CoalescedWaiters => Interlocked.Read(ref _coalescedWaiters);
    public long Faults => Interlocked.Read(ref _faults);
    public int InFlightCount => _inFlight.Count;

    public TValue Execute(TKey key, Func<TKey, TValue> factory, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ct.ThrowIfCancellationRequested();

        (InFlightCall call, bool isLeader) = AcquireCall(key);
        if (!isLeader)
        {
            Interlocked.Increment(ref _coalescedWaiters);
            return WaitForCompletionSync(key, call, ct);
        }

        Interlocked.Increment(ref _totalExecutions);
        try
        {
            TValue result = factory(key);
            CompleteResult(key, call, result);
            return result;
        }
        catch (OperationCanceledException oce) when (call.CancelTriggered)
        {
            CompleteCanceled(key, call, oce.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _faults);
            CompleteException(key, call, ex);
            throw;
        }
        finally
        {
            call.ReleaseWaiter(canceled: false, out _);
            call.ReleaseCtsUser();
        }
    }

    public Task<TValue> ExecuteAsync(
        TKey key,
        Func<TKey, CancellationToken, Task<TValue>> factory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ct.ThrowIfCancellationRequested();

        (InFlightCall call, bool isLeader) = AcquireCall(key);
        if (isLeader)
        {
            Interlocked.Increment(ref _totalExecutions);
            _ = Task.Run(() => RunAsync(key, call, factory));
        }
        else
        {
            Interlocked.Increment(ref _coalescedWaiters);
        }

        return WaitForCompletionAsync(key, call, ct);
    }

    private (InFlightCall Call, bool IsLeader) AcquireCall(TKey key)
    {
        while (true)
        {
            if (_inFlight.TryGetValue(key, out InFlightCall? existing))
            {
                if (existing.TryAddWaiter())
                {
                    return (existing, false);
                }

                // Existing flight is completing or cancelling; ensure slot is clear before retrying.
                RemoveEntryIfMatches(key, existing);
                continue;
            }

            var created = new InFlightCall();
            if (_inFlight.TryAdd(key, created))
            {
                return (created, true);
            }

            created.Dispose();
        }
    }

    private async Task RunAsync(
        TKey key,
        InFlightCall call,
        Func<TKey, CancellationToken, Task<TValue>> factory)
    {
        try
        {
            TValue result = await factory(key, call.SharedToken).ConfigureAwait(false);
            CompleteResult(key, call, result);
        }
        catch (OperationCanceledException oce) when (call.CancelTriggered)
        {
            CompleteCanceled(key, call, oce.CancellationToken);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _faults);
            CompleteException(key, call, ex);
        }
        finally
        {
            call.ReleaseCtsUser();
        }
    }

    private TValue WaitForCompletionSync(TKey key, InFlightCall call, CancellationToken ct)
    {
        bool canceled = false;
        try
        {
            return ct.CanBeCanceled
                ? call.Completion.Task.WaitAsync(ct).GetAwaiter().GetResult()
                : call.Completion.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
            throw;
        }
        finally
        {
            HandleWaiterExit(key, call, canceled);
        }
    }

    private async Task<TValue> WaitForCompletionAsync(TKey key, InFlightCall call, CancellationToken ct)
    {
        bool canceled = false;
        try
        {
            if (ct.CanBeCanceled)
            {
                return await call.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return await call.Completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
            throw;
        }
        finally
        {
            HandleWaiterExit(key, call, canceled);
        }
    }

    private void HandleWaiterExit(TKey key, InFlightCall call, bool canceled)
    {
        if (!call.ReleaseWaiter(canceled, out bool shouldCancelShared))
        {
            return;
        }

        if (shouldCancelShared)
        {
            RemoveEntryIfMatches(key, call);
            try
            {
                call.CancelShared();
            }
            finally
            {
                call.ReleaseCtsUser();
            }
        }
    }

    private void CompleteResult(TKey key, InFlightCall call, TValue result)
    {
        call.MarkCompleted();
        RemoveEntryIfMatches(key, call);
        call.Completion.TrySetResult(result);
    }

    private void CompleteCanceled(TKey key, InFlightCall call, CancellationToken token)
    {
        call.MarkCompleted();
        RemoveEntryIfMatches(key, call);
        call.Completion.TrySetCanceled(token);
    }

    private void CompleteException(TKey key, InFlightCall call, Exception exception)
    {
        call.MarkCompleted();
        RemoveEntryIfMatches(key, call);
        if (call.Completion.TrySetException(exception))
        {
            // Mark exception observed so abandoned flights never raise UnobservedTaskException.
            _ = call.Completion.Task.Exception;
        }
    }

    private void RemoveEntryIfMatches(TKey key, InFlightCall call)
    {
        var collection = (ICollection<KeyValuePair<TKey, InFlightCall>>)_inFlight;
        collection.Remove(new KeyValuePair<TKey, InFlightCall>(key, call));
    }

    private sealed class InFlightCall : IDisposable
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _sharedCts = new();
        private int _activeWaiters = 1;
        private int _ctsUsers = 1;
        private bool _completed;
        private bool _cancelTriggered;
        private bool _disposed;

        public TaskCompletionSource<TValue> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken SharedToken => _sharedCts.Token;

        public bool CancelTriggered
        {
            get
            {
                lock (_sync)
                {
                    return _cancelTriggered;
                }
            }
        }

        public bool TryAddWaiter()
        {
            lock (_sync)
            {
                if (_completed || _cancelTriggered || _disposed)
                {
                    return false;
                }

                _activeWaiters++;
                return true;
            }
        }

        public bool ReleaseWaiter(bool canceled, out bool shouldCancelShared)
        {
            shouldCancelShared = false;
            lock (_sync)
            {
                if (_activeWaiters > 0)
                {
                    _activeWaiters--;
                }

                if (canceled && _activeWaiters == 0 && !_completed && !_cancelTriggered && !_disposed)
                {
                    _cancelTriggered = true;
                    _ctsUsers++;
                    shouldCancelShared = true;
                    return true;
                }

                return false;
            }
        }

        public void MarkCompleted()
        {
            lock (_sync)
            {
                _completed = true;
            }
        }

        public void CancelShared()
        {
            try
            {
                _sharedCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Shared cancellation source already completed and released.
            }
        }

        public void ReleaseCtsUser()
        {
            bool disposeNow;
            lock (_sync)
            {
                _ctsUsers--;
                disposeNow = _ctsUsers <= 0 && !_disposed;
                if (disposeNow)
                {
                    _disposed = true;
                }
            }

            if (disposeNow)
            {
                _sharedCts.Dispose();
            }
        }

        public void Dispose()
        {
            bool disposeNow;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                disposeNow = true;
            }

            if (disposeNow)
            {
                _sharedCts.Dispose();
            }
        }
    }
}
