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
        if (IsWindowClosingOrClosed) return;
        var token = BeginAsyncPreviewRequest(out var requestId, out var previewVersion);
        var capturedContext = CaptureCurrentExecutionToken();
        PreviewSession.ActivateSurface(PreviewSurfaceKind.AnimatorGraph, AssetListDataGrid?.SelectedItem as AssetItem, isLoading: true, loadingStatusText: "Loading animator preview...");
        PreviewSession.TextContent = "Loading animator preview...";
        TextPreviewBox.Text = PreviewSession.TextContent; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;

        AnimatorAnimationPreviewCoordinator.StartAnimatorGraphPreview(
            assetsManager, asset, PreviewSession,
            isCurrent: () => !IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token) && IsExecutionTokenCurrentForActiveContext(capturedContext),
            dispatchToUi: action =>
            {
                if (IsWindowClosingOrClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsExecutionTokenCurrentForActiveContext(capturedContext)) action();
                });
            },
            applyTextOnUi: (text, errorStatus) =>
            {
                if (IsWindowClosingOrClosed) return;
                TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
                if (errorStatus != null) StatusStripUpdate(errorStatus);
            },
            logError: msg => logger.Log(LoggerEvent.Error, msg),
            token: token);
    }

    private static AssetStudio.Object[] SnapshotFileObjects(SerializedFile file) =>
        AnimatorAnimationPreviewCoordinator.SnapshotFileObjects(file);
}
