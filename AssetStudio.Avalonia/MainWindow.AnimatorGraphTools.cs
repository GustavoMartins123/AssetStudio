#nullable enable
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private AnimatorToolsHostCallbacks CreateAnimatorToolsHostCallbacks() => new(
        assetsManager, GetLoadedFilesSnapshot, EnsureLazyAssetReadyForPreview,
        EnsureLazyAssetsLoadedForExport, ResolveSemanticRelationHandleForPreview);

    internal Task OpenAnimatorGraphDialogCommandHandlerAsync() =>
        AnimatorAnimationPreviewCoordinator.OpenAnimatorGraphDialogAsync(
            candidate: AssetListDataGrid?.SelectedItem as AssetItem ?? assetContextItem ?? PreviewSession.ActiveAsset,
            isClosing: () => IsWindowClosingOrClosed,
            host: CreateAnimatorToolsHostCallbacks(),
            dialogService: ViewModel.DialogService,
            statusUpdate: StatusStripUpdate,
            logError: msg => logger.Log(LoggerEvent.Error, msg),
            navigateToReferenceAsync: targetRef => Dispatcher.UIThread.InvokeAsync(() => NavigateToReferencedAssetCoreAsync(targetRef, recordHistory: true)),
            showDialog: vm => { var dialog = new AnimatorGraphDialog(vm); if (IsVisible) dialog.Show(this); else dialog.Show(); });

    internal Task ExportSelectedAnimationClipMetadataCommandHandlerAsync() =>
        AnimatorAnimationPreviewCoordinator.ExportSelectedAnimationClipMetadataAsync(
            selectedAssets: GetSelectedAssets(),
            fallback: AssetListDataGrid?.SelectedItem as AssetItem ?? assetContextItem ?? PreviewSession.ActiveAsset,
            exportFolderPath: appSettings.ExportFolderPath,
            isClosing: () => IsWindowClosingOrClosed,
            host: CreateAnimatorToolsHostCallbacks(),
            dialogService: ViewModel.DialogService,
            pickExportFolderAsync: PickExportFolderDialogAsync,
            saveExportFolder: SaveExportFolder,
            statusUpdate: StatusStripUpdate,
            logError: msg => logger.Log(LoggerEvent.Error, msg));
}
