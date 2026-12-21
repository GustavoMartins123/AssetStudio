using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Modding
{
    internal static class ProjectPreloadWindow
    {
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

            lock (preloaderLock)
            {
                preloaderCts?.Cancel();
                preloaderCts?.Dispose();
                if (shouldPausePreload?.Invoke() == true)
                {
                    preloaderCts = null;
                    return;
                }

                preloaderCts = new CancellationTokenSource();
                var token = preloaderCts.Token;

                var (sortedItemsToLoad, toUnload) = ComputePreloadWindowPlan(
                    visibleAssetItems,
                    currentItem,
                    preloadedUniqueIds,
                    maxWindowSize,
                    maxTotalPreloadBytes,
                    maxSingleItemPreloadBytes);

                if (sortedItemsToLoad.Count == 0 && toUnload.Count == 0)
                {
                    return;
                }

                foreach (var uid in toUnload)
                {
                    preloadedUniqueIds.Remove(uid);
                    var handle = assetsManager.ProjectIndex.GetHandle(uid);
                    if (handle != null)
                    {
                        LazyAssetResolutionService.UnloadAsset(handle);
                    }
                }

                _ = Task.Run(async () =>
                {
                    foreach (var item in sortedItemsToLoad)
                    {
                        if (token.IsCancellationRequested) break;

                        while (!token.IsCancellationRequested && shouldPausePreload?.Invoke() == true)
                        {
                            await Task.Delay(Math.Max(50, delayMilliseconds), token);
                        }

                        if (token.IsCancellationRequested) break;

                        try
                        {
                            if (token.IsCancellationRequested) break;

                            if (item.Handle?.UniqueID == null) continue;

                            bool alreadyLoaded;
                            lock (preloaderLock)
                            {
                                alreadyLoaded = preloadedUniqueIds.Contains(item.Handle.UniqueID);
                            }

                            if (alreadyLoaded)
                            {
                                continue;
                            }

                            if (item.Handle.RealObject != null)
                            {
                                PreprocessPreloadedAssetForPreview(item, token);
                                lock (preloaderLock)
                                {
                                    preloadedUniqueIds.Add(item.Handle.UniqueID);
                                }
                                continue;
                            }

                            ensureLazyAssetReadyForPreview(item);
                            assetsManager.ResolveHandle(item.Handle);

                            if (item.Handle?.UniqueID != null && item.Handle.RealObject != null)
                            {
                                PreprocessPreloadedAssetForPreview(item, token);
                                lock (preloaderLock)
                                {
                                    preloadedUniqueIds.Add(item.Handle.UniqueID);
                                }
                            }
                        }
                        catch
                        {
                            // Ignore individual load errors
                        }

                        if (delayMilliseconds > 0)
                        {
                            await Task.Delay(delayMilliseconds, token);
                        }
                    }
                }, token);
            }
        }
    }
}
