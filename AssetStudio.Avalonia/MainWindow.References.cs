using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private AsyncPreviewRequestCoordinator _referencesRequestCoordinator => PreviewSession.ReferencesCoordinator;
    private bool _isNavigatingHistory;

    private void RecordCurrentAssetInNavigationHistory(AssetItem? item)
    {
        if (_isNavigatingHistory || item == null)
        {
            return;
        }

        PreviewSession.RecordNavigation(AssetNavigationEntry.FromAssetItem(item));
    }

    private async Task NavigateBackCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!PreviewSession.TryNavigateBack(out var entry) || entry == null)
        {
            return;
        }

        _isNavigatingHistory = true;
        try
        {
            await NavigateToReferencedAssetCoreAsync(entry.ToReferenceItem(), recordHistory: false);
        }
        finally
        {
            _isNavigatingHistory = false;
        }
    }

    private async Task NavigateForwardCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (!PreviewSession.TryNavigateForward(out var entry) || entry == null)
        {
            return;
        }

        _isNavigatingHistory = true;
        try
        {
            await NavigateToReferencedAssetCoreAsync(entry.ToReferenceItem(), recordHistory: false);
        }
        finally
        {
            _isNavigatingHistory = false;
        }
    }

    private async Task UpdateReferencesForAssetAsync(AssetItem assetItem, bool isSceneTarget, Scene3DRenderItem? pickedItem)
    {
        var token = PreviewSession.BeginReferencesRequest(out var requestId, assetItem);
        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        var isLazy = assetsManager.LazyLoading;
        IReadOnlyList<SerializedFile> files = isLazy ? Array.Empty<SerializedFile>() : GetLoadedFilesSnapshot();
        var scan = currentScanResult;
        var folder = GetCurrentCacheFolderPath();
        var filter = PreviewSession.ReferencesFilterText;
        var type = PreviewSession.ActiveReferencesTypeFilter;
        var projectIndex = assetsManager.ProjectIndex;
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
                        throw new InvalidOperationException("The project index is required to browse lazy references.");
                    var signature = _sqliteCache.GetFolderSignature(scan);
                    pending = _sqliteCache.OpenReferenceBrowser(folder, signature, uid, token);
                    lookup = (id, incoming, outgoing, limit) =>
                        _sqliteCache.LoadAssetReferencesFromSemanticCache(folder, signature, id, incoming, outgoing, limit);
                }
                else
                {
                    if (obj == null)
                        throw new InvalidOperationException("The selected object is not loaded.");
                    pending = AssetReferencesService.OpenLoadedReferenceBrowser(assetItem, obj, files, projectIndex, token);
                }

                var first = pending.ReadPages(filter: filter,
                    matchesType: type == ReferencesTypeFilter.All ? null : t => AssetVisualReferencesService.MatchesTypeFilter(t, type),
                    token: token);
                var context = new AssetReferencesQueryContext
                {
                    LoadedFiles = files,
                    ProjectIndex = projectIndex,
                    SemanticCacheLoader = lookup,
                    MaxItemsPerDirection = AssetReferenceBrowser.PageSize
                };
                // Visual cards are a bounded preview, independent of the complete graph and its search filters.
                var cards = type == ReferencesTypeFilter.All && string.IsNullOrWhiteSpace(filter)
                    ? first : pending.ReadPages(token: token);
                var snapshot = new AssetReferencesSnapshot
                {
                    TargetUniqueId = uid, TargetName = assetItem.Name, TargetType = assetItem.Type,
                    ReferencedBy = cards.Incoming.Items, References = cards.Outgoing.Items
                };
                var visualSnapshot = AssetVisualReferencesService.BuildVisualSnapshot(
                    assetItem, obj, snapshot, context,
                    resolveReferenceObject: ResolveReferenceObjectLightweight,
                    cancellationToken: token);
                return (first, visualSnapshot);
            }, token);

            if (!PreviewSession.IsReferencesRequestCurrent(requestId, token)
                || !IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem)
                || !PreviewSession.CompleteReferenceBrowserRequest(requestId, pending!, pages, filter, type))
                return;

            pending = null; // The preview session now owns this selection's SQLite workspace.
            PreviewSession.SetVisualReferencesSnapshot(requestId, visual);
            if (visual.LinkedTextures.Count > 0)
                _ = HydrateVisualReferenceThumbnailsAsync(requestId, visual.LinkedTextures, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Warning, $"Failed to build references for {assetItem.Name}: {ex.Message}");
            if (PreviewSession.IsReferencesRequestCurrent(requestId, token)
                && IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem))
                PreviewSession.FailReferencesRequest(requestId, ex.Message);
        }
        finally
        {
            pending?.Dispose();
        }
    }

    private AssetStudio.Object? ResolveReferenceObjectLightweight(AssetReferenceItem reference)
    {
        if (reference == null || string.IsNullOrWhiteSpace(reference.AssetUniqueId))
        {
            return null;
        }

        var handle = assetsManager.ProjectIndex.GetHandle(reference.AssetUniqueId);
        if (handle != null)
        {
            if (handle.RealObject != null)
            {
                return handle.RealObject;
            }

            if (handle.SourceFile != null)
            {
                return assetsManager.ResolveHandle(handle);
            }
        }

        return null;
    }

    private async Task HydrateVisualReferenceThumbnailsAsync(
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
                        || !PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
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
                        || !PreviewSession.IsReferencesRequestCurrent(requestId, cancellationToken))
                    {
                        return;
                    }

                    if (pngBytes != null || !string.IsNullOrEmpty(resText))
                    {
                        PreviewSession.UpdateVisualTextureThumbnail(requestId, i, pngBytes, resText);
                    }
                }
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Verbose, $"Visual reference thumbnail hydration skipped: {ex.Message}");
        }
    }

    private async Task ExportLinkedAssetsCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var linkedIds = PreviewSession.ExportableLinkedUniqueIds;
        if (linkedIds == null || linkedIds.Count == 0)
        {
            StatusStripUpdate("No exportable linked assets available for the selected item.");
            return;
        }

        var toExport = new List<AssetItem>(linkedIds.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        if (_isArenaAssetListMode)
        {
            for (int i = 0; i < linkedIds.Count; i++)
            {
                var uid = linkedIds[i];
                if (string.IsNullOrWhiteSpace(uid) || !seenIds.Add(uid))
                {
                    continue;
                }

                var handle = assetsManager.ProjectIndex.GetHandle(uid);
                if (handle != null)
                {
                    toExport.Add(new AssetItem(handle));
                }
            }
        }
        else
        {
            var byUid = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
            for (int i = 0; i < _eagerExportableAssets.Count; i++)
            {
                var item = _eagerExportableAssets[i];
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

        if (toExport.Count == 0)
        {
            StatusStripUpdate("Could not resolve linked exportable assets in the current project.");
            return;
        }

        await ExportAssetsList(toExport);
    }

    private void ReferencesListBox_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox listBox && listBox.SelectedItem is AssetReferenceItem referenceItem && referenceItem.IsNavigable)
        {
            _ = NavigateToReferencedAssetCommandHandlerAsync(referenceItem);
        }
    }

    private Task NavigateToReferencedAssetCommandHandlerAsync(AssetReferenceItem? target)
    {
        return NavigateToReferencedAssetCoreAsync(target, recordHistory: true);
    }

    private async Task NavigateToReferencedAssetCoreAsync(AssetReferenceItem? target, bool recordHistory)
    {
        if (target == null || !target.IsNavigable || IsWindowClosingOrClosed)
        {
            return;
        }

        PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);

        // Ensure the asset we are jumping FROM is recorded before jumping to the target.
        if (recordHistory && AssetListDataGrid.SelectedItem is AssetItem currentItem)
        {
            RecordCurrentAssetInNavigationHistory(currentItem);
        }

        PreviewSession.ClearGameObjectInspector();

        // Switch left panel to Asset List tab so the target row is visible.
        if (LeftTabControl != null && LeftTabControl.SelectedIndex != 1)
        {
            LeftTabControl.SelectedIndex = 1;
        }

        AssetItem? locatedItem = await LocateAssetItemInAssetListAsync(target);
        if (locatedItem == null)
        {
            // If the referenced asset is a non-exportable component/object (e.g. GameObject, MeshRenderer)
            // and DisplayAll is currently off, enable DisplayAll cleanly so navigation always succeeds.
            if (!ViewModel.Options.DisplayAll && !IsLazyExportableType(target.AssetType))
            {
                ViewModel.Options.DisplayAll = true;
                await BuildAssetStructuresAsync();
                locatedItem = await LocateAssetItemInAssetListAsync(target);
            }
        }

        if (locatedItem == null)
        {
            StatusStripUpdate($"Referenced asset not found in Asset List: {target.Name} (PathID: {target.PathIdText}).");
            return;
        }

        // Select the exact indexed asset and preserve navigation history.
        var previousHistoryFlag = _isNavigatingHistory;
        if (!recordHistory)
        {
            _isNavigatingHistory = true;
        }
        try
        {
            AssetListDataGrid.SelectedItem = locatedItem;
            AssetListDataGrid.ScrollIntoView(locatedItem, null);
            if (recordHistory)
            {
                RecordCurrentAssetInNavigationHistory(locatedItem);
            }
        }
        finally
        {
            _isNavigatingHistory = previousHistoryFlag;
        }

        // SelectionChanged already requested the new reference pages. Stay in the graph
        // when following an edge or navigating back and forward from this tab.
        if (!PreviewSession.IsReferencesTabActive)
        {
            if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
                RightTabControl.SelectedIndex = 0;
            else
                QueuePreviewAsset(locatedItem, immediate: true);
        }

        StatusStripUpdate($"Navigated to {locatedItem.DisplayType}: {locatedItem.Name}");
    }

    private async Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target)
    {
        if (string.IsNullOrWhiteSpace(target.AssetUniqueId))
        {
            return null;
        }

        if (_isArenaAssetListMode)
        {
            if (!assetsManager.ProjectIndex.TryGetIndexByUniqueId(target.AssetUniqueId, out var arenaIndex))
            {
                return null;
            }

            var row = ViewModel.AssetList.LocateVisibleArenaRowByArenaIndex(arenaIndex);
            if (row < 0)
            {
                await ClearAssetListFiltersForNavigationAsync();
                row = ViewModel.AssetList.LocateVisibleArenaRowByArenaIndex(arenaIndex);
            }

            if (row >= 0 && row < visibleAssetItems.Count)
            {
                return visibleAssetItems[row];
            }

            return null;
        }

        // Eager mode: check visible list first, then full exportable list (clearing filters if hidden).
        var match = FindMatchingAssetItem(_eagerVisibleAssets, target);
        if (match != null)
        {
            return match;
        }

        var hiddenMatch = FindMatchingAssetItem(_eagerExportableAssets, target);
        if (hiddenMatch == null)
        {
            return null;
        }

        await ClearAssetListFiltersForNavigationAsync();
        return FindMatchingAssetItem(_eagerVisibleAssets, target) ?? hiddenMatch;
    }

    private async Task ClearAssetListFiltersForNavigationAsync()
    {
        listSearchDebounce?.Cancel();
        ViewModel.AssetList.ClearClassFilterOverride();
        ViewModel.AssetList.SelectAllClassTypes();
        ViewModel.AssetList.SearchText = string.Empty;

        updatingFilterTypeMenu = true;
        try
        {
            filterTypeAll.IsChecked = true;
            foreach (var menuItem in GetFilterTypeItems())
            {
                menuItem.IsChecked = false;
            }
        }
        finally
        {
            updatingFilterTypeMenu = false;
        }

        if (listSearch != null && !string.IsNullOrEmpty(listSearch.Text))
        {
            listSearch.Text = string.Empty;
        }

        await FilterAssetListAsync(CancellationToken.None);
    }

    private static AssetItem? FindMatchingAssetItem(IReadOnlyList<AssetItem> items, AssetReferenceItem target)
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
