#nullable enable
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal ExternalMiddlewareRegistry EnsureExternalMiddlewareRegistry()
        => OperationCoordinator.EnsureExternalMiddlewareRegistry();

    internal string? GetCurrentProjectRootOrLoadedFolder()
        => OperationCoordinator.ResolveProjectRootOrLoadedFolder(
            ViewModel.ProjectSession.ProjectFolderPath,
            assetsManager.ProjectRoot,
            GetCurrentCacheFolderPath(),
            assetsManager.assetsFileList);

    internal async Task OpenExternalMiddlewareCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        ExternalMiddlewareSessionLaunch launch = OperationCoordinator.PrepareExternalMiddlewareSession(
            ViewModel.ProjectSession.ProjectFolderPath,
            assetsManager.ProjectRoot,
            GetCurrentCacheFolderPath(),
            assetsManager.assetsFileList);

        var window = new ExternalMiddlewareWindow(launch.ViewModel, autoScanOnOpen: launch.AutoScanOnOpen);

        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }
    }
}
