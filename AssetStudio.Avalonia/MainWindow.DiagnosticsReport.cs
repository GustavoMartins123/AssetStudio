#nullable enable
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Diagnostics;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal Task ExportSanitizedDiagnosticReportCommandHandlerAsync()
        => OperationCoordinator.ExportSanitizedDiagnosticReportAsync(
            dialogService: ViewModel.DialogService,
            suggestedExportFolder: appSettings.ExportFolderPath,
            buildSnapshot: BuildSanitizedDiagnosticReportSnapshot,
            reportStatus: StatusStripUpdate,
            isCancelledOrClosing: () => IsWindowClosingOrClosed);

    internal SanitizedDiagnosticReport BuildSanitizedDiagnosticReportSnapshot()
    {
        string? projectRoot = !string.IsNullOrWhiteSpace(projectContext?.Project.ProjectRoot)
            ? projectContext.Project.ProjectRoot
            : (!string.IsNullOrWhiteSpace(appSettings.ProjectRoot) ? appSettings.ProjectRoot : null);

        var context = new DiagnosticReportSnapshotContext(
            Options: ViewModel.Options,
            LazyLoading: assetsManager.LazyLoading,
            SessionLogStore: logger,
            UnexpectedErrors: ViewModel.UnexpectedErrors,
            UnreadableFiles: ViewModel.UnreadableFiles,
            ProjectRoot: projectRoot);

        return OperationCoordinator.BuildSanitizedDiagnosticReportSnapshot(context);
    }
}
