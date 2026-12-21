#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Task<IReadOnlyList<string>> PickOpenFilesDialogAsync(string title, bool allowMultiple)
        => ViewModel.DialogService.PickOpenFilesAsync(
            ApplicationLifecycleCoordinator.CreateOpenFilesRequest(title, allowMultiple, appSettings.LoadFolderPath));

    private Task<string?> PickLoadFolderDialogAsync(string title)
        => ViewModel.DialogService.PickOpenFolderAsync(
            ApplicationLifecycleCoordinator.CreateOpenFolderRequest(title, appSettings.LoadFolderPath));

    private Task<string?> PickExportFolderDialogAsync(string title)
        => ViewModel.DialogService.PickOpenFolderAsync(
            ApplicationLifecycleCoordinator.CreateOpenFolderRequest(title, appSettings.ExportFolderPath));

    private Task<string?> PickSaveModelDialogAsync(string title, string suggestedFileName)
        => ViewModel.DialogService.PickSaveFileAsync(
            ApplicationLifecycleCoordinator.CreateSaveModelRequest(title, suggestedFileName, exportOptions, appSettings.ExportFolderPath));

    private void SaveLoadFolder(string path)
        => ApplicationLifecycleCoordinator.SaveLoadFolder(appSettings, path, SaveAppSettings);

    private void SaveExportFolder(string path)
        => ApplicationLifecycleCoordinator.SaveExportFolder(appSettings, path, SaveAppSettings);

    private Task<RiskyLoadChoice> ConfirmFolderLoadIfRisky(string folderPath)
        => ApplicationLifecycleCoordinator.ConfirmFolderLoadIfRiskyAsync(
            folderPath,
            ViewModel.DialogService,
            StatusStripUpdate,
            result => currentScanResult = result);

    private static string FormatBytes(long bytes)
        => ApplicationLifecycleCoordinator.FormatBytes(bytes);

    private Task<MemoryPressureResult> ShowMemoryPressureWarningDialog(string message)
        => ViewModel.DialogService.ShowMemoryPressureDialogAsync("Memory pressure warning", message);

    private void ShowMemoryPressureError(MemoryPressureException ex)
    {
        StatusStripUpdate($"Loading stopped: memory pressure at {ex.MemoryLoadPercent}%.");
        _ = ViewModel.DialogService.ShowErrorAsync(
            "Memory pressure — loading stopped",
            ResourceLifetimeCoordinator.BuildMemoryPressureErrorMessage(ex));
    }
}
