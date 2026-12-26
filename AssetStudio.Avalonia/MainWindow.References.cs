using Avalonia.Controls;
using Avalonia.Input;
using AssetStudio;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private AssetReferenceCoordinator? _assetReferenceCoordinator;

    private AssetReferenceCoordinator AssetReferences =>
        Volatile.Read(ref _assetReferenceCoordinator)
        ?? Interlocked.CompareExchange(
            ref _assetReferenceCoordinator,
            new AssetReferenceCoordinator(new ReferenceHost(this)),
            null)
        ?? _assetReferenceCoordinator!;

    private AsyncPreviewRequestCoordinator _referencesRequestCoordinator => PreviewSession.ReferencesCoordinator;

    private bool _isNavigatingHistory
    {
        get => AssetReferences.IsNavigatingHistory;
        set => AssetReferences.IsNavigatingHistory = value;
    }

    private void RecordCurrentAssetInNavigationHistory(AssetItem? item) =>
        AssetReferences.RecordCurrentAssetInNavigationHistory(item);

    private Task NavigateBackCommandHandlerAsync() =>
        AssetReferences.NavigateBackAsync();

    private Task NavigateForwardCommandHandlerAsync() =>
        AssetReferences.NavigateForwardAsync();

    private Task UpdateReferencesForAssetAsync(AssetItem assetItem, bool isSceneTarget, Scene3DRenderItem? pickedItem) =>
        AssetReferences.UpdateReferencesForAssetAsync(assetItem, isSceneTarget, pickedItem);

    private Task ExportLinkedAssetsCommandHandlerAsync() =>
        AssetReferences.ExportLinkedAssetsAsync();

    private void ReferencesListBox_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox listBox && listBox.SelectedItem is AssetReferenceItem referenceItem && referenceItem.IsNavigable)
        {
            _ = NavigateToReferencedAssetCommandHandlerAsync(referenceItem);
        }
    }

    private Task NavigateToReferencedAssetCommandHandlerAsync(AssetReferenceItem? target) =>
        NavigateToReferencedAssetCoreAsync(target, recordHistory: true);

    private Task NavigateToReferencedAssetCoreAsync(AssetReferenceItem? target, bool recordHistory) =>
        AssetReferences.NavigateToReferencedAssetCoreAsync(target, recordHistory);

    private Task<AssetItem?> LocateAssetItemInAssetListAsync(AssetReferenceItem target) =>
        AssetReferences.LocateAssetItemInAssetListAsync(target);

    private Task ClearAssetListFiltersForNavigationAsync() =>
        AssetReferences.ClearAssetListFiltersForNavigationAsync();

    private sealed class ReferenceHost(MainWindow window) : IAssetReferenceHost
    {
        public bool IsClosingOrClosed => window.IsWindowClosingOrClosed;
        public AssetsManager AssetsManager => window.assetsManager;
        public SQLiteProjectIndexCache SqliteCache => window._sqliteCache;
        public PreviewSessionViewModel PreviewSession => window.PreviewSession;
        public AssetListViewModel AssetList => window.ViewModel.AssetList;
        public ProjectScanResult? CurrentScanResult => window.currentScanResult;
        public bool DisplayAllOption
        {
            get => window.ViewModel.Options.DisplayAll;
            set => window.ViewModel.Options.DisplayAll = value;
        }
        public bool IsArenaAssetListMode => window._isArenaAssetListMode;
        public List<AssetItem> EagerExportableAssets => window._eagerExportableAssets;
        public List<AssetItem> EagerVisibleAssets => window._eagerVisibleAssets;
        public VirtualAssetList VisibleAssetItems => window.visibleAssetItems;
        public AssetItem? SelectedAssetListItem => window.AssetListDataGrid.SelectedItem as AssetItem;

        public string? GetCurrentCacheFolderPath() => window.GetCurrentCacheFolderPath();
        public string? GetCurrentSessionKey()
        {
            var token = window.CaptureCurrentExecutionToken();
            return token.IsEmpty ? window.GetCurrentCacheFolderPath() : $"{token.SessionId}:{token.SessionGeneration}";
        }
        public Func<byte[]?, object?>? DecodeThumbnailBitmap => PngBytesToBitmapConverter.DecodeBitmapOffThread;
        public Action<object?>? DisposeThumbnailBitmap => PngBytesToBitmapConverter.DisposeBitmapSafely;
        public void PrioritizeUserInteraction() => window.PrioritizeUserInteraction(UserPreviewPriorityMilliseconds);
        public IReadOnlyList<SerializedFile> GetLoadedFilesSnapshot() => window.GetLoadedFilesSnapshot();
        public bool IsInspectionTargetStillCurrent(AssetItem assetItem, bool isSceneTarget, Scene3DRenderItem? pickedItem) =>
            window.IsInspectionTargetStillCurrent(assetItem, isSceneTarget, pickedItem);
        public bool IsLazyExportableType(ClassIDType type) => MainWindow.IsLazyExportableType(type);

        public void ActivateLeftAssetListTab()
        {
            if (window.LeftTabControl != null && window.LeftTabControl.SelectedIndex != 1)
            {
                window.LeftTabControl.SelectedIndex = 1;
            }
        }

        public void SelectAndScrollAssetListItem(AssetItem item)
        {
            window.AssetListDataGrid.SelectedItem = item;
            if (window.ViewModel.AssetList.IsGalleryViewMode)
            {
                window.SyncAssetGallerySelection();
                window.ScrollGalleryItemIntoView(item);
            }
            else
            {
                window.AssetListDataGrid.ScrollIntoView(item, null);
            }
        }

        public void ActivateRightPreviewTabOrQueuePreview(AssetItem item)
        {
            if (window.RightTabControl != null && window.RightTabControl.SelectedIndex != 0)
            {
                window.RightTabControl.SelectedIndex = 0;
            }
            else
            {
                window.QueuePreviewAsset(item, immediate: true);
            }
        }

        public void CancelListSearchDebounce() => window._assetSelectionCoordinator?.CancelSearchDebounce();

        public void ResetFilterTypeMenuAndSearchBox()
        {
            window.updatingFilterTypeMenu = true;
            try
            {
                window.filterTypeAll.IsChecked = true;
                foreach (var menuItem in window.GetFilterTypeItems())
                {
                    menuItem.IsChecked = false;
                }
            }
            finally
            {
                window.updatingFilterTypeMenu = false;
            }

            if (window.listSearch != null && !string.IsNullOrEmpty(window.listSearch.Text))
            {
                window.listSearch.Text = string.Empty;
            }
        }

        public Task FilterAssetListAsync(CancellationToken token) => window.FilterAssetListAsync(token);
        public Task BuildAssetStructuresAsync() => window.BuildAssetStructuresAsync();
        public Task ExportAssetsListAsync(List<AssetItem> toExport) => window.ExportAssetsList(toExport);
        public void StatusStripUpdate(string text) => window.StatusStripUpdate(text);
        public void LogWarning(string message) => window.logger.Log(LoggerEvent.Warning, message);
        public void LogVerbose(string message) => window.logger.Log(LoggerEvent.Verbose, message);
    }
}
