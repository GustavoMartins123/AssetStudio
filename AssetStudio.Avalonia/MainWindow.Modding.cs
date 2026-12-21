#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow : IEditingWorkflowHost
{
    private readonly DockedEditorSessionCoordinator _dockedEditorSessions = new();
    private readonly EditingCoordinator _editingCoordinator = new();
    private readonly ModdingCoordinator _moddingCoordinator = new();

    private MaterialEditorViewModel? _dockedMaterialEditorVm => _dockedEditorSessions.ActiveMaterialEditorVm;
    private AssetItem? _dockedMaterialEditorItem => _dockedEditorSessions.ActiveMaterialEditorItem;

    private enum AssetEditDispatchChoice
    {
        Cancel,
        SaveImmediate,
        AddToBatchQueue
    }

    private string? ResolveCurrentProjectRootForHistory()
        => _moddingCoordinator.ResolveCurrentProjectRootForHistory(
            ViewModel.ProjectSession.ProjectFolderPath,
            GetCurrentCacheFolderPath());

    internal Task OpenModdingHubCommandHandlerAsync()
        => OpenModdingHubCommandHandlerAsync(initialTabIndex: 0);

    internal async Task OpenModdingHubCommandHandlerAsync(int initialTabIndex)
    {
        if (IsWindowClosingOrClosed) return;
        var window = new ModdingHubWindow(_moddingCoordinator.CreateModdingHubViewModel(ResolveCurrentProjectRootForHistory(), initialTabIndex));
        if (IsVisible) await window.ShowDialog(this);
        else window.Show();
    }

    private async Task<AssetEditDispatchChoice> AskSaveNowOrQueueAsync(string dialogTitle, string assetLabel, string changeSummary)
        => await _moddingCoordinator.AskSaveNowOrQueueAsync(this, dialogTitle, assetLabel, changeSummary) switch
        {
            ModEditDispatchChoice.SaveImmediate => AssetEditDispatchChoice.SaveImmediate,
            ModEditDispatchChoice.AddToBatchQueue => AssetEditDispatchChoice.AddToBatchQueue,
            _ => AssetEditDispatchChoice.Cancel
        };

    private Task<ModBatchQueuedItem> EnqueueBatchEditAndNotifyAsync(
        string sourcePath, string? serializedEntryName, string assetType, string assetName,
        long pathId, string summary, BatchEditOperation operation, bool replaceExistingSameTarget = false)
        => _moddingCoordinator.EnqueueBatchEditAndNotifyAsync(
            this, sourcePath, serializedEntryName, assetType, assetName, pathId, summary, operation, replaceExistingSameTarget);

    private static string DescribeMaterialSpecSummary(MaterialEditSpec spec)
        => DockedEditorSessionCoordinator.DescribeMaterialSpecSummary(spec);

    internal Task EditSelectedMaterialCopyCommandHandlerAsync()
        => _editingCoordinator.EditSelectedMaterialCopyWorkflowAsync(this);

    private static string FormatEditedContainerKindLabel(
        bool isUnityFsBundle, string? containerSignature, bool isLegacyBundle, UnityFsCompressionMode compressionMode)
        => ModdingCoordinator.FormatEditedContainerKindLabel(isUnityFsBundle, containerSignature, isLegacyBundle, compressionMode);

    internal (AssetEditCapabilityAssessment Assessment, ContainerEditCapabilityMatrix? Matrix) EvaluateAssetEditCapability(
        AssetItem item, string sourcePath, ClassIDType classId, AssetEditCommandKind? commandKind)
        => _editingCoordinator.EvaluateAssetEditCapability(assetsManager, item, sourcePath, classId, commandKind);

    internal Task<bool> PrecheckAssetEditCapabilityAsync(
        AssetItem item, string sourcePath, ClassIDType classId, AssetEditCommandKind? commandKind, string dialogTitle)
        => _editingCoordinator.PrecheckAssetEditCapabilityAndNotifyAsync(this, item, sourcePath, classId, commandKind, dialogTitle);

    internal Task EditMaterialAssetItemAsync(AssetItem item)
        => _editingCoordinator.EditMaterialAssetItemWorkflowAsync(this, item);

    private MaterialTextureResolutionContext CreateMaterialTextureResolutionContext()
        => new(
            assetsManager, TryResolveExistingPath, ResolveLazyHandleSourcePath, ResolveSceneDependencyDiskPath,
            static sf => sf.SnapshotObjects(), LoadTexturePreviewThumbnail, TryLoadCachedTexturePreviewThumbnailByAssetId,
            MaxCachedPreviewTextureDimension);

    private void OpenDockedMaterialEditor(
        AssetItem item, Material resolvedMaterial, string sourcePath, string? serializedEntryName, string materialDisplayName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);
        var sourceFile = resolvedMaterial.assetsFile ?? item.SourceFile;
        var texContext = CreateMaterialTextureResolutionContext();
        var editorVm = _dockedEditorSessions.CreateAndBeginMaterialSession(
            item, resolvedMaterial, sourceFile, sourcePath, serializedEntryName, materialDisplayName, texContext);

        AttachScene3DSessionToMaterialEditor(editorVm, item, resolvedMaterial, sourcePath, serializedEntryName, materialDisplayName);
        StartMaterialEditorHistory(editorVm);
        editorVm.LivePreviewChanged += OnDockedMaterialEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedMaterialEditorRequestClose;

        if (RightTabControl != null && RightTabControl.SelectedIndex != 0) RightTabControl.SelectedIndex = 0;

        if (DockedEditorSessionCoordinator.ShouldOpenFallbackMaterialPreview(
                ViewModel.Scene3DPreview.IsSceneModeActive, GLPreviewControl?.IsVisible == true,
                GLPreviewControl?.IsMaterialPbrModeActive == true, PreviewSession.ActiveKind,
                PreviewSession.ShaderPreview.IsActive, ReferenceEquals(PreviewSession.ActiveAsset, item), resolvedMaterial.version))
        {
            PreviewMaterial(item, resolvedMaterial, forceInteractivePbrForLiveEdit: false);
        }

        MountDockedPanel(DockedMaterialEditorPanel, editorVm);
        ShowDockedEditorHost();
        StatusStripUpdate($"Editing Material '{materialDisplayName}' (docked live preview).");
        _dockedEditorSessions.StartMaterialTextureChoiceHydration(
            editorVm, resolvedMaterial, sourceFile, serializedEntryName, texContext,
            () => IsWindowClosingOrClosed,
            action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));

        if (DockedEditorSessionCoordinator.ShouldNotifyInitialMaterialLivePreview(_dockedMaterialSessionEdit, editorVm, out bool suppress))
        {
            bool prev = _suppressScene3DSessionCommit;
            if (suppress) _suppressScene3DSessionCommit = true;
            try { NotifyDockedMaterialEditorLivePreviewChanged(editorVm); }
            finally { _suppressScene3DSessionCommit = prev; }
        }
    }

    internal void CloseDockedMaterialEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        var sessionEdit = _dockedMaterialSessionEdit;
        _dockedMaterialSessionEdit = null;

        if (_dockedEditorSessions.CloseMaterialSession() is { } closingVm)
        {
            closingVm.LivePreviewChanged -= OnDockedMaterialEditorLivePreviewChanged;
            closingVm.RequestClose -= OnDockedMaterialEditorRequestClose;
            StopDockedEditorHistory(closingVm);
        }

        MountDockedPanel(DockedMaterialEditorPanel, null);
        if (updateHostVisibility) UpdateDockedEditorHostVisibility();

        if (sessionEdit != null)
        {
            if (!IsWindowClosingOrClosed) SyncScene3DSessionMaterialRenderer(sessionEdit);
            return;
        }
        if (restoreLivePreview) ClearDockedMaterialEditorLivePreview();
    }

    internal void ReapplyDockedMaterialEditorLivePreviewIfActive(AssetItem? assetItem = null)
    {
        var vm = _dockedEditorSessions.ActiveMaterialEditorVm;
        if (vm == null || !vm.LivePreviewEnabled || IsWindowClosingOrClosed) return;
        if (assetItem != null && !ReferenceEquals(_dockedEditorSessions.ActiveMaterialEditorItem, assetItem)) return;
        NotifyDockedMaterialEditorLivePreviewChanged(vm);
    }

    private void OnDockedMaterialEditorLivePreviewChanged()
    {
        var vm = _dockedEditorSessions.ActiveMaterialEditorVm;
        if (vm == null || IsWindowClosingOrClosed) return;
        NotifyDockedMaterialEditorLivePreviewChanged(vm);
        ObserveDockedEditorState(vm);
    }

    private void NotifyDockedMaterialEditorLivePreviewChanged(MaterialEditorViewModel vm)
    {
        if (TryHandleScene3DSessionMaterialSuppressed()) return;

        bool sceneSessionMode = _dockedMaterialSessionEdit != null && IsScene3DSessionEditingActive;
        if (!vm.LivePreviewEnabled && !sceneSessionMode)
        {
            ClearDockedMaterialEditorLivePreview();
            return;
        }

        if (GLPreviewControl == null || (!GLPreviewControl.IsUnifiedSceneRendererActive && !GLPreviewControl.IsVisible)) return;

        var liveOverride = _dockedEditorSessions.BuildMaterialLivePreviewOverride(
            vm, CreateMaterialTextureResolutionContext(), () => IsWindowClosingOrClosed,
            action => Dispatcher.UIThread.Post(action), NotifyDockedMaterialEditorLivePreviewChanged);

        if (TryCommitScene3DSessionMaterial(vm, liveOverride)) return;
        if (PreviewSession.ShaderPreview.IsActive && PreviewSession.ShaderPreview.ApplyLiveMaterialOverride(liveOverride)) return;
        GLPreviewControl.ApplyScene3DLiveMaterialOverride(liveOverride);
    }

    private void ClearDockedMaterialEditorLivePreview()
    {
        PreviewSession.ShaderPreview.ClearLiveMaterialOverride();
        GLPreviewControl?.ClearScene3DLiveMaterialOverrides();
    }

    private void OnDockedMaterialEditorRequestClose(bool confirmed)
        => _editingCoordinator.HandleMaterialEditorCloseRequest(this, confirmed);

    private bool TryResolveLocalTextureEditTarget(
        MaterialPendingLocalTextureEdit texEdit, SerializedFile? materialSourceFile,
        string materialSourcePath, string? materialSerializedEntryName,
        out string? diskPath, out string? serializedEntryName)
        => _moddingCoordinator.TryResolveLocalTextureEditTarget(
            assetsManager, texEdit, materialSourceFile, materialSourcePath, materialSerializedEntryName,
            TryResolveExistingPath, ResolveLazyHandleSourcePath, ResolveSceneDependencyDiskPath,
            out diskPath, out serializedEntryName);

    internal Task EditSelectedAudioClipCopyCommandHandlerAsync()
        => _editingCoordinator.EditSelectedAudioClipCopyWorkflowAsync(this);

    internal Task EditSelectedAnimationClipCopyCommandHandlerAsync()
        => _editingCoordinator.EditSelectedAnimationClipCopyWorkflowAsync(this);

    internal Task LoadExternalTypeTreeSchemaCommandHandlerAsync()
        => _moddingCoordinator.LoadExternalTypeTreeSchemaWorkflowAsync(this);

    internal Task CreateModPatchPackageCommandHandlerAsync()
        => _moddingCoordinator.CreateModPatchPackageWorkflowAsync(this);

    internal Task ApplyModPatchPackageCommandHandlerAsync()
        => _moddingCoordinator.ApplyModPatchPackageWorkflowAsync(this);

    internal Task RestoreModPatchPackageCommandHandlerAsync()
        => _moddingCoordinator.RestoreModPatchPackageWorkflowAsync(this);

    AssetsManager IModdingWorkflowHost.AssetsManager => assetsManager;
    IDialogService IModdingWorkflowHost.Dialogs => ViewModel.DialogService;
    bool IModdingWorkflowHost.IsUiVisible => IsVisible;
    bool IModdingWorkflowHost.IsShuttingDown => IsWindowClosingOrClosed;
    string? IModdingWorkflowHost.ProjectFolderPath => ViewModel.ProjectSession.ProjectFolderPath;
    string? IModdingWorkflowHost.CacheFolderPath => GetCurrentCacheFolderPath();
    void IModdingWorkflowHost.UpdateStatus(string text) => StatusStripUpdate(text);
    Task<string?> IModdingWorkflowHost.PickExportFolderAsync(string title) => PickExportFolderDialogAsync(title);
    Task<MessageBoxResult> IModdingWorkflowHost.ShowMessageBoxAsync(MessageBoxViewModel viewModel) => MessageBox.ShowDialogAsync(this, viewModel);
    Task<bool> IModdingWorkflowHost.ShowConfirmationAsync(string message, string title, string confirmLabel, string cancelLabel)
        => MessageBox.ShowConfirmationAsync(this, message, title: title, confirmLabel: confirmLabel, cancelLabel: cancelLabel);
    Task IModdingWorkflowHost.OpenModdingHubAsync(int initialTabIndex) => OpenModdingHubCommandHandlerAsync(initialTabIndex);
    string? IModdingWorkflowHost.FindMatchingAddressablesCatalog(string sourcePath) => TryFindMatchingAddressablesCatalog(sourcePath);

    bool IEditingWorkflowHost.OpenAfterExport => exportOptions.OpenAfterExport;
    Scene3DPreviewViewModel IEditingWorkflowHost.Scene3DPreview => ViewModel.Scene3DPreview;
    EditHistoryViewModel IEditingWorkflowHost.EditHistory => ViewModel.EditHistory;
    Scene3DSessionEditStore IEditingWorkflowHost.Scene3DSessionEdits => _scene3DSessionEdits;
    DockedEditorSessionCoordinator IEditingWorkflowHost.DockedSessions => _dockedEditorSessions;
    ModdingCoordinator IEditingWorkflowHost.Modding => _moddingCoordinator;
    Scene3DMaterialSessionEdit? IEditingWorkflowHost.ActiveMaterialSessionEdit => _dockedMaterialSessionEdit;
    Scene3DTransformSessionEdit? IEditingWorkflowHost.ActiveTransformSessionEdit => _dockedTransformSessionEdit;
    void IEditingWorkflowHost.SaveExportFolder(string path) => SaveExportFolder(path);
    void IEditingWorkflowHost.OpenFolder(string path) => OpenFolder(path);
    AssetItem? IEditingWorkflowHost.ResolveSingleSelectedAsset(ClassIDType expectedType) => ResolveSingleSelectedAsset(expectedType);
    SelectedMeshMaterialHint? IEditingWorkflowHost.GetSelectedMeshMaterialSlotHint() => SelectedMeshMaterialSlot is { } s
        ? new SelectedMeshMaterialHint(s.MaterialSourceFileName, s.MaterialPathId, s.MaterialName) : null;
    string? IEditingWorkflowHost.ResolveEditableSourceFilePath(AssetItem item) => ResolveEditableSourceFilePath(item);
    string? IEditingWorkflowHost.ResolveSceneDependencyDiskPath(string serializedFileName) => ResolveSceneDependencyDiskPath(serializedFileName);
    string? IEditingWorkflowHost.TryResolveExistingPath(string? path) => TryResolveExistingPath(path);
    string? IEditingWorkflowHost.ResolveLazyHandleSourcePath(AssetHandle handle) => ResolveLazyHandleSourcePath(handle);
    AssetHandle? IEditingWorkflowHost.TryFindIndexedHandle(string serializedFileName, long pathId) => TryFindIndexedHandle(serializedFileName, pathId);
    AssetItem? IEditingWorkflowHost.ResolveScene3DAssetItem(string? sourceFileName, long pathId, ClassIDType expectedType, string? fallbackName)
        => ResolveScene3DAssetItem(sourceFileName, pathId, expectedType, fallbackName);
    Task<AssetItem?> IEditingWorkflowHost.ResolveScene3DAssetItemAsync(string? sourceFileName, long pathId, ClassIDType expectedType, string? fallbackName)
        => ResolveScene3DAssetItemAsync(sourceFileName, pathId, expectedType, fallbackName);
    AssetItem? IEditingWorkflowHost.FindAssetItemByNameAndType(string name, ClassIDType type, string? preferredSourceFile, string? excludeUniqueId)
        => FindAssetItemByNameAndType(name, type, preferredSourceFile, excludeUniqueId);
    AssetStudio.Object? IEditingWorkflowHost.ResolveAssetForPreview(AssetItem item) => ResolveAssetForPreview(item);
    MaterialTextureResolutionContext IEditingWorkflowHost.CreateMaterialTextureResolutionContext() => CreateMaterialTextureResolutionContext();
    void IEditingWorkflowHost.OpenDockedMaterialEditor(AssetItem item, Material resolvedMaterial, string sourcePath, string? serializedEntryName, string materialDisplayName)
        => OpenDockedMaterialEditor(item, resolvedMaterial, sourcePath, serializedEntryName, materialDisplayName);
    void IEditingWorkflowHost.ShowMaterialEditorDialog(Material resolvedMaterial, IReadOnlyList<MaterialTextureChoice> availableTextures, string materialDisplayName)
        => new MaterialEditorDialog(new MaterialEditorViewModel(resolvedMaterial, availableTextures, materialDisplayName)).Show();
    void IEditingWorkflowHost.CloseDockedMonoBehaviourEditor() => CloseDockedMonoBehaviourEditor();
    void IEditingWorkflowHost.CloseDockedTexture2DEditor(bool restoreLivePreview) => CloseDockedTexture2DEditor(restoreLivePreview);
    void IEditingWorkflowHost.CloseDockedMeshEditor(bool restoreLivePreview) => CloseDockedMeshEditor(restoreLivePreview);
    void IEditingWorkflowHost.CloseDockedMaterialEditor(bool restoreLivePreview) => CloseDockedMaterialEditor(restoreLivePreview);
    void IEditingWorkflowHost.CloseDockedTransformEditor(bool restoreLivePreview) => CloseDockedTransformEditor(restoreLivePreview);
    void IEditingWorkflowHost.ForgetScene3DSessionAsset(Scene3DAssetSessionEdit? edit) => ForgetScene3DSessionAsset(edit);
    void IEditingWorkflowHost.ForgetScene3DSessionMaterial(Scene3DMaterialSessionEdit? edit) => ForgetScene3DSessionMaterial(edit);
    void IEditingWorkflowHost.ForgetScene3DSessionTransform(Scene3DTransformSessionEdit? edit) => ForgetScene3DSessionTransform(edit);
    void IEditingWorkflowHost.MarkScene3DSessionEntryQueued(Scene3DSessionEditEntry? entry, IEnumerable<string> batchItemIds) => MarkScene3DSessionEntryQueued(entry, batchItemIds);
    Task IEditingWorkflowHost.EditMeshCopyForItemAsync(AssetItem item) => EditMeshCopyForItemAsync(item);
    Task IEditingWorkflowHost.EditTexture2DCopyForItemAsync(AssetItem item) => EditTexture2DCopyForItemAsync(item);
    Task IEditingWorkflowHost.EditMonoBehaviourCopyForItemAsync(AssetItem item) => EditMonoBehaviourCopyForItemAsync(item);
    void IEditingWorkflowHost.RefreshActiveEditHistory() => RefreshActiveEditHistory();
    void IEditingWorkflowHost.UpdateSelectedItemEditBadge() => UpdateSelectedItemEditBadge();
    void IEditingWorkflowHost.OnScene3DSessionAssetStateApplied(Scene3DAssetSessionEdit edit, bool fromHistory) => OnScene3DSessionAssetStateApplied(edit, fromHistory);
}
