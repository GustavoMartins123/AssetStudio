#nullable enable
using System.Linq;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private async Task AuditIl2CppMetadataCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (RightTabControl.SelectedIndex != 3)
        {
            RightTabControl.SelectedIndex = 3;
        }

        await OperationCoordinator.AuditIl2CppMetadataAsync(
            projectRoot: ResolveEffectiveScriptProjectRoot(),
            analysisReport: CurrentProjectAnalysisReport,
            customScriptsDirectory: _customScriptsDirectory,
            loadedAssemblyDirectory: _lastLoadedAssemblyDirectory,
            loadedFilesSnapshot: assetsManager.assetsFileList.ToArray(),
            projectIndex: assetsManager.ProjectIndex,
            snapshotFileObjects: static file => file.SnapshotObjects(),
            previewSession: PreviewSession,
            dialogService: ViewModel.DialogService,
            reportStatus: StatusStripUpdate,
            isCancelledOrClosing: () => IsWindowClosingOrClosed);
    }
}
