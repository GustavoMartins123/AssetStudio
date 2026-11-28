#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal async Task ExportLive2DModelsCommandHandlerAsync()
    {
        var loadedFiles = assetsManager.assetsFileList.ToList();
        if (loadedFiles.Count == 0)
        {
            const string msg = "No serialized files are currently loaded in memory. Load a Live2D bundle file or open the folder in Full/Eager mode first.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", msg);
            return;
        }

        var savePath = await PickExportFolderDialogAsync("Select folder to export Live2D models (Cubism 3/4/5)");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        SaveExportFolder(savePath);
        StatusStripUpdate("Exporting Live2D models...");

        try
        {
            var summary = await Task.Run(() =>
                GuiFeatureBridgeService.ExportLive2DModels(loadedFiles, savePath, CancellationToken.None));

            StatusStripUpdate(summary.StatusMessage);

            if (summary.ModelCount == 0 || summary.Status != ExportOutcomeStatus.Completed)
            {
                var detail = string.IsNullOrWhiteSpace(summary.ReportPath)
                    ? summary.StatusMessage
                    : $"{summary.StatusMessage}\n\nReport: {summary.ReportPath}";
                await ViewModel.DialogService.ShowMessageAsync("Export Live2D Models", detail);
            }

            if (exportOptions.OpenAfterExport && summary.ModelCount > 0)
            {
                OpenFolder(savePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error exporting Live2D models", ex);
            StatusStripUpdate($"Live2D export failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Export Live2D Models Failed", ex.Message);
        }
    }

    internal async Task EditSelectedTextAssetCopyCommandHandlerAsync()
    {
        var selectedAssets = GetSelectedAssets();
        var item = selectedAssets.Count == 1
            ? selectedAssets[0]
            : (assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem);

        if (item == null || item.Type != ClassIDType.TextAsset)
        {
            const string msg = "Select a single TextAsset in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? sourcePath = ResolveTextAssetSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected TextAsset.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement file for TextAsset '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Text / Data Files", "*.txt", "*.json", "*.xml", "*.bytes", "*.csv", "*.yaml", "*.yml"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified edited copy for TextAsset '{item.Name}'...");

        try
        {
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedTextAssetEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                CancellationToken.None));

            string kind = result.IsUnityFsBundle ? "uncompressed UnityFS bundle" : "standalone serialized file";
            StatusStripUpdate($"Created verified {kind} copy: {result.EditedFilePath}");

            string summary =
                $"Verified {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)\n\n" +
                "Note: Addressables catalogs/CRCs are not modified by copy editing.";
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified TextAsset edited copy", ex);
            StatusStripUpdate($"TextAsset copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack TextAsset Copy Failed", ex.Message);
        }
    }

    private string? ResolveTextAssetSourceFilePath(AssetItem item)
    {
        string? candidate = !string.IsNullOrWhiteSpace(item.SourceFile?.originalPath)
            ? item.SourceFile!.originalPath
            : item.SourceFile?.fullName;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = item.Handle?.OriginalPath;
        }

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            return candidate;
        }

        if (item.Handle != null)
        {
            var resolved = ResolveLazyHandleSourcePath(item.Handle);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return candidate;
    }
}
