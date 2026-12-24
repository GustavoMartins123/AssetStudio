#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Scheduling;

/// <summary>
/// Thread-safe multi-priority work queue with optional bounded capacity backpressure,
/// anti-starvation fairness quantum, deterministic cancellation, and clean shutdown.
/// </summary>
public sealed class PriorityWorkQueue<T> : IDisposable
{
    public const int DefaultInteractiveBurstFairnessLimit = 8;

    private const int PriorityLevelCount = 5;

    private sealed class EnqueueWaiter : IDisposable
    {
        public readonly T Item;
        public readonly WorkloadPriority Priority;
        public readonly TaskCompletionSource<bool> Tcs;
        public LinkedListNode<EnqueueWaiter>? Node;
        public CancellationTokenRegistration Registration;
        public int HasRegistration;
        public bool Completed;

        public EnqueueWaiter(T item, WorkloadPriority priority)
        {
            Item = item;
            Priority = priority;
            Tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void SetRegistration(CancellationTokenRegistration registration)
        {
            Registration = registration;
            Volatile.Write(ref HasRegistration, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref HasRegistration, 0) == 0)
            {
                return;
            }

            CancellationTokenRegistration registration = Registration;
            Registration = default;
            registration.Dispose();
        }
    }

    private sealed class DequeueWaiter : IDisposable
    {
        public readonly TaskCompletionSource<T> Tcs;
        public LinkedListNode<DequeueWaiter>? Node;
        public CancellationTokenRegistration Registration;
        public int HasRegistration;
        public bool Completed;

        public DequeueWaiter()
        {
            Tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void SetRegistration(CancellationTokenRegistration registration)
        {
            Registration = registration;
            Volatile.Write(ref HasRegistration, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref HasRegistration, 0) == 0)
            {
                return;
            }

            CancellationTokenRegistration registration = Registration;
            Registration = default;
            registration.Dispose();
        }
    }

    private readonly object _gate = new();
    private readonly Queue<T>[] _queues;
    private readonly LinkedList<EnqueueWaiter>[] _waitingProducers;
    private readonly LinkedList<DequeueWaiter> _waitingConsumers = new();
    private readonly int _capacity;
    private readonly int _interactiveBurstFairnessLimit;
    private int _queuedCount;
    private int _consecutiveInteractiveDequeues;
    private int _consecutiveNormalDequeues;
    private int _consecutiveInteractivePromotions;
    private int _consecutiveNormalPromotions;
    private bool _completed;
    private bool _disposed;

    public PriorityWorkQueue(
        int capacity = 0,
        int interactiveBurstFairnessLimit = DefaultInteractiveBurstFairnessLimit)
    {
        if (capacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Queue capacity cannot be negative.");
        }

        if (interactiveBurstFairnessLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(interactiveBurstFairnessLimit), interactiveBurstFairnessLimit, "Fairness limit cannot be negative.");
        }

