#nullable enable
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private ExternalMiddlewareRegistry? _externalMiddlewareRegistry;

    internal ExternalMiddlewareRegistry EnsureExternalMiddlewareRegistry()
        => _externalMiddlewareRegistry ??= ExternalMiddlewareRegistry.CreateDefault();

    internal string? GetCurrentProjectRootOrLoadedFolder()
    {
        if (!string.IsNullOrWhiteSpace(ViewModel.ProjectSession.ProjectFolderPath)
            && Directory.Exists(ViewModel.ProjectSession.ProjectFolderPath))
        {
            return ViewModel.ProjectSession.ProjectFolderPath;
        }

        if (!string.IsNullOrWhiteSpace(assetsManager.ProjectRoot)
            && Directory.Exists(assetsManager.ProjectRoot))
        {
            return assetsManager.ProjectRoot;
        }

        string cacheFolder = GetCurrentCacheFolderPath();
        if (!string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            return cacheFolder;
        }

        if (assetsManager.assetsFileList != null && assetsManager.assetsFileList.Count > 0)
        {
            for (int i = 0; i < assetsManager.assetsFileList.Count; i++)
            {
                var sf = assetsManager.assetsFileList[i];
                string? candidatePath = !string.IsNullOrWhiteSpace(sf.originalPath)
                    ? sf.originalPath
                    : sf.fullName;
                if (string.IsNullOrWhiteSpace(candidatePath))
                {
                    continue;
                }

                string? dir = Path.GetDirectoryName(candidatePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    return dir;
                }
            }
        }

        return null;
    }

    internal async Task OpenExternalMiddlewareCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        string? initialRoot = GetCurrentProjectRootOrLoadedFolder();
        bool hasExistingFolder = !string.IsNullOrWhiteSpace(initialRoot) && Directory.Exists(initialRoot);

        EnsureLocalDecryptionLoaded(initialRoot);
        var sharedRegistry = EnsureExternalMiddlewareRegistry();
        EnsurePluginRuntimeInitialized(sharedRegistry);
        var vm = new ExternalMiddlewareViewModel(
            registry: sharedRegistry,
            initialRootDirectory: initialRoot);
        vm.LoadKeyProfilesFromLoadedDecryptionProfiles();
        var window = new ExternalMiddlewareWindow(vm, autoScanOnOpen: hasExistingFolder);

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
