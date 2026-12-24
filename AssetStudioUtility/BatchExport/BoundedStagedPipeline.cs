#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.BatchExport
{
    /// <summary>
    /// Idempotent lease representing reserved pending bytes inside a <see cref="ByteBackpressureGate"/>.
    /// </summary>
    public sealed class ByteBackpressureLease : IDisposable
    {
        private ByteBackpressureGate? _owner;
        private readonly long _bytes;

        internal ByteBackpressureLease(ByteBackpressureGate owner, long bytes)
        {
            _owner = owner;
            _bytes = bytes;
        }

        public long ReservedBytes => _bytes;

        public void Dispose()
        {
            ByteBackpressureGate? owner = Interlocked.Exchange(ref _owner, null);
            owner?.Release(_bytes);
        }
    }

    /// <summary>
    /// FIFO byte-accounting backpressure gate. Always grants a request immediately when nothing is
    /// currently in flight so a single item larger than the budget never deadlocks the pipeline.
    /// </summary>
    public sealed class ByteBackpressureGate : IDisposable
    {
        private sealed class Waiter
        {
            public readonly long RequestedBytes;
            public readonly TaskCompletionSource<bool> Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Granted;
            public bool Cancelled;

            public Waiter(long requestedBytes)
            {
                RequestedBytes = requestedBytes;
            }
        }

        private readonly object _gate = new();
        private readonly long _maxBytes;
        private readonly Queue<Waiter> _waiters = new();
        private long _inFlightBytes;
        private long _peakInFlightBytes;
        private long _backpressureWaitCount;
        private bool _disposed;

        public ByteBackpressureGate(long maxBytes)
        {
            if (maxBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "Backpressure budget must be positive.");
            }

            _maxBytes = maxBytes;
        }

        public long MaxBytes => _maxBytes;

        public long InFlightBytes
        {
            get
            {
                lock (_gate)
                {
                    return _inFlightBytes;
                }
            }
        }

        public long PeakInFlightBytes
        {
            get
            {
                lock (_gate)
                {
                    return _peakInFlightBytes;
                }
            }
        }

        public long BackpressureWaitCount
        {
            get
            {
                lock (_gate)
                {
                    return _backpressureWaitCount;
                }
            }
        }

        public ByteBackpressureLease Acquire(long requestedBytes, CancellationToken cancellationToken = default)
        {
            return AcquireAsync(requestedBytes, cancellationToken).AsTask().GetAwaiter().GetResult();
        }

        public async ValueTask<ByteBackpressureLease> AcquireAsync(
            long requestedBytes,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long effectiveBytes = Math.Max(0L, requestedBytes);
            if (effectiveBytes == 0)
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                }

                return new ByteBackpressureLease(this, 0L);
            }

            Waiter waiter;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_waiters.Count == 0 && CanGrantLocked(effectiveBytes))
                {
                    CommitGrantLocked(effectiveBytes);
                    return new ByteBackpressureLease(this, effectiveBytes);
                }

                waiter = new Waiter(effectiveBytes);
                _waiters.Enqueue(waiter);
                _backpressureWaitCount++;
            }

            using CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state =>
                {
                    var tuple = ((ByteBackpressureGate Gate, Waiter Entry, CancellationToken Token))state!;
                    tuple.Gate.CancelWaiter(tuple.Entry, tuple.Token);
                }, (this, waiter, cancellationToken))
                : default;

            await waiter.Signal.Task.ConfigureAwait(false);
            return new ByteBackpressureLease(this, effectiveBytes);
        }

        public void Dispose()
        {
            List<Waiter>? waitersToFail = null;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_waiters.Count > 0)
                {
                    waitersToFail = new List<Waiter>(_waiters.Count);
                    while (_waiters.TryDequeue(out Waiter? waiter))
                    {
                        waitersToFail.Add(waiter);
                    }
                }
            }

            if (waitersToFail != null)
            {
                var ex = new ObjectDisposedException(nameof(ByteBackpressureGate));
                for (int i = 0; i < waitersToFail.Count; i++)
                {
                    waitersToFail[i].Signal.TrySetException(ex);
                }
            }
        }

        internal void Release(long bytes)
        {
            long releaseBytes = Math.Max(0L, bytes);
            List<Waiter>? granted = null;

            lock (_gate)
            {
                _inFlightBytes = releaseBytes >= _inFlightBytes ? 0L : _inFlightBytes - releaseBytes;
                granted = GrantWaitersLocked();
            }

            SignalGranted(granted);
        }

        private void CancelWaiter(Waiter waiter, CancellationToken token)
        {
            List<Waiter>? granted = null;
            bool shouldCancel = false;

            lock (_gate)
            {
                if (!waiter.Granted && !waiter.Signal.Task.IsCompleted && !waiter.Cancelled)
                {
                    waiter.Cancelled = true;
                    shouldCancel = true;
                    granted = GrantWaitersLocked();
                }
            }

            if (shouldCancel)
            {
                waiter.Signal.TrySetCanceled(token);
            }

            SignalGranted(granted);
        }

        private bool CanGrantLocked(long requestedBytes)
        {
            return _inFlightBytes == 0
                || (_inFlightBytes <= long.MaxValue - requestedBytes && _inFlightBytes + requestedBytes <= _maxBytes);
        }

        private void CommitGrantLocked(long requestedBytes)
        {
            _inFlightBytes = _inFlightBytes > long.MaxValue - requestedBytes
                ? long.MaxValue
                : _inFlightBytes + requestedBytes;
            if (_inFlightBytes > _peakInFlightBytes)
            {
                _peakInFlightBytes = _inFlightBytes;
            }
        }

        private List<Waiter>? GrantWaitersLocked()
        {
            List<Waiter>? granted = null;
            while (_waiters.Count > 0)
            {
                Waiter head = _waiters.Peek();
                if (head.Cancelled || head.Signal.Task.IsCompleted)
                {
                    _waiters.Dequeue();
                    continue;
                }

                if (!CanGrantLocked(head.RequestedBytes))
                {
                    break;
                }

                head.Granted = true;
                _waiters.Dequeue();
                CommitGrantLocked(head.RequestedBytes);
                granted ??= new List<Waiter>(2);
                granted.Add(head);
            }

            return granted;
        }

        private static void SignalGranted(List<Waiter>? granted)
        {
            if (granted == null)
            {
                return;
            }

            for (int i = 0; i < granted.Count; i++)
            {
                granted[i].Signal.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Runs bounded, storage- and memory-aware staged async pipelines with byte backpressure,
    /// per-item error isolation, optional deterministic in-order finalization, and leak-free cancellation.
    /// </summary>
    public sealed class BoundedStagedPipeline
    {
        private readonly record struct LoadedItem<TItem, TLoaded>(TItem Item, int Index, TLoaded Loaded);
        private readonly record struct PendingWriteItem<TItem, TPrepared>(
            TItem Item,
            int Index,
            TPrepared Payload,
            ByteBackpressureLease Lease);

        private sealed class OrderedFinalizer<TItem, TWritten>
        {
            private readonly record struct CompletedSlot(bool HasValue, TWritten? Value);

            private readonly object _gate = new();
            private readonly IReadOnlyList<TItem> _items;
            private readonly Action<TWritten, int> _finalize;
            private readonly Action<TItem, int, Exception>? _onError;
            private readonly Dictionary<int, CompletedSlot> _pending = new();
            private int _nextIndex;
            private bool _draining;

            public OrderedFinalizer(
                IReadOnlyList<TItem> items,
                Action<TWritten, int> finalize,
                Action<TItem, int, Exception>? onError)
            {
                _items = items;
                _finalize = finalize;
                _onError = onError;
            }

            public void Complete(int index, TWritten value)
            {
                EnqueueAndDrain(index, new CompletedSlot(true, value));
            }

            public void Skip(int index)
            {
                EnqueueAndDrain(index, new CompletedSlot(false, default));
            }

            public async ValueTask DisposePendingAsync()
            {
                List<TWritten>? toDispose = null;
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        return;
                    }

                    foreach (CompletedSlot slot in _pending.Values)
                    {
                        if (slot.HasValue && slot.Value is IDisposable or IAsyncDisposable)
                        {
                            toDispose ??= new List<TWritten>();
                            toDispose.Add(slot.Value);
                        }
                    }

                    _pending.Clear();
                }

                if (toDispose != null)
                {
                    for (int i = 0; i < toDispose.Count; i++)
                    {
                        await DisposeIfDisposableAsync(toDispose[i]).ConfigureAwait(false);
                    }
                }
            }

            private void EnqueueAndDrain(int index, CompletedSlot slot)
            {
                lock (_gate)
                {
                    if (index < _nextIndex)
                    {
                        return;
                    }

                    _pending[index] = slot;
                    if (_draining)
                    {
                        return;
                    }

                    _draining = true;
                }

                bool resetDone = false;
                try
                {
                    while (true)
                    {
                        int currentIndex;
                        CompletedSlot ready;
                        lock (_gate)
                        {
                            if (!_pending.Remove(_nextIndex, out ready))
                            {
                                _draining = false;
                                resetDone = true;
                                return;
                            }

                            currentIndex = _nextIndex;
                            _nextIndex++;
                        }

                        if (!ready.HasValue)
                        {
                            continue;
                        }

                        try
                        {
                            _finalize(ready.Value!, currentIndex);
                        }
                        catch (Exception ex)
                        {
                            _onError?.Invoke(_items[currentIndex], currentIndex, ex);
                        }
                    }
                }
                finally
                {
                    if (!resetDone)
                    {
                        lock (_gate)
                        {
                            _draining = false;
                        }
                    }
                }
            }
        }

        public static async Task RunAsync<TItem, TPrepared, TWritten>(
            IReadOnlyList<TItem> items,
            PipelineStageConcurrency concurrency,
            Func<TItem, int, CancellationToken, ValueTask<TPrepared>> prepareStage,
            Func<TPrepared, long> estimatePendingBytes,
            Func<TPrepared, CancellationToken, ValueTask<TWritten>> writeStage,
            Action<TWritten, int>? finalizeInOrder = null,
            Action<TItem, int, Exception>? onError = null,
            CancellationToken cancellationToken = default,
            ByteBackpressureGate? backpressureGate = null,
            bool preserveFinalizationOrder = true)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(prepareStage);
            ArgumentNullException.ThrowIfNull(estimatePendingBytes);
            ArgumentNullException.ThrowIfNull(writeStage);

            if (items.Count == 0)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int queueCapacity = Math.Max(1, concurrency.BoundedQueueCapacity);
            int prepareWorkerCount = Math.Max(1, Math.Min(items.Count, concurrency.DecodeAndConvert));
            int writeWorkerCount = Math.Max(1, Math.Min(items.Count, concurrency.Write));

            using ByteBackpressureGate? ownedGate = backpressureGate == null
                ? new ByteBackpressureGate(Math.Max(1L, concurrency.MaxPendingWriteBytes))
                : null;
            ByteBackpressureGate gate = backpressureGate ?? ownedGate!;

            var errorGate = new object();
            Action<TItem, int, Exception>? safeOnError = onError == null
                ? null
                : (item, idx, ex) =>
                {
                    lock (errorGate)
                    {
                        onError(item, idx, ex);
                    }
                };

            OrderedFinalizer<TItem, TWritten>? finalizer = finalizeInOrder != null && preserveFinalizationOrder
                ? new OrderedFinalizer<TItem, TWritten>(items, finalizeInOrder, safeOnError)
                : null;

            Channel<PendingWriteItem<TItem, TPrepared>> writeChannel =
                Channel.CreateBounded<PendingWriteItem<TItem, TPrepared>>(
                    new BoundedChannelOptions(queueCapacity)
                    {
                        SingleWriter = false,
                        SingleReader = false,
                        FullMode = BoundedChannelFullMode.Wait
                    });

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken stageCt = pipelineCts.Token;
            Exception? firstFault = null;

            void FaultPipeline(Exception ex)
            {
                Interlocked.CompareExchange(ref firstFault, ex, null);
                try
                {
                    pipelineCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                writeChannel.Writer.TryComplete(ex);
            }

            int nextIndex = -1;

            Task prepareCoordinator = RunPrepareCoordinatorAsync(
                items,
                prepareWorkerCount,
                () => Interlocked.Increment(ref nextIndex),
                prepareStage,
                estimatePendingBytes,
                gate,
                writeChannel.Writer,
                finalizer,
                safeOnError,
                FaultPipeline,
                stageCt);

            Task writeCoordinator = RunWriteCoordinatorAsync(
                items,
                writeWorkerCount,
                writeChannel.Reader,
                writeStage,
                finalizeInOrder,
                finalizer,
                safeOnError,
                FaultPipeline,
                stageCt);

            try
            {
                await Task.WhenAll(prepareCoordinator, writeCoordinator).ConfigureAwait(false);
            }
            catch when (firstFault != null)
            {
            }
            finally
            {
                await DrainPendingWritesAsync(writeChannel.Reader).ConfigureAwait(false);
                if (finalizer != null)
                {
                    await finalizer.DisposePendingAsync().ConfigureAwait(false);
                }
            }

            if (firstFault != null)
            {
                ExceptionDispatchInfo.Capture(firstFault).Throw();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        public static async Task RunAsync<TItem, TLoaded, TProcessed, TWritten>(
            IReadOnlyList<TItem> items,
            PipelineStageConcurrency concurrency,
            Func<TItem, int, CancellationToken, ValueTask<TLoaded>> loadStage,
            Func<TLoaded, int, CancellationToken, ValueTask<TProcessed>> processStage,
            Func<TProcessed, long> estimatePendingBytes,
            Func<TProcessed, CancellationToken, ValueTask<TWritten>> writeStage,
            Action<TWritten, int>? finalizeInOrder = null,
            Action<TItem, int, Exception>? onError = null,
            CancellationToken cancellationToken = default,
            ByteBackpressureGate? backpressureGate = null,
            bool preserveFinalizationOrder = true)
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(loadStage);
            ArgumentNullException.ThrowIfNull(processStage);
            ArgumentNullException.ThrowIfNull(estimatePendingBytes);
            ArgumentNullException.ThrowIfNull(writeStage);

            if (items.Count == 0)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int queueCapacity = Math.Max(1, concurrency.BoundedQueueCapacity);
            int loadWorkerCount = Math.Max(1, Math.Min(items.Count, concurrency.ReadAndLoad));
            int processWorkerCount = Math.Max(1, Math.Min(items.Count, concurrency.DecodeAndConvert));
            int writeWorkerCount = Math.Max(1, Math.Min(items.Count, concurrency.Write));

            using ByteBackpressureGate? ownedGate = backpressureGate == null
                ? new ByteBackpressureGate(Math.Max(1L, concurrency.MaxPendingWriteBytes))
                : null;
            ByteBackpressureGate gate = backpressureGate ?? ownedGate!;

            var errorGate = new object();
            Action<TItem, int, Exception>? safeOnError = onError == null
                ? null
                : (item, idx, ex) =>
                {
                    lock (errorGate)
                    {
                        onError(item, idx, ex);
                    }
                };

            OrderedFinalizer<TItem, TWritten>? finalizer = finalizeInOrder != null && preserveFinalizationOrder
                ? new OrderedFinalizer<TItem, TWritten>(items, finalizeInOrder, safeOnError)
                : null;

            Channel<LoadedItem<TItem, TLoaded>> loadedChannel =
                Channel.CreateBounded<LoadedItem<TItem, TLoaded>>(
                    new BoundedChannelOptions(queueCapacity)
                    {
                        SingleWriter = false,
                        SingleReader = false,
                        FullMode = BoundedChannelFullMode.Wait
                    });

            Channel<PendingWriteItem<TItem, TProcessed>> writeChannel =
                Channel.CreateBounded<PendingWriteItem<TItem, TProcessed>>(
                    new BoundedChannelOptions(queueCapacity)
                    {
                        SingleWriter = false,
                        SingleReader = false,
                        FullMode = BoundedChannelFullMode.Wait
                    });

            using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            CancellationToken stageCt = pipelineCts.Token;
            Exception? firstFault = null;

            void FaultPipeline(Exception ex)
            {
                Interlocked.CompareExchange(ref firstFault, ex, null);
                try
                {
                    pipelineCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                loadedChannel.Writer.TryComplete(ex);
                writeChannel.Writer.TryComplete(ex);
            }

            int nextIndex = -1;

            Task loadCoordinator = RunLoadCoordinatorAsync(
                items,
                loadWorkerCount,
                () => Interlocked.Increment(ref nextIndex),
                loadStage,
                loadedChannel.Writer,
                finalizer,
                safeOnError,
                FaultPipeline,
                stageCt);

            Task processCoordinator = RunProcessCoordinatorAsync(
                processWorkerCount,
                loadedChannel.Reader,
                processStage,
                estimatePendingBytes,
                gate,
                writeChannel.Writer,
                finalizer,
                safeOnError,
                FaultPipeline,
                stageCt);

            Task writeCoordinator = RunWriteCoordinatorAsync(
                items,
                writeWorkerCount,
                writeChannel.Reader,
                writeStage,
                finalizeInOrder,
                finalizer,
                safeOnError,
                FaultPipeline,
                stageCt);

            try
            {
                await Task.WhenAll(loadCoordinator, processCoordinator, writeCoordinator).ConfigureAwait(false);
            }
            catch when (firstFault != null)
            {
            }
            finally
            {
                await DrainLoadedItemsAsync(loadedChannel.Reader).ConfigureAwait(false);
                await DrainPendingWritesAsync(writeChannel.Reader).ConfigureAwait(false);
                if (finalizer != null)
                {
                    await finalizer.DisposePendingAsync().ConfigureAwait(false);
                }
            }

            if (firstFault != null)
            {
                ExceptionDispatchInfo.Capture(firstFault).Throw();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        private static readonly WorkloadDescriptor LoadWorkDescriptor = new(
            WorkloadKind.IoBound,
            WorkloadPriority.Background,
            Source: "BoundedStagedPipeline.Load");

        private static readonly WorkloadDescriptor PrepareWorkDescriptor = new(
            WorkloadKind.Background,
            WorkloadPriority.Background,
            Source: "BoundedStagedPipeline.Prepare");

        private static readonly WorkloadDescriptor ProcessWorkDescriptor = new(
            WorkloadKind.Background,
            WorkloadPriority.Background,
            Source: "BoundedStagedPipeline.Process");

        private static readonly WorkloadDescriptor WriteWorkDescriptor = new(
            WorkloadKind.IoBound,
            WorkloadPriority.Normal,
            Source: "BoundedStagedPipeline.Write");

        private static async Task RunPrepareCoordinatorAsync<TItem, TPrepared, TWritten>(
            IReadOnlyList<TItem> items,
            int workerCount,
            Func<int> claimNextIndex,
            Func<TItem, int, CancellationToken, ValueTask<TPrepared>> prepareStage,
            Func<TPrepared, long> estimatePendingBytes,
            ByteBackpressureGate gate,
            ChannelWriter<PendingWriteItem<TItem, TPrepared>> writeWriter,
            OrderedFinalizer<TItem, TWritten>? finalizer,
            Action<TItem, int, Exception>? onError,
            Action<Exception> onFault,
            CancellationToken cancellationToken)
        {
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    try
                    {
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            int index = claimNextIndex();
                            if ((uint)index >= (uint)items.Count)
                            {
                                break;
                            }

                            TItem item = items[index];
                            await PrepareAndEnqueueAsync(
                                item,
                                index,
                                static (state, ct) => GlobalWorkloadCoordinator.Default.RunValueTaskAsync(
                                    PrepareWorkDescriptor,
                                    state,
                                    static (inner, innerCt) => inner.Stage(inner.Item, inner.Index, innerCt),
                                    ct),
                                (Stage: prepareStage, Item: item, Index: index),
                                sourceCandidate: null,
                                estimatePendingBytes,
                                gate,
                                writeWriter,
                                finalizer,
                                onError,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException && cancellationToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        onFault(ex);
                        throw;
                    }
                });
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                writeWriter.TryComplete();
            }
        }

        private static async Task RunLoadCoordinatorAsync<TItem, TLoaded, TWritten>(
            IReadOnlyList<TItem> items,
            int workerCount,
            Func<int> claimNextIndex,
            Func<TItem, int, CancellationToken, ValueTask<TLoaded>> loadStage,
            ChannelWriter<LoadedItem<TItem, TLoaded>> loadedWriter,
            OrderedFinalizer<TItem, TWritten>? finalizer,
            Action<TItem, int, Exception>? onError,
            Action<Exception> onFault,
            CancellationToken cancellationToken)
        {
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    try
                    {
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            int index = claimNextIndex();
                            if ((uint)index >= (uint)items.Count)
                            {
                                break;
                            }

                            TItem item = items[index];
                            bool hasLoaded = false;
                            TLoaded loaded = default!;
                            bool enqueued = false;

                            try
                            {
                                loaded = await GlobalWorkloadCoordinator.Default.RunValueTaskAsync(
                                    LoadWorkDescriptor,
                                    (Stage: loadStage, Item: item, Index: index),
                                    static (state, ct) => state.Stage(state.Item, state.Index, ct),
                                    cancellationToken).ConfigureAwait(false);
                                hasLoaded = true;
                                await loadedWriter.WriteAsync(new LoadedItem<TItem, TLoaded>(item, index, loaded), cancellationToken)
                                    .ConfigureAwait(false);
                                enqueued = true;
                            }
                            catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException && cancellationToken.IsCancellationRequested)
                            {
                                finalizer?.Skip(index);
                                break;
                            }
                            catch (Exception ex)
                            {
                                finalizer?.Skip(index);
                                onError?.Invoke(item, index, ex);
                            }
                            finally
                            {
                                if (hasLoaded && !enqueued)
                                {
                                    await DisposeIfDisposableAsync(loaded).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException && cancellationToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        onFault(ex);
                        throw;
                    }
                });
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                loadedWriter.TryComplete();
            }
        }

        private static async Task RunProcessCoordinatorAsync<TItem, TLoaded, TProcessed, TWritten>(
            int workerCount,
            ChannelReader<LoadedItem<TItem, TLoaded>> loadedReader,
            Func<TLoaded, int, CancellationToken, ValueTask<TProcessed>> processStage,
            Func<TProcessed, long> estimatePendingBytes,
            ByteBackpressureGate gate,
            ChannelWriter<PendingWriteItem<TItem, TProcessed>> writeWriter,
            OrderedFinalizer<TItem, TWritten>? finalizer,
            Action<TItem, int, Exception>? onError,
            Action<Exception> onFault,
            CancellationToken cancellationToken)
        {
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    try
                    {
                        while (await loadedReader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (loadedReader.TryRead(out LoadedItem<TItem, TLoaded> work))
                            {
                                bool forwardedSameInstance = false;
                                object? sourceCandidate = work.Loaded is IDisposable or IAsyncDisposable
                                    ? work.Loaded
                                    : null;
                                try
                                {
                                    forwardedSameInstance = await PrepareAndEnqueueAsync(
                                        work.Item,
                                        work.Index,
                                        static (state, ct) => GlobalWorkloadCoordinator.Default.RunValueTaskAsync(
                                            ProcessWorkDescriptor,
                                            state,
                                            static (inner, innerCt) => inner.Stage(inner.Loaded, inner.Index, innerCt),
                                            ct),
                                        (Stage: processStage, Loaded: work.Loaded, Index: work.Index),
                                        sourceCandidate,
                                        estimatePendingBytes,
                                        gate,
                                        writeWriter,
                                        finalizer,
                                        onError,
                                        cancellationToken).ConfigureAwait(false);
                                }
                                finally
                                {
                                    if (!forwardedSameInstance)
                                    {
                                        await DisposeIfDisposableAsync(work.Loaded).ConfigureAwait(false);
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        onFault(ex);
                        throw;
                    }
                });
            }

            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            finally
            {
                writeWriter.TryComplete();
            }
        }

        private static async Task<bool> PrepareAndEnqueueAsync<TItem, TState, TPrepared, TWritten>(
            TItem item,
            int index,
            Func<TState, CancellationToken, ValueTask<TPrepared>> produce,
            TState state,
            object? sourceCandidate,
            Func<TPrepared, long> estimatePendingBytes,
            ByteBackpressureGate gate,
            ChannelWriter<PendingWriteItem<TItem, TPrepared>> writeWriter,
            OrderedFinalizer<TItem, TWritten>? finalizer,
            Action<TItem, int, Exception>? onError,
            CancellationToken cancellationToken)
        {
            bool hasPrepared = false;
            TPrepared prepared = default!;
            ByteBackpressureLease? lease = null;
            bool enqueued = false;

            try
            {
                prepared = await produce(state, cancellationToken).ConfigureAwait(false);
                hasPrepared = true;
                long pendingBytes = Math.Max(0L, estimatePendingBytes(prepared));
                lease = await gate.AcquireAsync(pendingBytes, cancellationToken).ConfigureAwait(false);
                await writeWriter.WriteAsync(
                    new PendingWriteItem<TItem, TPrepared>(item, index, prepared, lease),
                    cancellationToken).ConfigureAwait(false);
                enqueued = true;
                return sourceCandidate != null && ReferenceEquals(sourceCandidate, prepared);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException && cancellationToken.IsCancellationRequested)
            {
                finalizer?.Skip(index);
                return false;
            }
            catch (Exception ex)
            {
                finalizer?.Skip(index);
                onError?.Invoke(item, index, ex);
                return false;
            }
            finally
            {
                if (!enqueued)
                {
                    lease?.Dispose();
                    bool isForwardedSource = sourceCandidate != null && ReferenceEquals(sourceCandidate, prepared);
                    if (hasPrepared && !isForwardedSource)
                    {
                        await DisposeIfDisposableAsync(prepared).ConfigureAwait(false);
                    }
                }
            }
        }

        private static async Task RunWriteCoordinatorAsync<TItem, TPrepared, TWritten>(
            IReadOnlyList<TItem> items,
            int workerCount,
            ChannelReader<PendingWriteItem<TItem, TPrepared>> writeReader,
            Func<TPrepared, CancellationToken, ValueTask<TWritten>> writeStage,
            Action<TWritten, int>? finalizeInOrder,
            OrderedFinalizer<TItem, TWritten>? finalizer,
            Action<TItem, int, Exception>? onError,
            Action<Exception> onFault,
            CancellationToken cancellationToken)
        {
            var workers = new Task[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    try
                    {
                        while (await writeReader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            while (writeReader.TryRead(out PendingWriteItem<TItem, TPrepared> work))
                            {
                                bool hasWritten = false;
                                TWritten written = default!;
                                try
                                {
                                    written = await GlobalWorkloadCoordinator.Default.RunValueTaskAsync(
                                        WriteWorkDescriptor,
                                        (Stage: writeStage, Payload: work.Payload),
                                        static (state, ct) => state.Stage(state.Payload, ct),
                                        cancellationToken).ConfigureAwait(false);
                                    hasWritten = true;
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                {
                                    finalizer?.Skip(work.Index);
                                    continue;
                                }
                                catch (Exception ex)
                                {
                                    finalizer?.Skip(work.Index);
                                    onError?.Invoke(work.Item, work.Index, ex);
                                    continue;
                                }
                                finally
                                {
                                    work.Lease.Dispose();
                                    if (!(hasWritten && ReferenceEquals(work.Payload, written)))
                                    {
                                        await DisposeIfDisposableAsync(work.Payload).ConfigureAwait(false);
                                    }
                                }

                                if (hasWritten && finalizeInOrder != null)
                                {
                                    if (finalizer != null)
                                    {
                                        finalizer.Complete(work.Index, written);
                                    }
                                    else
                                    {
                                        try
                                        {
                                            finalizeInOrder(written, work.Index);
                                        }
                                        catch (Exception ex)
                                        {
                                            onError?.Invoke(items[work.Index], work.Index, ex);
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        onFault(ex);
                        throw;
                    }
                });
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        private static async Task DrainLoadedItemsAsync<TItem, TLoaded>(
            ChannelReader<LoadedItem<TItem, TLoaded>> reader)
        {
            while (reader.TryRead(out LoadedItem<TItem, TLoaded> item))
            {
                await DisposeIfDisposableAsync(item.Loaded).ConfigureAwait(false);
            }
        }

        private static async Task DrainPendingWritesAsync<TItem, TPrepared>(
            ChannelReader<PendingWriteItem<TItem, TPrepared>> reader)
        {
            while (reader.TryRead(out PendingWriteItem<TItem, TPrepared> item))
            {
                item.Lease.Dispose();
                await DisposeIfDisposableAsync(item.Payload).ConfigureAwait(false);
            }
        }

        private static async ValueTask DisposeIfDisposableAsync<T>(T value)
        {
            if (value is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (value is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
