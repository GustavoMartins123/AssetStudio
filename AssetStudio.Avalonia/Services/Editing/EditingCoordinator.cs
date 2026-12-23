#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Editing;

public sealed record SelectedMeshMaterialHint(
    string? MaterialSourceFileName,
    long MaterialPathId,
    string? MaterialName);

public sealed record StructuredEditWorkbenchTarget(
    string? ContainerPath,
    long? TargetPathId,
    string? SerializedFileName);

public sealed record AssetEditPrecheckResult(
    bool CanWrite,
    string? StatusMessage,
    string? DialogMessage);

public sealed record AssetEditExecutionReport(
    string StatusMessage,
    string DialogTitle,
    string DialogMessage,
    string OutputDirectoryToOpen);

public sealed record Scene3DTextureOverridePayloadResult(
    int[] TextureIndices,
    MaterialLiveTexturePayload Payload);

public sealed record PreparedScene3DTransformEdit(
    ResolvedScene3DTransformTarget Target,
    string SourcePath,
    string? SerializedEntryName);

public delegate bool TryMaterializeTypedObjectDelegate<T>(SerializedFile sf, long pathId, out T? resolved)
    where T : AssetStudio.Object;

public interface IEditingWorkflowHost : IModdingWorkflowHost
{
    bool OpenAfterExport { get; }
    Scene3DPreviewViewModel Scene3DPreview { get; }
    EditHistoryViewModel EditHistory { get; }
    Scene3DSessionEditStore Scene3DSessionEdits { get; }
    DockedEditorSessionCoordinator DockedSessions { get; }
    ModdingCoordinator Modding { get; }

    void SaveExportFolder(string path);
    void OpenFolder(string path);
    AssetItem? ResolveSingleSelectedAsset(ClassIDType expectedType);
    SelectedMeshMaterialHint? GetSelectedMeshMaterialSlotHint();
    string? ResolveEditableSourceFilePath(AssetItem item);
    string? ResolveSceneDependencyDiskPath(string serializedFileName);
    string? TryResolveExistingPath(string? path);
    string? ResolveLazyHandleSourcePath(AssetHandle handle);
    AssetHandle? TryFindIndexedHandle(string serializedFileName, long pathId);
    AssetItem? ResolveScene3DAssetItem(string? sourceFileName, long pathId, ClassIDType expectedType, string? fallbackName);
    Task<AssetItem?> ResolveScene3DAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? fallbackName);
    AssetItem? FindAssetItemByNameAndType(string name, ClassIDType type, string? preferredSourceFile, string? excludeUniqueId);
    AssetStudio.Object? ResolveAssetForPreview(AssetItem item);
    MaterialTextureResolutionContext CreateMaterialTextureResolutionContext();
    Scene3DMaterialSessionEdit? ActiveMaterialSessionEdit { get; }
    Scene3DTransformSessionEdit? ActiveTransformSessionEdit { get; }

    void OpenDockedMaterialEditor(AssetItem item, Material resolvedMaterial, string sourcePath, string? serializedEntryName, string materialDisplayName);
    void ShowMaterialEditorDialog(Material resolvedMaterial, IReadOnlyList<MaterialTextureChoice> availableTextures, string materialDisplayName);
    void CloseDockedMonoBehaviourEditor();
    void CloseDockedTexture2DEditor(bool restoreLivePreview);
    void CloseDockedMeshEditor(bool restoreLivePreview);
    void CloseDockedMaterialEditor(bool restoreLivePreview);
    void CloseDockedTransformEditor(bool restoreLivePreview);
    void ForgetScene3DSessionAsset(Scene3DAssetSessionEdit? edit);
    void ForgetScene3DSessionMaterial(Scene3DMaterialSessionEdit? edit);
    void ForgetScene3DSessionTransform(Scene3DTransformSessionEdit? edit);
    void MarkScene3DSessionEntryQueued(Scene3DSessionEditEntry? entry, IEnumerable<string> batchItemIds);
    Task EditMeshCopyForItemAsync(AssetItem item);
    Task EditTexture2DCopyForItemAsync(AssetItem item);
    Task EditMonoBehaviourCopyForItemAsync(AssetItem item);
    void RefreshActiveEditHistory();
    void UpdateSelectedItemEditBadge();
    void OnScene3DSessionAssetStateApplied(Scene3DAssetSessionEdit edit, bool fromHistory);
}

public sealed class EditingCoordinator
{
    private const int Scene3DTexturePreviewCacheLimit = 16;

    private readonly record struct TexturePreviewCacheEntry(string Path, MaterialLiveTexturePayload? Payload);

    private readonly ModBatchQueueService? _defaultBatchQueue;
    private readonly object _texturePreviewCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<TexturePreviewCacheEntry>> _scene3DTexturePreviewCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<TexturePreviewCacheEntry> _scene3DTexturePreviewLru = new();

    private IEditingWorkflowHost? _hookedHost;
    private Action<string>? _editHistoryAppliedHandler;
    private Action<Scene3DMaterialSessionEdit, bool>? _materialStateAppliedHandler;
    private PropertyChangedEventHandler? _scene3DPreviewPropertyChangedHandler;
    private Action<Scene3DRenderItem>? _editMeshRequestedHandler;
    private Action<Scene3DRenderItem>? _editTextureRequestedHandler;
    private Action<Scene3DRenderItem>? _editScriptRequestedHandler;
    private Action<Scene3DScriptChoice>? _scriptChoiceSelectedHandler;
    private Action<Scene3DAssetSessionEdit, bool>? _assetStateAppliedHandler;

    public Action<string>? InvalidateAssetThumbnail { get; set; }
    public Action<string>? InvalidateSourceFileThumbnails { get; set; }

    public EditingCoordinator()
        : this(batchQueue: null)
    {
    }

    public EditingCoordinator(ModBatchQueueService? batchQueue)
    {
        _defaultBatchQueue = batchQueue;
    }

    private ModBatchQueueService ResolveBatchQueue(
        IEditingWorkflowHost? host = null,
        ModBatchQueueService? explicitQueue = null) =>
        explicitQueue ?? host?.SessionBatchQueue ?? _defaultBatchQueue ?? ModBatchQueueService.Default;

    public void InitializeEditHistoryHooks(IEditingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        DetachEditHistoryHooks();

        _hookedHost = host;
        _editHistoryAppliedHandler = message =>
        {
            host.UpdateStatus(message);
            InvalidateActiveEditorThumbnails(host);
        };
        _scene3DPreviewPropertyChangedHandler = (_, e) =>
        {
            if (e.PropertyName == nameof(Scene3DPreviewViewModel.IsSceneModeActive))
            {
                host.RefreshActiveEditHistory();
            }
            else if (e.PropertyName == nameof(Scene3DPreviewViewModel.SelectedItem))
            {
                host.UpdateSelectedItemEditBadge();
            }
        };
        _editMeshRequestedHandler = item => _ = EditScene3DMeshWorkflowAsync(host, item);
        _editTextureRequestedHandler = item => _ = EditScene3DTextureWorkflowAsync(host, item);
        _editScriptRequestedHandler = item => _ = EditScene3DScriptWorkflowAsync(host, item);
        _scriptChoiceSelectedHandler = choice => _ = EditScene3DScriptChoiceWorkflowAsync(host, choice);
        _materialStateAppliedHandler = (edit, _) => NotifyThumbnailInvalidated(edit.Item);
        _assetStateAppliedHandler = (edit, fromHistory) =>
        {
            if (edit.Kind == Scene3DAssetEditKind.Texture2D)
            {
                NotifyThumbnailInvalidated(edit.Item);
            }

            host.OnScene3DSessionAssetStateApplied(edit, fromHistory);
        };

        host.EditHistory.Applied += _editHistoryAppliedHandler;
        host.Scene3DPreview.PropertyChanged += _scene3DPreviewPropertyChangedHandler;
        host.Scene3DPreview.EditMeshRequested += _editMeshRequestedHandler;
        host.Scene3DPreview.EditTextureRequested += _editTextureRequestedHandler;
        host.Scene3DPreview.EditScriptRequested += _editScriptRequestedHandler;
        host.Scene3DPreview.ScriptChoiceSelected += _scriptChoiceSelectedHandler;
        host.Scene3DSessionEdits.MaterialStateApplied += _materialStateAppliedHandler;
        host.Scene3DSessionEdits.AssetStateApplied += _assetStateAppliedHandler;
        host.RefreshActiveEditHistory();
    }

    public void DetachEditHistoryHooks()
    {
        var host = _hookedHost;
        if (host == null)
        {
            return;
        }

        if (_editHistoryAppliedHandler != null)
        {
            host.EditHistory.Applied -= _editHistoryAppliedHandler;
        }

        if (_scene3DPreviewPropertyChangedHandler != null)
        {
            host.Scene3DPreview.PropertyChanged -= _scene3DPreviewPropertyChangedHandler;
        }

        if (_editMeshRequestedHandler != null)
        {
            host.Scene3DPreview.EditMeshRequested -= _editMeshRequestedHandler;
        }

        if (_editTextureRequestedHandler != null)
        {
            host.Scene3DPreview.EditTextureRequested -= _editTextureRequestedHandler;
        }

        if (_editScriptRequestedHandler != null)
        {
            host.Scene3DPreview.EditScriptRequested -= _editScriptRequestedHandler;
        }

        if (_scriptChoiceSelectedHandler != null)
        {
            host.Scene3DPreview.ScriptChoiceSelected -= _scriptChoiceSelectedHandler;
        }

        if (_materialStateAppliedHandler != null)
        {
            host.Scene3DSessionEdits.MaterialStateApplied -= _materialStateAppliedHandler;
        }

        if (_assetStateAppliedHandler != null)
        {
            host.Scene3DSessionEdits.AssetStateApplied -= _assetStateAppliedHandler;
        }

        _hookedHost = null;
        _editHistoryAppliedHandler = null;
        _materialStateAppliedHandler = null;
        _scene3DPreviewPropertyChangedHandler = null;
        _editMeshRequestedHandler = null;
        _editTextureRequestedHandler = null;
        _editScriptRequestedHandler = null;
        _scriptChoiceSelectedHandler = null;
        _assetStateAppliedHandler = null;
    }