        _capacity = capacity;
        _interactiveBurstFairnessLimit = interactiveBurstFairnessLimit;
        _queues = new Queue<T>[PriorityLevelCount];
        _waitingProducers = new LinkedList<EnqueueWaiter>[PriorityLevelCount];
        for (int i = 0; i < PriorityLevelCount; i++)
        {
            _queues[i] = new Queue<T>();
            _waitingProducers[i] = new LinkedList<EnqueueWaiter>();
        }
    }

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _queuedCount;
            }
        }
    }

    public bool IsCompleted
    {
        get
        {
            lock (_gate)
            {
                return _completed;
            }
        }
    }

    public bool TryEnqueue(T item, WorkloadPriority priority = WorkloadPriority.Normal)
    {
        int priorityIndex = ValidatePriorityIndex(priority);
        while (true)
        {
            DequeueWaiter? consumer;

            lock (_gate)
            {
                if (_disposed || _completed)
                {
                    return false;
                }

                consumer = DequeueLiveConsumerLocked();
                if (consumer == null)
                {
                    if (_capacity > 0 && _queuedCount >= _capacity)
                    {
                        return false;
                    }

                    _queues[priorityIndex].Enqueue(item);
                    _queuedCount++;
                    return true;
                }
            }

            consumer.Dispose();
            if (consumer.Tcs.TrySetResult(item))
            {
                return true;
            }
        }
    }

    public ValueTask EnqueueAsync(
        T item,
        WorkloadPriority priority = WorkloadPriority.Normal,
        CancellationToken cancellationToken = default)
    {
        int priorityIndex = ValidatePriorityIndex(priority);
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled(cancellationToken);
        }

        while (true)
        {
            DequeueWaiter? consumer;
            EnqueueWaiter? producerWaiter = null;

            lock (_gate)
            {
                if (_disposed)
                {
                    return ValueTask.FromException(new ObjectDisposedException(nameof(PriorityWorkQueue<T>)));
                }

                if (_completed)
                {
                    return ValueTask.FromException(new InvalidOperationException("PriorityWorkQueue has been completed."));
                }

                consumer = DequeueLiveConsumerLocked();
                if (consumer == null)
                {
                    if (_capacity == 0 || _queuedCount < _capacity)
                    {
                        _queues[priorityIndex].Enqueue(item);
                        _queuedCount++;
                        return ValueTask.CompletedTask;
                    }

                    producerWaiter = new EnqueueWaiter(item, priority);
                    producerWaiter.Node = _waitingProducers[priorityIndex].AddLast(producerWaiter);
                }
            }

            if (consumer != null)
            {
                consumer.Dispose();
                if (consumer.Tcs.TrySetResult(item))
                {
                    return ValueTask.CompletedTask;
                }

                continue;
            }

            if (cancellationToken.CanBeCanceled)
            {
                var registration = cancellationToken.Register(static state =>
                {
                    var (queue, waiter, token) = ((PriorityWorkQueue<T>, EnqueueWaiter, CancellationToken))state!;
                    queue.CancelProducer(waiter, token);
                }, (this, producerWaiter!, cancellationToken));

                bool disposeImmediately;
                lock (_gate)
                {
                    if (producerWaiter!.Completed)
                    {
                        disposeImmediately = true;
                    }
                    else
                    {
                        producerWaiter.SetRegistration(registration);
                        disposeImmediately = false;
                    }
                }

                if (disposeImmediately)
                {
                    registration.Dispose();
                }
            }

            return new ValueTask(producerWaiter!.Tcs.Task);
        }
    }

    public bool TryDequeue(out T item) => TryDequeue(out item, out _);

    public bool TryDequeue(out T item, out WorkloadPriority priority)
    {
        EnqueueWaiter? promotedProducer = null;
        bool dequeued;

        lock (_gate)
        {
            dequeued = TryDequeueItemLocked(out item, out priority);
            if (dequeued && _capacity > 0 && _queuedCount < _capacity)
            {
                promotedProducer = TryDequeueLiveProducerLocked();
                if (promotedProducer != null)
                {
                    _queues[(int)promotedProducer.Priority].Enqueue(promotedProducer.Item);
                    _queuedCount++;
                }
            }
        }

        if (promotedProducer != null)
        {
            promotedProducer.Dispose();
            promotedProducer.Tcs.TrySetResult(true);
        }

        return dequeued;
    }

    public ValueTask<T> DequeueAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<T>(cancellationToken);
        }

        T item;
        bool dequeued;
        EnqueueWaiter? promotedProducer = null;
        DequeueWaiter? consumerWaiter = null;

        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.FromException<T>(new ObjectDisposedException(nameof(PriorityWorkQueue<T>)));
            }

            dequeued = TryDequeueItemLocked(out item, out _);
            if (dequeued)
            {
                if (_capacity > 0 && _queuedCount < _capacity)
                {
                    promotedProducer = TryDequeueLiveProducerLocked();
                    if (promotedProducer != null)
                    {
                        _queues[(int)promotedProducer.Priority].Enqueue(promotedProducer.Item);
                        _queuedCount++;
                    }
                }
            }
            else if (_completed)
            {
                return ValueTask.FromException<T>(new InvalidOperationException("PriorityWorkQueue has been completed and drained."));
            }
            else
            {
                consumerWaiter = new DequeueWaiter();
                consumerWaiter.Node = _waitingConsumers.AddLast(consumerWaiter);
            }
        }

        if (dequeued)
        {
            if (promotedProducer != null)
            {
                promotedProducer.Dispose();
                promotedProducer.Tcs.TrySetResult(true);
            }

            return ValueTask.FromResult(item);
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(static state =>
            {
                var (queue, waiter, token) = ((PriorityWorkQueue<T>, DequeueWaiter, CancellationToken))state!;
                queue.CancelConsumer(waiter, token);
            }, (this, consumerWaiter!, cancellationToken));

            bool disposeImmediately;
            lock (_gate)
            {
                if (consumerWaiter!.Completed)
                {
                    disposeImmediately = true;
                }
                else
                {
                    consumerWaiter.SetRegistration(registration);
                    disposeImmediately = false;
                }
            }

            if (disposeImmediately)
            {
                registration.Dispose();
            }
        }

        return new ValueTask<T>(consumerWaiter!.Tcs.Task);
    }

    public void Complete()
    {
        List<EnqueueWaiter>? rejectedProducers = null;
        List<DequeueWaiter>? drainedConsumers = null;

        lock (_gate)
        {
            if (_completed || _disposed)
            {
                return;
            }

            _completed = true;
            rejectedProducers = CollectAllProducersLocked();
            if (_queuedCount == 0)
            {
                drainedConsumers = CollectAllConsumersLocked();
            }
        }

        if (rejectedProducers != null)
        {
            var completedEx = new InvalidOperationException("PriorityWorkQueue has been completed.");
            for (int i = 0; i < rejectedProducers.Count; i++)
            {
                var producer = rejectedProducers[i];
                producer.Dispose();
                producer.Tcs.TrySetException(completedEx);
            }
        }

        if (drainedConsumers != null)
        {
            var completedEx = new InvalidOperationException("PriorityWorkQueue has been completed and drained.");
            for (int i = 0; i < drainedConsumers.Count; i++)
            {
                var consumer = drainedConsumers[i];
                consumer.Dispose();
                consumer.Tcs.TrySetException(completedEx);
            }
        }
    }

    public void Dispose()
    {
        List<EnqueueWaiter>? rejectedProducers;
        List<DequeueWaiter>? rejectedConsumers;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _completed = true;
            rejectedProducers = CollectAllProducersLocked();
            rejectedConsumers = CollectAllConsumersLocked();
            for (int i = 0; i < PriorityLevelCount; i++)
            {
                _queues[i].Clear();
            }

            _queuedCount = 0;
        }

        var disposedEx = new ObjectDisposedException(nameof(PriorityWorkQueue<T>));
        if (rejectedProducers != null)
        {
            for (int i = 0; i < rejectedProducers.Count; i++)
            {
                var producer = rejectedProducers[i];
                producer.Dispose();
                producer.Tcs.TrySetException(disposedEx);
            }
        }

        if (rejectedConsumers != null)
        {
            for (int i = 0; i < rejectedConsumers.Count; i++)
            {
                var consumer = rejectedConsumers[i];
                consumer.Dispose();
                consumer.Tcs.TrySetException(disposedEx);
            }
        }
    }

    private bool TryDequeueItemLocked(out T item, out WorkloadPriority priority)
    {
        bool hasInteractive = _queues[(int)WorkloadPriority.Interactive].Count > 0;
        bool hasNormal = _queues[(int)WorkloadPriority.High].Count > 0 || _queues[(int)WorkloadPriority.Normal].Count > 0;
        bool hasBackground = _queues[(int)WorkloadPriority.Background].Count > 0 || _queues[(int)WorkloadPriority.Speculative].Count > 0;

        if (!hasInteractive && !hasNormal && !hasBackground)
        {
            item = default!;
            priority = WorkloadPriority.Normal;
            return false;
        }

        bool preferLower = _interactiveBurstFairnessLimit > 0
            && hasInteractive
            && (hasNormal || hasBackground)
            && _consecutiveInteractiveDequeues >= _interactiveBurstFairnessLimit;

        if (preferLower)
        {
            if (TryPopNormalLocked(out item, out priority))
            {
                _consecutiveInteractiveDequeues = 0;
                _consecutiveNormalDequeues = hasBackground ? _consecutiveNormalDequeues + 1 : 0;
                return true;
            }

            if (TryPopBackgroundLocked(out item, out priority))
            {
                _consecutiveInteractiveDequeues = 0;
                _consecutiveNormalDequeues = 0;
                return true;
            }
        }

        if (hasInteractive)
        {
            item = _queues[(int)WorkloadPriority.Interactive].Dequeue();
            priority = WorkloadPriority.Interactive;
            _queuedCount--;
            _consecutiveInteractiveDequeues = (hasNormal || hasBackground) ? _consecutiveInteractiveDequeues + 1 : 0;
            return true;
        }

        bool preferBg = _interactiveBurstFairnessLimit > 0
            && hasNormal
            && hasBackground
            && _consecutiveNormalDequeues >= _interactiveBurstFairnessLimit;

        if (preferBg && TryPopBackgroundLocked(out item, out priority))
        {
            _consecutiveNormalDequeues = 0;
            return true;
        }

        if (TryPopNormalLocked(out item, out priority))
        {
            _consecutiveNormalDequeues = hasBackground ? _consecutiveNormalDequeues + 1 : 0;
            return true;
        }

        if (TryPopBackgroundLocked(out item, out priority))
        {
            _consecutiveNormalDequeues = 0;
            return true;
        }

        item = default!;
        priority = WorkloadPriority.Normal;
        return false;
    }

    private bool TryPopNormalLocked(out T item, out WorkloadPriority priority)
    {
        if (_queues[(int)WorkloadPriority.High].Count > 0)
        {
            item = _queues[(int)WorkloadPriority.High].Dequeue();
            priority = WorkloadPriority.High;
            _queuedCount--;
            return true;
        }

        if (_queues[(int)WorkloadPriority.Normal].Count > 0)
        {
            item = _queues[(int)WorkloadPriority.Normal].Dequeue();
            priority = WorkloadPriority.Normal;
            _queuedCount--;
            return true;
        }

        item = default!;
        priority = WorkloadPriority.Normal;
        return false;
    }

    private bool TryPopBackgroundLocked(out T item, out WorkloadPriority priority)
    {
        if (_queues[(int)WorkloadPriority.Background].Count > 0)
        {
            item = _queues[(int)WorkloadPriority.Background].Dequeue();
            priority = WorkloadPriority.Background;
            _queuedCount--;
            return true;
        }

        if (_queues[(int)WorkloadPriority.Speculative].Count > 0)
        {
            item = _queues[(int)WorkloadPriority.Speculative].Dequeue();
            priority = WorkloadPriority.Speculative;
            _queuedCount--;
            return true;
        }

        item = default!;
        priority = WorkloadPriority.Background;
        return false;
    }

    private DequeueWaiter? DequeueLiveConsumerLocked()
    {
        while (_waitingConsumers.First != null)
        {
            var node = _waitingConsumers.First;
            _waitingConsumers.RemoveFirst();
            var waiter = node.Value;
            waiter.Node = null;
            if (!waiter.Completed)
            {
                waiter.Completed = true;
                return waiter;
            }
        }

        return null;
    }

    private EnqueueWaiter? TryDequeueLiveProducerLocked()
    {
        bool hasInteractive = _waitingProducers[(int)WorkloadPriority.Interactive].Count > 0;
        bool hasNormal = _waitingProducers[(int)WorkloadPriority.High].Count > 0
            || _waitingProducers[(int)WorkloadPriority.Normal].Count > 0;
        bool hasBackground = _waitingProducers[(int)WorkloadPriority.Background].Count > 0
            || _waitingProducers[(int)WorkloadPriority.Speculative].Count > 0;

        if (!hasInteractive && !hasNormal && !hasBackground)
        {
            return null;
        }

        bool preferLower = _interactiveBurstFairnessLimit > 0
            && hasInteractive
            && (hasNormal || hasBackground)
            && _consecutiveInteractivePromotions >= _interactiveBurstFairnessLimit;

        if (preferLower)
        {
            var fairNormal = TryPopNormalProducerLocked();
            if (fairNormal != null)
            {
                _consecutiveInteractivePromotions = 0;
                _consecutiveNormalPromotions = hasBackground ? _consecutiveNormalPromotions + 1 : 0;
                return fairNormal;
            }

            var fairBg = TryPopBackgroundProducerLocked();
            if (fairBg != null)
            {
                _consecutiveInteractivePromotions = 0;
                _consecutiveNormalPromotions = 0;
                return fairBg;
            }
        }

        var interactive = TryPopLiveProducerFromListLocked(_waitingProducers[(int)WorkloadPriority.Interactive]);
        if (interactive != null)
        {
            _consecutiveInteractivePromotions = (hasNormal || hasBackground) ? _consecutiveInteractivePromotions + 1 : 0;
            return interactive;
        }

        bool preferBg = _interactiveBurstFairnessLimit > 0
            && hasNormal
            && hasBackground
            && _consecutiveNormalPromotions >= _interactiveBurstFairnessLimit;

        if (preferBg)
        {
            var fairBg = TryPopBackgroundProducerLocked();
            if (fairBg != null)
            {
                _consecutiveNormalPromotions = 0;
                return fairBg;
            }
        }

        var normal = TryPopNormalProducerLocked();
        if (normal != null)
        {
            _consecutiveNormalPromotions = hasBackground ? _consecutiveNormalPromotions + 1 : 0;
            return normal;
        }

        var bg = TryPopBackgroundProducerLocked();
        if (bg != null)
        {
            _consecutiveNormalPromotions = 0;
            return bg;
        }

        return null;
    }

    private EnqueueWaiter? TryPopNormalProducerLocked()
    {
        return TryPopLiveProducerFromListLocked(_waitingProducers[(int)WorkloadPriority.High])
            ?? TryPopLiveProducerFromListLocked(_waitingProducers[(int)WorkloadPriority.Normal]);
    }

    private EnqueueWaiter? TryPopBackgroundProducerLocked()
    {
        return TryPopLiveProducerFromListLocked(_waitingProducers[(int)WorkloadPriority.Background])
            ?? TryPopLiveProducerFromListLocked(_waitingProducers[(int)WorkloadPriority.Speculative]);
    }

    private static EnqueueWaiter? TryPopLiveProducerFromListLocked(LinkedList<EnqueueWaiter> list)
    {
        while (list.First != null)
        {
            var node = list.First;
            list.RemoveFirst();
            var waiter = node.Value;
            waiter.Node = null;
            if (!waiter.Completed)
            {
                waiter.Completed = true;
                return waiter;
            }
        }

        return null;
    }

    private void CancelProducer(EnqueueWaiter waiter, CancellationToken token)
    {
        bool removed = false;
        lock (_gate)
        {
            if (!waiter.Completed && waiter.Node != null)
            {
                _waitingProducers[(int)waiter.Priority].Remove(waiter.Node);
                waiter.Node = null;
                waiter.Completed = true;
                removed = true;
            }
        }

        if (removed)
        {
            waiter.Dispose();
            waiter.Tcs.TrySetCanceled(token);
        }
    }

    private void CancelConsumer(DequeueWaiter waiter, CancellationToken token)
    {
        bool removed = false;
        lock (_gate)
        {
            if (!waiter.Completed && waiter.Node != null)
            {
                _waitingConsumers.Remove(waiter.Node);
                waiter.Node = null;
                waiter.Completed = true;
                removed = true;
            }
        }

        if (removed)
        {
            waiter.Dispose();
            waiter.Tcs.TrySetCanceled(token);
        }
    }

    private List<EnqueueWaiter>? CollectAllProducersLocked()
    {
        List<EnqueueWaiter>? result = null;
        for (int i = 0; i < PriorityLevelCount; i++)
        {
            var list = _waitingProducers[i];
            while (list.First != null)
            {
                var node = list.First;
                list.RemoveFirst();
                var waiter = node.Value;
                waiter.Node = null;
                if (!waiter.Completed)
                {
                    waiter.Completed = true;
                    result ??= new List<EnqueueWaiter>();
                    result.Add(waiter);
                }
            }
        }

        return result;
    }

    private List<DequeueWaiter>? CollectAllConsumersLocked()
    {
        List<DequeueWaiter>? result = null;
        while (_waitingConsumers.First != null)
        {
            var node = _waitingConsumers.First;
            _waitingConsumers.RemoveFirst();
            var waiter = node.Value;
            waiter.Node = null;
            if (!waiter.Completed)
            {
                waiter.Completed = true;
                result ??= new List<DequeueWaiter>();
                result.Add(waiter);
            }
        }

        return result;
    }

    private static int ValidatePriorityIndex(WorkloadPriority priority)
    {
        int index = (int)priority;
        if ((uint)index >= PriorityLevelCount)
        {
            throw new ArgumentOutOfRangeException(nameof(priority), priority, "Unknown workload priority.");
        }

        return index;
    }
}
