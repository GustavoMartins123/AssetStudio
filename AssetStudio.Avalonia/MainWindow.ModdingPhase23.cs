#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private string? ResolveCurrentProjectRootForHistory()
    {
        if (!string.IsNullOrWhiteSpace(ViewModel.ProjectSession.ProjectFolderPath))
        {
            return ViewModel.ProjectSession.ProjectFolderPath;
        }

        string cacheFolder = GetCurrentCacheFolderPath();
        return string.IsNullOrWhiteSpace(cacheFolder) ? null : cacheFolder;
    }

    private enum AssetEditDispatchChoice
    {
        Cancel,
        SaveImmediate,
        AddToBatchQueue
    }

    internal Task OpenModdingHubCommandHandlerAsync()
        => OpenModdingHubCommandHandlerAsync(initialTabIndex: 0);

    internal async Task OpenModdingHubCommandHandlerAsync(int initialTabIndex)
    {
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        string? projectRoot = ResolveCurrentProjectRootForHistory();
        var vm = new ModdingHubViewModel(
            historyStore: ModHistoryStore.Default,
            currentProjectRoot: projectRoot,
            batchQueue: ModBatchQueueService.Default)
        {
            SelectedTabIndex = initialTabIndex
        };
        var window = new ModdingHubWindow(vm);

        if (IsVisible)
        {
            await window.ShowDialog(this);
        }
        else
        {
            window.Show();
        }
    }

    private async Task<AssetEditDispatchChoice> AskSaveNowOrQueueAsync(
        string dialogTitle,
        string assetLabel,
        string changeSummary)
    {
        if (!IsVisible)
        {
            return AssetEditDispatchChoice.SaveImmediate;
        }

        int existingCount = ModBatchQueueService.Default.Count;
        string queueHint = existingCount > 0
            ? $"There are currently {existingCount} edit(s) staged in the Batch Queue."
            : "Use the Batch Queue to combine multiple edits into one single repack/re-encryption pass per bundle or build a .asmod package directly.";

        string prompt =
            $"Ready to apply edit to {assetLabel}:\n" +
            $"  {changeSummary}\n\n" +
            $"{queueHint}\n\n" +
            "How would you like to proceed?";

        var vm = new MessageBoxViewModel(
            message: prompt,
            title: dialogTitle,
            variant: MessageBoxVariant.RiskyLoad,
            primaryButtonLabel: "Save Verified Copy Now...",
            secondaryButtonLabel: "Add to Batch Queue",
            cancelButtonLabel: "Cancel",
            showCopyButton: false,
            useMonospaceLines: false,
            isPrimaryBold: true,
            dialogWidth: 560,
            dialogHeight: 240,
            dialogMinWidth: 460,
            dialogMinHeight: 200,
            canResize: false);

        var result = await MessageBox.ShowDialogAsync(this, vm);
        return result switch
        {
            MessageBoxResult.Primary => AssetEditDispatchChoice.SaveImmediate,
            MessageBoxResult.Secondary => AssetEditDispatchChoice.AddToBatchQueue,
            _ => AssetEditDispatchChoice.Cancel
        };
    }

    private async Task EnqueueBatchEditAndNotifyAsync(
        string sourcePath,
        string? serializedEntryName,
        string assetType,
        string assetName,
        long pathId,
        string summary,
        BatchEditOperation operation)
    {
        string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
        string? projectRoot = ResolveCurrentProjectRootForHistory();

        var queued = ModBatchQueueService.Default.Enqueue(ModBatchQueuedItem.Create(
            sourceFilePath: sourcePath,
            serializedEntryName: serializedEntryName,
            assetType: assetType,
            assetName: assetName,
            pathId: pathId,
            summary: summary,
            operation: operation,
            projectRoot: projectRoot,
            catalogPath: catalogPath));

        int totalQueued = ModBatchQueueService.Default.Count;
        int distinctFiles = ModBatchQueueService.Default.GroupBySourceFile().Count;
        StatusStripUpdate(
            $"Queued {assetType} '{queued.AssetName}' for batch repack ({totalQueued} item(s) across {distinctFiles} file(s)). Open Modding Hub (Ctrl+Shift+M) to execute.");

        if (!IsVisible)
        {
            return;
        }

        bool openHub = await MessageBox.ShowConfirmationAsync(
            this,
            $"Staged {assetType} '{queued.AssetName}' (PathID {pathId}) in the Batch Queue.\n\n" +
            $"Change: {summary}\n" +
            $"Source: {Path.GetFileName(sourcePath)}\n" +
            $"Queue total: {totalQueued} edit(s) across {distinctFiles} file(s).\n\n" +
            "Open Modding Hub now to review or execute the Batch Queue?",
            title: "Added to Batch Queue",
            confirmLabel: "Open Modding Hub",
            cancelLabel: "Keep Editing");

        if (openHub)
        {
            await OpenModdingHubCommandHandlerAsync(initialTabIndex: 2);
        }
    }

    private static string DescribeMaterialSpecSummary(MaterialEditSpec spec)
    {
        int changes = 0;
        changes += spec.Colors?.Count ?? 0;
        changes += spec.Floats?.Count ?? 0;
        changes += spec.Ints?.Count ?? 0;
        changes += spec.Textures?.Count ?? 0;
        changes += spec.RemoveProperties?.Count ?? 0;
        changes += spec.AddValidKeywords?.Count ?? 0;
        changes += spec.RemoveValidKeywords?.Count ?? 0;
        if (spec.ShaderPPtr.HasValue) changes++;
        if (spec.CustomRenderQueue.HasValue) changes++;
        if (spec.EnableInstancingVariants.HasValue) changes++;
        if (spec.DoubleSidedGI.HasValue) changes++;
        return string.Create(CultureInfo.InvariantCulture, $"{changes} property/state change(s)");
    }

    internal async Task EditSelectedMaterialCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.Material);
        if (item == null)
        {
            const string msg = "Select a single Material in the Asset List to edit its properties or texture PPtrs into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Material Properties", msg);
            return;
        }

        await EditMaterialAssetItemAsync(item);
    }

    internal async Task EditMaterialAssetItemAsync(AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            string? fallbackSfName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
            if (!string.IsNullOrWhiteSpace(fallbackSfName))
            {
                string? diskPath = ResolveSceneDependencyDiskPath(fallbackSfName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    sourcePath = diskPath;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Material.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Material Properties", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        MaterialEditSpec? spec = null;
        Material? resolvedMaterial = item.Asset as Material;
        if (resolvedMaterial == null)
        {
            resolvedMaterial = await Task.Run(() => ResolveAssetForPreview(item)) as Material;
        }

        string materialDisplayName = !string.IsNullOrWhiteSpace(item.Name)
            ? item.Name
            : (!string.IsNullOrWhiteSpace(resolvedMaterial?.m_Name)
                ? resolvedMaterial!.m_Name
                : string.Create(CultureInfo.InvariantCulture, $"Material #{item.PathID}"));

        if (resolvedMaterial != null)
        {
            var availableTextures = CollectAvailableTextureChoicesForMaterial(
                resolvedMaterial.assetsFile ?? item.SourceFile,
                serializedEntryName);
            var editorVm = new MaterialEditorViewModel(resolvedMaterial, availableTextures, materialDisplayName);
            var dialog = new MaterialEditorDialog(editorVm);

            if (IsVisible)
            {
                await dialog.ShowDialog(this);
            }
            else
            {
                dialog.Show();
                return;
            }

            if (editorVm.Outcome == MaterialEditorDialogOutcome.Cancelled || editorVm.ConfirmedSpec == null)
            {
                return;
            }

            spec = editorVm.ConfirmedSpec;
            if (editorVm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
            {
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "Material",
                    assetName: materialDisplayName,
                    pathId: item.PathID,
                    summary: DescribeMaterialSpecSummary(spec),
                    operation: new BatchMaterialEdit(serializedEntryName, item.PathID, spec));
                return;
            }
        }
        else
        {
            var patchFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
                title: $"Select Material patch JSON for '{materialDisplayName}' (PathID {item.PathID})",
                allowMultiple: false,
                fileTypeFilters: new[]
                {
                    new FileTypeFilterSpec("Material Patch JSON", "*.json"),
                    new FileTypeFilterSpec("All Files", "*")
                }));
            if (patchFiles.Count == 0 || string.IsNullOrWhiteSpace(patchFiles[0]))
                return;

            try
            {
                spec = GuiFeatureBridgeService.ParseMaterialEditSpecFromJsonFile(patchFiles[0]);
            }
            catch (Exception ex)
            {
                Logger.Error("Error parsing Material patch JSON", ex);
                StatusStripUpdate($"Material patch parse failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Material Properties Failed", ex.Message);
                return;
            }

            var choice = await AskSaveNowOrQueueAsync(
                "Edit & Repack Material Properties",
                $"Material '{materialDisplayName}' (PathID {item.PathID})",
                $"{DescribeMaterialSpecSummary(spec)} from '{Path.GetFileName(patchFiles[0])}'");
            if (choice == AssetEditDispatchChoice.Cancel)
            {
                return;
            }
            if (choice == AssetEditDispatchChoice.AddToBatchQueue)
            {
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "Material",
                    assetName: materialDisplayName,
                    pathId: item.PathID,
                    summary: DescribeMaterialSpecSummary(spec),
                    operation: new BatchMaterialEdit(serializedEntryName, item.PathID, spec));
                return;
            }
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified Material edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
            return;

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Editing Material '{materialDisplayName}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedMaterialEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                spec,
                outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: materialDisplayName));

            string kind = result.IsUnityFsBundle ? $"UnityFS bundle ({result.CompressionMode})" : "standalone serialized file";
            StatusStripUpdate($"Created verified Material {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            await ViewModel.DialogService.ShowMessageAsync(
                "Edit & Repack Material Properties",
                $"Verified Material {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedPropertyCount} change(s))" +
                reEncryptLine +
                catalogLine);

            if (exportOptions.OpenAfterExport)
                OpenFolder(result.OutputDirectory);
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Material edited copy", ex);
            StatusStripUpdate($"Material edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Material Properties Failed", ex.Message);
        }
    }

    private IReadOnlyList<MaterialTextureChoice> CollectAvailableTextureChoicesForMaterial(
        SerializedFile? sourceFile,
        string? serializedEntryName,
        int maxChoices = 2000)
    {
        var choices = new List<MaterialTextureChoice>();
        var seen = new HashSet<(int FileId, long PathId)>();

        void AddTextureChoice(string? rawName, int fileId, long pathId)
        {
            if (pathId == 0 || !seen.Add((fileId, pathId)))
            {
                return;
            }

            string displayName = !string.IsNullOrWhiteSpace(rawName)
                ? rawName.Trim()
                : string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pathId}");
            choices.Add(new MaterialTextureChoice(displayName, fileId, pathId));
        }

        void CollectFromSerializedFile(SerializedFile? file, string? fallbackFileName, int fileId)
        {
            if (file != null && file.Objects != null)
            {
                for (int i = 0; i < file.Objects.Count; i++)
                {
                    if (file.Objects[i] is Texture2D tex)
                    {
                        AddTextureChoice(tex.m_Name, fileId, tex.m_PathID);
                    }
                }
            }

            string? indexFileName = file?.fileName ?? fallbackFileName;
            if (!string.IsNullOrWhiteSpace(indexFileName))
            {
                foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(indexFileName))
                {
                    if (handle.Type == ClassIDType.Texture2D)
                    {
                        AddTextureChoice(handle.Name, fileId, handle.PathID);
                    }
                }
            }
        }

        CollectFromSerializedFile(sourceFile, serializedEntryName, fileId: 0);

        if (sourceFile?.m_Externals != null)
        {
            for (int i = 0; i < sourceFile.m_Externals.Count; i++)
            {
                var ext = sourceFile.m_Externals[i];
                if (assetsManager.TryFindSerializedFile(ext?.fileName, ext?.pathName, out var extFile) && extFile != null)
                {
                    CollectFromSerializedFile(extFile, extFile.fileName, fileId: i + 1);
                }
            }
        }

        choices.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            if (cmp != 0) return cmp;
            cmp = a.FileId.CompareTo(b.FileId);
            return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
        });

        if (choices.Count > maxChoices)
        {
            choices.RemoveRange(maxChoices, choices.Count - maxChoices);
        }

        return choices;
    }

    internal async Task EditSelectedAudioClipCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.AudioClip);
        if (item == null)
        {
            const string msg = "Select a single AudioClip in the Asset List to replace its audio payload into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Replace AudioClip Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected AudioClip.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Replace AudioClip Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var audioFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement WAV or FSB5 audio for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Audio Files (WAV / FSB5)", "*.wav", "*.fsb", "*.fsb5"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (audioFiles.Count == 0 || string.IsNullOrWhiteSpace(audioFiles[0]))
            return;

        var audioChoice = await AskSaveNowOrQueueAsync(
            "Replace AudioClip Copy",
            $"AudioClip '{item.Name}' (PathID {item.PathID})",
            $"Replace audio from '{Path.GetFileName(audioFiles[0])}'");
        if (audioChoice == AssetEditDispatchChoice.Cancel)
            return;

        if (audioChoice == AssetEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var spec = await Task.Run(() =>
                {
                    byte[] audioBytes = File.ReadAllBytes(audioFiles[0]);
                    bool isFsb5 = audioBytes.Length >= 4
                        && audioBytes[0] == 'F'
                        && audioBytes[1] == 'S'
                        && audioBytes[2] == 'B'
                        && audioBytes[3] == '5';
                    return isFsb5
                        ? AudioClipReplacementSpec.FromFsb5Bytes(audioBytes, writeToStreamedResource: null)
                        : AudioClipReplacementSpec.FromWavBytes(audioBytes, writeToStreamedResource: null);
                });

                string summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{spec.Channels}ch {spec.Frequency} Hz {spec.LengthSeconds:F2}s ({spec.CompressionFormat}, {Path.GetFileName(audioFiles[0])})");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "AudioClip",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: summary,
                    operation: new BatchAudioClipEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging AudioClip replacement in batch queue", ex);
                StatusStripUpdate($"AudioClip batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Replace AudioClip Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified AudioClip edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
            return;

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Replacing AudioClip '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedAudioClipEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                audioFiles[0],
                outputRoot,
                writeToStreamedResource: null,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = result.IsUnityFsBundle ? $"UnityFS bundle ({result.CompressionMode})" : "standalone serialized file";
            StatusStripUpdate($"Created verified AudioClip {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            await ViewModel.DialogService.ShowMessageAsync(
                "Replace AudioClip Copy",
                $"Verified AudioClip {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"Audio: {result.Channels}ch, {result.Frequency} Hz, {result.LengthSeconds:F2}s ({result.CompressionFormat}, streamed={result.IsStreamed})" +
                reEncryptLine +
                catalogLine);

            if (exportOptions.OpenAfterExport)
                OpenFolder(result.OutputDirectory);
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified AudioClip edited copy", ex);
            StatusStripUpdate($"AudioClip replacement failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Replace AudioClip Copy Failed", ex.Message);
        }
    }

    internal async Task EditSelectedAnimationClipCopyCommandHandlerAsync()
    {
        var item = ResolveSingleSelectedAsset(ClassIDType.AnimationClip);
        if (item == null)
        {
            const string msg = "Select a single AnimationClip in the Asset List to replace its curves from a Unity .anim YAML file into a verified copy.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Replace AnimationClip Copy", msg);
            return;
        }

        string? sourcePath = ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected AnimationClip.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowErrorAsync("Replace AnimationClip Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;

        var animFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement Unity .anim YAML for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Unity AnimationClip YAML", "*.anim", "*.yaml", "*.yml"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (animFiles.Count == 0 || string.IsNullOrWhiteSpace(animFiles[0]))
            return;

        var animChoice = await AskSaveNowOrQueueAsync(
            "Replace AnimationClip Copy",
            $"AnimationClip '{item.Name}' (PathID {item.PathID})",
            $"Replace curves from '{Path.GetFileName(animFiles[0])}'");
        if (animChoice == AssetEditDispatchChoice.Cancel)
            return;

        if (animChoice == AssetEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var spec = await Task.Run(() => AnimationClipReplacementSpec.FromUnityAnimFile(animFiles[0]));
                string summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{spec.TotalCurveCount} curve(s) ({Path.GetFileName(animFiles[0])})");
                await EnqueueBatchEditAndNotifyAsync(
                    sourcePath,
                    serializedEntryName,
                    assetType: "AnimationClip",
                    assetName: item.Name,
                    pathId: item.PathID,
                    summary: summary,
                    operation: new BatchAnimationClipEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging AnimationClip replacement in batch queue", ex);
                StatusStripUpdate($"AnimationClip batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Replace AnimationClip Copy Failed", ex.Message);
            }
            return;
        }

        var outputRoot = await PickExportFolderDialogAsync("Select destination folder for verified AnimationClip edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
            return;

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Replacing AnimationClip '{item.Name}'...");

        try
        {
            string? catalogPath = TryFindMatchingAddressablesCatalog(sourcePath);
            string? projectRoot = ResolveCurrentProjectRootForHistory();
            var result = await Task.Run(() => GuiFeatureBridgeService.CreateVerifiedAnimationClipEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                animFiles[0],
                outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = result.IsUnityFsBundle ? $"UnityFS bundle ({result.CompressionMode})" : "standalone serialized file";
            StatusStripUpdate($"Created verified AnimationClip {kind} copy: {result.EditedFilePath}");

            string reEncryptLine = !string.IsNullOrWhiteSpace(result.ReEncryptedProfileId)
                ? $"\nRe-encrypted with profile: {result.ReEncryptedProfileId}"
                : string.Empty;
            string catalogLine = result.CatalogUpdate != null
                ? $"\nAddressables catalog updated: {result.CatalogUpdate.OutputCatalogPath} (CRC 0x{result.CatalogUpdate.NewCrc32:X8}, {result.CatalogUpdate.NewBundleSize:N0} bytes)"
                : string.Empty;

            await ViewModel.DialogService.ShowMessageAsync(
                "Replace AnimationClip Copy",
                $"Verified AnimationClip {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"Clip: '{result.ClipName}' ({result.CurveCount} curve(s), {result.SampleRate:F1} fps, {result.DurationSeconds:F3}s)" +
                reEncryptLine +
                catalogLine);

            if (exportOptions.OpenAfterExport)
                OpenFolder(result.OutputDirectory);
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified AnimationClip edited copy", ex);
            StatusStripUpdate($"AnimationClip replacement failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Replace AnimationClip Copy Failed", ex.Message);
        }
    }

    internal async Task LoadExternalTypeTreeSchemaCommandHandlerAsync()
    {
        var files = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Select External TypeTree Schema (.tpk or .json)",
            allowMultiple: true,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("TypeTree Schemas (.tpk / .json)", "*.tpk", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (files.Count == 0)
            return;

        try
        {
            int totalLoaded = 0;
            foreach (var file in files)
            {
                if (string.IsNullOrWhiteSpace(file)) continue;
                var summary = await Task.Run(() => GuiFeatureBridgeService.LoadExternalTypeTreeSchema(assetsManager, file));
                totalLoaded += summary.LoadedEntryCount;
            }

            StatusStripUpdate($"Loaded {totalLoaded} external TypeTree schema entry(ies) (total in store: {assetsManager.TypeTreeStore.ExternalSchemaEntryCount}).");
            await ViewModel.DialogService.ShowMessageAsync(
                "External TypeTree Schemas",
                $"Loaded {totalLoaded} schema entry(ies) from {files.Count} file(s).\n" +
                $"Active external schema entries: {assetsManager.TypeTreeStore.ExternalSchemaEntryCount}.\n\n" +
                "Stripped serialized files already loaded have been refreshed automatically.");
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to load external TypeTree schema", ex);
            StatusStripUpdate($"External TypeTree schema load failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Load External TypeTree Schema Failed", ex.Message);
        }
    }

    internal async Task CreateModPatchPackageCommandHandlerAsync()
    {
        var originalDir = await PickExportFolderDialogAsync("Step 1/3: Select ORIGINAL (unmodified) game folder");
        if (string.IsNullOrWhiteSpace(originalDir)) return;

        var modifiedDir = await PickExportFolderDialogAsync("Step 2/3: Select MODIFIED folder containing edited files");
        if (string.IsNullOrWhiteSpace(modifiedDir)) return;

        var outputDir = await PickExportFolderDialogAsync("Step 3/3: Select output folder for the .asmod patch package");
        if (string.IsNullOrWhiteSpace(outputDir)) return;

        string modBaseName = Path.GetFileName(Path.TrimEndingDirectorySeparator(modifiedDir));
        if (string.IsNullOrWhiteSpace(modBaseName)) modBaseName = "mod_patch";
        string modId = AssetExportHelper.FixFileName(modBaseName).ToLowerInvariant().Replace(' ', '-');
        string packagePath = Path.Combine(outputDir, $"{modId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{ModPatchPackage.DefaultPackageExtension}");

        StatusStripUpdate("Building non-destructive mod patch package...");
        try
        {
            var metadata = new ModPatchMetadata(modId, modBaseName, "1.0.0");
            var manifest = await Task.Run(() => GuiFeatureBridgeService.CreateModPatchPackageFromDiff(
                originalDir, modifiedDir, metadata, packagePath, asZipArchive: true));

            StatusStripUpdate($"Created mod patch package ({manifest.Entries.Count} file(s)): {packagePath}");
            await ViewModel.DialogService.ShowMessageAsync(
                "Create Mod Patch Package",
                $"Mod patch package created successfully.\n\n" +
                $"Package: {packagePath}\n" +
                $"Mod ID: {manifest.Id} v{manifest.Version}\n" +
                $"Files included: {manifest.Entries.Count}");
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to create mod patch package", ex);
            StatusStripUpdate($"Mod patch packaging failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Create Mod Patch Package Failed", ex.Message);
        }
    }

    internal async Task ApplyModPatchPackageCommandHandlerAsync()
    {
        var pkgFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Step 1/3: Select Mod Patch Package (.asmod / .zip)",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("AssetStudio Mod Package", "*.asmod", "*.zip"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (pkgFiles.Count == 0 || string.IsNullOrWhiteSpace(pkgFiles[0])) return;

        var targetGameDir = await PickExportFolderDialogAsync("Step 2/3: Select target game folder to apply mod");
        if (string.IsNullOrWhiteSpace(targetGameDir)) return;

        var backupDir = await PickExportFolderDialogAsync("Step 3/3: Select backup folder for original files & restore manifest");
        if (string.IsNullOrWhiteSpace(backupDir)) return;

        StatusStripUpdate("Validating and applying mod patch package...");
        try
        {
            var result = await Task.Run(() => GuiFeatureBridgeService.ApplyModPatchPackage(
                pkgFiles[0], targetGameDir, backupDir, allowOriginalHashMismatch: false));

            StatusStripUpdate($"Applied mod '{result.Manifest.ModName}' ({result.Manifest.Entries.Count} file(s)).");
            await ViewModel.DialogService.ShowMessageAsync(
                "Apply Mod Patch Package",
                $"Mod '{result.Manifest.ModName}' (v{result.Manifest.ModVersion}) applied safely.\n\n" +
                $"Files applied: {result.Manifest.Entries.Count}\n" +
                $"Restore manifest: {result.RestoreManifestPath}\n" +
                $"Backup folder: {result.BackupDirectory}");
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to apply mod patch package", ex);
            StatusStripUpdate($"Mod apply failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Apply Mod Patch Package Failed", ex.Message);
        }
    }

    internal async Task RestoreModPatchPackageCommandHandlerAsync()
    {
        var manifestFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: "Step 1/2: Select restore-manifest.json from a mod backup",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Restore Manifest", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (manifestFiles.Count == 0 || string.IsNullOrWhiteSpace(manifestFiles[0])) return;

        var targetGameDir = await PickExportFolderDialogAsync("Step 2/2: Select target game folder to restore");
        if (string.IsNullOrWhiteSpace(targetGameDir)) return;

        StatusStripUpdate("Restoring original files from backup manifest...");
        try
        {
            var result = await Task.Run(() => GuiFeatureBridgeService.RestoreModPatchPackage(
                manifestFiles[0], targetGameDir, deleteBackupAfterRestore: false));

            StatusStripUpdate($"Restored {result.RestoredFileCount} file(s) and removed {result.RemovedAddedFileCount} added file(s).");
            await ViewModel.DialogService.ShowMessageAsync(
                "Restore Mod Backup",
                $"Game folder restored successfully.\n\n" +
                $"Original files restored: {result.RestoredFileCount}\n" +
                $"Mod-added files removed: {result.RemovedAddedFileCount}");
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to restore mod backup", ex);
            StatusStripUpdate($"Mod restore failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Restore Mod Backup Failed", ex.Message);
        }
    }
}