    private void InvalidateActiveEditorThumbnails(IEditingWorkflowHost host)
    {
        NotifyThumbnailInvalidated(host.DockedSessions.ActiveTexture2DEditorItem);
        NotifyThumbnailInvalidated(host.DockedSessions.ActiveMaterialEditorItem);
        NotifyThumbnailInvalidated(host.ActiveMaterialSessionEdit?.Item);
    }

    private void NotifyThumbnailInvalidated(AssetItem? item)
    {
        if (item == null || InvalidateAssetThumbnail == null)
        {
            return;
        }

        if (item.Type is not (ClassIDType.Texture2D or ClassIDType.Material or ClassIDType.Sprite))
        {
            return;
        }

        NotifyThumbnailInvalidatedByUniqueId(BuildAssetUniqueId(item));
    }

    private void NotifyThumbnailInvalidatedByUniqueId(string? assetUniqueId)
    {
        var callback = InvalidateAssetThumbnail;
        if (callback == null || string.IsNullOrWhiteSpace(assetUniqueId))
        {
            return;
        }

        try
        {
            callback(assetUniqueId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Thumbnail invalidation callback failed for '{assetUniqueId}': {ex.Message}");
        }
    }

    private void NotifySourceFileThumbnailsInvalidated(string? sourceFileKey)
    {
        var callback = InvalidateSourceFileThumbnails;
        if (callback == null || string.IsNullOrWhiteSpace(sourceFileKey))
        {
            return;
        }

        try
        {
            callback(sourceFileKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Logger.Warning($"Source-file thumbnail invalidation callback failed for '{sourceFileKey}': {ex.Message}");
        }
    }

    private static string BuildAssetUniqueId(AssetItem item)
    {
        if (item.Handle != null && !string.IsNullOrWhiteSpace(item.Handle.UniqueID))
        {
            return item.Handle.UniqueID;
        }

        if (!string.IsNullOrWhiteSpace(item.UniqueID))
        {
            return item.UniqueID;
        }

        if (item.SourceFile != null)
        {
            return AssetHandle.BuildUniqueID(item.SourceFile, item.PathID);
        }

        return $"{item.Type}:{item.PathID}:{item.Name}";
    }

    public StructuredEditWorkbenchTarget ResolveStructuredEditWorkbenchTarget(
        IReadOnlyList<AssetItem> selectedAssets,
        AssetItem? fallbackSelected,
        Func<AssetItem, string?> resolveEditableSourcePath,
        Func<string, string?> resolveSceneDependencyDiskPath)
    {
        ArgumentNullException.ThrowIfNull(selectedAssets);
        ArgumentNullException.ThrowIfNull(resolveEditableSourcePath);
        ArgumentNullException.ThrowIfNull(resolveSceneDependencyDiskPath);

        string? containerPath = null;
        long? targetPathId = null;
        string? serializedFileName = null;

        AssetItem? selected = selectedAssets.Count > 0
            ? selectedAssets[0]
            : fallbackSelected;

        if (selected != null)
        {
            targetPathId = selected.PathID;
            serializedFileName = selected.SourceFile?.fileName ?? selected.Handle?.SerializedFileName;

            string? candidate = resolveEditableSourcePath(selected);
            if ((string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                && !string.IsNullOrWhiteSpace(serializedFileName))
            {
                string? diskPath = resolveSceneDependencyDiskPath(serializedFileName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    candidate = diskPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                containerPath = candidate;
            }
        }

        return new StructuredEditWorkbenchTarget(containerPath, targetPathId, serializedFileName);
    }

    public StructuredEditWorkbenchViewModel CreateStructuredEditWorkbenchViewModel(StructuredEditWorkbenchTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: target.ContainerPath,
            initialTargetPathId: target.TargetPathId,
            initialSerializedFileName: target.SerializedFileName);

        if (!string.IsNullOrWhiteSpace(target.ContainerPath))
        {
            AsyncTaskObserver.Observe(vm.ProbeContainerAsync(), "EditingCoordinator.ProbeStructuredEditWorkbench");
        }
        else
        {
            vm.RefreshJournals();
        }

        return vm;
    }

    public (string? SourcePath, string? SerializedEntryName) ResolveEditableSourcePathWithSceneFallback(
        AssetItem item,
        Func<AssetItem, string?> resolveEditableSourcePath,
        Func<string, string?> resolveSceneDependencyDiskPath)
    {
        ArgumentNullException.ThrowIfNull(item);
        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        string? sourcePath = resolveEditableSourcePath(item);
        if ((string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            && !string.IsNullOrWhiteSpace(serializedEntryName))
        {
            string? diskPath = resolveSceneDependencyDiskPath(serializedEntryName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                sourcePath = diskPath;
            }
        }

        return (sourcePath, serializedEntryName);
    }

    private static async Task<(string? SourcePath, string? SerializedEntryName)> ResolveEditableSourcePathWithSceneFallbackAsync(
        AssetItem item,
        Func<AssetItem, string?> resolveEditableSourcePath,
        Func<string, string?> resolveSceneDependencyDiskPath)
    {
        ArgumentNullException.ThrowIfNull(item);
        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        string? sourcePath = resolveEditableSourcePath(item);
        bool sourceExists = !string.IsNullOrWhiteSpace(sourcePath) && await Task.Run(() => File.Exists(sourcePath));
        if (!sourceExists && !string.IsNullOrWhiteSpace(serializedEntryName))
        {
            string? diskPath = resolveSceneDependencyDiskPath(serializedEntryName);
            if (!string.IsNullOrWhiteSpace(diskPath) && await Task.Run(() => File.Exists(diskPath)))
            {
                sourcePath = diskPath;
                sourceExists = true;
            }
        }

        return (sourceExists ? sourcePath : null, serializedEntryName);
    }

    public (AssetEditCapabilityAssessment Assessment, ContainerEditCapabilityMatrix? Matrix) EvaluateAssetEditCapability(
        AssetsManager assetsManager,
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind)
    {
        ArgumentNullException.ThrowIfNull(assetsManager);
        ArgumentNullException.ThrowIfNull(item);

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

    public async Task<AssetEditPrecheckResult> PrecheckAssetEditCapabilityAsync(
        AssetsManager assetsManager,
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind)
    {
        var (assessment, matrix) = await Task.Run(() => EvaluateAssetEditCapability(assetsManager, item, sourcePath, classId, commandKind));
        if (assessment.CanWrite)
        {
            return new AssetEditPrecheckResult(CanWrite: true, StatusMessage: null, DialogMessage: null);
        }

        string statusMessage = $"Edit unavailable ({classId}): {assessment.Reason}";
        string dialogMessage = FormatEditUnavailableMessage(item, classId, assessment, matrix);
        return new AssetEditPrecheckResult(CanWrite: false, StatusMessage: statusMessage, DialogMessage: dialogMessage);
    }

    public async Task<bool> PrecheckAssetEditCapabilityAndNotifyAsync(
        IEditingWorkflowHost host,
        AssetItem item,
        string sourcePath,
        ClassIDType classId,
        AssetEditCommandKind? commandKind,
        string dialogTitle)
    {
        var result = await PrecheckAssetEditCapabilityAsync(host.AssetsManager, item, sourcePath, classId, commandKind);
        if (result.CanWrite)
        {
            return true;
        }

        host.UpdateStatus(result.StatusMessage!);
        await host.Dialogs.ShowMessageAsync(dialogTitle, result.DialogMessage!);
        return false;
    }

    public static string FormatEditUnavailableMessage(
        AssetItem item,
        ClassIDType classId,
        AssetEditCapabilityAssessment assessment,
        ContainerEditCapabilityMatrix? matrix)
    {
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

        return sb.ToString().TrimEnd();
    }

    public async Task EditSelectedMaterialCopyWorkflowAsync(IEditingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var item = host.ResolveSingleSelectedAsset(ClassIDType.Material);
        if (item == null && host.GetSelectedMeshMaterialSlotHint() is { } meshSlot
            && (meshSlot.MaterialPathId != 0
                || (!string.IsNullOrWhiteSpace(meshSlot.MaterialName)
                    && !string.Equals(meshSlot.MaterialName, "No Material", StringComparison.Ordinal))))
        {
            host.UpdateStatus($"Resolving Material '{meshSlot.MaterialName}'...");
            item = await host.ResolveScene3DAssetItemAsync(
                meshSlot.MaterialSourceFileName ?? string.Empty,
                meshSlot.MaterialPathId,
                ClassIDType.Material,
                meshSlot.MaterialName);
            if (item == null && !string.IsNullOrWhiteSpace(meshSlot.MaterialName))
            {
                item = host.FindAssetItemByNameAndType(meshSlot.MaterialName, ClassIDType.Material, meshSlot.MaterialSourceFileName, null);
            }
        }

        if (item == null)
        {
            const string msg = "Select a Material in the Asset List (or a Mesh with an assigned Material) to edit its properties or textures.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowMessageAsync("Edit & Repack Material Properties", msg);
            return;
        }

        await EditMaterialAssetItemWorkflowAsync(host, item);
    }

    public async Task EditMaterialAssetItemWorkflowAsync(IEditingWorkflowHost host, AssetItem item)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(item);
        if (host.IsShuttingDown)
        {
            return;
        }

        var (sourcePath, serializedEntryName) = await ResolveEditableSourcePathWithSceneFallbackAsync(
            item,
            host.ResolveEditableSourceFilePath,
            host.ResolveSceneDependencyDiskPath);
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            const string msg = "Could not locate the source file on disk for the selected Material.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowErrorAsync("Edit & Repack Material Properties", msg);
            return;
        }

        if (!await PrecheckAssetEditCapabilityAndNotifyAsync(
                host,
                item,
                sourcePath,
                ClassIDType.Material,
                AssetEditCommandKind.ModifyMaterialProperty,
                "Edit & Repack Material Properties"))
        {
            return;
        }

        Material? resolvedMaterial = item.Asset as Material
            ?? await Task.Run(() => host.ResolveAssetForPreview(item)) as Material;

        string materialDisplayName = !string.IsNullOrWhiteSpace(item.Name)
            ? item.Name
            : (!string.IsNullOrWhiteSpace(resolvedMaterial?.m_Name)
                ? resolvedMaterial!.m_Name
                : string.Create(CultureInfo.InvariantCulture, $"Material #{item.PathID}"));

        if (resolvedMaterial != null)
        {
            if (host.IsUiVisible)
            {
                host.OpenDockedMaterialEditor(item, resolvedMaterial, sourcePath, serializedEntryName, materialDisplayName);
                return;
            }

            var availableTextures = host.DockedSessions.CollectAvailableTextureChoicesForMaterial(
                resolvedMaterial,
                resolvedMaterial.assetsFile ?? item.SourceFile,
                serializedEntryName,
                host.CreateMaterialTextureResolutionContext());
            host.ShowMaterialEditorDialog(resolvedMaterial, availableTextures, materialDisplayName);
            return;
        }

        var patchFiles = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select Material patch JSON for '{materialDisplayName}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Material Patch JSON", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (patchFiles.Count == 0 || string.IsNullOrWhiteSpace(patchFiles[0]))
        {
            return;
        }

        MaterialEditSpec spec;
        try
        {
            spec = EditPatchFiles.ParseMaterialEditSpecFromJsonFile(patchFiles[0]);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error parsing Material patch JSON", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Material patch parse failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit & Repack Material Properties Failed", compact);
            return;
        }

        var choice = await host.Modding.AskSaveNowOrQueueAsync(
            host,
            "Edit & Repack Material Properties",
            $"Material '{materialDisplayName}' (PathID {item.PathID})",
            $"{DockedEditorSessionCoordinator.DescribeMaterialSpecSummary(spec)} from '{Path.GetFileName(patchFiles[0])}'");
        if (choice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (choice == ModEditDispatchChoice.AddToBatchQueue)
        {
            await host.Modding.EnqueueBatchEditAndNotifyAsync(
                host,
                sourcePath,
                serializedEntryName,
                assetType: "Material",
                assetName: materialDisplayName,
                pathId: item.PathID,
                summary: DockedEditorSessionCoordinator.DescribeMaterialSpecSummary(spec),
                operation: new BatchMaterialEdit(serializedEntryName, item.PathID, spec));
            return;
        }

        var outputRoot = await host.PickExportFolderAsync("Select destination folder for verified Material edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Editing Material '{materialDisplayName}'...");
        try
        {
            var report = await ExecuteMaterialEditAsync(
                sourcePath,
                serializedEntryName,
                item.PathID,
                materialDisplayName,
                spec,
                outputRoot,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath));
            NotifyThumbnailInvalidated(item);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Material edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Material edit failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit & Repack Material Properties Failed", compact);
        }
    }

    public async Task EditSelectedAudioClipCopyWorkflowAsync(IEditingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var item = host.ResolveSingleSelectedAsset(ClassIDType.AudioClip);
        if (item == null)
        {
            const string msg = "Select a single AudioClip in the Asset List to replace its audio payload into a verified copy.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowMessageAsync("Replace AudioClip Copy", msg);
            return;
        }

        string? sourcePath = host.ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !await Task.Run(() => File.Exists(sourcePath)))
        {
            const string msg = "Could not locate the source file on disk for the selected AudioClip.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowErrorAsync("Replace AudioClip Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await PrecheckAssetEditCapabilityAndNotifyAsync(
                host, item, sourcePath, ClassIDType.AudioClip, AssetEditCommandKind.ReplaceAudioClip, "Replace AudioClip Copy"))
        {
            return;
        }

        var audioFiles = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement audio (WAV / FSB5 / OGG / MP3 / FSB4) for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Audio Files (WAV / FSB5 / OGG / MP3 / FSB4)", "*.wav", "*.fsb", "*.fsb5", "*.fsb4", "*.ogg", "*.mp3"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (audioFiles.Count == 0 || string.IsNullOrWhiteSpace(audioFiles[0]))
        {
            return;
        }

        var audioChoice = await host.Modding.AskSaveNowOrQueueAsync(
            host,
            "Replace AudioClip Copy",
            $"AudioClip '{item.Name}' (PathID {item.PathID})",
            $"Replace audio from '{Path.GetFileName(audioFiles[0])}'");
        if (audioChoice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (audioChoice == ModEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var (spec, summary) = await LoadAudioClipBatchSpecAsync(sourcePath, serializedEntryName, item.PathID, audioFiles[0]);
                await host.Modding.EnqueueBatchEditAndNotifyAsync(
                    host, sourcePath, serializedEntryName, "AudioClip", item.Name, item.PathID,
                    summary, new BatchAudioClipEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error staging AudioClip replacement in batch queue", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                host.UpdateStatus($"AudioClip batch staging failed: {compact}");
                await host.Dialogs.ShowErrorAsync("Replace AudioClip Copy Failed", compact);
            }
            return;
        }

        var outputRoot = await host.PickExportFolderAsync("Select destination folder for verified AudioClip edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Replacing AudioClip '{item.Name}'...");
        try
        {
            var report = await ExecuteAudioClipEditAsync(
                sourcePath, serializedEntryName, item.PathID, item.Name, audioFiles[0], outputRoot,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath));
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified AudioClip edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"AudioClip replacement failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Replace AudioClip Copy Failed", compact);
        }
    }

