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
    }

    internal sealed class AssetReferenceCoordinator
    {
        private readonly IAssetReferenceHost _host;

        public AssetReferenceCoordinator(IAssetReferenceHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public bool IsNavigatingHistory { get; set; }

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
            var token = _host.PreviewSession.BeginReferencesRequest(out var requestId, assetItem);
            _host.PrioritizeUserInteraction();
            var isLazy = _host.AssetsManager.LazyLoading;
            IReadOnlyList<SerializedFile> files = isLazy ? Array.Empty<SerializedFile>() : _host.GetLoadedFilesSnapshot();
            var scan = _host.CurrentScanResult;
            var folder = _host.GetCurrentCacheFolderPath();
            var filter = _host.PreviewSession.ReferencesFilterText;
            var type = _host.PreviewSession.ActiveReferencesTypeFilter;
            var projectIndex = _host.AssetsManager.ProjectIndex;
            AssetReferenceBrowser? pending = null;

            try
            {
                var (pages, visual) = await Task.Run(() =>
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
                    return (first, visualSnapshot);
                }, token);

                if (!_host.PreviewSession.IsReferencesRequestCurrent(requestId, token)
                    || !_host.IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem)
                    || !_host.PreviewSession.CompleteReferenceBrowserRequest(requestId, pending!, pages, filter, type))
                {
                    return;
                }

                pending = null; // The preview session now owns this selection's SQLite workspace.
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
            try
            {
                await Task.Run(() =>
                {
                    for (int i = 0; i < cards.Count; i++)
                    {
                        if (cancellationToken.IsCancellationRequested
                            || !_host.PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
                        {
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
                            return;
                        }

                        if (pngBytes != null || !string.IsNullOrEmpty(resText))
                        {
                            _host.PreviewSession.UpdateVisualTextureThumbnail(requestId, i, pngBytes, resText);
                        }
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
                var eagerAssets = _host.EagerExportableAssets;
                var byUid = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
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

            var toExport = ResolveExportableLinkedAssets(linkedIds);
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

            // Eager mode: check visible list first, then full exportable list (clearing filters if hidden).
            var match = FindMatchingAssetItem(_host.EagerVisibleAssets, target);
            if (match != null)
            {
                return match;
            }

            var hiddenMatch = FindMatchingAssetItem(_host.EagerExportableAssets, target);
            if (hiddenMatch == null)
            {
                return null;
            }

            await ClearAssetListFiltersForNavigationAsync();
            return FindMatchingAssetItem(_host.EagerVisibleAssets, target) ?? hiddenMatch;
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
