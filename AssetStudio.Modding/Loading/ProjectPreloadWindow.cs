using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;
using AssetStudio.Scheduling;

namespace AssetStudio.Modding
{
    internal static class ProjectPreloadWindow
    {
        private sealed class CtsLease
        {
            private int _refCount = 1;
            public CancellationTokenSource Cts { get; }

            public CtsLease(CancellationTokenSource cts)
            {
                Cts = cts;
            }

            public void AddRef() => Interlocked.Increment(ref _refCount);

            public void Release()
            {
                if (Interlocked.Decrement(ref _refCount) == 0)
                {
                    try
                    {
                        Cts.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        private sealed class WorkerEntry
        {
            public Task? Task;
            public bool Completed;
        }

        private sealed class PreloaderState
        {
            public CtsLease? ActiveCts;
            public readonly HashSet<string> InFlightUniqueIds = new(StringComparer.Ordinal);
            public readonly Dictionary<string, long> PreloadedBytesByUid = new(StringComparer.Ordinal);
            public readonly List<WorkerEntry> ActiveWorkers = new();
        }

        private static readonly ConditionalWeakTable<object, PreloaderState> States = new();

        internal static Task WaitForIdleAsync(object preloaderLock)
        {
            if (preloaderLock == null || !States.TryGetValue(preloaderLock, out var state))
            {
                return Task.CompletedTask;
            }

            Task[] snapshot;
            lock (preloaderLock)
            {
                if (state.ActiveWorkers.Count == 0)
                {
                    return Task.CompletedTask;
                }

                snapshot = new Task[state.ActiveWorkers.Count];
                for (int i = 0; i < state.ActiveWorkers.Count; i++)
                {
                    snapshot[i] = state.ActiveWorkers[i].Task ?? Task.CompletedTask;
                }
            }

            return Task.WhenAll(snapshot);
        }

        private static void SafeCancel(CancellationTokenSource cts)
        {
            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        internal static void PreprocessPreloadedAssetForPreview(AssetItem? item, CancellationToken token)
        {
            if (token.IsCancellationRequested || item?.Handle?.RealObject is not Mesh mesh)
            {
                return;
            }

            mesh.EnsureProcessed();
        }

        internal static bool IsLazyHandlePinnedForPreview(
            AssetHandle? handle,
            object preloaderLock,
            HashSet<string> preloadedUniqueIds,
            string? currentlySelectedUniqueId)
        {
            if (handle == null || !handle.HasUniqueId || preloaderLock == null || preloadedUniqueIds == null)
            {
                return false;
            }

            lock (preloaderLock)
            {
                if (preloadedUniqueIds.Count == 0 && string.IsNullOrEmpty(currentlySelectedUniqueId))
                {
                    return false;
                }

                var uniqueId = handle.UniqueID;
                return !string.IsNullOrEmpty(uniqueId)
                    && (preloadedUniqueIds.Contains(uniqueId)
                        || string.Equals(currentlySelectedUniqueId, uniqueId, StringComparison.Ordinal));
            }
        }

        internal static (List<AssetItem> SortedItemsToLoad, List<string> UniqueIdsToUnload) ComputePreloadWindowPlan(
            IEnumerable<AssetItem> visibleAssetItems,
            AssetItem currentItem,
            HashSet<string> preloadedUniqueIds,
            int maxWindowSize = ProjectLoadingService.AssetPreloadWindowSize,
            long maxTotalPreloadBytes = ProjectLoadingService.DefaultMaxPreloadWindowBytes,
            long maxSingleItemPreloadBytes = ProjectLoadingService.DefaultMaxSinglePreloadItemBytes)
        {
            if (visibleAssetItems == null || currentItem == null || maxWindowSize <= 0)
            {
                return (new List<AssetItem>(), new List<string>());
            }

            var preloadItems = visibleAssetItems
                .Where(item => item != null && item.Type == currentItem.Type)
                .ToList();

            var currentIdx = preloadItems.IndexOf(currentItem);
            if (currentIdx < 0)
            {
                return (new List<AssetItem>(), new List<string>());
            }

            int total = preloadItems.Count;
            int windowSize = Math.Min(maxWindowSize, total);
            int start = currentIdx - windowSize / 2;
            if (start < 0) start = 0;
            if (start + windowSize > total) start = total - windowSize;
            int end = start + windowSize - 1;

            var windowIndices = new List<int>(windowSize);
            for (int i = start; i <= end; i++)
            {
                windowIndices.Add(i);
            }

            windowIndices.Sort((a, b) =>
            {
                int distCmp = Math.Abs(a - currentIdx).CompareTo(Math.Abs(b - currentIdx));
                return distCmp != 0 ? distCmp : a.CompareTo(b);
            });

            var itemsToKeep = new HashSet<string>(StringComparer.Ordinal);
            var sortedItemsToLoad = new List<AssetItem>();
            long cumulativeBytes = 0;

            for (int n = 0; n < windowIndices.Count; n++)
            {
                var item = preloadItems[windowIndices[n]];
                if (item.Handle == null || string.IsNullOrEmpty(item.Handle.UniqueID))
                {
                    continue;
                }

                long itemBytes = item.Handle.ByteSize > 0 ? item.Handle.ByteSize : 0L;
                if (maxSingleItemPreloadBytes > 0 && itemBytes > maxSingleItemPreloadBytes)
                {
                    continue;
                }

                if (maxTotalPreloadBytes > 0
                    && (cumulativeBytes >= maxTotalPreloadBytes || cumulativeBytes + itemBytes > maxTotalPreloadBytes))
                {
                    break;
                }

                cumulativeBytes += itemBytes;
                itemsToKeep.Add(item.Handle.UniqueID);
                if (item.Handle.RealObject == null)
                {
                    sortedItemsToLoad.Add(item);
                }
            }

            var toUnload = new List<string>();
            if (preloadedUniqueIds != null)
            {
                foreach (var uid in preloadedUniqueIds)
                {
                    if (!itemsToKeep.Contains(uid))
                    {
                        toUnload.Add(uid);
                    }
                }
            }

            return (sortedItemsToLoad, toUnload);
        }

        internal static void CancelPreloadWindow(
            object preloaderLock,
            ref CancellationTokenSource? preloaderCts,
            HashSet<string>? preloadedUniqueIds = null,
            bool clearPreloadedIds = false)
        {
            if (preloaderLock == null)
            {
                return;
            }

            CtsLease? priorLeaseToCancel;
            CancellationTokenSource? unmanagedPriorCts;

            lock (preloaderLock)
            {
                if (States.TryGetValue(preloaderLock, out var state))
                {
                    CapturePriorCtsLocked(state, ref preloaderCts, out priorLeaseToCancel, out unmanagedPriorCts);
                }
                else
                {
                    priorLeaseToCancel = null;
                    unmanagedPriorCts = preloaderCts;
                    preloaderCts = null;
                }

                if (clearPreloadedIds)
                {
                    preloadedUniqueIds?.Clear();
                }
            }

            CancelPrior(priorLeaseToCancel, unmanagedPriorCts);
        }

        internal static void UpdatePreloadWindow(
            AssetsManager assetsManager,
            bool isProgressiveIndexingActive,
            IEnumerable<AssetItem> visibleAssetItems,
            AssetItem? currentItem,
            object preloaderLock,
            HashSet<string> preloadedUniqueIds,
            ref CancellationTokenSource? preloaderCts,
            Action<AssetItem> ensureLazyAssetReadyForPreview,
            int maxWindowSize = ProjectLoadingService.AssetPreloadWindowSize,
            int delayMilliseconds = 15,
            Func<bool>? shouldPausePreload = null,
            long maxTotalPreloadBytes = ProjectLoadingService.DefaultMaxPreloadWindowBytes,
            long maxSingleItemPreloadBytes = ProjectLoadingService.DefaultMaxSinglePreloadItemBytes)
        {
            if (assetsManager == null || !assetsManager.LazyLoading || isProgressiveIndexingActive || currentItem == null)
            {
                return;
            }

            var state = States.GetValue(preloaderLock, static _ => new PreloaderState());
            CtsLease? priorLeaseToCancel = null;
            CancellationTokenSource? unmanagedPriorCts = null;

            bool paused = false;
            try
            {
                paused = shouldPausePreload?.Invoke() == true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Preload pause callback failed: {ex.Message}");
                paused = true;
            }

            if (paused)
            {
                lock (preloaderLock)
                {
                    CapturePriorCtsLocked(state, ref preloaderCts, out priorLeaseToCancel, out unmanagedPriorCts);
                }

                CancelPrior(priorLeaseToCancel, unmanagedPriorCts);
                return;
            }

            HashSet<string> preloadedSnapshot;
            lock (preloaderLock)
            {
                preloadedSnapshot = new HashSet<string>(preloadedUniqueIds, StringComparer.Ordinal);
            }

            var projectKey = string.IsNullOrWhiteSpace(assetsManager.ProjectRoot) ? null : assetsManager.ProjectRoot;
            var currentUid = currentItem.Handle?.UniqueID;
            if (!string.IsNullOrEmpty(currentUid)
                && currentItem.Handle?.RealObject != null
                && preloadedSnapshot.Contains(currentUid))
            {
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.MaterializedObject, projectKey);
            }

            var (sortedItemsToLoad, toUnload) = ComputePreloadWindowPlan(
                visibleAssetItems,
                currentItem,
                preloadedSnapshot,
                maxWindowSize,
                maxTotalPreloadBytes,
                maxSingleItemPreloadBytes);

            List<string>? idsToUnload = null;
            CtsLease? newLease = null;
            CancellationToken token = default;

            lock (preloaderLock)
            {
                CapturePriorCtsLocked(state, ref preloaderCts, out priorLeaseToCancel, out unmanagedPriorCts);

                if (sortedItemsToLoad.Count == 0 && toUnload.Count == 0)
                {
                    // No new work and nothing to unload; do not allocate a CTS.
                }
                else
                {
                    if (toUnload.Count > 0)
                    {
                        idsToUnload = new List<string>(toUnload.Count);
                        foreach (var uid in toUnload)
                        {
                            if (!state.InFlightUniqueIds.Contains(uid))
                            {
                                preloadedUniqueIds.Remove(uid);
                                idsToUnload.Add(uid);
                            }
                        }
                    }

                    if (sortedItemsToLoad.Count > 0)
                    {
                        var newCts = new CancellationTokenSource();
                        newLease = new CtsLease(newCts);
                        token = newCts.Token;
                        preloaderCts = newCts;
                        state.ActiveCts = newLease;
                    }
                }
            }

            CancelPrior(priorLeaseToCancel, unmanagedPriorCts);

            if (idsToUnload != null)
            {
                foreach (var uid in idsToUnload)
                {
                    bool canUnload;
                    long trackedBytes = 0;
                    lock (preloaderLock)
                    {
                        canUnload = !preloadedUniqueIds.Contains(uid) && !state.InFlightUniqueIds.Contains(uid);
                        if (canUnload && state.PreloadedBytesByUid.Remove(uid, out var storedBytes))
                        {
                            trackedBytes = storedBytes;
                        }
                    }

                    if (!canUnload)
                    {
                        continue;
                    }

                    var handle = assetsManager.ProjectIndex.GetHandle(uid);
                    if (handle != null)
                    {
                        long reclaimedBytes = trackedBytes > 0
                            ? trackedBytes
                            : (handle.ByteSize > 0 ? handle.ByteSize : 0L);
                        LazyAssetResolutionService.UnloadAsset(handle);
                        CacheCoordinatorRegistry.Default.RecordEviction(
                            CacheCategory.MaterializedObject,
                            projectKey,
                            reclaimedBytes);
                        if (trackedBytes > 0)
                        {
                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                                CacheCategory.MaterializedObject,
                                projectKey,
                                -trackedBytes);
                        }
                    }
                    else if (trackedBytes > 0)
                    {
                        CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                            CacheCategory.MaterializedObject,
                            projectKey,
                            -trackedBytes);
                    }
                }
            }

            if (newLease == null)
            {
                return;
            }

            var capturedLease = newLease;
            var workerEntry = new WorkerEntry();
            async Task RunPreloadWorkerAsync()
            {
                try
                {
                    foreach (var item in sortedItemsToLoad)
                    {
                        if (token.IsCancellationRequested) break;

                        while (!token.IsCancellationRequested && (shouldPausePreload?.Invoke() == true || HasPendingInteractivePressure()))
                        {
                            await Task.Delay(Math.Max(50, delayMilliseconds), token).ConfigureAwait(false);
                        }

                        if (token.IsCancellationRequested) break;

                        var uid = item.Handle?.UniqueID;
                        if (string.IsNullOrEmpty(uid))
                        {
                            continue;
                        }

                        bool acquiredInFlight = false;
                        lock (preloaderLock)
                        {
                            if (token.IsCancellationRequested || preloadedUniqueIds.Contains(uid))
                            {
                                continue;
                            }

                            acquiredInFlight = state.InFlightUniqueIds.Add(uid);
                        }

                        if (!acquiredInFlight)
                        {
                            continue;
                        }

                        try
                        {
                            await GlobalWorkloadCoordinator.Default.RunAsync(
                                new WorkloadDescriptor(
                                    WorkloadKind.Background,
                                    WorkloadPriority.Speculative,
                                    Source: "ProjectPreloadWindow"),
                                ct => Task.Run(() =>
                                {
                                    ct.ThrowIfCancellationRequested();
                                    if (item.Handle!.RealObject == null)
                                    {
                                        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.MaterializedObject, projectKey);
                                        long startTicks = Stopwatch.GetTimestamp();
                                        ensureLazyAssetReadyForPreview(item);
                                        assetsManager.ResolveHandle(item.Handle);
                                        CacheCoordinatorRegistry.Default.RecordRebuild(
                                            CacheCategory.MaterializedObject,
                                            projectKey,
                                            Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);
                                    }

                                    if (!ct.IsCancellationRequested && item.Handle?.RealObject != null)
                                    {
                                        PreprocessPreloadedAssetForPreview(item, ct);
                                        long itemBytes = item.Handle.ByteSize > 0 ? item.Handle.ByteSize : 0L;
                                        long addedBytes = 0;
                                        lock (preloaderLock)
                                        {
                                            if (!ct.IsCancellationRequested && preloadedUniqueIds.Add(uid))
                                            {
                                                state.PreloadedBytesByUid[uid] = itemBytes;
                                                addedBytes = itemBytes;
                                            }
                                        }

                                        if (addedBytes > 0)
                                        {
                                            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                                                CacheCategory.MaterializedObject,
                                                projectKey,
                                                addedBytes);
                                        }
                                    }
                                }, ct),
                                token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Failed to preload preview asset '{item.Name}': {ex.Message}");
                        }
                        finally
                        {
                            lock (preloaderLock)
                            {
                                state.InFlightUniqueIds.Remove(uid);
                            }
                        }

                        if (delayMilliseconds > 0 && !token.IsCancellationRequested)
                        {
                            await Task.Delay(delayMilliseconds, token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Preview preload worker terminated unexpectedly: {ex.Message}");
                }
                finally
                {
                    lock (preloaderLock)
                    {
                        if (ReferenceEquals(state.ActiveCts, capturedLease))
                        {
                            state.ActiveCts = null;
                        }

                        workerEntry.Completed = true;
                        state.ActiveWorkers.Remove(workerEntry);
                    }

                    capturedLease.Release();
                }
            }

            var workerTask = RunPreloadWorkerAsync();

            lock (preloaderLock)
            {
                workerEntry.Task = workerTask;
                if (!workerEntry.Completed)
                {
                    state.ActiveWorkers.Add(workerEntry);
                }
            }

            AsyncTaskObserver.Observe(workerTask, "ProjectPreloadWindow.UpdatePreloadWindow");
        }

        private static bool HasPendingInteractivePressure()
        {
            var snapshot = GlobalWorkloadCoordinator.Default.GetTelemetrySnapshot();
            if (snapshot.Lanes.TryGetValue(WorkloadKind.LatencySensitive, out var latencyLane)
                && (latencyLane.ActiveCount > 0 || latencyLane.QueuedInteractiveCount > 0))
            {
                return true;
            }

            foreach (var lane in snapshot.Lanes.Values)
            {
                if (lane.QueuedInteractiveCount > 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static void CapturePriorCtsLocked(
            PreloaderState state,
            ref CancellationTokenSource? preloaderCts,
            out CtsLease? priorLeaseToCancel,
            out CancellationTokenSource? unmanagedPriorCts)
        {
            priorLeaseToCancel = null;
            unmanagedPriorCts = null;

            if (state.ActiveCts != null && (preloaderCts == null || ReferenceEquals(state.ActiveCts.Cts, preloaderCts)))
            {
                priorLeaseToCancel = state.ActiveCts;
                priorLeaseToCancel.AddRef();
                state.ActiveCts = null;
            }
            else if (preloaderCts != null)
            {
                unmanagedPriorCts = preloaderCts;
            }

            preloaderCts = null;
        }

        private static void CancelPrior(CtsLease? priorLease, CancellationTokenSource? unmanagedPriorCts)
        {
            if (priorLease != null)
            {
                try
                {
                    SafeCancel(priorLease.Cts);
                }
                finally
                {
                    priorLease.Release();
                }
            }
            else if (unmanagedPriorCts != null)
            {
                SafeCancel(unmanagedPriorCts);
            }
        }
    }
}