    public async Task EditSelectedAnimationClipCopyWorkflowAsync(IEditingWorkflowHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var item = host.ResolveSingleSelectedAsset(ClassIDType.AnimationClip);
        if (item == null)
        {
            const string msg = "Select a single AnimationClip in the Asset List to replace its curves from a Unity .anim YAML file into a verified copy.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowMessageAsync("Replace AnimationClip Copy", msg);
            return;
        }

        string? sourcePath = host.ResolveEditableSourceFilePath(item);
        if (string.IsNullOrWhiteSpace(sourcePath) || !await Task.Run(() => File.Exists(sourcePath)))
        {
            const string msg = "Could not locate the source file on disk for the selected AnimationClip.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowErrorAsync("Replace AnimationClip Copy", msg);
            return;
        }

        string? serializedEntryName = item.SourceFile?.fileName ?? item.Handle?.SerializedFileName;
        if (!await PrecheckAssetEditCapabilityAndNotifyAsync(
                host, item, sourcePath, ClassIDType.AnimationClip, AssetEditCommandKind.ModifyAnimationClip, "Replace AnimationClip Copy"))
        {
            return;
        }

        var animFiles = await host.Dialogs.PickOpenFilesAsync(new FilePickerRequest(
            title: $"Select replacement Unity .anim YAML for '{item.Name}' (PathID {item.PathID})",
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Unity AnimationClip YAML", "*.anim", "*.yaml", "*.yml"),
                new FileTypeFilterSpec("All Files", "*")
            }));
        if (animFiles.Count == 0 || string.IsNullOrWhiteSpace(animFiles[0]))
        {
            return;
        }

        var animChoice = await host.Modding.AskSaveNowOrQueueAsync(
            host,
            "Replace AnimationClip Copy",
            $"AnimationClip '{item.Name}' (PathID {item.PathID})",
            $"Replace curves from '{Path.GetFileName(animFiles[0])}'");
        if (animChoice == ModEditDispatchChoice.Cancel)
        {
            return;
        }

