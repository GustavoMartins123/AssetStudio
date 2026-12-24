using System;
using System.Threading;
using AssetStudio.Scheduling;

namespace AssetStudio;

internal sealed class AssetLoadQueue(AssetsManager manager)
{
    internal async System.Threading.Tasks.Task DrainLoadQueueAsync(
        LoadContext context,
        bool highPriority,
        int configuredThreadCount,
        Func<int> incrementCompletedCount)
    {
        if (context.Queue.IsEmpty)
        {
            return;
        }

        var budget = manager.MemoryBudget;
        var workPriority = highPriority ? WorkPriority.Interactive : WorkPriority.Batch;
        var coordPriority = highPriority ? WorkloadPriority.Interactive : WorkloadPriority.Normal;
        int coordinatedIo = GlobalWorkloadCoordinator.Default.GetEffectiveConcurrency(WorkloadKind.IoBound, coordPriority);
        int boundedConfigured = Math.Min(configuredThreadCount, coordinatedIo);
        int effectiveThreads = budget != null
            ? Math.Min(boundedConfigured, budget.EffectiveMaxIoConcurrency)
            : boundedConfigured;
        int threadCount = Math.Min(highPriority && manager.LazyLoading ? 1 : effectiveThreads, Math.Max(1, context.Queue.Count));
        if (threadCount < 1) threadCount = 1;
        using var lazyLoadGateLease = manager.LazyLoading && !highPriority ? manager.Concurrency.GetLazyLoadGate(configuredThreadCount) : null;
        var lazyLoadGateForOperation = lazyLoadGateLease?.Semaphore;

        int activeWorkers = threadCount;
        var tasks = new System.Threading.Tasks.Task[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = System.Threading.Tasks.Task.Run(async () =>
            {
                bool isWorkerActive = true;
                try
                {
                    while (true)
                    {
                        await manager.YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken).ConfigureAwait(false);

                        if (manager.EffectiveShouldStopLoading || manager.IsCanceledOrSuperseded(context))
                        {
                            break;
                        }

                        if (context.Queue.TryDequeue(out var file))
                        {
                            manager.ThrowIfMemoryPressureTooHighForInstance("loading files");

                            if (manager.EffectiveShouldStopLoading || manager.IsCanceledOrSuperseded(context))
                            {
                                break;
                            }

                            if (!isWorkerActive)
                            {
                                Interlocked.Increment(ref activeWorkers);
                                isWorkerActive = true;
                            }

                            try
                            {
                                bool gateEntered = false;
                                if (lazyLoadGateForOperation != null)
                                {
                                    await lazyLoadGateForOperation.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                                    gateEntered = true;
                                }

                                try
                                {
                                    manager.ThrowIfCanceledOrSuperseded(context);
                                    using var ioSlot = budget != null
                                        ? await budget.AcquireIoSlotAsync(workPriority, context.CancellationToken).ConfigureAwait(false)
                                        : null;
                                    AssetContainerLoader.LoadFile(manager, file, context);
                                }
                                finally
                                {
                                    if (gateEntered && lazyLoadGateForOperation != null)
                                    {
                                        try { lazyLoadGateForOperation.Release(); } catch (ObjectDisposedException) { }
                                    }
                                }
                            }
                            catch (ObjectDisposedException) when (manager.IsDisposed)
                            {
                                break;
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch (Exception ex)
                            {
                                context.ReportLoadError($"Error loading file {file}", ex, filePath: file, defaultStage: AssetOperationStage.Read);
                            }
                            var completed = incrementCompletedCount();
                            manager.ReportProgress(completed, Volatile.Read(ref context.TotalCount));
                        }
                        else
                        {
                            var waitTask = context.GetQueueChangedTask();
                            if (isWorkerActive)
                            {
                                isWorkerActive = false;
                                if (Interlocked.Decrement(ref activeWorkers) == 0 && context.Queue.IsEmpty)
                                {
                                    context.SignalQueueChanged();
                                    break;
                                }
                            }
                            else if (Volatile.Read(ref activeWorkers) == 0 && context.Queue.IsEmpty)
                            {
                                context.SignalQueueChanged();
                                break;
                            }

                            if (!context.Queue.IsEmpty || manager.EffectiveShouldStopLoading || manager.IsCanceledOrSuperseded(context))
                            {
                                continue;
                            }

                            try
                            {
                                await waitTask.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    if (isWorkerActive)
                    {
                        isWorkerActive = false;
                        if (System.Threading.Interlocked.Decrement(ref activeWorkers) == 0)
                        {
                            context.SignalQueueChanged();
                        }
                    }
                }
            });
        }
        await System.Threading.Tasks.Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
