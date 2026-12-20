#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int MaterialEditorThumbnailMaxDimension = 72;
    private const int MaterialEditorMaxHydratedPickerChoices = 40;
    private const int MaterialEditorLiveTextureMaxDimension = 1024;
    private const int MaterialEditorMaxLiveTextureCacheEntries = 16;

    private MaterialEditorViewModel? _dockedMaterialEditorVm;
    private AssetItem? _dockedMaterialEditorItem;
    private Material? _dockedMaterialEditorMaterial;
    private string? _dockedMaterialEditorSourcePath;
    private string? _dockedMaterialEditorSerializedEntryName;
    private string? _dockedMaterialEditorDisplayName;
    private CancellationTokenSource? _dockedMaterialEditorThumbCts;
    private CancellationTokenSource? _dockedMaterialTextureChoicesCts;
    private readonly Dictionary<string, MaterialLiveTexturePayload?> _dockedLiveTexturePayloadCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dockedLiveTextureDecodeInFlight = new(StringComparer.OrdinalIgnoreCase);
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

    private async Task<ModBatchQueuedItem> EnqueueBatchEditAndNotifyAsync(
        string sourcePath,
        string? serializedEntryName,
        string assetType,
        string assetName,
        long pathId,
        string summary,
        BatchEditOperation operation,
        bool replaceExistingSameTarget = false)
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
            catalogPath: catalogPath), replaceExistingSameTarget);

        int totalQueued = ModBatchQueueService.Default.Count;
        int distinctFiles = ModBatchQueueService.Default.GroupBySourceFile().Count;
        StatusStripUpdate(
            $"Queued {assetType} '{queued.AssetName}' for batch repack ({totalQueued} item(s) across {distinctFiles} file(s)). Open Modding Hub (Ctrl+Shift+M) to execute.");

        if (!IsVisible)
        {
            return queued;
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

        return queued;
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
        if (item == null && SelectedMeshMaterialSlot is { } meshSlot
            && (meshSlot.MaterialPathId != 0 || (!string.IsNullOrWhiteSpace(meshSlot.MaterialName) && !string.Equals(meshSlot.MaterialName, "No Material", StringComparison.Ordinal))))
        {
            StatusStripUpdate($"Resolving Material '{meshSlot.MaterialName}'...");
            item = await ResolveScene3DAssetItemAsync(
                meshSlot.MaterialSourceFileName,
                meshSlot.MaterialPathId,
                ClassIDType.Material,
                meshSlot.MaterialName);
            if (item == null && !string.IsNullOrWhiteSpace(meshSlot.MaterialName))
            {
                item = FindAssetItemByNameAndType(meshSlot.MaterialName, ClassIDType.Material, meshSlot.MaterialSourceFileName, null);
            }
        }

        if (item == null)
        {
            const string msg = "Select a Material in the Asset List (or a Mesh with an assigned Material) to edit its properties or textures.";
            StatusStripUpdate(msg);
            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Material Properties", msg);
            return;
        }

        await EditMaterialAssetItemAsync(item);
    }

    private static string FormatEditedContainerKindLabel(
        bool isUnityFsBundle,
        string? containerSignature,
        bool isLegacyBundle,
        UnityFsCompressionMode compressionMode)
    {
        if (!string.IsNullOrWhiteSpace(containerSignature))
        {
            return $"{containerSignature} bundle ({compressionMode})";
        }

        if (isUnityFsBundle)
        {
            return $"UnityFS bundle ({compressionMode})";
        }

        if (isLegacyBundle)
        {
            return $"legacy bundle ({compressionMode})";
        }

        return "standalone serialized file";
    }

    internal (AssetEditCapabilityAssessment Assessment, ContainerEditCapabilityMatrix? Matrix) EvaluateAssetEditCapability(
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind)
    {
        var registry = AssetEditCapabilityRegistry.Default;
        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourcePath);
        bool hasExternalSchema = assetsManager.TypeTreeStore.HasAnySchemas;

        if (item.SourceFile is { } sf)
        {
            sf.ObjectInfoDic.TryGetValue(item.PathID, out var objInfo);
            ContainerEditCapabilityMatrix matrix = registry.BuildContainerMatrix(sf, probe, hasExternalSchemaOrAssembly: hasExternalSchema);
            AssetEditCapabilityAssessment assessment;
            if (objInfo != null)
            {
                AssetEditCapabilityQuery query = AssetEditCapabilityQuery.FromSerializedFile(
                    sf,
                    objInfo,
                    commandKind,
                    probe.CompressionKind,
                    probe.StorageKind,
                    hasExternalSchema) with
                {
                    BundleSignature = probe.BundleSignature,
                    BundleFormatVersion = probe.BundleFormatVersion,
                    IsMultiLevelLegacyBundle = probe.IsMultiLevelLegacyBundle
                };
                if (probe.StorageKind == ContainerStorageKind.SplitArchive && probe.CanRepack && query.ContainerByteLength <= 0)
                {
                    query = query with { ContainerByteLength = 1 };
                }
                assessment = registry.Assess(query);
            }
            else
            {
                assessment = matrix.AssessOperation(
                    classId,
                    commandKind,
                    hasExternalTypeTree: hasExternalSchema,
                    registry: registry);
            }
            return (assessment, matrix);
        }

        IReadOnlyList<ContainerEditCapabilityMatrix> matrices = AssetEditUseCases.ProbeEditCapabilities(sourcePath, registry);
        string? sfName = item.Handle?.SerializedFileName;
        ContainerEditCapabilityMatrix? matchedMatrix = !string.IsNullOrWhiteSpace(sfName)
            ? matrices.FirstOrDefault(m =>
                string.Equals(m.SerializedFileName, sfName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(m.SerializedFileName), sfName, StringComparison.OrdinalIgnoreCase))
            : null;
        matchedMatrix ??= matrices.FirstOrDefault();

        if (matchedMatrix != null)
        {
            AssetEditCapabilityAssessment assessment = matchedMatrix.AssessOperation(
                classId,
                commandKind,
                hasExternalTypeTree: hasExternalSchema,
                registry: registry);
            return (assessment, matchedMatrix);
        }

        AssetEditCapabilityAssessment fallback = registry.Assess(
            classId,
            item.Handle?.UnityVersion ?? string.Empty,
            SerializedFileFormatVersion.Unsupported,
            hasTypeTrees: false,
            probe.CompressionKind,
            probe.StorageKind,
            commandKind);
        return (fallback, null);
    }

    internal async Task<bool> PrecheckAssetEditCapabilityAsync(
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind,
        string dialogTitle)
    {
        var (assessment, matrix) = await Task.Run(() => EvaluateAssetEditCapability(item, sourcePath, classId, commandKind));
        if (assessment.CanWrite)
        {
            return true;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Editing {classId} '{item.Name}' (PathID {item.PathID}) is not available for this container.");
        sb.AppendLine();
        sb.AppendLine($"Reason: {assessment.Reason}");

        if (matrix != null)
        {
            string containerLabel = !string.IsNullOrWhiteSpace(matrix.BundleSignature)
                ? $"{matrix.BundleSignature} v{matrix.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"} ({matrix.StorageKind})"
                : matrix.StorageKind.ToString();
            string endian = matrix.IsLittleEndian ? "LittleEndian" : "BigEndian";
            string outputs = matrix.SupportedOutputCompressions.Count > 0
                ? string.Join(", ", matrix.SupportedOutputCompressions)
                : "None (ReadOnly)";

            sb.AppendLine();
            sb.AppendLine($"Container: {containerLabel} | Compression: {matrix.SourceCompression} | Outputs: {outputs}");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"SerializedFile: Unity {matrix.UnityVersion} | Format {(uint)matrix.FormatVersion} | {matrix.TargetPlatform} | {endian} | TypeTrees={matrix.HasEmbeddedTypeTrees}"));

            string[] writableClasses = matrix.ClassCapabilities
                .Where(static c => c.CanWrite)
                .Select(static c => c.DisplayName)
                .ToArray();
            string[] blockedClasses = matrix.ClassCapabilities
                .Where(static c => c.IsBlocked)
                .Select(static c => c.DisplayName)
                .ToArray();

            sb.AppendLine($"Writable classes: {(writableClasses.Length > 0 ? string.Join(", ", writableClasses) : "none")}");
            sb.AppendLine($"Read-only classes: {(blockedClasses.Length > 0 ? string.Join(", ", blockedClasses) : "none")}");
        }

        StatusStripUpdate($"Edit unavailable ({classId}): {assessment.Reason}");
        await ViewModel.DialogService.ShowMessageAsync(dialogTitle, sb.ToString().TrimEnd());
        return false;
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

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.Material,
                AssetEditCommandKind.ModifyMaterialProperty,
                "Edit & Repack Material Properties"))
        {
            return;
        }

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
            if (IsVisible)
            {
                OpenDockedMaterialEditor(
                    item,
                    resolvedMaterial,
                    sourcePath,
                    serializedEntryName,
                    materialDisplayName);
                return;
            }

            var availableTextures = CollectAvailableTextureChoicesForMaterial(
                resolvedMaterial,
                resolvedMaterial.assetsFile ?? item.SourceFile,
                serializedEntryName);
            var editorVm = new MaterialEditorViewModel(resolvedMaterial, availableTextures, materialDisplayName);
            var dialog = new MaterialEditorDialog(editorVm);
            dialog.Show();
            return;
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
                spec = EditPatchFiles.ParseMaterialEditSpecFromJsonFile(patchFiles[0]);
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
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMaterialEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                spec,
                outputRoot,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: materialDisplayName));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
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

    private void OpenDockedMaterialEditor(
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);

        var sourceFile = resolvedMaterial.assetsFile ?? item.SourceFile;
        // Resolve ONLY the material's currently assigned texture slots synchronously (O(slots), < 1ms)
        // so the docked editor opens immediately without blocking the UI thread scanning thousands of project textures.
        var assignedTextures = CollectAssignedTextureChoicesFast(
            resolvedMaterial,
            sourceFile,
            serializedEntryName);

        var editorVm = new MaterialEditorViewModel(resolvedMaterial, assignedTextures, materialDisplayName)
        {
            IsDockedMode = true
        };

        _dockedMaterialEditorVm = editorVm;
        _dockedMaterialEditorItem = item;
        _dockedMaterialEditorMaterial = resolvedMaterial;
        _dockedMaterialEditorSourcePath = sourcePath;
        _dockedMaterialEditorSerializedEntryName = serializedEntryName;
        _dockedMaterialEditorDisplayName = materialDisplayName;
        AttachScene3DSessionToMaterialEditor(
            editorVm,
            item,
            resolvedMaterial,
            sourcePath,
            serializedEntryName,
            materialDisplayName);
        StartMaterialEditorHistory(editorVm);

        editorVm.LivePreviewChanged += OnDockedMaterialEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedMaterialEditorRequestClose;

        if (RightTabControl != null && RightTabControl.SelectedIndex != 0)
        {
            RightTabControl.SelectedIndex = 0;
        }

        bool keepActiveMesh3DPreview = !ViewModel.Scene3DPreview.IsSceneModeActive
            && GLPreviewControl != null
            && GLPreviewControl.IsVisible
            && (PreviewSession.ActiveKind is PreviewSurfaceKind.Mesh3D
                or PreviewSurfaceKind.Avatar
                or PreviewSurfaceKind.Animation3D
                or PreviewSurfaceKind.Prefab);

        if (!ViewModel.Scene3DPreview.IsSceneModeActive
            && !keepActiveMesh3DPreview
            && (PreviewSession.ActiveKind != PreviewSurfaceKind.Material
                || PreviewSession.ShaderPreview.IsActive
                || GLPreviewControl == null
                || !GLPreviewControl.IsMaterialPbrModeActive
                || !ReferenceEquals(PreviewSession.ActiveAsset, item)
                || ShaderPreviewService.UsesShaderPreview(resolvedMaterial.version)))
        {
            PreviewMaterial(item, resolvedMaterial, forceInteractivePbrForLiveEdit: false);
        }

        if (DockedMaterialEditorPanel != null)
        {
            DockedMaterialEditorPanel.DataContext = editorVm;
            DockedMaterialEditorPanel.IsVisible = true;
        }
        ShowDockedEditorHost();

        StatusStripUpdate($"Editing Material '{materialDisplayName}' (docked live preview).");
        StartMaterialEditorTextureChoiceHydrationAsync(editorVm, resolvedMaterial, sourceFile, serializedEntryName);
        if (_dockedMaterialSessionEdit != null)
        {
            if (_dockedMaterialSessionEdit.IsModified || editorVm.PendingChangeCount > 0)
            {
                bool previousSuppress = _suppressScene3DSessionCommit;
                _suppressScene3DSessionCommit = true;
                try
                {
                    NotifyDockedMaterialEditorLivePreviewChanged(editorVm);
                }
                finally
                {
                    _suppressScene3DSessionCommit = previousSuppress;
                }
            }
        }
        else if (editorVm.PendingChangeCount > 0)
        {
            NotifyDockedMaterialEditorLivePreviewChanged(editorVm);
        }
    }

    private void StartMaterialEditorTextureChoiceHydrationAsync(
        MaterialEditorViewModel editorVm,
        Material resolvedMaterial,
        SerializedFile? sourceFile,
        string? serializedEntryName)
    {
        if (_dockedMaterialTextureChoicesCts != null)
        {
            try { _dockedMaterialTextureChoicesCts.Cancel(); } catch { }
            _dockedMaterialTextureChoicesCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _dockedMaterialTextureChoicesCts = cts;
        var token = cts.Token;

        // Immediately hydrate thumbnails for assigned texture slots so previews appear right away.
        StartMaterialEditorThumbnailHydrationAsync(editorVm, sourceFile, serializedEntryName);

        // Populate full browsable project texture picker choices off the UI thread so large projects stay instant.
        _ = Task.Run(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            IReadOnlyList<MaterialTextureChoice> fullChoices;
            try
            {
                fullChoices = CollectAvailableTextureChoicesForMaterial(
                    resolvedMaterial,
                    sourceFile,
                    serializedEntryName,
                    maxChoices: 2000,
                    cancellationToken: token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }

            if (token.IsCancellationRequested || IsWindowClosingOrClosed)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested
                    || IsWindowClosingOrClosed
                    || !ReferenceEquals(_dockedMaterialEditorVm, editorVm))
                {
                    return;
                }

                editorVm.UpdateAvailableTextures(fullChoices);
                StartMaterialEditorThumbnailHydrationAsync(editorVm, sourceFile, serializedEntryName);
            }, DispatcherPriority.Background);
        }, token);
    }

    internal void CloseDockedMaterialEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        var sessionEdit = _dockedMaterialSessionEdit;
        _dockedMaterialSessionEdit = null;
        if (_dockedMaterialTextureChoicesCts != null)
        {
            try
            {
                _dockedMaterialTextureChoicesCts.Cancel();
            }
            catch
            {
            }
            _dockedMaterialTextureChoicesCts.Dispose();
            _dockedMaterialTextureChoicesCts = null;
        }
        if (_dockedMaterialEditorThumbCts != null)
        {
            try
            {
                _dockedMaterialEditorThumbCts.Cancel();
            }
            catch
            {
            }
            _dockedMaterialEditorThumbCts.Dispose();
            _dockedMaterialEditorThumbCts = null;
        }

        if (_dockedMaterialEditorVm != null)
        {
            _dockedMaterialEditorVm.LivePreviewChanged -= OnDockedMaterialEditorLivePreviewChanged;
            _dockedMaterialEditorVm.RequestClose -= OnDockedMaterialEditorRequestClose;
            StopDockedEditorHistory(_dockedMaterialEditorVm);
            _dockedMaterialEditorVm = null;
        }

        _dockedMaterialEditorItem = null;
        _dockedMaterialEditorMaterial = null;
        _dockedMaterialEditorSourcePath = null;
        _dockedMaterialEditorSerializedEntryName = null;
        _dockedMaterialEditorDisplayName = null;
        _dockedLiveTexturePayloadCache.Clear();
        _dockedLiveTextureDecodeInFlight.Clear();

        if (DockedMaterialEditorPanel != null)
        {
            DockedMaterialEditorPanel.DataContext = null;
            DockedMaterialEditorPanel.IsVisible = false;
        }
        if (updateHostVisibility)
        {
            UpdateDockedEditorHostVisibility();
        }

        if (sessionEdit != null)
        {
            if (!IsWindowClosingOrClosed)
            {
                SyncScene3DSessionMaterialRenderer(sessionEdit);
            }
            return;
        }

        if (restoreLivePreview)
        {
            ClearDockedMaterialEditorLivePreview();
        }
    }

    internal void ReapplyDockedMaterialEditorLivePreviewIfActive(AssetItem? assetItem = null)
    {
        var vm = _dockedMaterialEditorVm;
        if (vm == null || !vm.LivePreviewEnabled || IsWindowClosingOrClosed)
        {
            return;
        }

        if (assetItem != null && !ReferenceEquals(_dockedMaterialEditorItem, assetItem))
        {
            return;
        }

        NotifyDockedMaterialEditorLivePreviewChanged(vm);
    }

    private void OnDockedMaterialEditorLivePreviewChanged()
    {
        var vm = _dockedMaterialEditorVm;
        if (vm == null || IsWindowClosingOrClosed)
        {
            return;
        }

        NotifyDockedMaterialEditorLivePreviewChanged(vm);
        ObserveDockedEditorState(vm);
    }

    private static readonly string[] LivePreviewBaseColorSlotNames =
    {
        "_BaseMap", "_BaseColorMap", "_MainTex", "_UnlitColorMap", "_BaseColorMap0",
        "_AlbedoMap", "_Albedo", "_BaseColorTexture", "_Diffuse", "_DiffuseMap",
        "_DiffuseTex", "_MainTexture", "_BaseColorTex", "_AlbedoTex", "_Texture"
    };

    private static readonly string[] LivePreviewNormalSlotNames =
    {
        "_BumpMap", "_NormalMap", "_NormalTex", "_Normal", "_DetailNormalMap"
    };

    private static readonly string[] LivePreviewMaskSlotNames =
    {
        "_MaskMap", "_MetallicGlossMap", "_SpecGlossMap", "_MetallicMap", "_RoughnessMap", "_ORMMap", "_MRAOMap"
    };

    private static readonly string[] LivePreviewEmissionSlotNames =
    {
        "_EmissionMap", "_EmissiveColorMap", "_EmissiveMap", "_EmissiveTex"
    };

    private void NotifyDockedMaterialEditorLivePreviewChanged(MaterialEditorViewModel vm)
    {
        if (TryHandleScene3DSessionMaterialSuppressed())
        {
            return;
        }

        bool sceneSessionMode = _dockedMaterialSessionEdit != null && IsScene3DSessionEditingActive;
        if (!vm.LivePreviewEnabled && !sceneSessionMode)
        {
            ClearDockedMaterialEditorLivePreview();
            return;
        }

        if (GLPreviewControl == null || (!GLPreviewControl.IsUnifiedSceneRendererActive && !GLPreviewControl.IsVisible))
        {
            return;
        }

        var sourceMaterial = _dockedMaterialEditorMaterial;
        var sourceFile = sourceMaterial?.assetsFile ?? _dockedMaterialEditorItem?.SourceFile;
        var (colors, floats, texEnvs, keywords, renderQueue) = vm.BuildMergedLiveMaterialState(sourceFile);

        Dictionary<string, string>? tags = null;
        if (sourceMaterial?.stringTagMap is { Length: > 0 } rawTags)
        {
            tags = new Dictionary<string, string>(rawTags.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rawTags.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(rawTags[i].Key))
                {
                    tags[rawTags[i].Key] = rawTags[i].Value ?? string.Empty;
                }
            }
        }

        string materialSourceFileName = _dockedMaterialEditorSerializedEntryName
            ?? sourceFile?.fileName
            ?? string.Empty;
        long materialPathId = _dockedMaterialEditorItem?.PathID ?? vm.PathId;
        string materialName = _dockedMaterialEditorDisplayName ?? vm.MaterialName;

        // First resolve the surface slot names so we map the exact Base/Normal/Mask/Emission channels cleanly.
        var shaderMeta = vm.Snapshot.ShaderMetadata;
        var preliminarySurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            materialName,
            vm.ShaderName,
            new Dictionary<string, Color>(colors, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, float>(floats, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, UnityTexEnv>(texEnvs, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase),
            tags ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            renderQueue,
            shaderMetadata: shaderMeta);

        var (baseMode, baseTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.BaseColorSlot?.PropertyName,
            LivePreviewBaseColorSlotNames);
        var (normalMode, normalTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.NormalSlot?.PropertyName,
            LivePreviewNormalSlotNames);
        var (maskMode, maskTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.MetallicRoughnessOrMaskSlot?.PropertyName,
            LivePreviewMaskSlotNames);
        var (emissionMode, emissionTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.EmissionSlot?.PropertyName,
            LivePreviewEmissionSlotNames);

        var shaderTextureOverrides = new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in vm.Textures)
        {
            var (mode, payload) = ResolveLiveTextureOverrideForRow(vm, sourceFile, row);
            if (mode == LiveTextureOverrideMode.Replace || mode == LiveTextureOverrideMode.Clear)
            {
                shaderTextureOverrides[row.PropertyName] = mode == LiveTextureOverrideMode.Replace
                    ? payload
                    : null;
            }
        }

        var liveOverride = MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: materialSourceFileName,
            materialPathId: materialPathId,
            materialName: materialName,
            shaderName: vm.ShaderName,
            colors: colors,
            floats: floats,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: tags,
            renderQueue: renderQueue,
            baseMode: baseMode,
            baseTexture: baseTex,
            normalMode: normalMode,
            normalTexture: normalTex,
            maskMode: maskMode,
            maskTexture: maskTex,
            emissionMode: emissionMode,
            emissionTexture: emissionTex,
            shaderMetadata: shaderMeta,
            shaderTextureOverrides: shaderTextureOverrides);

        if (TryCommitScene3DSessionMaterial(vm, liveOverride))
        {
            return;
        }

        if (PreviewSession.ShaderPreview.IsActive
            && PreviewSession.ShaderPreview.ApplyLiveMaterialOverride(liveOverride))
        {
            return;
        }

        // Unified live preview: one single API works identically across Full-Scene 3D, Material Sphere, Single Mesh, and ModelGroup!
        GLPreviewControl.ApplyScene3DLiveMaterialOverride(liveOverride);
    }

    private (LiveTextureOverrideMode Mode, MaterialLiveTexturePayload? Payload) ResolveLiveChannelTextureOverride(
        MaterialEditorViewModel vm,
        SerializedFile? sourceFile,
        string? primarySlotName,
        string[] fallbackSlotNames)
    {
        MaterialTextureRowViewModel? row = FindTextureRowForLiveChannel(vm, primarySlotName, fallbackSlotNames);
        if (row == null)
        {
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        MaterialEditorTextureSnapshot? origSlot = null;
        foreach (var snap in vm.Snapshot.Textures)
        {
            if (string.Equals(snap.PropertyName, row.PropertyName, StringComparison.OrdinalIgnoreCase))
            {
                origSlot = snap;
                break;
            }
        }

        bool originallyHadTexture = origSlot != null && origSlot.PathId != 0;

        if (row.IsRemoved)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        // Priority 1: Local PNG/JPG replacement staged on this slot
        if (row.HasLocalReplacementImage && !string.IsNullOrWhiteSpace(row.PendingLocalImagePath))
        {
            string localPath = row.PendingLocalImagePath!;
            string cacheKey = "file:" + localPath;
            if (_dockedLiveTexturePayloadCache.TryGetValue(cacheKey, out var cachedPayload))
            {
                return cachedPayload != null
                    ? (LiveTextureOverrideMode.Replace, cachedPayload)
                    : (LiveTextureOverrideMode.KeepOriginal, null);
            }

            StartAsyncLiveLocalTextureDecode(vm, cacheKey, localPath);
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        // Priority 2: Cleared slot (was assigned, now PathID == 0)
        if (row.CurrentPathId == 0)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        // Priority 3: Swapped to a different project Texture2D PPtr
        bool pptrChanged = origSlot == null
            || row.CurrentFileId != origSlot.FileId
            || row.CurrentPathId != origSlot.PathId;
        if (!pptrChanged)
        {
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        string pptrKey = string.Create(CultureInfo.InvariantCulture, $"pptr:{row.CurrentFileId}:{row.CurrentPathId}");
        if (_dockedLiveTexturePayloadCache.TryGetValue(pptrKey, out var cachedTexPayload))
        {
            return cachedTexPayload != null
                ? (LiveTextureOverrideMode.Replace, cachedTexPayload)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        StartAsyncLiveProjectTextureDecode(
            vm,
            pptrKey,
            sourceFile,
            row.CurrentFileId,
            row.CurrentPathId,
            row.TargetSerializedFileName,
            row.TargetSourceDiskPath);
        return (LiveTextureOverrideMode.KeepOriginal, null);
    }

    private (LiveTextureOverrideMode Mode, MaterialLiveTexturePayload? Payload)
        ResolveLiveTextureOverrideForRow(
        MaterialEditorViewModel vm,
        SerializedFile? sourceFile,
        MaterialTextureRowViewModel row)
    {
        MaterialEditorTextureSnapshot? origSlot = null;
        foreach (var snap in vm.Snapshot.Textures)
        {
            if (string.Equals(snap.PropertyName, row.PropertyName, StringComparison.OrdinalIgnoreCase))
            {
                origSlot = snap;
                break;
            }
        }

        bool originallyHadTexture = origSlot != null && origSlot.PathId != 0;
        if (row.IsRemoved)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        if (row.HasLocalReplacementImage && !string.IsNullOrWhiteSpace(row.PendingLocalImagePath))
        {
            string localPath = row.PendingLocalImagePath!;
            string cacheKey = "file:" + localPath;
            if (_dockedLiveTexturePayloadCache.TryGetValue(cacheKey, out var cachedPayload))
            {
                return cachedPayload != null
                    ? (LiveTextureOverrideMode.Replace, cachedPayload)
                    : (LiveTextureOverrideMode.KeepOriginal, null);
            }

            StartAsyncLiveLocalTextureDecode(vm, cacheKey, localPath);
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        if (row.CurrentPathId == 0)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        bool pptrChanged = origSlot == null
            || row.CurrentFileId != origSlot.FileId
            || row.CurrentPathId != origSlot.PathId;
        if (!pptrChanged)
        {
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        string pptrKey = string.Create(CultureInfo.InvariantCulture, $"pptr:{row.CurrentFileId}:{row.CurrentPathId}");
        if (_dockedLiveTexturePayloadCache.TryGetValue(pptrKey, out var cachedTexPayload))
        {
            return cachedTexPayload != null
                ? (LiveTextureOverrideMode.Replace, cachedTexPayload)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        StartAsyncLiveProjectTextureDecode(
            vm,
            pptrKey,
            sourceFile,
            row.CurrentFileId,
            row.CurrentPathId,
            row.TargetSerializedFileName,
            row.TargetSourceDiskPath);
        return (LiveTextureOverrideMode.KeepOriginal, null);
    }

    private static MaterialTextureRowViewModel? FindTextureRowForLiveChannel(
        MaterialEditorViewModel vm,
        string? primarySlotName,
        string[] fallbackSlotNames)
    {
        if (!string.IsNullOrWhiteSpace(primarySlotName))
        {
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, primarySlotName, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }
        }

        for (int i = 0; i < fallbackSlotNames.Length; i++)
        {
            string candidate = fallbackSlotNames[i];
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    if (row.HasLocalReplacementImage || row.IsModified || row.CurrentPathId != 0)
                    {
                        return row;
                    }
                }
            }
        }

        for (int i = 0; i < fallbackSlotNames.Length; i++)
        {
            string candidate = fallbackSlotNames[i];
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }
        }

        return null;
    }

    private void StartAsyncLiveLocalTextureDecode(
        MaterialEditorViewModel vm,
        string cacheKey,
        string localImagePath)
    {
        if (!_dockedLiveTextureDecodeInFlight.Add(cacheKey))
        {
            return;
        }

        var token = _dockedMaterialEditorThumbCts?.Token ?? CancellationToken.None;
        _ = Task.Run(() =>
        {
            MaterialLiveTexturePayload? decoded = null;
            try
            {
                if (!token.IsCancellationRequested)
                {
                    decoded = MaterialLivePreviewService.TryDecodeImageFileToLivePayload(
                        localImagePath,
                        MaterialEditorLiveTextureMaxDimension);
                }
            }
            catch
            {
                decoded = null;
            }

            Dispatcher.UIThread.Post(() =>
            {
                _dockedLiveTextureDecodeInFlight.Remove(cacheKey);
                if (token.IsCancellationRequested || IsWindowClosingOrClosed || !ReferenceEquals(_dockedMaterialEditorVm, vm))
                {
                    return;
                }

                StoreLiveTextureCacheEntry(cacheKey, decoded);
                NotifyDockedMaterialEditorLivePreviewChanged(vm);
            });
        }, token);
    }

    private void StartAsyncLiveProjectTextureDecode(
        MaterialEditorViewModel vm,
        string cacheKey,
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        string? targetSfName,
        string? targetDiskPath)
    {
        if (!_dockedLiveTextureDecodeInFlight.Add(cacheKey))
        {
            return;
        }

        string? resolvedSfName = targetSfName;
        string? resolvedDiskPath = TryResolveExistingPath(targetDiskPath);
        if (fileId == 0)
        {
            resolvedSfName ??= sourceFile?.fileName ?? _dockedMaterialEditorSerializedEntryName;
            resolvedDiskPath ??= TryResolveExistingPath(_dockedMaterialEditorSourcePath);
        }
        else if (sourceFile?.m_Externals != null && fileId > 0 && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            foreach (var cand in EnumerateExternalCandidateFileNames(ext))
            {
                resolvedSfName ??= cand;
                resolvedDiskPath ??= ResolveSceneDependencyDiskPath(cand);
                if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedDiskPath) && !string.IsNullOrWhiteSpace(resolvedSfName))
        {
            resolvedDiskPath = ResolveSceneDependencyDiskPath(resolvedSfName);
        }

        var token = _dockedMaterialEditorThumbCts?.Token ?? CancellationToken.None;
        _ = Task.Run(() =>
        {
            MaterialLiveTexturePayload? decoded = null;
            try
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Texture2D? loadedTex = null;
                if (!string.IsNullOrWhiteSpace(resolvedSfName)
                    && assetsManager.TryFindSerializedFile(resolvedSfName, null, out var loadedSf)
                    && loadedSf != null
                    && loadedSf.TryGetObject(pathId, out var loadedObj)
                    && loadedObj is Texture2D foundTex)
                {
                    loadedTex = foundTex;
                }
                else if (fileId == 0 && sourceFile != null && sourceFile.TryGetObject(pathId, out var localObj) && localObj is Texture2D localTex)
                {
                    loadedTex = localTex;
                }

                if (loadedTex != null)
                {
                    using var img = LoadTexturePreviewThumbnail(loadedTex, MaterialEditorLiveTextureMaxDimension);
                    decoded = MaterialLivePreviewService.FromSkBitmap(img?.Image, MaterialEditorLiveTextureMaxDimension);
                }
                else if (!string.IsNullOrWhiteSpace(resolvedDiskPath) && File.Exists(resolvedDiskPath))
                {
                    using var scope = Scene3DEphemeralBundleReader.Open(
                        resolvedDiskPath,
                        projectRoot: assetsManager.ProjectRoot,
                        specifyUnityVersion: assetsManager.SpecifyUnityVersion,
                        externalTypeTreeStore: assetsManager.TypeTreeStore,
                        serializedFilesOnly: false,
                        lazyBlockDecompression: true);
                    if (scope != null)
                    {
                        Texture2D? ephemeralTex = !string.IsNullOrWhiteSpace(resolvedSfName)
                            ? scope.MaterializeObject<Texture2D>(resolvedSfName, pathId, cacheInSerializedFile: false)
                            : null;
                        if (ephemeralTex == null)
                        {
                            foreach (var sf in scope.SerializedFiles)
                            {
                                ephemeralTex = scope.MaterializeObject<Texture2D>(sf.fileName, pathId, cacheInSerializedFile: false);
                                if (ephemeralTex != null)
                                {
                                    break;
                                }
                            }
                        }

                        if (ephemeralTex != null)
                        {
                            using var img = LoadTexturePreviewThumbnail(ephemeralTex, MaterialEditorLiveTextureMaxDimension);
                            decoded = MaterialLivePreviewService.FromSkBitmap(img?.Image, MaterialEditorLiveTextureMaxDimension);
                        }
                    }
                }
            }
            catch
            {
                decoded = null;
            }

            Dispatcher.UIThread.Post(() =>
            {
                _dockedLiveTextureDecodeInFlight.Remove(cacheKey);
                if (token.IsCancellationRequested || IsWindowClosingOrClosed || !ReferenceEquals(_dockedMaterialEditorVm, vm))
                {
                    return;
                }

                StoreLiveTextureCacheEntry(cacheKey, decoded);
                NotifyDockedMaterialEditorLivePreviewChanged(vm);
            });
        }, token);
    }

    private void StoreLiveTextureCacheEntry(string cacheKey, MaterialLiveTexturePayload? payload)
    {
        if (_dockedLiveTexturePayloadCache.Count >= MaterialEditorMaxLiveTextureCacheEntries)
        {
            _dockedLiveTexturePayloadCache.Clear();
        }

        _dockedLiveTexturePayloadCache[cacheKey] = payload;
    }

    private void ClearDockedMaterialEditorLivePreview()
    {
        PreviewSession.ShaderPreview.ClearLiveMaterialOverride();
        GLPreviewControl?.ClearScene3DLiveMaterialOverrides();
    }

    private void OnDockedMaterialEditorRequestClose(bool confirmed)
    {
        var vm = _dockedMaterialEditorVm;
        var item = _dockedMaterialEditorItem;
        var material = _dockedMaterialEditorMaterial;
        var sourcePath = _dockedMaterialEditorSourcePath;
        var serializedEntryName = _dockedMaterialEditorSerializedEntryName;
        var materialDisplayName = _dockedMaterialEditorDisplayName;

        if (!confirmed
            || vm == null
            || item == null
            || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled)
        {
            CloseDockedMaterialEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedDockedMaterialEditorAsync(
            vm,
            item,
            material,
            sourcePath,
            serializedEntryName,
            materialDisplayName ?? vm.MaterialName);
    }

    private async Task HandleConfirmedDockedMaterialEditorAsync(
        MaterialEditorViewModel editorVm,
        AssetItem item,
        Material? resolvedMaterial,
        string materialSourcePath,
        string? materialSerializedEntryName,
        string materialDisplayName)
    {
        var spec = editorVm.ConfirmedSpec;
        var localTexEdits = editorVm.ConfirmedLocalTextureEdits;
        var sessionEdit = _dockedMaterialSessionEdit;
        if (spec == null && localTexEdits.Count == 0)
        {
            CloseDockedMaterialEditor(restoreLivePreview: true);
            return;
        }

        var resolvedTexTargets = new List<(MaterialPendingLocalTextureEdit Edit, string SourceDiskPath, string? SerializedEntryName)>(localTexEdits.Count);
        foreach (var texEdit in localTexEdits)
        {
            if (string.IsNullOrWhiteSpace(texEdit.LocalImageFilePath) || !File.Exists(texEdit.LocalImageFilePath))
            {
                await ViewModel.DialogService.ShowErrorAsync(
                    "Replace Material Texture Failed",
                    $"Replacement image file for slot '{texEdit.SlotPropertyName}' was not found:\n{texEdit.LocalImageFilePath}");
                return;
            }

            if (!TryResolveLocalTextureEditTarget(
                texEdit,
                resolvedMaterial?.assetsFile ?? item.SourceFile,
                materialSourcePath,
                materialSerializedEntryName,
                out string? targetDiskPath,
                out string? targetSerializedEntry)
                || string.IsNullOrWhiteSpace(targetDiskPath)
                || !File.Exists(targetDiskPath))
            {
                await ViewModel.DialogService.ShowErrorAsync(
                    "Replace Material Texture Failed",
                    $"Could not locate the physical source file on disk for Texture2D '{texEdit.TargetTextureName}' " +
                    $"(slot {texEdit.SlotPropertyName}, FileID {texEdit.TargetFileId}, PathID {texEdit.TargetPathId}).");
                return;
            }

            resolvedTexTargets.Add((texEdit, targetDiskPath, targetSerializedEntry));
        }

        string? projectRoot = ResolveCurrentProjectRootForHistory();

        if (editorVm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            try
            {
                var stagedItems = new List<ModBatchQueuedItem>(1 + resolvedTexTargets.Count);

                if (spec != null)
                {
                    stagedItems.Add(ModBatchQueuedItem.Create(
                        sourceFilePath: materialSourcePath,
                        serializedEntryName: materialSerializedEntryName,
                        assetType: "Material",
                        assetName: materialDisplayName,
                        pathId: item.PathID,
                        summary: DescribeMaterialSpecSummary(spec),
                        operation: new BatchMaterialEdit(materialSerializedEntryName, item.PathID, spec),
                        projectRoot: projectRoot,
                        catalogPath: TryFindMatchingAddressablesCatalog(materialSourcePath)));
                }

                if (resolvedTexTargets.Count > 0)
                {
                    StatusStripUpdate($"Preparing {resolvedTexTargets.Count} Texture2D replacement(s) for Batch Queue...");
                    var decodedSpecs = await Task.Run(() =>
                        resolvedTexTargets.Select(t => (
                            Target: t,
                            Spec: Texture2DImageLoader.LoadFromImageFile(
                                t.Edit.LocalImageFilePath,
                                generateMipmaps: true,
                                writeToStreamedResS: null))).ToArray());

                    foreach (var (target, texSpec) in decodedSpecs)
                    {
                        string texSummary = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(target.Edit.LocalImageFilePath)}) [{target.Edit.SlotPropertyName}]");
                        stagedItems.Add(ModBatchQueuedItem.Create(
                            sourceFilePath: target.SourceDiskPath,
                            serializedEntryName: target.SerializedEntryName,
                            assetType: "Texture2D",
                            assetName: target.Edit.TargetTextureName,
                            pathId: target.Edit.TargetPathId,
                            summary: texSummary,
                            operation: new BatchTexture2DEdit(target.SerializedEntryName, target.Edit.TargetPathId, texSpec),
                            projectRoot: projectRoot,
                            catalogPath: TryFindMatchingAddressablesCatalog(target.SourceDiskPath)));
                    }
                }

                var queuedIds = new List<string>(stagedItems.Count);
                foreach (var queued in stagedItems)
                {
                    queuedIds.Add(ModBatchQueueService.Default.Enqueue(queued, replaceExistingSameTarget: sessionEdit != null).Id);
                }

                CloseDockedMaterialEditor(restoreLivePreview: true);
                MarkScene3DSessionEntryQueued(sessionEdit, queuedIds);

                int totalQueued = ModBatchQueueService.Default.Count;
                int distinctFiles = ModBatchQueueService.Default.GroupBySourceFile().Count;
                StatusStripUpdate(
                    $"Queued {stagedItems.Count} edit(s) from Material '{materialDisplayName}' ({totalQueued} total across {distinctFiles} file(s)).");

                if (IsVisible)
                {
                    bool openHub = await MessageBox.ShowConfirmationAsync(
                        this,
                        $"Staged {stagedItems.Count} edit(s) for Material '{materialDisplayName}' in the Batch Queue.\n\n" +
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
            }
            catch (Exception ex)
            {
                Logger.Error("Error staging Material & Texture2D edits in batch queue", ex);
                StatusStripUpdate($"Batch staging failed: {ex.Message}");
                await ViewModel.DialogService.ShowErrorAsync("Add to Batch Queue Failed", ex.Message);
            }

            return;
        }

        // SaveImmediate
        var outputRoot = await PickExportFolderDialogAsync(
            "Select destination folder for verified edited copy (original game files are never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        SaveExportFolder(outputRoot);
        StatusStripUpdate($"Saving verified edited copy for Material '{materialDisplayName}'...");

        try
        {
            if (spec != null && resolvedTexTargets.Count == 0)
            {
                string? catalogPath = TryFindMatchingAddressablesCatalog(materialSourcePath);
                var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedMaterialEditedCopy(
                    materialSourcePath,
                    materialSerializedEntryName,
                    item.PathID,
                    spec,
                    outputRoot,
                    compression: null,
                    catalogPath: catalogPath,
                    cancellationToken: CancellationToken.None,
                    historyStore: ModHistoryStore.Default,
                    projectRoot: projectRoot,
                    assetName: materialDisplayName));

                CloseDockedMaterialEditor(restoreLivePreview: true);
                ForgetScene3DSessionMaterial(sessionEdit);

                string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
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
                return;
            }

            // Combined Material + local Texture2D image edit(s): execute via an isolated ModBatchQueueService
            // so edits targeting the same bundle/file repack cleanly together in a single pass!
            var batchResult = await Task.Run(() =>
            {
                var localQueue = new ModBatchQueueService();

                if (spec != null)
                {
                    localQueue.Enqueue(ModBatchQueuedItem.Create(
                        sourceFilePath: materialSourcePath,
                        serializedEntryName: materialSerializedEntryName,
                        assetType: "Material",
                        assetName: materialDisplayName,
                        pathId: item.PathID,
                        summary: DescribeMaterialSpecSummary(spec),
                        operation: new BatchMaterialEdit(materialSerializedEntryName, item.PathID, spec),
                        projectRoot: projectRoot,
                        catalogPath: TryFindMatchingAddressablesCatalog(materialSourcePath)));
                }

                foreach (var target in resolvedTexTargets)
                {
                    var texSpec = Texture2DImageLoader.LoadFromImageFile(
                        target.Edit.LocalImageFilePath,
                        generateMipmaps: true,
                        writeToStreamedResS: null);
                    string texSummary = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(target.Edit.LocalImageFilePath)})");
                    localQueue.Enqueue(ModBatchQueuedItem.Create(
                        sourceFilePath: target.SourceDiskPath,
                        serializedEntryName: target.SerializedEntryName,
                        assetType: "Texture2D",
                        assetName: target.Edit.TargetTextureName,
                        pathId: target.Edit.TargetPathId,
                        summary: texSummary,
                        operation: new BatchTexture2DEdit(target.SerializedEntryName, target.Edit.TargetPathId, texSpec),
                        projectRoot: projectRoot,
                        catalogPath: TryFindMatchingAddressablesCatalog(target.SourceDiskPath)));
                }

                return localQueue.ExecuteQueue(
                    outputRootDirectory: outputRoot,
                    compression: null,
                    clearQueueOnSuccess: true,
                    historyStore: ModHistoryStore.Default,
                    cancellationToken: CancellationToken.None);
            });

            CloseDockedMaterialEditor(restoreLivePreview: true);
            ForgetScene3DSessionMaterial(sessionEdit);

            StatusStripUpdate(
                $"Created {batchResult.TotalFilesRepacked} verified edited file(s) ({batchResult.TotalOperationsApplied} operation(s)) in {batchResult.OutputRootDirectory}");

            var sb = new StringBuilder();
            sb.AppendLine(
                $"Created {batchResult.TotalFilesRepacked} verified edited file(s) ({batchResult.TotalOperationsApplied} edit(s)) — original game files were not modified.");
            sb.AppendLine();
            foreach (var fileRes in batchResult.Files)
            {
                sb.AppendLine($"• Edited: {fileRes.EditedFilePath}");
                sb.AppendLine($"  Backup: {fileRes.BackupFilePath}");
                if (fileRes.SidecarPaths.Count > 0)
                {
                    sb.AppendLine($"  Sidecars: {string.Join(", ", fileRes.SidecarPaths)}");
                }
                if (!string.IsNullOrWhiteSpace(fileRes.ReEncryptedProfileId))
                {
                    sb.AppendLine($"  Re-encrypted profile: {fileRes.ReEncryptedProfileId}");
                }
                if (fileRes.CatalogUpdate != null)
                {
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  Catalog updated: {fileRes.CatalogUpdate.OutputCatalogPath} (CRC 0x{fileRes.CatalogUpdate.NewCrc32:X8}, {fileRes.CatalogUpdate.NewBundleSize:N0} bytes)"));
                }
            }

            await ViewModel.DialogService.ShowMessageAsync("Edit & Repack Material & Textures", sb.ToString().TrimEnd());

            if (exportOptions.OpenAfterExport)
            {
                string folderToOpen = batchResult.Files.Count == 1
                    ? batchResult.Files[0].OutputDirectory
                    : batchResult.OutputRootDirectory;
                OpenFolder(folderToOpen);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error creating verified Material/Texture2D edited copy", ex);
            StatusStripUpdate($"Material edit failed: {ex.Message}");
            await ViewModel.DialogService.ShowErrorAsync("Edit & Repack Material Properties Failed", ex.Message);
        }
    }

    private bool TryResolveLocalTextureEditTarget(
        MaterialPendingLocalTextureEdit texEdit,
        SerializedFile? materialSourceFile,
        string materialSourcePath,
        string? materialSerializedEntryName,
        out string? diskPath,
        out string? serializedEntryName)
    {
        diskPath = TryResolveExistingPath(texEdit.TargetSourceDiskPath);
        serializedEntryName = texEdit.TargetSerializedFileName;

        if (texEdit.TargetFileId == 0)
        {
            serializedEntryName ??= materialSourceFile?.fileName ?? materialSerializedEntryName;
            diskPath ??= TryResolveExistingPath(materialSourcePath);
            return !string.IsNullOrWhiteSpace(diskPath);
        }

        if (materialSourceFile?.m_Externals != null
            && texEdit.TargetFileId > 0
            && texEdit.TargetFileId - 1 < materialSourceFile.m_Externals.Count)
        {
            var ext = materialSourceFile.m_Externals[texEdit.TargetFileId - 1];
            foreach (var candidateName in EnumerateExternalCandidateFileNames(ext))
            {
                serializedEntryName ??= candidateName;
                if (assetsManager.TryFindIndexedAssetByFileNameAndPathId(
                    candidateName,
                    texEdit.TargetPathId,
                    out _,
                    out _,
                    out var uniqueId,
                    out var origin))
                {
                    if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                    {
                        serializedEntryName = origin.SerializedFileName;
                    }
                    diskPath ??= TryResolveExistingPath(origin.OriginalPath);
                    if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(uniqueId))
                    {
                        var handle = assetsManager.ProjectIndex.GetHandle(uniqueId);
                        if (handle != null)
                        {
                            diskPath = ResolveLazyHandleSourcePath(handle);
                        }
                    }
                }

                diskPath ??= ResolveSceneDependencyDiskPath(candidateName);
                if (!string.IsNullOrWhiteSpace(diskPath))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(serializedEntryName))
        {
            diskPath = ResolveSceneDependencyDiskPath(serializedEntryName);
        }

        return !string.IsNullOrWhiteSpace(diskPath);
    }

    private static IEnumerable<string> EnumerateExternalCandidateFileNames(FileIdentifier? ext)
    {
        if (ext == null)
        {
            yield break;
        }

        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string? NormalizeCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string trimmed = raw.Trim().Replace('\\', '/');
            int lastSlash = trimmed.LastIndexOf('/');
            string leaf = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
            return string.IsNullOrWhiteSpace(leaf) ? null : leaf;
        }

        string? rawFileName = string.IsNullOrWhiteSpace(ext.fileName) ? null : ext.fileName.Trim();
        if (!string.IsNullOrWhiteSpace(rawFileName) && yielded.Add(rawFileName))
        {
            yield return rawFileName;
        }

        string? normFileName = NormalizeCandidate(ext.fileName);
        if (!string.IsNullOrWhiteSpace(normFileName) && yielded.Add(normFileName))
        {
            yield return normFileName;
        }

        string? normPathLeaf = NormalizeCandidate(ext.pathName);
        if (!string.IsNullOrWhiteSpace(normPathLeaf) && yielded.Add(normPathLeaf))
        {
            yield return normPathLeaf;
        }
    }

    private IReadOnlyList<MaterialTextureChoice> CollectAssignedTextureChoicesFast(
        Material? material,
        SerializedFile? sourceFile,
        string? serializedEntryName)
    {
        var choices = new List<MaterialTextureChoice>(8);
        var seen = new HashSet<(int FileId, long PathId)>();
        var texEnvs = material?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null || texEnvs.Length == 0)
        {
            return choices;
        }

        var localCandidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(sourceFile?.fileName))
        {
            localCandidates.Add(sourceFile.fileName);
        }
        if (!string.IsNullOrWhiteSpace(serializedEntryName)
            && !string.Equals(serializedEntryName, sourceFile?.fileName, StringComparison.OrdinalIgnoreCase))
        {
            localCandidates.Add(serializedEntryName);
        }

        for (int i = 0; i < texEnvs.Length; i++)
        {
            var pptr = texEnvs[i].Value?.m_Texture;
            if (pptr == null || pptr.m_PathID == 0)
            {
                continue;
            }

            int fId = pptr.m_FileID;
            long pId = pptr.m_PathID;
            if (!seen.Add((fId, pId)))
            {
                continue;
            }

            string? resolvedName = null;
            string? resolvedDiskPath = null;
            string? resolvedSfName = null;
            string? resolvedDims = null;

            try
            {
                if (pptr.TryGet(out var loadedTexObj) && loadedTexObj is Texture2D loadedTex)
                {
                    resolvedName = loadedTex.m_Name;
                    resolvedSfName = loadedTex.assetsFile?.fileName;
                    resolvedDiskPath = TryResolveExistingPath(loadedTex.assetsFile?.originalPath);
                    if (loadedTex.m_Width > 0 && loadedTex.m_Height > 0)
                    {
                        resolvedDims = string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}");
                    }
                }
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(resolvedName) || string.IsNullOrWhiteSpace(resolvedDiskPath))
            {
                IEnumerable<string> lookupNames = fId == 0
                    ? localCandidates
                    : (sourceFile?.m_Externals != null && fId > 0 && fId - 1 < sourceFile.m_Externals.Count
                        ? EnumerateExternalCandidateFileNames(sourceFile.m_Externals[fId - 1])
                        : Array.Empty<string>());

                foreach (var cand in lookupNames)
                {
                    resolvedSfName ??= cand;
                    if (assetsManager.TryFindIndexedAssetByFileNameAndPathId(
                        cand,
                        pId,
                        out _,
                        out _,
                        out var uniqueId,
                        out var origin))
                    {
                        var handle = !string.IsNullOrWhiteSpace(uniqueId)
                            ? assetsManager.ProjectIndex.GetHandle(uniqueId)
                            : null;
                        if (handle != null && !string.IsNullOrWhiteSpace(handle.Name))
                        {
                            resolvedName ??= handle.Name;
                        }
                        if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                        {
                            resolvedSfName = origin.SerializedFileName;
                        }
                        resolvedDiskPath ??= TryResolveExistingPath(origin.OriginalPath)
                            ?? (handle != null ? ResolveLazyHandleSourcePath(handle) : null);
                    }

                    resolvedDiskPath ??= ResolveSceneDependencyDiskPath(cand);
                    if (!string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(resolvedDiskPath))
                    {
                        break;
                    }
                }
            }

            string displayName = !string.IsNullOrWhiteSpace(resolvedName)
                ? resolvedName.Trim()
                : string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pId}");
            string? sourceLabel = !string.IsNullOrWhiteSpace(resolvedDiskPath)
                ? Path.GetFileName(resolvedDiskPath)
                : (!string.IsNullOrWhiteSpace(resolvedSfName) ? resolvedSfName.Trim() : null);

            choices.Add(new MaterialTextureChoice(
                DisplayName: displayName,
                FileId: fId,
                PathId: pId,
                SourceFileLabel: sourceLabel,
                SourceDiskPath: resolvedDiskPath,
                SerializedFileName: resolvedSfName,
                DimensionsText: resolvedDims));
        }

        return choices;
    }

    private IReadOnlyList<MaterialTextureChoice> CollectAvailableTextureChoicesForMaterial(
        Material? material,
        SerializedFile? sourceFile,
        string? serializedEntryName,
        int maxChoices = 2000,
        CancellationToken cancellationToken = default)
    {
        var choices = new List<MaterialTextureChoice>();
        var choiceIndexByKey = new Dictionary<(int FileId, long PathId), int>();

        static string? BuildSourceLabel(string? diskPath, string? fallbackName)
        {
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                string fileOnly = Path.GetFileName(diskPath);
                if (!string.IsNullOrWhiteSpace(fileOnly))
                {
                    return fileOnly;
                }
            }

            return !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : null;
        }

        void AddOrMergeTextureChoice(
            string? rawName,
            int fileId,
            long pathId,
            string? sourceFileLabel,
            string? sourceDiskPath,
            string? sfName,
            string? dimensionsText = null)
        {
            if (pathId == 0)
            {
                return;
            }

            var key = (fileId, pathId);
            string displayName = !string.IsNullOrWhiteSpace(rawName)
                ? rawName.Trim()
                : string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pathId}");

            if (choiceIndexByKey.TryGetValue(key, out int existingIdx))
            {
                var existing = choices[existingIdx];
                bool upgradeName = existing.DisplayName.StartsWith("Texture2D #", StringComparison.Ordinal)
                    && !displayName.StartsWith("Texture2D #", StringComparison.Ordinal);
                choices[existingIdx] = existing with
                {
                    DisplayName = upgradeName ? displayName : existing.DisplayName,
                    SourceFileLabel = !string.IsNullOrWhiteSpace(existing.SourceFileLabel) ? existing.SourceFileLabel : sourceFileLabel,
                    SourceDiskPath = !string.IsNullOrWhiteSpace(existing.SourceDiskPath) ? existing.SourceDiskPath : sourceDiskPath,
                    SerializedFileName = !string.IsNullOrWhiteSpace(existing.SerializedFileName) ? existing.SerializedFileName : sfName,
                    DimensionsText = !string.IsNullOrWhiteSpace(existing.DimensionsText) ? existing.DimensionsText : dimensionsText
                };
                return;
            }

            choiceIndexByKey[key] = choices.Count;
            choices.Add(new MaterialTextureChoice(
                DisplayName: displayName,
                FileId: fileId,
                PathId: pathId,
                SourceFileLabel: sourceFileLabel,
                SourceDiskPath: sourceDiskPath,
                SerializedFileName: sfName,
                DimensionsText: dimensionsText));
        }

        void CollectFromFileAndCandidates(SerializedFile? file, IEnumerable<string> candidateNames, int fileId)
        {
            string? resolvedDiskPath = TryResolveExistingPath(file?.originalPath);
            string? primarySfName = file?.fileName;
            var distinctNames = new List<string>(4);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(file?.fileName) && seenNames.Add(file.fileName))
            {
                distinctNames.Add(file.fileName);
            }
            foreach (var name in candidateNames)
            {
                if (!string.IsNullOrWhiteSpace(name) && seenNames.Add(name))
                {
                    distinctNames.Add(name);
                    primarySfName ??= name;
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedDiskPath))
            {
                for (int i = 0; i < distinctNames.Count; i++)
                {
                    resolvedDiskPath = ResolveSceneDependencyDiskPath(distinctNames[i]);
                    if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                    {
                        break;
                    }
                }
            }

            string? defaultSourceLabel = BuildSourceLabel(resolvedDiskPath, primarySfName);

            var fileObjects = file?.SnapshotObjects();
            if (fileObjects is { Length: > 0 })
            {
                for (int i = 0; i < fileObjects.Length; i++)
                {
                    if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                    {
                        return;
                    }
                    if (fileObjects[i] is Texture2D tex)
                    {
                        string? dims = tex.m_Width > 0 && tex.m_Height > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"{tex.m_Width}×{tex.m_Height}")
                            : null;
                        AddOrMergeTextureChoice(
                            tex.m_Name,
                            fileId,
                            tex.m_PathID,
                            defaultSourceLabel,
                            resolvedDiskPath,
                            primarySfName,
                            dims);
                    }
                }
            }

            for (int i = 0; i < distinctNames.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                {
                    return;
                }
                string indexName = distinctNames[i];
                foreach (var handle in assetsManager.ProjectIndex.GetHandlesForFile(indexName))
                {
                    if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                    {
                        return;
                    }
                    if (handle.Type != ClassIDType.Texture2D)
                    {
                        continue;
                    }

                    string? handleDiskPath = ResolveLazyHandleSourcePath(handle) ?? resolvedDiskPath;
                    string? handleSfName = !string.IsNullOrWhiteSpace(handle.SerializedFileName)
                        ? handle.SerializedFileName
                        : primarySfName ?? indexName;
                    string? handleLabel = BuildSourceLabel(handleDiskPath, handleSfName) ?? defaultSourceLabel;

                    AddOrMergeTextureChoice(
                        handle.Name,
                        fileId,
                        handle.PathID,
                        handleLabel,
                        handleDiskPath,
                        handleSfName);
                }
            }
        }

        // 1. Local SerializedFile (FileID = 0)
        var localCandidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(sourceFile?.fileName))
        {
            localCandidates.Add(sourceFile.fileName);
        }
        if (!string.IsNullOrWhiteSpace(serializedEntryName))
        {
            localCandidates.Add(serializedEntryName);
        }
        CollectFromFileAndCandidates(sourceFile, localCandidates, fileId: 0);

        // 2. External SerializedFiles (m_Externals, FileID = i + 1) — works in BOTH Eager AND Lazy Loading modes!
        if (sourceFile?.m_Externals != null && choices.Count < maxChoices)
        {
            for (int i = 0; i < sourceFile.m_Externals.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                {
                    break;
                }
                var ext = sourceFile.m_Externals[i];
                if (ext == null)
                {
                    continue;
                }

                assetsManager.TryFindSerializedFile(ext.fileName, ext.pathName, out var extFile);
                CollectFromFileAndCandidates(extFile, EnumerateExternalCandidateFileNames(ext), fileId: i + 1);
            }
        }

        // 3. Guarantee every currently assigned texture slot resolves its real name/bundle/disk path!
        var assignedKeys = new HashSet<(int FileId, long PathId)>();
        var texEnvs = material?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var pptr = texEnvs[i].Value?.m_Texture;
                if (pptr == null || pptr.m_PathID == 0)
                {
                    continue;
                }

                int fId = pptr.m_FileID;
                long pId = pptr.m_PathID;
                assignedKeys.Add((fId, pId));

                if (choiceIndexByKey.ContainsKey((fId, pId)))
                {
                    continue;
                }

                string? resolvedName = null;
                string? resolvedDiskPath = null;
                string? resolvedSfName = null;
                string? resolvedDims = null;

                // 3a. Direct TryGet if already loaded in memory
                try
                {
                    if (pptr.TryGet(out var loadedTexObj) && loadedTexObj is Texture2D loadedTex)
                    {
                        resolvedName = loadedTex.m_Name;
                        resolvedSfName = loadedTex.assetsFile?.fileName;
                        resolvedDiskPath = TryResolveExistingPath(loadedTex.assetsFile?.originalPath);
                        if (loadedTex.m_Width > 0 && loadedTex.m_Height > 0)
                        {
                            resolvedDims = string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}");
                        }
                    }
                }
                catch
                {
                }

                // 3b. Resolve via m_Externals + TryFindIndexedAssetByFileNameAndPathId
                if (string.IsNullOrWhiteSpace(resolvedName) || string.IsNullOrWhiteSpace(resolvedDiskPath))
                {
                    IEnumerable<string> lookupNames = fId == 0
                        ? localCandidates
                        : (sourceFile?.m_Externals != null && fId > 0 && fId - 1 < sourceFile.m_Externals.Count
                            ? EnumerateExternalCandidateFileNames(sourceFile.m_Externals[fId - 1])
                            : Array.Empty<string>());

                    foreach (var cand in lookupNames)
                    {
                        resolvedSfName ??= cand;
                        if (assetsManager.TryFindIndexedAssetByFileNameAndPathId(
                            cand,
                            pId,
                            out _,
                            out _,
                            out var uniqueId,
                            out var origin))
                        {
                            var handle = !string.IsNullOrWhiteSpace(uniqueId)
                                ? assetsManager.ProjectIndex.GetHandle(uniqueId)
                                : null;
                            if (handle != null && !string.IsNullOrWhiteSpace(handle.Name))
                            {
                                resolvedName ??= handle.Name;
                            }
                            if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                            {
                                resolvedSfName = origin.SerializedFileName;
                            }
                            resolvedDiskPath ??= TryResolveExistingPath(origin.OriginalPath)
                                ?? (handle != null ? ResolveLazyHandleSourcePath(handle) : null);
                        }

                        resolvedDiskPath ??= ResolveSceneDependencyDiskPath(cand);
                        if (!string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(resolvedDiskPath))
                        {
                            break;
                        }
                    }
                }

                // 3c. Last-resort PathID match in ProjectIndex (handles renamed external bundles / Addressables)
                if (string.IsNullOrWhiteSpace(resolvedName) && !cancellationToken.IsCancellationRequested)
                {
                    var arena = assetsManager.ProjectIndex.Arena;
                    int arenaCount = arena.Count;
                    for (int idx = 0; idx < arenaCount; idx++)
                    {
                        if ((idx & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                        if (arena.GetPathId(idx) == pId && arena.GetType(idx) == ClassIDType.Texture2D)
                        {
                            var handle = assetsManager.ProjectIndex.MaterializeHandle(idx);
                            if (!string.IsNullOrWhiteSpace(handle.Name))
                            {
                                resolvedName = handle.Name;
                            }
                            resolvedSfName ??= handle.SerializedFileName;
                            resolvedDiskPath ??= ResolveLazyHandleSourcePath(handle)
                                ?? (!string.IsNullOrWhiteSpace(handle.SerializedFileName)
                                    ? ResolveSceneDependencyDiskPath(handle.SerializedFileName)
                                    : null);
                            break;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(resolvedName)
                    || !string.IsNullOrWhiteSpace(resolvedDiskPath)
                    || !string.IsNullOrWhiteSpace(resolvedSfName))
                {
                    AddOrMergeTextureChoice(
                        resolvedName,
                        fId,
                        pId,
                        BuildSourceLabel(resolvedDiskPath, resolvedSfName),
                        resolvedDiskPath,
                        resolvedSfName,
                        resolvedDims);
                }
            }
        }

        choices.Sort((a, b) =>
        {
            bool aAssigned = assignedKeys.Contains((a.FileId, a.PathId));
            bool bAssigned = assignedKeys.Contains((b.FileId, b.PathId));
            if (aAssigned != bAssigned) return aAssigned ? -1 : 1;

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

    private void StartMaterialEditorThumbnailHydrationAsync(
        MaterialEditorViewModel editorVm,
        SerializedFile? sourceFile,
        string? serializedEntryName)
    {
        if (_dockedMaterialEditorThumbCts != null)
        {
            try
            {
                _dockedMaterialEditorThumbCts.Cancel();
            }
            catch
            {
            }
            _dockedMaterialEditorThumbCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _dockedMaterialEditorThumbCts = cts;
        var token = cts.Token;

        // Build prioritized work list: assigned slots FIRST, then top picker choices (bounded).
        var targets = new List<(int FileId, long PathId, string? SerializedFileName, string? DiskPath, string? SourceLabel)>();
        var seen = new HashSet<(int FileId, long PathId)>();

        var choiceLookup = new Dictionary<(int FileId, long PathId), MaterialTextureChoice>();
        foreach (var c in editorVm.AvailableTextures)
        {
            choiceLookup.TryAdd((c.FileId, c.PathId), c);
        }

        foreach (var row in editorVm.Textures)
        {
            if (row.CurrentPathId == 0 || !seen.Add((row.CurrentFileId, row.CurrentPathId)))
            {
                continue;
            }

            choiceLookup.TryGetValue((row.CurrentFileId, row.CurrentPathId), out var choice);
            targets.Add((
                row.CurrentFileId,
                row.CurrentPathId,
                choice?.SerializedFileName ?? (row.CurrentFileId == 0 ? (sourceFile?.fileName ?? serializedEntryName) : null),
                choice?.SourceDiskPath,
                choice?.SourceFileLabel));
        }

        int pickerAdded = 0;
        foreach (var choice in editorVm.AvailableTextures)
        {
            if (pickerAdded >= MaterialEditorMaxHydratedPickerChoices)
            {
                break;
            }
            if (choice.PathId == 0 || choice.HasThumbnail || !seen.Add((choice.FileId, choice.PathId)))
            {
                continue;
            }

            targets.Add((choice.FileId, choice.PathId, choice.SerializedFileName, choice.SourceDiskPath, choice.SourceFileLabel));
            pickerAdded++;
        }

        if (targets.Count == 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            var coldByDiskPath = new Dictionary<string, List<(int FileId, long PathId, string? SfName, string? SourceLabel)>>(
                StringComparer.OrdinalIgnoreCase);

            void PublishHydrated(int fileId, long pathId, byte[]? pngBytes, string? dimsText, string? sourceLabel, string? realName)
            {
                if (token.IsCancellationRequested || IsWindowClosingOrClosed)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested
                        || IsWindowClosingOrClosed
                        || !ReferenceEquals(_dockedMaterialEditorVm, editorVm))
                    {
                        return;
                    }

                    editorVm.ApplyHydratedTextureMetadata(fileId, pathId, pngBytes, dimsText, sourceLabel, realName);
                }, DispatcherPriority.Background);
            }

            // Pass 1: warm SQLite preview thumbnail cache + already-in-memory Texture2D objects (0 extra bundle I/O!)
            for (int i = 0; i < targets.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                var t = targets[i];
                string? sfName = t.SerializedFileName;
                string? diskPath = t.DiskPath;
                string? uniqueId = null;

                if (!string.IsNullOrWhiteSpace(sfName)
                    && assetsManager.TryFindIndexedAssetByFileNameAndPathId(sfName, t.PathId, out _, out _, out var foundUid, out var origin))
                {
                    uniqueId = foundUid;
                    if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                    {
                        sfName = origin.SerializedFileName;
                    }
                    diskPath ??= TryResolveExistingPath(origin.OriginalPath);
                }

                if (string.IsNullOrWhiteSpace(uniqueId) && !string.IsNullOrWhiteSpace(sfName))
                {
                    uniqueId = string.Create(CultureInfo.InvariantCulture, $"{sfName}#{t.PathId}");
                }

                // 1a. Try cached SQLite thumbnail
                if (!string.IsNullOrWhiteSpace(uniqueId))
                {
                    try
                    {
                        using var cached = TryLoadCachedTexturePreviewThumbnailByAssetId(uniqueId, MaxCachedPreviewTextureDimension)
                            ?? TryLoadCachedTexturePreviewThumbnailByAssetId(uniqueId, 96);
                        if (cached?.Image != null)
                        {
                            byte[]? png = MaterialEditorPanel.EncodeDownscaledPng(cached.Image, MaterialEditorThumbnailMaxDimension);
                            string? dims = cached.SourceWidth > 0 && cached.SourceHeight > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"{cached.SourceWidth}×{cached.SourceHeight}")
                                : null;
                            if (png is { Length: > 0 })
                            {
                                PublishHydrated(t.FileId, t.PathId, png, dims, t.SourceLabel, realName: null);
                                continue;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                // 1b. Try already-loaded SerializedFile in memory
                Texture2D? loadedTex = null;
                if (!string.IsNullOrWhiteSpace(sfName)
                    && assetsManager.TryFindSerializedFile(sfName, null, out var loadedSf)
                    && loadedSf != null
                    && loadedSf.TryGetObject(t.PathId, out var obj)
                    && obj is Texture2D foundTex)
                {
                    loadedTex = foundTex;
                }
                else if (t.FileId == 0 && sourceFile != null && sourceFile.TryGetObject(t.PathId, out var localObj) && localObj is Texture2D localTex)
                {
                    loadedTex = localTex;
                }

                if (loadedTex != null)
                {
                    try
                    {
                        using var previewImg = LoadTexturePreviewThumbnail(loadedTex, 96);
                        byte[]? png = previewImg?.Image != null
                            ? MaterialEditorPanel.EncodeDownscaledPng(previewImg.Image, MaterialEditorThumbnailMaxDimension)
                            : null;
                        string? dims = loadedTex.m_Width > 0 && loadedTex.m_Height > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}")
                            : null;
                        if (png is { Length: > 0 } || !string.IsNullOrWhiteSpace(dims))
                        {
                            PublishHydrated(t.FileId, t.PathId, png, dims, t.SourceLabel, loadedTex.m_Name);
                            continue;
                        }
                    }
                    catch
                    {
                    }
                }

                // 1c. Group cold misses by physical bundle/file disk path for ephemeral 1-by-1 decoding
                if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(sfName))
                {
                    diskPath = ResolveSceneDependencyDiskPath(sfName);
                }

                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    if (!coldByDiskPath.TryGetValue(diskPath, out var list))
                    {
                        list = new List<(int, long, string?, string?)>(4);
                        coldByDiskPath[diskPath] = list;
                    }
                    list.Add((t.FileId, t.PathId, sfName, t.SourceLabel ?? Path.GetFileName(diskPath)));
                }
            }

            // Pass 2: Ephemeral single-bundle decode — NEVER retains Texture2D or SerializedFile in main AssetsManager!
            foreach (var group in coldByDiskPath)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    using var scope = Scene3DEphemeralBundleReader.Open(
                        group.Key,
                        projectRoot: assetsManager.ProjectRoot,
                        specifyUnityVersion: assetsManager.SpecifyUnityVersion,
                        externalTypeTreeStore: assetsManager.TypeTreeStore,
                        serializedFilesOnly: false,
                        lazyBlockDecompression: true);
                    if (scope == null)
                    {
                        continue;
                    }

                    foreach (var item in group.Value)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        try
                        {
                            Texture2D? tex = !string.IsNullOrWhiteSpace(item.SfName)
                                ? scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false)
                                : null;

                            if (tex == null)
                            {
                                foreach (var sf in scope.SerializedFiles)
                                {
                                    tex = scope.MaterializeObject<Texture2D>(sf.fileName, item.PathId, cacheInSerializedFile: false);
                                    if (tex != null)
                                    {
                                        break;
                                    }
                                }
                            }

                            if (tex != null)
                            {
                                using var previewImg = LoadTexturePreviewThumbnail(tex, 96);
                                byte[]? png = previewImg?.Image != null
                                    ? MaterialEditorPanel.EncodeDownscaledPng(previewImg.Image, MaterialEditorThumbnailMaxDimension)
                                    : null;
                                string? dims = tex.m_Width > 0 && tex.m_Height > 0
                                    ? string.Create(CultureInfo.InvariantCulture, $"{tex.m_Width}×{tex.m_Height}")
                                    : null;
                                PublishHydrated(item.FileId, item.PathId, png, dims, item.SourceLabel, tex.m_Name);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }, token);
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

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.AudioClip,
                AssetEditCommandKind.ReplaceAudioClip,
                "Replace AudioClip Copy"))
        {
            return;
        }

        var audioFiles = await ViewModel.DialogService.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement audio (WAV / FSB5 / OGG / MP3 / FSB4) for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Audio Files (WAV / FSB5 / OGG / MP3 / FSB4)", "*.wav", "*.fsb", "*.fsb5", "*.fsb4", "*.ogg", "*.mp3"),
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
                var spec = await Task.Run(() => AssetEditUseCases.LoadAudioReplacementSpecForTarget(
                    sourcePath,
                    serializedEntryName,
                    item.PathID,
                    audioFiles[0],
                    writeToStreamedResource: null));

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
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedAudioClipEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                audioFiles[0],
                outputRoot,
                writeToStreamedResource: null,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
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

        if (!await PrecheckAssetEditCapabilityAsync(
                item,
                sourcePath,
                ClassIDType.AnimationClip,
                AssetEditCommandKind.ModifyAnimationClip,
                "Replace AnimationClip Copy"))
        {
            return;
        }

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
            var result = await Task.Run(() => AssetEditUseCases.CreateVerifiedAnimationClipEditedCopy(
                sourcePath,
                serializedEntryName,
                item.PathID,
                animFiles[0],
                outputRoot,
                compression: null,
                catalogPath: catalogPath,
                cancellationToken: CancellationToken.None,
                historyStore: ModHistoryStore.Default,
                projectRoot: projectRoot,
                assetName: item.Name));

            string kind = FormatEditedContainerKindLabel(result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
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
                var summary = await Task.Run(() => TypeTreeSchemaUseCases.LoadExternalTypeTreeSchema(assetsManager, file));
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
            var manifest = await Task.Run(() => ModPackageUseCases.CreateModPatchPackageFromDiff(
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
            var result = await Task.Run(() => ModPackageUseCases.ApplyModPatchPackage(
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
            var result = await Task.Run(() => ModPackageUseCases.RestoreModPatchPackage(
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