        if (animChoice == ModEditDispatchChoice.AddToBatchQueue)
        {
            try
            {
                var (spec, summary) = await LoadAnimationClipBatchSpecAsync(animFiles[0]);
                await host.Modding.EnqueueBatchEditAndNotifyAsync(
                    host, sourcePath, serializedEntryName, "AnimationClip", item.Name, item.PathID,
                    summary, new BatchAnimationClipEdit(serializedEntryName, item.PathID, spec));
            }
            catch (Exception ex)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error staging AnimationClip replacement in batch queue", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                host.UpdateStatus($"AnimationClip batch staging failed: {compact}");
                await host.Dialogs.ShowErrorAsync("Replace AnimationClip Copy Failed", compact);
            }
            return;
        }

        var outputRoot = await host.PickExportFolderAsync("Select destination folder for verified AnimationClip edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            return;
        }

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Replacing AnimationClip '{item.Name}'...");
        try
        {
            var report = await ExecuteAnimationClipEditAsync(
                sourcePath, serializedEntryName, item.PathID, item.Name, animFiles[0], outputRoot,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath));
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified AnimationClip edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"AnimationClip replacement failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Replace AnimationClip Copy Failed", compact);
        }
    }

    public void HandleMonoBehaviourEditorCloseRequest(IEditingWorkflowHost host, bool confirmed)
    {
        var s = host.DockedSessions;
        var vm = s.ActiveMonoBehaviourEditorVm;
        var item = s.ActiveMonoBehaviourEditorItem;
        var sourcePath = s.ActiveMonoBehaviourEditorSourcePath;
        var serializedEntryName = s.ActiveMonoBehaviourEditorSerializedEntryName;
        var externalTypeTree = s.ActiveMonoBehaviourExternalTypeTree;

        if (!confirmed || vm == null || item == null || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MonoBehaviourEditorDialogOutcome.Cancelled
            || vm.ConfirmedPatches == null || vm.ConfirmedPatches.Count == 0)
        {
            host.CloseDockedMonoBehaviourEditor();
            return;
        }

        _ = HandleConfirmedMonoBehaviourEditorAsync(host, vm, item, sourcePath, serializedEntryName, externalTypeTree);
    }

    public void HandleTexture2DEditorCloseRequest(IEditingWorkflowHost host, bool confirmed)
    {
        var s = host.DockedSessions;
        var vm = s.ActiveTexture2DEditorVm;
        var item = s.ActiveTexture2DEditorItem;
        var sourcePath = s.ActiveTexture2DEditorSourcePath;
        var serializedEntryName = s.ActiveTexture2DEditorSerializedEntryName;

        if (!confirmed || vm == null || item == null || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled
            || string.IsNullOrWhiteSpace(vm.ConfirmedReplacementFilePath))
        {
            host.CloseDockedTexture2DEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedTexture2DEditorAsync(host, vm, item, sourcePath, serializedEntryName);
    }

    public void HandleMeshEditorCloseRequest(IEditingWorkflowHost host, bool confirmed)
    {
        var s = host.DockedSessions;
        var vm = s.ActiveMeshEditorVm;
        var item = s.ActiveMeshEditorItem;
        var sourcePath = s.ActiveMeshEditorSourcePath;
        var serializedEntryName = s.ActiveMeshEditorSerializedEntryName;

        if (!confirmed || vm == null || item == null || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled
            || vm.ConfirmedSpec == null || string.IsNullOrWhiteSpace(vm.ConfirmedReplacementFilePath))
        {
            host.CloseDockedMeshEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedMeshEditorAsync(host, vm, item, sourcePath, serializedEntryName);
    }

    public void HandleMaterialEditorCloseRequest(IEditingWorkflowHost host, bool confirmed)
    {
        var s = host.DockedSessions;
        var vm = s.ActiveMaterialEditorVm;
        var item = s.ActiveMaterialEditorItem;
        var material = s.ActiveMaterialEditorMaterial;
        var sourcePath = s.ActiveMaterialEditorSourcePath;
        var serializedEntryName = s.ActiveMaterialEditorSerializedEntryName;
        var displayName = s.ActiveMaterialEditorDisplayName;

        if (!confirmed || vm == null || item == null || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == MaterialEditorDialogOutcome.Cancelled)
        {
            host.CloseDockedMaterialEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedMaterialEditorAsync(
            host, vm, item, material, sourcePath, serializedEntryName,
            displayName ?? vm.MaterialName, host.ActiveMaterialSessionEdit);
    }

    public void HandleTransformEditorCloseRequest(IEditingWorkflowHost host, bool confirmed)
    {
        var s = host.DockedSessions;
        var vm = s.ActiveTransformEditorVm;
        var sourcePath = s.ActiveTransformEditorSourcePath;
        var serializedEntryName = s.ActiveTransformEditorSerializedEntryName;

        if (!confirmed || vm == null || string.IsNullOrWhiteSpace(sourcePath)
            || vm.Outcome == SceneTransformEditorOutcome.Cancelled
            || (vm.ConfirmedTransformSpec == null && vm.ConfirmedGameObjectSpec == null))
        {
            host.CloseDockedTransformEditor(restoreLivePreview: true);
            return;
        }

        _ = HandleConfirmedTransformEditorAsync(host, vm, sourcePath, serializedEntryName, host.ActiveTransformSessionEdit);
    }

    public async Task HandleConfirmedMonoBehaviourEditorAsync(
        IEditingWorkflowHost host,
        MonoBehaviourEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        var patches = vm.ConfirmedPatches;
        var sessionEdit = host.DockedSessions.GetOwnedAssetSessionEdit(vm);
        if (patches == null || patches.Count == 0)
        {
            host.CloseDockedMonoBehaviourEditor();
            return;
        }

        if (vm.Outcome == MonoBehaviourEditorDialogOutcome.AddToBatchQueue)
        {
            host.CloseDockedMonoBehaviourEditor();
            string mbSummary = string.Create(CultureInfo.InvariantCulture, $"{patches.Count} field patch(es)");
            var queued = await host.Modding.EnqueueBatchEditAndNotifyAsync(
                host, sourcePath, serializedEntryName, "MonoBehaviour", item.Name, item.PathID,
                mbSummary, new BatchMonoBehaviourEdit(serializedEntryName, item.PathID, patches, externalTypeTreeForBatch),
                replaceExistingSameTarget: sessionEdit != null);
            host.MarkScene3DSessionEntryQueued(sessionEdit, new[] { queued.Id });
            return;
        }

        var outputRoot = await host.PickExportFolderAsync(
            "Select destination folder for verified MonoBehaviour edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot)) return;

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Patching MonoBehaviour fields for '{item.Name}'...");
        try
        {
            var report = await ExecuteMonoBehaviourEditAsync(
                sourcePath, serializedEntryName, item.PathID, item.Name, patches, outputRoot,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath),
                compression: UnityFsCompressionMode.Lz4HC);
            host.CloseDockedMonoBehaviourEditor();
            host.ForgetScene3DSessionAsset(sessionEdit);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified MonoBehaviour edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"MonoBehaviour field edit failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit & Repack MonoBehaviour Fields Failed", compact);
        }
    }

    public async Task HandleConfirmedTexture2DEditorAsync(
        IEditingWorkflowHost host,
        Texture2DEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName)
    {
        string replacementFile = vm.ConfirmedReplacementFilePath!;
        bool generateMipmaps = vm.GenerateMipmaps;
        var sessionEdit = host.DockedSessions.GetOwnedAssetSessionEdit(vm);

        if (vm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            try
            {
                var (spec, texSummary) = await LoadTexture2DBatchSpecAsync(replacementFile, generateMipmaps);
                host.CloseDockedTexture2DEditor(restoreLivePreview: true);
                var queued = await host.Modding.EnqueueBatchEditAndNotifyAsync(
                    host, sourcePath, serializedEntryName, "Texture2D", item.Name, item.PathID,
                    texSummary, new BatchTexture2DEdit(serializedEntryName, item.PathID, spec),
                    replaceExistingSameTarget: sessionEdit != null);
                host.MarkScene3DSessionEntryQueued(sessionEdit, new[] { queued.Id });
            }
            catch (Exception ex)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error staging Texture2D replacement in batch queue", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                host.UpdateStatus($"Texture2D batch staging failed: {compact}");
                await host.Dialogs.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", compact);
            }
            return;
        }

        var outputRoot = await host.PickExportFolderAsync(
            "Select destination folder for verified Texture2D edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot)) return;

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Creating verified Texture2D edited copy for '{item.Name}'...");
        try
        {
            var report = await ExecuteTexture2DEditAsync(
                sourcePath, serializedEntryName, item.PathID, item.Name, replacementFile, outputRoot, generateMipmaps,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath),
                compression: UnityFsCompressionMode.Lz4HC);
            NotifyThumbnailInvalidated(item);
            host.CloseDockedTexture2DEditor(restoreLivePreview: true);
            host.ForgetScene3DSessionAsset(sessionEdit);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Texture2D edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Texture2D copy edit failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit & Repack Texture2D Copy Failed", compact);
        }
    }

    public async Task HandleConfirmedMeshEditorAsync(
        IEditingWorkflowHost host,
        MeshEditorViewModel vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName)
    {
        var spec = vm.ConfirmedSpec!;
        string replacementPath = vm.ConfirmedReplacementFilePath!;
        var sessionEdit = host.DockedSessions.GetOwnedAssetSessionEdit(vm);

        if (vm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            host.CloseDockedMeshEditor(restoreLivePreview: true);
            string meshSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(replacementPath)})");
            var queued = await host.Modding.EnqueueBatchEditAndNotifyAsync(
                host, sourcePath, serializedEntryName, "Mesh", item.Name, item.PathID,
                meshSummary, new BatchMeshEdit(serializedEntryName, item.PathID, spec),
                replaceExistingSameTarget: sessionEdit != null);
            host.MarkScene3DSessionEntryQueued(sessionEdit, new[] { queued.Id });
            return;
        }

        var outputRoot = await host.PickExportFolderAsync(
            "Select destination folder for verified Mesh edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot)) return;

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Reimporting edited glTF/GLB into Mesh '{item.Name}'...");
        try
        {
            var report = await ExecuteMeshEditAsync(
                sourcePath, serializedEntryName, item.PathID, item.Name, replacementPath, outputRoot,
                host.FindMatchingAddressablesCatalog(sourcePath),
                host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath),
                compression: UnityFsCompressionMode.Lz4HC);
            host.CloseDockedMeshEditor(restoreLivePreview: true);
            host.ForgetScene3DSessionAsset(sessionEdit);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Mesh edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Mesh GLB reimport failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Reimport .glb / .gltf into Mesh Copy Failed", compact);
        }
    }

    public async Task HandleConfirmedMaterialEditorAsync(
        IEditingWorkflowHost host,
        MaterialEditorViewModel editorVm,
        AssetItem item,
        Material? resolvedMaterial,
        string materialSourcePath,
        string? materialSerializedEntryName,
        string materialDisplayName,
        Scene3DMaterialSessionEdit? sessionEdit)
    {
        var spec = editorVm.ConfirmedSpec;
        var localTexEdits = editorVm.ConfirmedLocalTextureEdits;
        if (spec == null && localTexEdits.Count == 0)
        {
            host.CloseDockedMaterialEditor(restoreLivePreview: true);
            return;
        }

        var resolution = host.Modding.ResolveLocalTextureTargets(
            host.AssetsManager,
            localTexEdits,
            resolvedMaterial?.assetsFile ?? item.SourceFile,
            materialSourcePath,
            materialSerializedEntryName,
            host.TryResolveExistingPath,
            host.ResolveLazyHandleSourcePath,
            host.ResolveSceneDependencyDiskPath);
        if (!resolution.IsSuccess)
        {
            await host.Dialogs.ShowErrorAsync(resolution.ErrorTitle!, resolution.ErrorMessage!);
            return;
        }

        string? projectRoot = host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath);
        if (editorVm.Outcome == MaterialEditorDialogOutcome.AddToBatchQueue)
        {
            try
            {
                if (resolution.Targets.Count > 0)
                    host.UpdateStatus($"Preparing {resolution.Targets.Count} Texture2D replacement(s) for Batch Queue...");

                var stagedItems = await BuildMaterialAndTexturesBatchItemsAsync(
                    materialSourcePath, materialSerializedEntryName, item.PathID, materialDisplayName,
                    spec, resolution.Targets, projectRoot, host.FindMatchingAddressablesCatalog);

                var batchQueue = ResolveBatchQueue(host);
                var queuedIds = new List<string>(stagedItems.Count);
                foreach (var queued in stagedItems)
                    queuedIds.Add(batchQueue.Enqueue(queued, replaceExistingSameTarget: sessionEdit != null).Id);

                host.CloseDockedMaterialEditor(restoreLivePreview: true);
                host.MarkScene3DSessionEntryQueued(sessionEdit, queuedIds);

                var batchSummary = ModdingCoordinator.BuildMultiItemBatchSummary(
                    subjectLabel: $"Material '{materialDisplayName}'",
                    statusSubjectLabel: $"from Material '{materialDisplayName}'",
                    addedCount: stagedItems.Count,
                    batchQueue: batchQueue);
                await host.Modding.NotifyMultiBatchQueuedAsync(host, batchSummary);
            }
            catch (Exception ex)
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error("Error staging Material & Texture2D edits in batch queue", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
                var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
                host.UpdateStatus($"Batch staging failed: {compact}");
                await host.Dialogs.ShowErrorAsync("Add to Batch Queue Failed", compact);
            }
            return;
        }

        var outputRoot = await host.PickExportFolderAsync(
            "Select destination folder for verified edited copy (original game files are never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot)) return;

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Saving verified edited copy for Material '{materialDisplayName}'...");
        try
        {
            var report = spec != null && resolution.Targets.Count == 0
                ? await ExecuteMaterialEditAsync(
                    materialSourcePath, materialSerializedEntryName, item.PathID, materialDisplayName,
                    spec, outputRoot, host.FindMatchingAddressablesCatalog(materialSourcePath), projectRoot)
                : await ExecuteMaterialWithTexturesBatchEditAsync(
                    materialSourcePath, materialSerializedEntryName, item.PathID, materialDisplayName,
                    spec, resolution.Targets, outputRoot, projectRoot, host.FindMatchingAddressablesCatalog);

            NotifyThumbnailInvalidated(item);
            for (int i = 0; i < resolution.Targets.Count; i++)
            {
                var target = resolution.Targets[i];
                var texItem = host.ResolveScene3DAssetItem(
                    target.SerializedEntryName,
                    target.Edit.TargetPathId,
                    ClassIDType.Texture2D,
                    target.Edit.TargetTextureName);
                if (texItem != null)
                {
                    NotifyThumbnailInvalidated(texItem);
                }
                else if (!string.IsNullOrWhiteSpace(target.SerializedEntryName) && target.Edit.TargetPathId != 0)
                {
                    var indexedHandle = host.TryFindIndexedHandle(target.SerializedEntryName, target.Edit.TargetPathId);
                    if (indexedHandle != null && !string.IsNullOrWhiteSpace(indexedHandle.UniqueID))
                    {
                        NotifyThumbnailInvalidatedByUniqueId(indexedHandle.UniqueID);
                    }
                    else
                    {
                        NotifyThumbnailInvalidatedByUniqueId(
                            AssetHandle.BuildUniqueID(target.SerializedEntryName, target.SourceDiskPath, target.Edit.TargetPathId));
                        if (!string.IsNullOrWhiteSpace(target.SourceDiskPath))
                        {
                            NotifySourceFileThumbnailsInvalidated(target.SourceDiskPath);
                        }

                        if (!string.Equals(target.SourceDiskPath, target.SerializedEntryName, StringComparison.OrdinalIgnoreCase))
                        {
                            NotifySourceFileThumbnailsInvalidated(target.SerializedEntryName);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(target.SourceDiskPath))
                {
                    NotifySourceFileThumbnailsInvalidated(target.SourceDiskPath);
                }
            }

            host.CloseDockedMaterialEditor(restoreLivePreview: true);
            host.ForgetScene3DSessionMaterial(sessionEdit);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Material/Texture2D edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Material edit failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit & Repack Material Properties Failed", compact);
        }
    }

    public async Task HandleConfirmedTransformEditorAsync(
        IEditingWorkflowHost host,
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName,
        Scene3DTransformSessionEdit? sessionEdit)
    {
        var trSpec = vm.ConfirmedTransformSpec;
        var goSpec = vm.ConfirmedGameObjectSpec;
        string? projectRoot = host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath);
        string? catalogPath = host.FindMatchingAddressablesCatalog(sourcePath);

        if (vm.Outcome == SceneTransformEditorOutcome.AddToBatchQueue)
        {
            var batchQueue = ResolveBatchQueue(host);
            var queuedIds = EnqueueTransformAndGameObjectBatchItems(
                sourcePath, serializedEntryName, vm.ObjectName, vm.TransformPathId, trSpec,
                vm.GameObjectPathId, goSpec, catalogPath, projectRoot, replaceExistingSameTarget: sessionEdit != null,
                batchQueue: batchQueue);
            host.CloseDockedTransformEditor(restoreLivePreview: true);
            host.MarkScene3DSessionEntryQueued(sessionEdit, queuedIds);

            var batchSummary = ModdingCoordinator.BuildMultiItemBatchSummary(
                subjectLabel: $"'{vm.ObjectName}'",
                statusSubjectLabel: $"Transform/GameObject for '{vm.ObjectName}'",
                addedCount: queuedIds.Count,
                batchQueue: batchQueue);
            await host.Modding.NotifyMultiBatchQueuedAsync(host, batchSummary);
            return;
        }

        var outputRoot = await host.PickExportFolderAsync(
            "Select destination folder for verified Transform/GameObject edited copy (original file is never modified)");
        if (string.IsNullOrWhiteSpace(outputRoot)) return;

        host.SaveExportFolder(outputRoot);
        host.UpdateStatus($"Saving verified Transform/GameObject edited copy for '{vm.ObjectName}'...");
        try
        {
            var report = await ExecuteTransformAndGameObjectBatchEditAsync(
                sourcePath, serializedEntryName, vm.ObjectName, vm.TransformPathId, trSpec,
                vm.GameObjectPathId, goSpec, outputRoot, catalogPath, projectRoot);
            host.CloseDockedTransformEditor(restoreLivePreview: true);
            host.ForgetScene3DSessionTransform(sessionEdit);
            await PresentExecutionReportAsync(host, report);
        }
        catch (Exception ex)
        {
            using (GUILogger.SuppressInteractivePresentation())
            {
                Logger.Error("Error creating verified Transform/GameObject edited copy", ex);
            }
            DiagnosticExceptionClassifier.MarkRecorded(ex);
            var compact = DiagnosticExceptionClassifier.FormatCompactSummary(ex);
            host.UpdateStatus($"Transform edit failed: {compact}");
            await host.Dialogs.ShowErrorAsync("Edit Transform & Visibility Failed", compact);
        }
    }

    public async Task<PreparedScene3DTransformEdit?> ResolveAndPrepareScene3DTransformEditAsync(
        IEditingWorkflowHost host,
        Scene3DRenderItem item)
    {
        host.UpdateStatus($"Resolving Transform for '{item.Name}'...");

        var goItem = host.ResolveScene3DAssetItem(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        string? sourcePath = goItem != null ? host.ResolveEditableSourceFilePath(goItem) : null;
        string? serializedEntryName = goItem?.SourceFile?.fileName ?? goItem?.Handle?.SerializedFileName ?? item.SourceFileName;
        bool sourceExists = !string.IsNullOrWhiteSpace(sourcePath) && await Task.Run(() => File.Exists(sourcePath));
        if (!sourceExists && !string.IsNullOrWhiteSpace(serializedEntryName))
        {
            string? diskPath = host.ResolveSceneDependencyDiskPath(serializedEntryName);
            if (!string.IsNullOrWhiteSpace(diskPath) && await Task.Run(() => File.Exists(diskPath)))
            {
                sourcePath = diskPath;
                sourceExists = true;
            }
        }

        if (!sourceExists || string.IsNullOrWhiteSpace(sourcePath))
        {
            string msg = goItem == null
                ? $"Could not locate GameObject '{item.Name}' (PathID {item.GameObjectPathId}) or its scene file on disk for Transform editing."
                : "Could not locate the source file on disk for the selected GameObject.";
            host.UpdateStatus(msg);
            await host.Dialogs.ShowErrorAsync("Edit Transform & Visibility", msg);
            return null;
        }

        string? projectRoot = host.AssetsManager.ProjectRoot
            ?? host.Modding.ResolveCurrentProjectRootForHistory(host.ProjectFolderPath, host.CacheFolderPath);
        var resolved = await host.DockedSessions.ResolveScene3DTransformTargetAsync(
            item,
            goItem,
            sourcePath,
            serializedEntryName,
            host.AssetsManager,
            projectRoot,
            host.ResolveAssetForPreview,
            host.TryFindIndexedHandle);

        return new PreparedScene3DTransformEdit(resolved, sourcePath, serializedEntryName);
    }

    public async Task EditScene3DMeshWorkflowAsync(IEditingWorkflowHost host, Scene3DRenderItem item)
    {
        if (host.IsShuttingDown || item == null || item.MeshPathId == 0) return;

        host.UpdateStatus($"Resolving Mesh for '{item.Name}'...");
        var meshItem = await host.ResolveScene3DAssetItemAsync(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
        if (host.IsShuttingDown) return;

        if (meshItem == null)
        {
            host.UpdateStatus($"Could not locate the Mesh of '{item.Name}' for editing.");
            return;
        }

        await host.EditMeshCopyForItemAsync(meshItem);
    }

    public async Task EditScene3DTextureWorkflowAsync(IEditingWorkflowHost host, Scene3DRenderItem item)
    {
        if (host.IsShuttingDown || !TryResolveScene3DTextureRef(host.Scene3DPreview.CurrentSnapshot, item, out var fileName, out var pathId))
        {
            host.UpdateStatus("The selected object has no texture that can be edited.");
            return;
        }

        host.UpdateStatus($"Resolving Texture2D for '{item.Name}'...");
        var textureItem = await host.ResolveScene3DAssetItemAsync(fileName, pathId, ClassIDType.Texture2D, null);
        if (host.IsShuttingDown) return;

        if (textureItem == null)
        {
            host.UpdateStatus($"Could not locate the Texture2D of '{item.Name}' for editing.");
            return;
        }

        await host.EditTexture2DCopyForItemAsync(textureItem);
    }

    public async Task EditScene3DScriptWorkflowAsync(IEditingWorkflowHost host, Scene3DRenderItem item)
    {
        if (host.IsShuttingDown || item == null || item.GameObjectPathId == 0) return;

        host.UpdateStatus($"Resolving scripts on '{item.Name}'...");
        var goItem = await host.ResolveScene3DAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (host.IsShuttingDown) return;

        var choices = goItem == null
            ? new List<Scene3DScriptChoice>()
            : await Task.Run(() => CollectScene3DScriptChoices(
                goItem,
                host.ResolveAssetForPreview,
                (SerializedFile sf, long pid, out MonoBehaviour? resolved) =>
                    host.DockedSessions.TryMaterializeSingleObjectFromSerializedFile(sf, pid, host.AssetsManager, host.TryFindIndexedHandle, out resolved)));
        if (host.IsShuttingDown || !ReferenceEquals(host.Scene3DPreview.SelectedItem, item)) return;

        if (choices.Count == 0)
        {
            host.UpdateStatus($"No editable MonoBehaviour scripts were found on '{item.Name}'.");
            return;
        }

        if (choices.Count == 1)
        {
            await EditScene3DScriptChoiceWorkflowAsync(host, choices[0]);
            return;
        }

        host.Scene3DPreview.SetScriptChoices(choices);
        host.UpdateStatus($"'{item.Name}' has {choices.Count} scripts. Pick one in the list next to Edit Script.");
    }

    public async Task EditScene3DScriptChoiceWorkflowAsync(IEditingWorkflowHost host, Scene3DScriptChoice choice)
    {
        if (host.IsShuttingDown || choice == null) return;

        var mbItem = await host.ResolveScene3DAssetItemAsync(choice.SourceFileName, choice.PathId, ClassIDType.MonoBehaviour, choice.Name);
        if (host.IsShuttingDown) return;

        if (mbItem == null)
        {
            host.UpdateStatus($"Could not locate script '{choice.Name}' for editing.");
            return;
        }

        await host.EditMonoBehaviourCopyForItemAsync(mbItem);
    }

    public Task<AssetEditExecutionReport> ExecuteTextAssetEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        string replacementFilePath,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        CancellationToken cancellationToken = default)
    {
        return RunWithExclusiveFileLockAsync(sourcePath, cancellationToken, () =>
        {
            var result = AssetEditUseCases.CreateVerifiedTextAssetEditedCopy(
                sourcePath, serializedEntryName, pathId, replacementFilePath, outputRoot,
                cancellationToken, compression: null, catalogPath: catalogPath, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            string catalogLine = result.CatalogUpdate != null
                ? FormatCatalogUpdateLine(result.CatalogUpdate)
                : "\nNote: No matching adjacent Addressables catalog was updated.";

            string summary =
                $"Verified {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.ReplacementByteCount:N0} replacement bytes)" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                catalogLine;

            return new AssetEditExecutionReport(
                $"Created verified {kind} copy: {result.EditedFilePath}",
                "Edit & Repack TextAsset Copy",
                summary,
                result.OutputDirectory);
        });
    }

    public Task<AssetEditExecutionReport> ExecuteMonoBehaviourEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        UnityFsCompressionMode? compression = UnityFsCompressionMode.Lz4HC,
        CancellationToken cancellationToken = default)
    {
        return RunWithExclusiveFileLockAsync(sourcePath, cancellationToken, () =>
        {
            var result = AssetEditUseCases.CreateVerifiedMonoBehaviourEditedCopy(
                sourcePath, serializedEntryName, pathId, patches, outputRoot,
                compression: compression, catalogPath: catalogPath, cancellationToken: cancellationToken, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);

            string summary =
                $"Verified MonoBehaviour {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedFieldCount} field(s) patched)" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified MonoBehaviour {kind} copy: {result.EditedFilePath}",
                "Edit & Repack MonoBehaviour Fields",
                summary,
                result.OutputDirectory);
        });
    }

    public Task<AssetEditExecutionReport> ExecuteTexture2DEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        string replacementFilePath,
        string outputRoot,
        bool generateMipmaps,
        string? catalogPath,
        string? projectRoot,
        UnityFsCompressionMode? compression = UnityFsCompressionMode.Lz4HC,
        CancellationToken cancellationToken = default)
    {
        return RunWithExclusiveFileLockAsync(sourcePath, cancellationToken, () =>
        {
            var result = AssetEditUseCases.CreateVerifiedTexture2DEditedCopy(
                sourcePath, serializedEntryName, pathId, replacementFilePath, outputRoot,
                generateMipmaps: generateMipmaps, writeToStreamedResS: null, compression: compression,
                catalogPath: catalogPath, cancellationToken: cancellationToken, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;

            string summary =
                $"Verified Texture2D {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.Width}x{result.Height}, {result.Format}, {result.MipCount} mip(s), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified Texture2D {kind} copy: {result.EditedFilePath}",
                "Edit & Repack Texture2D Copy",
                summary,
                result.OutputDirectory);
        });
    }

    public Task<AssetEditExecutionReport> ExecuteMeshEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        string replacementFilePath,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        UnityFsCompressionMode? compression = UnityFsCompressionMode.Lz4HC,
        CancellationToken cancellationToken = default)
    {
        return RunWithExclusiveFileLockAsync(sourcePath, cancellationToken, () =>
        {
            var result = AssetEditUseCases.CreateVerifiedMeshEditedCopy(
                sourcePath, serializedEntryName, pathId, replacementFilePath, outputRoot,
                meshIndex: 0, mergeAllMeshes: false, writeToStreamedResS: null, compression: compression,
                catalogPath: catalogPath, cancellationToken: cancellationToken, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);
            string sidecarLine = !string.IsNullOrWhiteSpace(result.SidecarResSPath)
                ? $"\nStreamed .resS: {result.SidecarResSPath}"
                : string.Empty;

            string summary =
                $"Verified Mesh {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}{sidecarLine}\n" +
                $"PathID: {result.PathId} ({result.VertexCount:N0} vertices, {result.TriangleCount:N0} triangles, {result.SubMeshCount} submesh(es), {(result.IsStreamed ? "streamed .resS" : "inline")})" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified Mesh {kind} copy: {result.EditedFilePath}",
                "Reimport .glb / .gltf into Mesh Copy",
                summary,
                result.OutputDirectory);
        });
    }

    public Task<AssetEditExecutionReport> ExecuteMaterialEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string materialDisplayName,
        MaterialEditSpec spec,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        CancellationToken cancellationToken = default)
    {
        return RunWithExclusiveFileLockAsync(sourcePath, cancellationToken, () =>
        {
            var result = AssetEditUseCases.CreateVerifiedMaterialEditedCopy(
                sourcePath, serializedEntryName, pathId, spec, outputRoot,
                compression: null, catalogPath: catalogPath, cancellationToken: cancellationToken,
                historyStore: ModHistoryStore.Default, projectRoot: projectRoot, assetName: materialDisplayName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);

            string summary =
                $"Verified Material {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"PathID: {result.PathId} ({result.PatchedPropertyCount} change(s))" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified Material {kind} copy: {result.EditedFilePath}",
                "Edit & Repack Material Properties",
                summary,
                result.OutputDirectory);
        });
    }

    private static async Task<AssetEditExecutionReport> RunWithExclusiveFileLockAsync(
        string sourcePath,
        CancellationToken cancellationToken,
        Func<AssetEditExecutionReport> work)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return await Task.Run(work, cancellationToken).ConfigureAwait(false);
        }

        var fileKey = ResourceAccessCoordinator.FileKey(sourcePath);
        using var fileLock = await ResourceAccessCoordinator.Shared.AcquireWriteAsync(
            fileKey,
            cancellationToken).ConfigureAwait(false);
        using var ownedKeyScope = ResourceAccessCoordinator.Shared.PushOwnedKeyScope(fileKey);
        return await Task.Run(work, cancellationToken).ConfigureAwait(false);
    }

    public Task<AssetEditExecutionReport> ExecuteMaterialWithTexturesBatchEditAsync(
        string materialSourcePath,
        string? materialSerializedEntryName,
        long materialPathId,
        string materialDisplayName,
        MaterialEditSpec? spec,
        IReadOnlyList<ResolvedLocalTextureEditTarget> resolvedTexTargets,
        string outputRoot,
        string? projectRoot,
        Func<string, string?> findMatchingCatalog,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var localQueue = new ModBatchQueueService();

            if (spec != null)
            {
                localQueue.Enqueue(ModBatchQueuedItem.Create(
                    sourceFilePath: materialSourcePath,
                    serializedEntryName: materialSerializedEntryName,
                    assetType: "Material",
                    assetName: materialDisplayName,
                    pathId: materialPathId,
                    summary: DockedEditorSessionCoordinator.DescribeMaterialSpecSummary(spec),
                    operation: new BatchMaterialEdit(materialSerializedEntryName, materialPathId, spec),
                    projectRoot: projectRoot,
                    catalogPath: findMatchingCatalog(materialSourcePath)));
            }

            foreach (var target in resolvedTexTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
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
                    catalogPath: findMatchingCatalog(target.SourceDiskPath)));
            }

            var batchResult = localQueue.ExecuteQueue(
                outputRootDirectory: outputRoot,
                compression: null,
                clearQueueOnSuccess: true,
                historyStore: ModHistoryStore.Default,
                cancellationToken: cancellationToken);

            string folderToOpen = batchResult.Files.Count == 1
                ? batchResult.Files[0].OutputDirectory
                : batchResult.OutputRootDirectory;

            return new AssetEditExecutionReport(
                $"Created {batchResult.TotalFilesRepacked} verified edited file(s) ({batchResult.TotalOperationsApplied} operation(s)) in {batchResult.OutputRootDirectory}",
                "Edit & Repack Material & Textures",
                ModdingCoordinator.FormatBatchExecutionFilesSummary(
                    $"Created {batchResult.TotalFilesRepacked} verified edited file(s) ({batchResult.TotalOperationsApplied} edit(s)) — original game files were not modified.",
                    batchResult),
                folderToOpen);
        }, cancellationToken);
    }

    public Task<AssetEditExecutionReport> ExecuteTransformAndGameObjectBatchEditAsync(
        string sourcePath,
        string? serializedEntryName,
        string objectName,
        long transformPathId,
        TransformEditSpec? transformSpec,
        long gameObjectPathId,
        GameObjectEditSpec? gameObjectSpec,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var localQueue = new ModBatchQueueService();
            if (transformSpec != null && transformPathId != 0)
            {
                localQueue.Enqueue(ModBatchQueuedItem.Create(
                    sourceFilePath: sourcePath,
                    serializedEntryName: serializedEntryName,
                    assetType: "Transform",
                    assetName: objectName,
                    pathId: transformPathId,
                    summary: DockedEditorSessionCoordinator.DescribeTransformSpecSummary(transformSpec),
                    operation: new BatchTransformEdit(serializedEntryName, transformPathId, transformSpec),
                    projectRoot: projectRoot,
                    catalogPath: catalogPath));
            }

            if (gameObjectSpec != null && gameObjectPathId != 0)
            {
                localQueue.Enqueue(ModBatchQueuedItem.Create(
                    sourceFilePath: sourcePath,
                    serializedEntryName: serializedEntryName,
                    assetType: "GameObject",
                    assetName: objectName,
                    pathId: gameObjectPathId,
                    summary: DockedEditorSessionCoordinator.DescribeGameObjectSpecSummary(gameObjectSpec),
                    operation: new BatchGameObjectEdit(serializedEntryName, gameObjectPathId, gameObjectSpec),
                    projectRoot: projectRoot,
                    catalogPath: catalogPath));
            }

            var batchResult = localQueue.ExecuteQueue(
                outputRootDirectory: outputRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                clearQueueOnSuccess: true,
                historyStore: ModHistoryStore.Default,
                cancellationToken: cancellationToken);

            string folderToOpen = batchResult.Files.Count == 1
                ? batchResult.Files[0].OutputDirectory
                : batchResult.OutputRootDirectory;

            return new AssetEditExecutionReport(
                $"Created verified Transform/GameObject edited copy ({batchResult.TotalOperationsApplied} edit(s)).",
                "Edit Transform & Visibility",
                ModdingCoordinator.FormatBatchExecutionFilesSummary(
                    $"Created verified edited copy for '{objectName}' ({batchResult.TotalOperationsApplied} edit(s)) — original game files were not modified.",
                    batchResult),
                folderToOpen);
        }, cancellationToken);
    }

    public Task<AssetEditExecutionReport> ExecuteAudioClipEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        string replacementAudioPath,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var result = AssetEditUseCases.CreateVerifiedAudioClipEditedCopy(
                sourcePath, serializedEntryName, pathId, replacementAudioPath, outputRoot,
                writeToStreamedResource: null, compression: null, catalogPath: catalogPath,
                cancellationToken: cancellationToken, historyStore: ModHistoryStore.Default, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);

            string summary =
                $"Verified AudioClip {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"Audio: {result.Channels}ch, {result.Frequency} Hz, {result.LengthSeconds:F2}s ({result.CompressionFormat}, streamed={result.IsStreamed})" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified AudioClip {kind} copy: {result.EditedFilePath}",
                "Replace AudioClip Copy",
                summary,
                result.OutputDirectory);
        }, cancellationToken);
    }

    public Task<AssetEditExecutionReport> ExecuteAnimationClipEditAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string assetName,
        string replacementAnimPath,
        string outputRoot,
        string? catalogPath,
        string? projectRoot,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var result = AssetEditUseCases.CreateVerifiedAnimationClipEditedCopy(
                sourcePath, serializedEntryName, pathId, replacementAnimPath, outputRoot,
                compression: null, catalogPath: catalogPath, cancellationToken: cancellationToken,
                historyStore: ModHistoryStore.Default, projectRoot: projectRoot, assetName: assetName);

            string kind = ModdingCoordinator.FormatEditedContainerKindLabel(
                result.IsUnityFsBundle, result.ContainerSignature, result.IsLegacyBundle, result.CompressionMode);

            string summary =
                $"Verified AnimationClip {kind} copy created successfully (original source file was not modified).\n\n" +
                $"Edited file: {result.EditedFilePath}\n" +
                $"Backup (.bak): {result.BackupFilePath}\n" +
                $"Clip: '{result.ClipName}' ({result.CurveCount} curve(s), {result.SampleRate:F1} fps, {result.DurationSeconds:F3}s)" +
                FormatReEncryptLine(result.ReEncryptedProfileId) +
                FormatCatalogUpdateLine(result.CatalogUpdate);

            return new AssetEditExecutionReport(
                $"Created verified AnimationClip {kind} copy: {result.EditedFilePath}",
                "Replace AnimationClip Copy",
                summary,
                result.OutputDirectory);
        }, cancellationToken);
    }

    public Task<(Texture2DReplacementSpec Spec, string Summary)> LoadTexture2DBatchSpecAsync(
        string replacementFilePath,
        bool generateMipmaps)
    {
        return Task.Run(() =>
        {
            var spec = Texture2DImageLoader.LoadFromImageFile(
                replacementFilePath,
                generateMipmaps: generateMipmaps,
                writeToStreamedResS: null);
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.Width}x{spec.Height} {spec.Format}, {spec.MipCount} mip(s) ({Path.GetFileName(replacementFilePath)})");
            return (spec, summary);
        });
    }

    public Task<(AudioClipReplacementSpec Spec, string Summary)> LoadAudioClipBatchSpecAsync(
        string sourcePath,
        string? serializedEntryName,
        long pathId,
        string replacementAudioPath)
    {
        return Task.Run(() =>
        {
            var spec = AssetEditUseCases.LoadAudioReplacementSpecForTarget(
                sourcePath, serializedEntryName, pathId, replacementAudioPath, writeToStreamedResource: null);
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.Channels}ch {spec.Frequency} Hz {spec.LengthSeconds:F2}s ({spec.CompressionFormat}, {Path.GetFileName(replacementAudioPath)})");
            return (spec, summary);
        });
    }

    public Task<(AnimationClipReplacementSpec Spec, string Summary)> LoadAnimationClipBatchSpecAsync(string replacementAnimPath)
    {
        return Task.Run(() =>
        {
            var spec = AnimationClipReplacementSpec.FromUnityAnimFile(replacementAnimPath);
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{spec.TotalCurveCount} curve(s) ({Path.GetFileName(replacementAnimPath)})");
            return (spec, summary);
        });
    }

    public async Task<List<ModBatchQueuedItem>> BuildMaterialAndTexturesBatchItemsAsync(
        string materialSourcePath,
        string? materialSerializedEntryName,
        long materialPathId,
        string materialDisplayName,
        MaterialEditSpec? spec,
        IReadOnlyList<ResolvedLocalTextureEditTarget> resolvedTexTargets,
        string? projectRoot,
        Func<string, string?> findMatchingCatalog)
    {
        var stagedItems = new List<ModBatchQueuedItem>(1 + resolvedTexTargets.Count);

        if (spec != null)
        {
            stagedItems.Add(ModBatchQueuedItem.Create(
                sourceFilePath: materialSourcePath,
                serializedEntryName: materialSerializedEntryName,
                assetType: "Material",
                assetName: materialDisplayName,
                pathId: materialPathId,
                summary: DockedEditorSessionCoordinator.DescribeMaterialSpecSummary(spec),
                operation: new BatchMaterialEdit(materialSerializedEntryName, materialPathId, spec),
                projectRoot: projectRoot,
                catalogPath: findMatchingCatalog(materialSourcePath)));
        }

        if (resolvedTexTargets.Count > 0)
        {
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
                    catalogPath: findMatchingCatalog(target.SourceDiskPath)));
            }
        }

        return stagedItems;
    }

    public List<string> EnqueueTransformAndGameObjectBatchItems(
        string sourcePath,
        string? serializedEntryName,
        string objectName,
        long transformPathId,
        TransformEditSpec? transformSpec,
        long gameObjectPathId,
        GameObjectEditSpec? gameObjectSpec,
        string? catalogPath,
        string? projectRoot,
        bool replaceExistingSameTarget,
        ModBatchQueueService? batchQueue = null)
    {
        var queue = batchQueue ?? _defaultBatchQueue ?? ModBatchQueueService.Default;
        var queuedIds = new List<string>(2);
        if (transformSpec != null && transformPathId != 0)
        {
            queuedIds.Add(queue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: sourcePath,
                serializedEntryName: serializedEntryName,
                assetType: "Transform",
                assetName: objectName,
                pathId: transformPathId,
                summary: DockedEditorSessionCoordinator.DescribeTransformSpecSummary(transformSpec),
                operation: new BatchTransformEdit(serializedEntryName, transformPathId, transformSpec),
                projectRoot: projectRoot,
                catalogPath: catalogPath), replaceExistingSameTarget).Id);
        }

        if (gameObjectSpec != null && gameObjectPathId != 0)
        {
            queuedIds.Add(queue.Enqueue(ModBatchQueuedItem.Create(
                sourceFilePath: sourcePath,
                serializedEntryName: serializedEntryName,
                assetType: "GameObject",
                assetName: objectName,
                pathId: gameObjectPathId,
                summary: DockedEditorSessionCoordinator.DescribeGameObjectSpecSummary(gameObjectSpec),
                operation: new BatchGameObjectEdit(serializedEntryName, gameObjectPathId, gameObjectSpec),
                projectRoot: projectRoot,
                catalogPath: catalogPath), replaceExistingSameTarget).Id);
        }

        return queuedIds;
    }

    public static Scene3DTextureEditState CaptureTextureState(Texture2DEditorViewModel vm)
        => new(vm.ReplacementFilePath, vm.ReplacementWidth, vm.ReplacementHeight, vm.ReplacementThumbnailPngBytes, vm.GenerateMipmaps);

    public static void ApplyTextureState(Texture2DEditorViewModel vm, Scene3DAssetEditState state)
    {
        if (state is not Scene3DTextureEditState texture || texture.IsEmpty)
        {
            vm.ClearReplacementImage();
            return;
        }

        vm.GenerateMipmaps = texture.GenerateMipmaps;
        vm.SetReplacementImage(texture.ReplacementFilePath!, texture.Width, texture.Height, texture.ThumbnailPng);
    }

    public static Scene3DMeshEditState CaptureMeshState(MeshEditorViewModel vm)
        => new(vm.ReplacementFilePath, vm.ReplacementSpec);

    public static void ApplyMeshState(MeshEditorViewModel vm, Scene3DAssetEditState state)
    {
        if (state is not Scene3DMeshEditState mesh || mesh.IsEmpty || string.IsNullOrWhiteSpace(mesh.ReplacementFilePath))
        {
            vm.ClearReplacementMesh();
            return;
        }

        vm.SetReplacementMesh(mesh.ReplacementFilePath!, mesh.Spec!);
    }

    public static Scene3DMonoBehaviourEditState CaptureMonoBehaviourState(MonoBehaviourEditorViewModel vm)
        => new(vm.BuildPatches());

    public static void ApplyMonoBehaviourState(MonoBehaviourEditorViewModel vm, Scene3DAssetEditState state)
    {
        vm.ResetAll();
        if (state is Scene3DMonoBehaviourEditState mb && !mb.IsEmpty)
        {
            vm.ApplyPatches(mb.Patches);
        }
    }

    public async Task<Scene3DTextureOverridePayloadResult?> BuildScene3DTextureOverridePayloadAsync(
        Scene3DPreviewSnapshot? snapshot,
        Scene3DAssetSessionEdit edit,
        Scene3DTextureEditState state)
    {
        if (snapshot == null || string.IsNullOrWhiteSpace(state.ReplacementFilePath))
        {
            return null;
        }

        var indices = new List<int>();
        foreach (var textureRef in snapshot.UniqueTextures)
        {
            if (Scene3DSceneBuilder.TrySplitAssetUniqueId(textureRef.AssetUniqueId, out var fileName, out var pathId)
                && Scene3DEditKey.Create(fileName, pathId) == edit.Key)
            {
                indices.Add(textureRef.TextureIndex);
            }
        }

        if (indices.Count == 0)
        {
            return null;
        }

        string path = state.ReplacementFilePath;
        MaterialLiveTexturePayload? payload = null;
        bool cacheHit;
        lock (_texturePreviewCacheLock)
        {
            if (_scene3DTexturePreviewCache.TryGetValue(path, out var existingNode))
            {
                _scene3DTexturePreviewLru.Remove(existingNode);
                _scene3DTexturePreviewLru.AddFirst(existingNode);
                payload = existingNode.Value.Payload;
                cacheHit = true;
            }
            else
            {
                cacheHit = false;
            }
        }

        if (!cacheHit)
        {
            payload = await Task.Run(() => MaterialLivePreviewService.TryDecodeImageFileToLivePayload(path));
            lock (_texturePreviewCacheLock)
            {
                if (_scene3DTexturePreviewCache.TryGetValue(path, out var existingNode))
                {
                    existingNode.Value = new TexturePreviewCacheEntry(path, payload);
                    _scene3DTexturePreviewLru.Remove(existingNode);
                    _scene3DTexturePreviewLru.AddFirst(existingNode);
                }
                else
                {
                    while (_scene3DTexturePreviewCache.Count >= Scene3DTexturePreviewCacheLimit && _scene3DTexturePreviewLru.Last != null)
                    {
                        var victim = _scene3DTexturePreviewLru.Last;
                        _scene3DTexturePreviewLru.RemoveLast();
                        _scene3DTexturePreviewCache.Remove(victim.Value.Path);
                    }

                    var node = new LinkedListNode<TexturePreviewCacheEntry>(new TexturePreviewCacheEntry(path, payload));
                    _scene3DTexturePreviewLru.AddFirst(node);
                    _scene3DTexturePreviewCache[path] = node;
                }
            }
        }

        return payload == null
            ? null
            : new Scene3DTextureOverridePayloadResult(indices.ToArray(), payload);
    }

    public async Task<IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>?> BuildScene3DMeshOverridePayloadsAsync(
        Scene3DPreviewSnapshot? snapshot,
        Scene3DAssetSessionEdit edit,
        Scene3DMeshEditState state)
    {
        if (snapshot == null || state.Spec == null)
        {
            return null;
        }

        var targets = snapshot.UniqueMeshes
            .Where(um => Scene3DEditKey.Create(um.MeshSourceFileName, um.MeshPathId) == edit.Key)
            .Select(um => (um.MeshIndex, um.FirstSubMesh, um.SubMeshCount))
            .ToArray();
        if (targets.Length == 0)
        {
            return null;
        }

        var spec = state.Spec;
        return await Task.Run(() =>
        {
            var map = new Dictionary<int, Scene3DMeshGeometryPayload>(targets.Length);
            foreach (var target in targets)
            {
                map[target.MeshIndex] = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(
                    spec,
                    target.FirstSubMesh,
                    target.SubMeshCount);
            }
            return (IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>)map;
        });
    }

    public bool TryResolveScene3DTextureRef(
        Scene3DPreviewSnapshot? snapshot,
        Scene3DRenderItem? item,
        out string fileName,
        out long pathId)
    {
        fileName = string.Empty;
        pathId = 0;
        if (item == null
            || snapshot == null
            || (uint)item.TextureIndex >= (uint)snapshot.UniqueTextures.Count)
        {
            return false;
        }

        return Scene3DSceneBuilder.TrySplitAssetUniqueId(
            snapshot.UniqueTextures[item.TextureIndex].AssetUniqueId,
            out fileName,
            out pathId);
    }

    public void MarkScene3DSessionEntryQueued(
        Scene3DSessionEditStore sessionEdits,
        Scene3DSessionEditEntry? entry,
        IEnumerable<string> batchItemIds,
        ModBatchQueueService? batchQueue = null)
    {
        ArgumentNullException.ThrowIfNull(sessionEdits);
        if (entry == null)
        {
            return;
        }

        var queue = batchQueue ?? _defaultBatchQueue ?? ModBatchQueueService.Default;
        var newIds = new HashSet<string>(batchItemIds, StringComparer.OrdinalIgnoreCase);
        foreach (var oldId in entry.QueuedBatchItemIds)
        {
            if (!newIds.Contains(oldId))
            {
                queue.Remove(oldId);
            }
        }

        sessionEdits.MarkQueued(entry, newIds);
        sessionEdits.ClearHistoryFor(entry);
    }

    public List<Scene3DScriptChoice> CollectScene3DScriptChoices(
        AssetItem goItem,
        Func<AssetItem, AssetStudio.Object?> resolveAssetForPreview,
        TryMaterializeTypedObjectDelegate<MonoBehaviour> tryMaterializeMonoBehaviour)
    {
        ArgumentNullException.ThrowIfNull(goItem);
        ArgumentNullException.ThrowIfNull(resolveAssetForPreview);
        ArgumentNullException.ThrowIfNull(tryMaterializeMonoBehaviour);

        var choices = new List<Scene3DScriptChoice>();
        var go = goItem.Asset as GameObject ?? resolveAssetForPreview(goItem) as GameObject;
        if (go?.m_Components == null)
        {
            return choices;
        }

        var sf = go.assetsFile;
        foreach (var componentPtr in go.m_Components)
        {
            if (componentPtr == null || componentPtr.IsNull)
            {
                continue;
            }

            MonoBehaviour? mb = null;
            if (componentPtr.TryGet(out var component))
            {
                mb = component as MonoBehaviour;
            }
            else if (componentPtr.m_FileID == 0 && sf != null)
            {
                tryMaterializeMonoBehaviour(sf, componentPtr.m_PathID, out mb);
            }

            if (mb == null)
            {
                continue;
            }

            string name = mb.m_Script != null
                && mb.m_Script.TryGet(out var script)
                && !string.IsNullOrWhiteSpace(script?.m_ClassName)
                ? script!.m_ClassName
                : !string.IsNullOrWhiteSpace(mb.m_Name) ? mb.m_Name : $"MonoBehaviour #{mb.m_PathID}";
            choices.Add(new Scene3DScriptChoice(name, mb.assetsFile?.fileName ?? string.Empty, mb.m_PathID));
        }

        return choices;
    }

    public void ClearPreviewCaches()
    {
        lock (_texturePreviewCacheLock)
        {
            _scene3DTexturePreviewCache.Clear();
            _scene3DTexturePreviewLru.Clear();
        }
    }

    private static async Task PresentExecutionReportAsync(IEditingWorkflowHost host, AssetEditExecutionReport report)
    {
        host.UpdateStatus(report.StatusMessage);
        await host.Dialogs.ShowMessageAsync(report.DialogTitle, report.DialogMessage);
        if (host.OpenAfterExport)
        {
            host.OpenFolder(report.OutputDirectoryToOpen);
        }
    }

    private static string FormatReEncryptLine(string? profileId)
        => !string.IsNullOrWhiteSpace(profileId)
            ? $"\nRe-encrypted with profile: {profileId}"
            : string.Empty;

    private static string FormatCatalogUpdateLine(AddressablesCatalogUpdateResult? catalogUpdate)
        => catalogUpdate != null
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"\nAddressables catalog updated: {catalogUpdate.OutputCatalogPath} (CRC 0x{catalogUpdate.NewCrc32:X8}, {catalogUpdate.NewBundleSize:N0} bytes)")
            : string.Empty;
}
