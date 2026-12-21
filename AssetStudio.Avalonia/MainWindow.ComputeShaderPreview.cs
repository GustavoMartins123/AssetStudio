#nullable enable
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private void ShowComputeShaderPreview(AssetItem assetItem, AssetStudio.Object asset)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ClearComputeShaderPreview();
        PreviewSession.ActivateSurface(PreviewSurfaceKind.ComputeShader, assetItem, isLoading: true, loadingStatusText: $"Inspecting ComputeShader: {assetItem.Name}...");
        TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        StatusStripUpdate($"Inspecting ComputeShader: {assetItem.Name}...");

        MaterialShaderPreviewCoordinator.StartComputeShaderInspection(
            assetItem, asset, PreviewSession,
            isCurrentAndSelected: () => IsPreviewRequestCurrent(requestId, previewVersion, token) && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem),
            dispatchToUi: action => Dispatcher.UIThread.Post(action),
            copyTextAction: text => { if (!string.IsNullOrEmpty(text)) _ = MaterialShaderPreviewCoordinator.CopyComputeShaderTextAsync(text, () => IsWindowClosingOrClosed, ViewModel.DialogService, StatusStripUpdate); },
            exportFileAction: (fileName, content) => MaterialShaderPreviewCoordinator.ExportComputeShaderFileAsync(fileName, content, appSettings.ExportFolderPath, () => IsWindowClosingOrClosed, ViewModel.DialogService, action => Dispatcher.UIThread.Post(action), SaveExportFolder, StatusStripUpdate),
            applyUiOnLoaded: summary => { TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false; StatusStripUpdate(summary); },
            logError: msg => logger.Log(LoggerEvent.Error, msg),
            token: token);
    }
}
