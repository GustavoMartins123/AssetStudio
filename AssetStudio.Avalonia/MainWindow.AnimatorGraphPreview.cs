#nullable enable
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly AnimatorAnimationPreviewCoordinator _animatorAnimationPreviewCoordinator = new();

    private void PreviewAnimatorGraph(AssetStudio.Object asset)
    {
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.AnimatorGraph, AssetListDataGrid?.SelectedItem as AssetItem, isLoading: true, loadingStatusText: "Loading animator preview...");
        PreviewSession.TextContent = "Loading animator preview...";
        TextPreviewBox.Text = PreviewSession.TextContent; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;

        AnimatorAnimationPreviewCoordinator.StartAnimatorGraphPreview(
            assetsManager, asset, PreviewSession,
            isCurrent: () => IsPreviewRequestCurrent(requestId, previewVersion, token),
            dispatchToUi: action => Dispatcher.UIThread.Post(action),
            applyTextOnUi: (text, errorStatus) =>
            {
                TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
                if (errorStatus != null) StatusStripUpdate(errorStatus);
            },
            logError: msg => logger.Log(LoggerEvent.Error, msg),
            token: token);
    }

    private static AssetStudio.Object[] SnapshotFileObjects(SerializedFile file) =>
        AnimatorAnimationPreviewCoordinator.SnapshotFileObjects(file);
}
