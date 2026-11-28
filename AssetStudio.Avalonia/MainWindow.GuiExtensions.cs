#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;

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
        var item = ResolveSingleSelectedAsset(ClassIDType.TextAsset);
        if (item == null)
        {
            const string msg = "Select a single TextAsset in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack TextAsset Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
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
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedTextAssetEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                CancellationToken.None,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified {kind} copy: {result.EditedFilePath}");

            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : "\nNote: No matching adjacent Addressables catalog was updated.";

            string summary =
                $"Verified {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)" +
                catalogLine;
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

    internal async Task EditSelectedTexture2DCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Texture2D);
        if (item == null)
        {
            const string msg = "Select a single Texture2D in the Asset List to create a verified edited copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Texture2D.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var replacementFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement image for Texture2D '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Image Files", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.tga", "*.webp"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (replacementFiles.Count == 0 || string.IsNullOrWhiteSpace(replacementFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Creating verified Texture2D edited copy for '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedTexture2DEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                replacementFiles[0],
                outputRoot,
                generateMipmaps: true,
                writeToStreamedResS: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified Texture2D {kind} copy: {result.EditedFilePath}");

            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified Texture2D {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Texture2D Copy", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Texture2D edited copy", ex);
            StatusStripUpdate($"Texture2D copy edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedMonoBehaviourCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.MonoBehaviour);
        if (item == null)
        {
            const string msg = "Select a single MonoBehaviour in the Asset List to patch serialized fields into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected MonoBehaviour.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var patchFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select field patch file (.json or field=value .txt) for MonoBehaviour '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Patch Files (JSON / key=value)", "*.json", "*.txt", "*.cfg", "*.ini"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (patchFiles.Count == 0 || string.IsNullOrWhiteSpace(patchFiles[0]))
        {
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Patching MonoBehaviour fields for '{item.Name}'...");

        try
        {
            var patches = GuiFeatureBridgeService.ParseMonoBehaviourPatchesFromFile(patchFiles[0]);
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                patches,
                outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None));

            string kind = result.IsUnityFsBundle
                ? $"UnityFS bundle ({result.CompressionMode})"
                : "standalone serialized file";
            StatusStripUpdate($"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}");

            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            string summary =
                $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)" +
                catalogLine;
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack MonoBehaviour Fields", summary);

            if (exportOptions.OpenAfterExport)
            {
                OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified MonoBehaviour edited copy", ex);
            StatusStripUpdate($"MonoBehaviour field edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack MonoBehaviour Fields Failed", ex.Message);
        }
    }

    private AssetItem? ResolveSingleSelectedAsset(ClassIDType expectedType)
    {
        var selectedAssets = GetSelectedAssets();
        var item = selectedAssets.Count == 1
            ? selectedAssets[0]
            : (assetContextItem ?? AssetListDataGrid.SelectedItem as AssetItem);
        return item != null && item.Type == expectedType ? item : null;
    }

    private string? ResolveEditableSourceFilePath(AssetItem item)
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

    private static string? TryFindMatchingAddressablesCatalog(string sourceFilePath)
    {
        try
        {
            string bundleName = Path.GetFileName(sourceFilePath);
            if (string.IsNullOrWhiteSpace(bundleName))
            {
                return null;
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(sourceFilePath));
            for (int depth = 0; depth < 3 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                foreach (var candidateName in new[] { "catalog.bin", "catalog.json" })
                {
                    string candidate = Path.Combine(dir, candidateName);
                    if (!File.Exists(candidate))
                    {
                        continue;
                    }

                    bool parsed = candidateName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                        ? AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(candidate, out var info)
                            && info != null
                            && info.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase))
                        : AddressablesCatalogDependencyResolver.TryParseJsonCatalog(candidate, out var jsonInfo)
                            && jsonInfo != null
                            && jsonInfo.Bundles.Any(b => string.Equals(b.BundleFileName, bundleName, StringComparison.OrdinalIgnoreCase));
                    if (parsed)
                    {
                        return candidate;
                    }
                }

                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        catch
        {
            // Best-effort auto-discovery only.
        }

        return null;
    }
}
