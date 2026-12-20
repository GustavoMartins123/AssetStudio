#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly Scene3DSessionEditStore _scene3DSessionEdits = new();
    private bool _scene3DSessionHooksAttached;
    private bool _suppressScene3DSessionCommit;
    private bool _scene3DLeavePromptActive;
    private Scene3DTransformSessionEdit? _dockedTransformSessionEdit;
    private Scene3DMaterialSessionEdit? _dockedMaterialSessionEdit;

    private int _scene3DTransformEditRequestVersion;

    private bool IsScene3DSessionEditingActive =>
        ViewModel.Scene3DPreview.IsSceneModeActive && GLPreviewControl != null;

    private void RetargetOpenTransformEditor(Scene3DRenderItem item)
    {
        var vm = _dockedTransformEditorVm;
        if (vm == null
            || item == null
            || item.GameObjectPathId == 0
            || !IsScene3DSessionEditingActive
            || GLPreviewControl.IsTransformGizmoDragging)
        {
            return;
        }

        string itemFile = !string.IsNullOrWhiteSpace(item.SourceFileName) ? item.SourceFileName : vm.SourceFileName;
        if (Scene3DEditKey.Create(itemFile, item.GameObjectPathId) == Scene3DEditKey.Create(vm.SourceFileName, vm.GameObjectPathId))
        {
            return;
        }

        _ = EditScene3DTransformAsync(item);
    }

    private void InitializeScene3DSessionEditHooks()
    {
        if (_scene3DSessionHooksAttached)
        {
            return;
        }

        _scene3DSessionHooksAttached = true;
        _scene3DSessionEdits.Changed += OnScene3DSessionEditsChanged;
        _scene3DSessionEdits.TransformStateApplied += OnScene3DSessionTransformStateApplied;
        _scene3DSessionEdits.MaterialStateApplied += OnScene3DSessionMaterialStateApplied;
        ViewModel.Scene3DPreview.QueueAllEditsRequested += () => _ = QueueAllScene3DSessionEditsAsync(promptToOpenHub: true);
        ViewModel.Scene3DPreview.LeaveSceneGuardAsync = ConfirmLeaveScene3DSessionAsync;
        AddHandler(KeyDownEvent, OnScene3DSessionKeyDown, RoutingStrategies.Tunnel);
        InitializeEditHistoryHooks();
    }

    private void OnScene3DSessionEditsChanged()
    {
        ViewModel.Scene3DPreview.PendingEditCount = _scene3DSessionEdits.PendingCount;
        ViewModel.Scene3DPreview.QueuedEditCount = _scene3DSessionEdits.QueuedCount;
        UpdateSelectedItemEditBadge();
    }

    private void OnScene3DSessionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled
            || e.Key != Key.Z
            || (e.KeyModifiers & KeyModifiers.Control) == 0
            || (e.KeyModifiers & KeyModifiers.Alt) != 0
            || !ViewModel.EditHistory.IsAvailable
            || FocusManager?.GetFocusedElement() is TextBox)
        {
            return;
        }

        e.Handled = true;
        if (IsScene3DSessionEditingActive && GLPreviewControl.IsTransformGizmoDragging)
        {
            return;
        }

        if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            ViewModel.EditHistory.Redo();
        }
        else
        {
            ViewModel.EditHistory.Undo();
        }
    }

    private void ResetScene3DSessionEdits(bool stopShaderView = true)
    {
        StopScene3DAnimation();
        if (stopShaderView)
        {
            ResetScene3DShaderViewForNewScene();
        }
        _dockedTransformSessionEdit = null;
        _dockedMaterialSessionEdit = null;
        _dockedAssetSessionEdit = null;
        _scene3DSessionEdits.Clear();
        ViewModel.Scene3DPreview.PendingEditCount = 0;
        ViewModel.Scene3DPreview.QueuedEditCount = 0;
        ViewModel.Scene3DPreview.SelectedItemEditBadge = string.Empty;
        RefreshActiveEditHistory();
    }

    private void ResetScene3DShaderViewForNewScene()
    {
        StopScene3DShaderView();
    }

    private void DiscardScene3DSessionEdits()
    {
        CloseAllDockedEditors(restoreLivePreview: true);
        ResetScene3DSessionEdits(stopShaderView: false);
        GLPreviewControl?.ClearScene3DLiveTransformOverrides();
        GLPreviewControl?.ClearScene3DSessionMaterialOverrides();
        GLPreviewControl?.ClearScene3DSessionAssetOverrides();
    }

    private static Scene3DTransformEditState CreateTransformEditState(SceneTransformEditorViewModel vm)
        => new(vm.CurrentLocalPosition, vm.CurrentLocalRotation, vm.CurrentLocalScale, vm.IsActive, vm.Layer);

    private void AttachScene3DSessionToTransformEditor(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName,
        System.Numerics.Vector3 initialLocalPos,
        System.Numerics.Quaternion initialLocalRot,
        System.Numerics.Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer)
    {
        _dockedTransformSessionEdit = null;
        if (!IsScene3DSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        var edit = _scene3DSessionEdits.GetOrAddTransform(
            vm.ObjectName,
            vm.SourceFileName,
            vm.GameObjectPathId,
            vm.TransformPathId,
            sourcePath,
            serializedEntryName,
            vm.ParentWorldMatrixLH,
            new Scene3DTransformEditState(initialLocalPos, initialLocalRot, initialLocalScale, initialIsActive, Math.Clamp(initialLayer, 0, 31)));
        _dockedTransformSessionEdit = edit;
        _scene3DSessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }
    }

    private void ApplyTransformStateToEditor(SceneTransformEditorViewModel vm, Scene3DTransformEditState state)
    {
        bool previous = _suppressScene3DSessionCommit;
        _suppressScene3DSessionCommit = true;
        try
        {
            vm.ApplyFromGizmo(state.LocalPosition, state.LocalRotation, state.LocalScale);
            vm.IsActive = state.IsActive;
            vm.Layer = state.Layer;
        }
        finally
        {
            _suppressScene3DSessionCommit = previous;
        }
    }

    private bool TryHandleScene3DSessionTransformLivePreview(SceneTransformEditorViewModel vm)
    {
        var edit = _dockedTransformSessionEdit;
        if (edit == null || !IsScene3DSessionEditingActive)
        {
            return false;
        }

        if (!_suppressScene3DSessionCommit)
        {
            _scene3DSessionEdits.CommitTransformState(edit, CreateTransformEditState(vm));
        }

        SyncScene3DSessionTransformRenderer(edit);
        return true;
    }

    private void SyncScene3DSessionTransformRenderer(Scene3DTransformSessionEdit edit)
    {
        if (GLPreviewControl == null)
        {
            return;
        }

        var openVm = _dockedTransformEditorVm;
        bool editorShowsOriginal = openVm != null
            && ReferenceEquals(_dockedTransformSessionEdit, edit)
            && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified)
        {
            GLPreviewControl.ApplyScene3DLiveTransformOverride(new Scene3DLiveTransformOverride(
                edit.SourceFileName,
                edit.GameObjectPathId,
                edit.ComputeWorldMatrixRH(),
                edit.Current.IsActive));
        }
        else
        {
            GLPreviewControl.RemoveScene3DLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
        }

        if (openVm != null && ReferenceEquals(_dockedTransformSessionEdit, edit) && !GLPreviewControl.IsTransformGizmoDragging)
        {
            SyncDockedTransformGizmo();
        }
    }

    private void OnScene3DSessionTransformStateApplied(Scene3DTransformSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _dockedTransformEditorVm is { } vm && ReferenceEquals(_dockedTransformSessionEdit, edit))
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }

        SyncScene3DSessionTransformRenderer(edit);
    }

    private void ForgetScene3DSessionTransform(Scene3DTransformSessionEdit? edit)
    {
        if (edit == null)
        {
            return;
        }

        if (ReferenceEquals(_dockedTransformSessionEdit, edit))
        {
            _dockedTransformSessionEdit = null;
        }

        _scene3DSessionEdits.RemoveTransform(edit);
        GLPreviewControl?.RemoveScene3DLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
    }

    private void AttachScene3DSessionToMaterialEditor(
        MaterialEditorViewModel vm,
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName)
    {
        _dockedMaterialSessionEdit = null;
        if (!IsScene3DSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        var sourceFile = resolvedMaterial.assetsFile ?? item.SourceFile;
        string keyFileName = serializedEntryName ?? sourceFile?.fileName ?? string.Empty;
        var edit = _scene3DSessionEdits.GetOrAddMaterial(
            materialDisplayName,
            keyFileName,
            item.PathID,
            sourcePath,
            item,
            resolvedMaterial);
        _dockedMaterialSessionEdit = edit;
        _scene3DSessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }
    }

    private void ApplyMaterialStateToEditor(MaterialEditorViewModel vm, Scene3DMaterialEditState state)
    {
        bool previous = _suppressScene3DSessionCommit;
        _suppressScene3DSessionCommit = true;
        try
        {
            vm.ResetAll();
            if (state.Spec != null)
            {
                vm.ApplySpec(state.Spec);
            }

            foreach (var local in state.LocalTextureEdits)
            {
                foreach (var row in vm.Textures)
                {
                    if (string.Equals(row.PropertyName, local.SlotPropertyName, StringComparison.Ordinal))
                    {
                        row.SetLocalReplacementImage(local.LocalImageFilePath, null, local.ImageWidth, local.ImageHeight);
                        break;
                    }
                }
            }
        }
        finally
        {
            _suppressScene3DSessionCommit = previous;
        }
    }

    private bool TryHandleScene3DSessionMaterialSuppressed()
    {
        var edit = _dockedMaterialSessionEdit;
        if (edit == null || !_suppressScene3DSessionCommit || !IsScene3DSessionEditingActive)
        {
            return false;
        }

        SyncScene3DSessionMaterialRenderer(edit);
        return true;
    }

    private bool TryCommitScene3DSessionMaterial(MaterialEditorViewModel vm, MaterialLivePreviewOverride liveOverride)
    {
        var edit = _dockedMaterialSessionEdit;
        if (edit == null || !IsScene3DSessionEditingActive)
        {
            return false;
        }

        if (!_suppressScene3DSessionCommit)
        {
            var state = new Scene3DMaterialEditState(
                vm.BuildEditSpec(),
                vm.GetPendingLocalTextureReplacements(),
                liveOverride);
            _scene3DSessionEdits.CommitMaterialState(edit, state);
        }

        SyncScene3DSessionMaterialRenderer(edit);
        return true;
    }

    private void SyncScene3DSessionMaterialRenderer(Scene3DMaterialSessionEdit edit)
    {
        if (GLPreviewControl == null)
        {
            return;
        }

        var openVm = _dockedMaterialEditorVm;
        bool editorShowsOriginal = openVm != null
            && ReferenceEquals(_dockedMaterialSessionEdit, edit)
            && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified && edit.Current.LiveOverride != null)
        {
            GLPreviewControl.SetScene3DSessionMaterialOverride(edit.Current.LiveOverride);
        }
        else
        {
            GLPreviewControl.RemoveScene3DSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
        }
    }

    private void OnScene3DSessionMaterialStateApplied(Scene3DMaterialSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _dockedMaterialEditorVm is { } vm && ReferenceEquals(_dockedMaterialSessionEdit, edit))
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }

        SyncScene3DSessionMaterialRenderer(edit);
    }

    private void ForgetScene3DSessionMaterial(Scene3DMaterialSessionEdit? edit)
    {
        if (edit == null)
        {
            return;
        }

        if (ReferenceEquals(_dockedMaterialSessionEdit, edit))
        {
            _dockedMaterialSessionEdit = null;
        }

        _scene3DSessionEdits.RemoveMaterial(edit);
        GLPreviewControl?.RemoveScene3DSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
    }

    private async Task<bool> ConfirmLeaveScene3DSessionAsync()
    {
        if (!_scene3DSessionEdits.HasPendingEdits)
        {
            return true;
        }

        if (!IsVisible || IsWindowClosingOrClosed)
        {
            DiscardScene3DSessionEdits();
            return true;
        }

        int count = _scene3DSessionEdits.PendingCount;
        string prompt = count == 1
            ? "This scene has 1 edit that was not sent to the Batch Queue yet.\n\nWhat do you want to do with it?"
            : $"This scene has {count} edits that were not sent to the Batch Queue yet.\n\nWhat do you want to do with them?";

        var dialogVm = new MessageBoxViewModel(
            message: prompt,
            title: "Unsaved Scene Edits",
            variant: MessageBoxVariant.RiskyLoad,
            primaryButtonLabel: "Send to Batch Queue",
            secondaryButtonLabel: "Discard",
            cancelButtonLabel: "Cancel",
            showCopyButton: false,
            useMonospaceLines: false,
            isPrimaryBold: true,
            dialogWidth: 520,
            dialogHeight: 200,
            dialogMinWidth: 440,
            dialogMinHeight: 180,
            canResize: false);

        var result = await MessageBox.ShowDialogAsync(this, dialogVm);
        switch (result)
        {
            case MessageBoxResult.Primary:
                return await QueueAllScene3DSessionEditsAsync(promptToOpenHub: false);
            case MessageBoxResult.Secondary:
                DiscardScene3DSessionEdits();
                StatusStripUpdate("Discarded unsaved scene edits.");
                return true;
            default:
                return false;
        }
    }

    private bool DeferUntilScene3DSessionResolved(Action continuation)
    {
        if (!IsScene3DSessionEditingActive || !_scene3DSessionEdits.HasPendingEdits)
        {
            return false;
        }

        if (_scene3DLeavePromptActive)
        {
            return true;
        }

        _scene3DLeavePromptActive = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (await ConfirmLeaveScene3DSessionAsync() && !IsWindowClosingOrClosed)
                {
                    continuation();
                }
            }
            finally
            {
                _scene3DLeavePromptActive = false;
            }
        });
        return true;
    }

    private async Task<bool> QueueAllScene3DSessionEditsAsync(bool promptToOpenHub)
    {
        if (!_scene3DSessionEdits.HasPendingEdits)
        {
            return true;
        }

        CloseAllDockedEditors(restoreLivePreview: true);

        string? projectRoot = ResolveCurrentProjectRootForHistory();
        var staged = new List<(Scene3DSessionEditEntry Entry, List<ModBatchQueuedItem> Items)>();
        var reverted = new List<Scene3DSessionEditEntry>();

        try
        {
            foreach (var entry in _scene3DSessionEdits.AllEntries.ToArray())
            {
                if (!entry.IsPending)
                {
                    continue;
                }

                if (!entry.IsModified)
                {
                    reverted.Add(entry);
                    continue;
                }

                var items = await BuildScene3DSessionQueueItemsAsync(entry, projectRoot);
                if (items == null)
                {
                    return false;
                }

                if (items.Count > 0)
                {
                    staged.Add((entry, items));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error preparing scene edits for the Batch Queue", ex);
            await ViewModel.DialogService.ShowErrorAsync("Send Scene Edits to Batch Queue", ex.Message);
            return false;
        }

        foreach (var entry in reverted)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                ModBatchQueueService.Default.Remove(id);
            }

            switch (entry)
            {
                case Scene3DTransformSessionEdit transform:
                    ForgetScene3DSessionTransform(transform);
                    break;
                case Scene3DMaterialSessionEdit material:
                    ForgetScene3DSessionMaterial(material);
                    break;
                case Scene3DAssetSessionEdit asset:
                    ForgetScene3DSessionAsset(asset);
                    break;
            }
        }

        int stagedCount = 0;
        foreach (var (entry, items) in staged)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                ModBatchQueueService.Default.Remove(id);
            }

            var ids = new List<string>(items.Count);
            foreach (var item in items)
            {
                ids.Add(ModBatchQueueService.Default.Enqueue(item, replaceExistingSameTarget: true).Id);
            }

            _scene3DSessionEdits.MarkQueued(entry, ids);
            stagedCount += items.Count;
        }

        _scene3DSessionEdits.CompleteQueueRound();

        int totalQueued = ModBatchQueueService.Default.Count;
        int distinctFiles = ModBatchQueueService.Default.GroupBySourceFile().Count;
        StatusStripUpdate($"Queued {stagedCount} edit(s) from {staged.Count} scene object(s) or asset(s) ({totalQueued} total across {distinctFiles} file(s)). They stay visible in the scene and are marked as in the queue.");

        if (promptToOpenHub && IsVisible)
        {
            bool openHub = await MessageBox.ShowConfirmationAsync(
                this,
                $"Sent {stagedCount} edit(s) from this scene to the Batch Queue.\n\n" +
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

        return true;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildScene3DSessionQueueItemsAsync(Scene3DSessionEditEntry entry, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>();
        switch (entry)
        {
            case Scene3DTransformSessionEdit edit:
            {
                string? catalogPath = TryFindMatchingAddressablesCatalog(edit.SourcePath);
                var trSpec = edit.BuildTransformSpec();
                if (trSpec != null)
                {
                    items.Add(ModBatchQueuedItem.Create(
                        sourceFilePath: edit.SourcePath,
                        serializedEntryName: edit.SerializedEntryName,
                        assetType: "Transform",
                        assetName: edit.ObjectName,
                        pathId: edit.TransformPathId,
                        summary: DescribeTransformSpecSummary(trSpec),
                        operation: new BatchTransformEdit(edit.SerializedEntryName, edit.TransformPathId, trSpec),
                        projectRoot: projectRoot,
                        catalogPath: catalogPath));
                }

                var goSpec = edit.BuildGameObjectSpec();
                if (goSpec != null)
                {
                    items.Add(ModBatchQueuedItem.Create(
                        sourceFilePath: edit.SourcePath,
                        serializedEntryName: edit.SerializedEntryName,
                        assetType: "GameObject",
                        assetName: edit.ObjectName,
                        pathId: edit.GameObjectPathId,
                        summary: DescribeGameObjectSpecSummary(goSpec),
                        operation: new BatchGameObjectEdit(edit.SerializedEntryName, edit.GameObjectPathId, goSpec),
                        projectRoot: projectRoot,
                        catalogPath: catalogPath));
                }
                break;
            }
            case Scene3DMaterialSessionEdit edit:
            {
                var spec = edit.Current.Spec;
                if (spec != null)
                {
                    items.Add(ModBatchQueuedItem.Create(
                        sourceFilePath: edit.SourcePath,
                        serializedEntryName: edit.SerializedEntryName,
                        assetType: "Material",
                        assetName: edit.DisplayName,
                        pathId: edit.MaterialPathId,
                        summary: DescribeMaterialSpecSummary(spec),
                        operation: new BatchMaterialEdit(edit.SerializedEntryName, edit.MaterialPathId, spec),
                        projectRoot: projectRoot,
                        catalogPath: TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                }

                foreach (var texEdit in edit.Current.LocalTextureEdits)
                {
                    if (string.IsNullOrWhiteSpace(texEdit.LocalImageFilePath) || !File.Exists(texEdit.LocalImageFilePath))
                    {
                        await ViewModel.DialogService.ShowErrorAsync(
                            "Send Scene Edits to Batch Queue",
                            $"Replacement image file for slot '{texEdit.SlotPropertyName}' of Material '{edit.DisplayName}' was not found:\n{texEdit.LocalImageFilePath}");
                        return null;
                    }

                    if (!TryResolveLocalTextureEditTarget(
                            texEdit,
                            edit.Material?.assetsFile ?? edit.Item.SourceFile,
                            edit.SourcePath,
                            edit.SerializedEntryName,
                            out string? targetDiskPath,
                            out string? targetSerializedEntry)
                        || string.IsNullOrWhiteSpace(targetDiskPath)
                        || !File.Exists(targetDiskPath))
                    {
                        await ViewModel.DialogService.ShowErrorAsync(
                            "Send Scene Edits to Batch Queue",
                            $"Could not locate the source file on disk for Texture2D '{texEdit.TargetTextureName}' " +
                            $"(slot {texEdit.SlotPropertyName} of Material '{edit.DisplayName}').");
                        return null;
                    }

                    var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                        texEdit.LocalImageFilePath,
                        generateMipmaps: true,
                        writeToStreamedResS: null));
                    items.Add(ModBatchQueuedItem.Create(
                        sourceFilePath: targetDiskPath,
                        serializedEntryName: targetSerializedEntry,
                        assetType: "Texture2D",
                        assetName: texEdit.TargetTextureName,
                        pathId: texEdit.TargetPathId,
                        summary: DescribeTextureQueueSummary(texSpec, texEdit.LocalImageFilePath, texEdit.SlotPropertyName),
                        operation: new BatchTexture2DEdit(targetSerializedEntry, texEdit.TargetPathId, texSpec),
                        projectRoot: projectRoot,
                        catalogPath: TryFindMatchingAddressablesCatalog(targetDiskPath)));
                }
                break;
            }
            case Scene3DAssetSessionEdit { Current: Scene3DTextureEditState texture } edit when !texture.IsEmpty:
            {
                string path = texture.ReplacementFilePath!;
                if (!File.Exists(path))
                {
                    await ViewModel.DialogService.ShowErrorAsync(
                        "Send Scene Edits to Batch Queue",
                        $"Replacement image for Texture2D '{edit.DisplayName}' was not found:\n{path}");
                    return null;
                }

                var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                    path,
                    generateMipmaps: texture.GenerateMipmaps,
                    writeToStreamedResS: null));
                items.Add(ModBatchQueuedItem.Create(
                    sourceFilePath: edit.SourcePath,
                    serializedEntryName: edit.SerializedEntryName,
                    assetType: "Texture2D",
                    assetName: edit.DisplayName,
                    pathId: edit.PathId,
                    summary: DescribeTextureQueueSummary(texSpec, path, null),
                    operation: new BatchTexture2DEdit(edit.SerializedEntryName, edit.PathId, texSpec),
                    projectRoot: projectRoot,
                    catalogPath: TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DAssetSessionEdit { Current: Scene3DMeshEditState mesh } edit when !mesh.IsEmpty:
            {
                var spec = mesh.Spec!;
                items.Add(ModBatchQueuedItem.Create(
                    sourceFilePath: edit.SourcePath,
                    serializedEntryName: edit.SerializedEntryName,
                    assetType: "Mesh",
                    assetName: edit.DisplayName,
                    pathId: edit.PathId,
                    summary: string.Create(
                        CultureInfo.InvariantCulture,
                        $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(mesh.ReplacementFilePath)})"),
                    operation: new BatchMeshEdit(edit.SerializedEntryName, edit.PathId, spec),
                    projectRoot: projectRoot,
                    catalogPath: TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DAssetSessionEdit { Current: Scene3DMonoBehaviourEditState mb } edit when !mb.IsEmpty:
            {
                items.Add(ModBatchQueuedItem.Create(
                    sourceFilePath: edit.SourcePath,
                    serializedEntryName: edit.SerializedEntryName,
                    assetType: "MonoBehaviour",
                    assetName: edit.DisplayName,
                    pathId: edit.PathId,
                    summary: string.Create(CultureInfo.InvariantCulture, $"{mb.Patches.Count} field patch(es)"),
                    operation: new BatchMonoBehaviourEdit(edit.SerializedEntryName, edit.PathId, mb.Patches, edit.Context as TypeTree),
                    projectRoot: projectRoot,
                    catalogPath: TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
        }

        return items;
    }

    private static string DescribeTextureQueueSummary(Texture2DReplacementSpec texSpec, string imagePath, string? slotName)
        => string.IsNullOrWhiteSpace(slotName)
            ? string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)})")
            : string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)}) [{slotName}]");
}
