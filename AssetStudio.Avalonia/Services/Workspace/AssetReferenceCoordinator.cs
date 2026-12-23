#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Workspace
{
    internal interface IAssetReferenceHost
    {
        bool IsClosingOrClosed { get; }
        AssetsManager AssetsManager { get; }
        SQLiteProjectIndexCache SqliteCache { get; }
        PreviewSessionViewModel PreviewSession { get; }
        AssetListViewModel AssetList { get; }
        ProjectScanResult? CurrentScanResult { get; }
        bool DisplayAllOption { get; set; }
        bool IsArenaAssetListMode { get; }
        List<AssetItem> EagerExportableAssets { get; }
        List<AssetItem> EagerVisibleAssets { get; }
        VirtualAssetList VisibleAssetItems { get; }
        AssetItem? SelectedAssetListItem { get; }

        string? GetCurrentCacheFolderPath();
        void PrioritizeUserInteraction();
        IReadOnlyList<SerializedFile> GetLoadedFilesSnapshot();
        bool IsInspectionTargetStillCurrent(AssetItem assetItem, bool isSceneTarget, Scene3DRenderItem? pickedItem);
        bool IsLazyExportableType(ClassIDType type);
        void ActivateLeftAssetListTab();
        void SelectAndScrollAssetListItem(AssetItem item);
        void ActivateRightPreviewTabOrQueuePreview(AssetItem item);
        void CancelListSearchDebounce();
        void ResetFilterTypeMenuAndSearchBox();
        Task FilterAssetListAsync(CancellationToken token);
        Task BuildAssetStructuresAsync();
        Task ExportAssetsListAsync(List<AssetItem> toExport);
        void StatusStripUpdate(string text);
        void LogWarning(string message);
        void LogVerbose(string message);
        string? GetCurrentSessionKey() => GetCurrentCacheFolderPath();
        Func<byte[]?, object?>? DecodeThumbnailBitmap => null;
        Action<object?>? DisposeThumbnailBitmap => null;
    }

    internal sealed class AssetReferenceCoordinator : IDisposable
    {
        private const int ThumbnailCommitBatchSize = 8;
        private const double ThumbnailCommitBatchDelayMs = 16.0;

        private readonly IAssetReferenceHost _host;
        private readonly object _uidCacheLock = new();
        private Dictionary<string, AssetItem>? _cachedEagerUidMap;
        private List<AssetItem>? _cachedEagerSourceRef;
        private int _cachedEagerCount = -1;
        private AssetItem? _cachedEagerFirst;
        private AssetItem? _cachedEagerLast;
        private string? _lastVisualUid;
        private string? _lastVisualSessionKey;
        private IReadOnlyList<VisualLinkedTextureItem>? _lastVisualCards;
        private CancellationTokenSource? _preservedHydrationCts;

        public AssetReferenceCoordinator(IAssetReferenceHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool IsNavigatingHistory { get; set; }

        public void Dispose()
        {
            var cts = Interlocked.Exchange(ref _preservedHydrationCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        public void RecordCurrentAssetInNavigationHistory(AssetItem? item)
        {
            if (IsNavigatingHistory || item == null)
            {
                return;
            }

            _host.PreviewSession.RecordNavigation(AssetNavigationEntry.FromAssetItem(item));
        }

        public async Task NavigateBackAsync()
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            if (!_host.PreviewSession.TryNavigateBack(out var entry) || entry == null)
            {
                return;
            }

            IsNavigatingHistory = true;
            try
            {
                await NavigateToReferencedAssetCoreAsync(entry.ToReferenceItem(), recordHistory: false);
            }
            finally
            {
                IsNavigatingHistory = false;
            }
        }

        public async Task NavigateForwardAsync()
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            if (!_host.PreviewSession.TryNavigateForward(out var entry) || entry == null)
            {
                return;
            }

            IsNavigatingHistory = true;
            try
            {
                await NavigateToReferencedAssetCoreAsync(entry.ToReferenceItem(), recordHistory: false);
            }
            finally
            {
                IsNavigatingHistory = false;
            }
        }

        public async Task UpdateReferencesForAssetAsync(
            AssetItem assetItem,
            bool isSceneTarget,
            Scene3DRenderItem? pickedItem)
        {
            var filter = _host.PreviewSession.ReferencesFilterText;
            var type = _host.PreviewSession.ActiveReferencesTypeFilter;
            var sessionKey = _host.GetCurrentSessionKey();
            var quickUid = assetItem.Handle?.UniqueID
                ?? (assetItem.SourceFile != null ? AssetHandle.BuildUniqueID(assetItem.SourceFile, assetItem.PathID) : assetItem.UniqueID);
            if (_host.PreviewSession.TryReusePreservedReferenceBrowser(quickUid, sessionKey, filter, type, out var reusedRequestId))
            {
                _host.PrioritizeUserInteraction();
                if (string.Equals(_lastVisualUid, quickUid, StringComparison.Ordinal)
                    && string.Equals(_lastVisualSessionKey ?? string.Empty, sessionKey ?? string.Empty, StringComparison.Ordinal)
                    && _lastVisualCards is { Count: > 0 })
                {
                    var hasMissingThumbnails = false;
                    var viewCards = _host.PreviewSession.VisualLinkedTextures;
                    for (var i = 0; i < viewCards.Count; i++)
                    {
                        if (!viewCards[i].HasThumbnail)
                        {
                            hasMissingThumbnails = true;
                            break;
                        }
                    }

                    if (hasMissingThumbnails)
                    {
                        var nextCts = new CancellationTokenSource();
                        var resumeToken = nextCts.Token;
                        var prevCts = Interlocked.Exchange(ref _preservedHydrationCts, nextCts);
                        if (prevCts != null)
                        {
                            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
                            try { prevCts.Dispose(); } catch (ObjectDisposedException) { }
                        }

                        _ = HydrateVisualReferenceThumbnailsAsync(reusedRequestId, _lastVisualCards, resumeToken);
                    }
                }
                return;
            }

            var stalePreservedCts = Interlocked.Exchange(ref _preservedHydrationCts, null);
            if (stalePreservedCts != null)
            {
                try { stalePreservedCts.Cancel(); } catch (ObjectDisposedException) { }
                try { stalePreservedCts.Dispose(); } catch (ObjectDisposedException) { }
            }

            var token = _host.PreviewSession.BeginReferencesRequest(out var requestId, assetItem);
            _host.PrioritizeUserInteraction();
            var isLazy = _host.AssetsManager.LazyLoading;
            IReadOnlyList<SerializedFile> files = isLazy ? Array.Empty<SerializedFile>() : _host.GetLoadedFilesSnapshot();
            var scan = _host.CurrentScanResult;
            var folder = _host.GetCurrentCacheFolderPath();
            var projectIndex = _host.AssetsManager.ProjectIndex;
            AssetReferenceBrowser? pending = null;

            try
            {
                var (resolvedUid, pages, visual) = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var obj = assetItem.Asset ?? assetItem.Handle?.RealObject;
                    var uid = AssetReferencesService.ResolveTargetUniqueId(assetItem, obj);
                    Action<string, List<AssetReferenceItem>, List<AssetReferenceItem>, int>? lookup = null;
                    if (isLazy)
                    {
                        if (scan == null || string.IsNullOrWhiteSpace(folder))
                        {
                            throw new InvalidOperationException("The project index is required to browse lazy references.");
                        }

                        var signature = _host.SqliteCache.GetFolderSignature(scan);
                        var resolvedFolder = folder;
                        pending = _host.SqliteCache.OpenReferenceBrowser(resolvedFolder, signature, uid, token);
                        lookup = (id, incoming, outgoing, limit) =>
                            _host.SqliteCache.LoadAssetReferencesFromSemanticCache(resolvedFolder, signature, id, incoming, outgoing, limit);
                    }
                    else
                    {
                        if (obj == null)
                        {
                            throw new InvalidOperationException("The selected object is not loaded.");
                        }

                        pending = AssetReferencesService.OpenLoadedReferenceBrowser(assetItem, obj, files, projectIndex, token);
                    }

                    var first = pending.ReadPages(
                        filter: filter,
                        matchesType: type == ReferencesTypeFilter.All ? null : t => AssetVisualReferencesService.MatchesTypeFilter(t, type),
                        token: token);
                    var context = new AssetReferencesQueryContext
                    {
                        LoadedFiles = files,
                        ProjectIndex = projectIndex,
                        SemanticCacheLoader = lookup,
                        MaxItemsPerDirection = AssetReferenceBrowser.PageSize
                    };
                    // Visual cards are a bounded preview, independent of search filters; reuse the first
                    // read whenever it already contains every reference BuildVisualSnapshot inspects.
                    var canReuseFirstForCards = (type == ReferencesTypeFilter.All && string.IsNullOrWhiteSpace(filter))
                        || obj is Renderer or Transform
                        || (string.IsNullOrWhiteSpace(filter)
                            && obj is Texture2D or Sprite
                            && type == ReferencesTypeFilter.Materials)
                        || (string.IsNullOrWhiteSpace(filter)
                            && obj is not (Material or Texture2D or Sprite or Mesh or GameObject or Renderer or Transform)
                            && assetItem.Type is not (ClassIDType.Material or ClassIDType.Mesh or ClassIDType.GameObject)
                            && type == ReferencesTypeFilter.Textures);
                    var cards = canReuseFirstForCards
                        ? first
                        : pending.ReadPages(token: token);
                    var snapshot = new AssetReferencesSnapshot
                    {
                        TargetUniqueId = uid,
                        TargetName = assetItem.Name,
                        TargetType = assetItem.Type,
                        ReferencedBy = cards.Incoming.Items,
                        References = cards.Outgoing.Items
                    };
                    var visualSnapshot = AssetVisualReferencesService.BuildVisualSnapshot(
                        assetItem,
                        obj,
                        snapshot,
                        context,
                        resolveReferenceObject: ResolveReferenceObjectLightweight,
                        cancellationToken: token);
                    return (uid, first, visualSnapshot);
                }, token);

                if (!_host.PreviewSession.IsReferencesRequestCurrent(requestId, token)
                    || !_host.IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem)
                    || !_host.PreviewSession.CompleteReferenceBrowserRequest(requestId, pending!, pages, filter, type, resolvedUid, sessionKey))
                {
                    return;
                }

                pending = null;
                _lastVisualUid = resolvedUid;
                _lastVisualSessionKey = sessionKey;
                _lastVisualCards = visual.LinkedTextures;
                _host.PreviewSession.SetVisualReferencesSnapshot(requestId, visual);
                if (visual.LinkedTextures.Count > 0)
                {
                    _ = HydrateVisualReferenceThumbnailsAsync(requestId, visual.LinkedTextures, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _host.LogWarning($"Failed to build references for {assetItem.Name}: {ex.Message}");
                if (_host.PreviewSession.IsReferencesRequestCurrent(requestId, token)
                    && _host.IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem))
                {
                    _host.PreviewSession.FailReferencesRequest(requestId, ex.Message);
                }
            }
            finally
            {
                pending?.Dispose();
            }
        }

        public AssetStudio.Object? ResolveReferenceObjectLightweight(AssetReferenceItem reference)
        {
            if (reference == null || string.IsNullOrWhiteSpace(reference.AssetUniqueId))
            {
                return null;
            }

            var handle = _host.AssetsManager.ProjectIndex.GetHandle(reference.AssetUniqueId);
            if (handle != null)
            {
                if (handle.RealObject != null)
                {
                    return handle.RealObject;
                }

                if (handle.SourceFile != null)
                {
                    return _host.AssetsManager.ResolveHandle(handle);
                }
            }

            return null;
        }

        public async Task HydrateVisualReferenceThumbnailsAsync(
            long requestId,
            IReadOnlyList<VisualLinkedTextureItem> cards,
            CancellationToken cancellationToken)
        {
            var decodeBitmap = _host.DecodeThumbnailBitmap;
            var disposeBitmap = _host.DisposeThumbnailBitmap;
            try
            {
                await Task.Run(() =>
                {
                    var batch = new List<(int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)>(
                        Math.Min(ThumbnailCommitBatchSize, cards.Count));
                    var ticksPerMs = System.Diagnostics.Stopwatch.Frequency / 1000.0;
                    var batchStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();

                    try
                    {
                        for (int i = 0; i < cards.Count; i++)
                        {
                            if (cancellationToken.IsCancellationRequested
                                || !_host.PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
                            {
                                DisposeUnflushedBatch(batch, disposeBitmap);
                                return;
                            }

                            var card = cards[i];
                            var tex = card.LiveTexture;
                            if (tex == null && !string.IsNullOrWhiteSpace(card.TextureReference.AssetUniqueId))
                            {
                                tex = ResolveReferenceObjectLightweight(card.TextureReference) as Texture2D;
                            }

                            if (tex == null)
                            {
                                continue;
                            }

                            var (pngBytes, resText) = AssetVisualReferencesService.DecodeThumbnailPng(
                                tex,
                                AssetVisualReferencesService.DefaultThumbnailMaxSide,
                                cancellationToken);
                            if (cancellationToken.IsCancellationRequested
                                || !_host.PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
                            {
                                DisposeUnflushedBatch(batch, disposeBitmap);
                                return;
                            }

                            object? decodedBitmap = null;
                            if (pngBytes is { Length: > 0 } && decodeBitmap != null)
                            {
                                decodedBitmap = decodeBitmap(pngBytes);
                            }

                            if (cancellationToken.IsCancellationRequested
                                || !_host.PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
                            {
                                DisposeBitmapQuietly(decodedBitmap, disposeBitmap);
                                DisposeUnflushedBatch(batch, disposeBitmap);
                                return;
                            }

                            if (pngBytes != null || decodedBitmap != null || !string.IsNullOrEmpty(resText))
                            {
                                batch.Add((i, pngBytes, resText, decodedBitmap));
                            }

                            var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - batchStartTicks) / ticksPerMs;
                            if (batch.Count >= ThumbnailCommitBatchSize || (batch.Count > 0 && elapsedMs >= ThumbnailCommitBatchDelayMs))
                            {
                                _host.PreviewSession.UpdateVisualTextureThumbnailsBatch(requestId, batch.ToArray(), disposeBitmap);
                                batch.Clear();
                                batchStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                            }
                        }

                        if (batch.Count > 0)
                        {
                            _host.PreviewSession.UpdateVisualTextureThumbnailsBatch(requestId, batch.ToArray(), disposeBitmap);
                            batch.Clear();
                        }
                    }
                    catch
                    {
                        DisposeUnflushedBatch(batch, disposeBitmap);
                        throw;
                    }
                }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _host.LogVerbose($"Visual reference thumbnail hydration skipped: {ex.Message}");
            }
        }

        private static void DisposeUnflushedBatch(
            List<(int CardIndex, byte[]? PngBytes, string? ResolutionText, object? DecodedBitmap)> batch,
            Action<object?>? disposeBitmap)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                DisposeBitmapQuietly(batch[i].DecodedBitmap, disposeBitmap);
            }
            batch.Clear();
        }

        private static void DisposeBitmapQuietly(object? bitmap, Action<object?>? disposeBitmap)
        {
            if (bitmap == null)
            {
                return;
            }

            if (disposeBitmap != null)
            {
                disposeBitmap(bitmap);
            }
            else if (bitmap is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        private Dictionary<string, AssetItem> GetOrBuildEagerUidMap(List<AssetItem> eagerAssets)
        {
            var count = eagerAssets.Count;
            var first = count > 0 ? eagerAssets[0] : null;
            var last = count > 0 ? eagerAssets[count - 1] : null;

            lock (_uidCacheLock)
            {
                if (_cachedEagerUidMap != null
                    && ReferenceEquals(_cachedEagerSourceRef, eagerAssets)
                    && _cachedEagerCount == count
                    && ReferenceEquals(_cachedEagerFirst, first)
                    && ReferenceEquals(_cachedEagerLast, last))
                {
                    return _cachedEagerUidMap;
                }
            }

            var built = BuildEagerUidMapCore(eagerAssets);
            lock (_uidCacheLock)
            {
                _cachedEagerUidMap = built;
                _cachedEagerSourceRef = eagerAssets;
                _cachedEagerCount = count;
                _cachedEagerFirst = first;
                _cachedEagerLast = last;
            }

            return built;
        }

        private Task<Dictionary<string, AssetItem>> GetOrBuildEagerUidMapAsync(List<AssetItem> eagerAssets)
        {
            var count = eagerAssets.Count;
            var first = count > 0 ? eagerAssets[0] : null;
            var last = count > 0 ? eagerAssets[count - 1] : null;

            lock (_uidCacheLock)
            {
                if (_cachedEagerUidMap != null
                    && ReferenceEquals(_cachedEagerSourceRef, eagerAssets)
                    && _cachedEagerCount == count
                    && ReferenceEquals(_cachedEagerFirst, first)
                    && ReferenceEquals(_cachedEagerLast, last))
                {
                    return Task.FromResult(_cachedEagerUidMap);
                }
            }

            var snapshot = eagerAssets.ToArray();
            return Task.Run(() =>
            {
                var built = BuildEagerUidMapCore(snapshot);
                lock (_uidCacheLock)
                {
                    _cachedEagerUidMap = built;
                    _cachedEagerSourceRef = eagerAssets;
                    _cachedEagerCount = count;
                    _cachedEagerFirst = first;
                    _cachedEagerLast = last;
                }
                return built;
            });
        }

        private static Dictionary<string, AssetItem> BuildEagerUidMapCore(IReadOnlyList<AssetItem> eagerAssets)
        {
            var byUid = new Dictionary<string, AssetItem>(eagerAssets.Count, StringComparer.Ordinal);
            for (int i = 0; i < eagerAssets.Count; i++)
            {
                var item = eagerAssets[i];
                if (item == null)
                {
                    continue;
                }

                var uid = item.Handle?.UniqueID
                    ?? (item.SourceFile != null ? AssetHandle.BuildUniqueID(item.SourceFile, item.PathID) : item.UniqueID);
                if (!string.IsNullOrWhiteSpace(uid))
                {
                    byUid.TryAdd(uid, item);
                }
            }

            return byUid;
        }

        public List<AssetItem> ResolveExportableLinkedAssets(IReadOnlyList<string> linkedIds)
        {
            var toExport = new List<AssetItem>(linkedIds.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            if (_host.IsArenaAssetListMode)
            {
                for (int i = 0; i < linkedIds.Count; i++)
                {
                    var uid = linkedIds[i];
                    if (string.IsNullOrWhiteSpace(uid) || !seenIds.Add(uid))
                    {
                        continue;
                    }

                    var handle = _host.AssetsManager.ProjectIndex.GetHandle(uid);
                    if (handle != null)
                    {
                        toExport.Add(new AssetItem(handle));
                    }
                }
            }
            else
            {
                var byUid = GetOrBuildEagerUidMap(_host.EagerExportableAssets);
                for (int i = 0; i < linkedIds.Count; i++)
                {
                    var uid = linkedIds[i];
                    if (!string.IsNullOrWhiteSpace(uid) && seenIds.Add(uid) && byUid.TryGetValue(uid, out var item))
                    {
                        toExport.Add(item);
                    }
                }
            }

            return toExport;
        }

        public async Task<List<AssetItem>> ResolveExportableLinkedAssetsAsync(IReadOnlyList<string> linkedIds)
        {
            var toExport = new List<AssetItem>(linkedIds.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            if (_host.IsArenaAssetListMode)
            {
                var projectIndex = _host.AssetsManager.ProjectIndex;
                return await Task.Run(() =>
                {
                    var resolved = new List<AssetItem>(linkedIds.Count);
                    for (int i = 0; i < linkedIds.Count; i++)
                    {
                        var uid = linkedIds[i];
                        if (string.IsNullOrWhiteSpace(uid) || !seenIds.Add(uid))
                        {
                            continue;
                        }

                        var handle = projectIndex.GetHandle(uid);
                        if (handle != null)
                        {
                            resolved.Add(new AssetItem(handle));
                        }
                    }
                    return resolved;
                });
            }

            var byUid = await GetOrBuildEagerUidMapAsync(_host.EagerExportableAssets);
            for (int i = 0; i < linkedIds.Count; i++)
            {
                var uid = linkedIds[i];
                if (!string.IsNullOrWhiteSpace(uid) && seenIds.Add(uid) && byUid.TryGetValue(uid, out var item))
                {
                    toExport.Add(item);
                }
            }

            return toExport;
        }

        public async Task ExportLinkedAssetsAsync()
        {
            if (_host.IsClosingOrClosed)
            {
                return;
            }

            var linkedIds = _host.PreviewSession.ExportableLinkedUniqueIds;
            if (linkedIds == null || linkedIds.Count == 0)
            {
                _host.StatusStripUpdate("No exportable linked assets available for the selected item.");
                return;
            }

            var toExport = await ResolveExportableLinkedAssetsAsync(linkedIds);
            if (toExport.Count == 0)
            {
                _host.StatusStripUpdate("Could not resolve linked exportable assets in the current project.");
                return;
            }

            await _host.ExportAssetsListAsync(toExport);
        }

        public Task NavigateToReferencedAssetAsync(AssetReferenceItem? target)
        {
            return NavigateToReferencedAssetCoreAsync(target, recordHistory: true);
        }

        public async Task NavigateToReferencedAssetCoreAsync(AssetReferenceItem? target, bool recordHistory)
        {
            if (target == null || !target.IsNavigable || _host.IsClosingOrClosed)
            {
                return;
            }

            _host.PrioritizeUserInteraction();

            // Ensure the asset we are jumping FROM is recorded before jumping to the target.
            if (recordHistory && _host.SelectedAssetListItem is AssetItem currentItem)
            {
                RecordCurrentAssetInNavigationHistory(currentItem);
            }

            _host.PreviewSession.ClearGameObjectInspector();
            _host.ActivateLeftAssetListTab();

            AssetItem? locatedItem = await LocateAssetItemInAssetListAsync(target);
            if (locatedItem == null)
            {
                // If the referenced asset is a non-exportable component/object (e.g. GameObject, MeshRenderer)
                // and DisplayAll is currently off, enable DisplayAll cleanly so navigation always succeeds.
                if (!_host.DisplayAllOption && !_host.IsLazyExportableType(target.AssetType))
                {
                    _host.DisplayAllOption = true;
                    await _host.BuildAssetStructuresAsync();
                    locatedItem = await LocateAssetItemInAssetListAsync(target);
                }
            }

            if (locatedItem == null)
            {
                _host.StatusStripUpdate($"Referenced asset not found in Asset List: {target.Name} (PathID: {target.PathIdText}).");
                return;
            }

            // Select the exact indexed asset and preserve navigation history.
            var previousHistoryFlag = IsNavigatingHistory;
            if (!recordHistory)
            {
                IsNavigatingHistory = true;
            }
            try
            {
                _host.SelectAndScrollAssetListItem(locatedItem);
                if (recordHistory)
                {
                    RecordCurrentAssetInNavigationHistory(locatedItem);
                }
            }
            finally
            {
                IsNavigatingHistory = previousHistoryFlag;
            }

            // SelectionChanged already requested the new reference pages. Stay in the graph
            // when following an edge or navigating back and forward from this tab.
            if (!_host.PreviewSession.IsReferencesTabActive)
            {
                _host.ActivateRightPreviewTabOrQueuePreview(locatedItem);
            }

            _host.StatusStripUpdate($"Navigated to {locatedItem.DisplayType}: {locatedItem.Name}");
        }

        public async Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target)
        {
            if (string.IsNullOrWhiteSpace(target.AssetUniqueId))
            {
                return null;
            }

            if (_host.IsArenaAssetListMode)
            {
                if (!_host.AssetsManager.ProjectIndex.TryGetIndexByUniqueId(target.AssetUniqueId, out var arenaIndex))
                {
                    return null;
                }

                var row = _host.AssetList.LocateVisibleArenaRowByArenaIndex(arenaIndex);
                if (row < 0)
                {
                    await ClearAssetListFiltersForNavigationAsync();
                    row = _host.AssetList.LocateVisibleArenaRowByArenaIndex(arenaIndex);
                }

                if (row >= 0 && row < _host.VisibleAssetItems.Count)
                {
                    return _host.VisibleAssetItems[row];
                }

                return null;
            }

            var byUid = await GetOrBuildEagerUidMapAsync(_host.EagerExportableAssets);
            if (!byUid.TryGetValue(target.AssetUniqueId, out var hiddenMatch))
            {
                return null;
            }

            var visibleRow = _host.AssetList.LocateVisibleRowIndexByUniqueId(target.AssetUniqueId);
            if (visibleRow >= 0 && visibleRow < _host.EagerVisibleAssets.Count)
            {
                return _host.EagerVisibleAssets[visibleRow];
            }

            await ClearAssetListFiltersForNavigationAsync();
            visibleRow = _host.AssetList.LocateVisibleRowIndexByUniqueId(target.AssetUniqueId);
            if (visibleRow >= 0 && visibleRow < _host.EagerVisibleAssets.Count)
            {
                return _host.EagerVisibleAssets[visibleRow];
            }

            return hiddenMatch;
        }

        public async Task ClearAssetListFiltersForNavigationAsync()
        {
            _host.CancelListSearchDebounce();
            _host.AssetList.ClearClassFilterOverride();
            _host.AssetList.SelectAllClassTypes();
            _host.AssetList.SearchText = string.Empty;
            _host.ResetFilterTypeMenuAndSearchBox();
            await _host.FilterAssetListAsync(CancellationToken.None);
        }

        public static AssetItem? FindMatchingAssetItem(IReadOnlyList<AssetItem> items, AssetReferenceItem target)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || item.PathID != target.PathId)
                {
                    continue;
                }

                var uid = item.Handle?.UniqueID
                    ?? (item.SourceFile != null
                        ? AssetHandle.BuildUniqueID(item.SourceFile, item.PathID)
                        : item.UniqueID);
                if (string.Equals(uid, target.AssetUniqueId, StringComparison.Ordinal))
                {
                    return item;
                }
            }

            return null;
        }
    }
}
