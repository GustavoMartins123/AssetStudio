#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

internal enum Scene3DLeavePromptChoice
{
    SendToBatchQueue = 0,
    Discard = 1,
    Cancel = 2
}

internal sealed record Scene3DSnapshotBuildRequest(
    GameObjectNode? SceneRoot,
    GameObjectNode? PreviewTargetNode,
    LazySceneDescriptor? Descriptor,
    string Title,
    bool EntireScene,
    int ReportedRenderers,
    string InitialCountHint,
    IReadOnlyList<SerializedFile> LoadedFilesSnapshot,
    string? CacheFolder,
    ProjectScanResult? ScanResultForCache,
    bool HasCacheFolder,
    string? ProjectRoot,
    string? SceneCacheKey,
    bool CanUseFullScene3DCache);

internal sealed record Scene3DSnapshotBuildResult(
    Scene3DPreviewSnapshot? Snapshot,
    bool LoadedFromCache,
    bool UseStreamingGpuUpload,
    string? CacheSignature);

internal sealed class Scene3DCoordinator : IDisposable
{
    public SceneAnimationController Animation { get; }
    public SceneSnapshotBuilder Snapshots { get; }
    public SceneMaterialResolver Materials { get; }
    public SceneAssetStreamer Streaming { get; }
    public SceneTextureStreamer Textures { get; }

    private readonly Scene3DSessionState _state;
    private readonly IScene3DHost _host;

    public Scene3DCoordinator(Scene3DSessionState state, IScene3DHost host)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(host);
        _state = state;
        _host = host;
        Animation = new SceneAnimationController(state.Animation, host);
        Snapshots = new SceneSnapshotBuilder(host);
        Materials = new SceneMaterialResolver(host);
        Textures = new SceneTextureStreamer(host);
        Streaming = new SceneAssetStreamer(state.Streams, host, Textures);
    }

    public Scene3DSessionState State => _state;

    public bool IsSessionEditingActive => _host.IsSceneModeActive && _host.IsViewportAvailable;

    public bool IsSuspendedForHiddenTab => _state.Streams.IsSuspendedForHiddenTab;

    public bool IsStreamingActive => _state.Streams.IsAnyStreamingActive;

    public void SuspendForHiddenTab()
    {
        _state.Streams.IsSuspendedForHiddenTab = true;
        _state.Streams.CancelPendingPreview();
        if (_host.Scene3DPreview.IsLoading)
        {
            _host.Scene3DPreview.EndLoading();
        }
    }

    public void ResumeAfterHiddenTab()
    {
        _state.Streams.IsSuspendedForHiddenTab = false;
    }

    public void CancelPendingPreview() => _state.Streams.CancelPendingPreview();

    private bool IsExecutionTokenCurrent(ExecutionContextToken captured)
    {
        if (captured.IsEmpty)
        {
            return true;
        }

        var current = _host.CaptureExecutionContextToken();
        if (current.IsEmpty)
        {
            return false;
        }

        return captured.HasTab
            ? ExecutionContextValidator.IsTabCurrent(captured, current)
            : ExecutionContextValidator.IsSessionCurrent(captured, current);
    }

    public void OnSessionEditsChanged()
    {
        _host.Scene3DPreview.PendingEditCount = _state.SessionEdits.PendingCount;
        _host.Scene3DPreview.QueuedEditCount = _state.SessionEdits.QueuedCount;
        _host.UpdateSelectedItemEditBadge();
    }

    public void ResetSessionEdits(bool stopShaderView = true)
    {
        Animation.StopAnimation();
        if (stopShaderView)
        {
            _host.StopShaderView();
        }
        _state.DockedTransformSessionEdit = null;
        _state.DockedMaterialSessionEdit = null;
        _host.ClearDockedAssetSessionEdit();
        _state.SessionEdits.Clear();
        _host.Scene3DPreview.PendingEditCount = 0;
        _host.Scene3DPreview.QueuedEditCount = 0;
        _host.Scene3DPreview.SelectedItemEditBadge = string.Empty;
        _host.RefreshActiveEditHistory();
    }

    public void DiscardSessionEdits()
    {
        _host.CloseAllDockedEditors(restoreLivePreview: true);
        ResetSessionEdits(stopShaderView: false);
        _host.ClearAllViewportOverrides();
    }

    public static Scene3DTransformEditState CreateTransformEditState(SceneTransformEditorViewModel vm) =>
        new(vm.CurrentLocalPosition, vm.CurrentLocalRotation, vm.CurrentLocalScale, vm.IsActive, vm.Layer);

    public void AttachSessionToTransformEditor(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName,
        Vector3 initialLocalPos,
        Quaternion initialLocalRot,
        Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer)
    {
        _state.DockedTransformSessionEdit = null;
        if (!IsSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath)) return;

        var edit = _state.SessionEdits.GetOrAddTransform(
            vm.ObjectName, vm.SourceFileName, vm.GameObjectPathId, vm.TransformPathId,
            sourcePath, serializedEntryName, vm.ParentWorldMatrixLH,
            new Scene3DTransformEditState(initialLocalPos, initialLocalRot, initialLocalScale, initialIsActive, Math.Clamp(initialLayer, 0, 31)));
        _state.DockedTransformSessionEdit = edit;
        _state.SessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }
    }

    public void ApplyTransformStateToEditor(SceneTransformEditorViewModel vm, Scene3DTransformEditState state)
    {
        bool previous = _state.SuppressSessionCommit;
        _state.SuppressSessionCommit = true;
        try
        {
            vm.ApplyFromGizmo(state.LocalPosition, state.LocalRotation, state.LocalScale);
            vm.IsActive = state.IsActive;
            vm.Layer = state.Layer;
        }
        finally
        {
            _state.SuppressSessionCommit = previous;
        }
    }

    public bool TryHandleTransformLivePreview(SceneTransformEditorViewModel vm)
    {
        var edit = _state.DockedTransformSessionEdit;
        if (edit == null || !IsSessionEditingActive) return false;

        if (!_state.SuppressSessionCommit)
        {
            _state.SessionEdits.CommitTransformState(edit, CreateTransformEditState(vm));
        }

        SyncTransformRenderer(edit);
        return true;
    }

    public void SyncTransformRenderer(Scene3DTransformSessionEdit edit)
    {
        if (!_host.IsViewportAvailable) return;

        var openVm = _host.DockedTransformEditorVm;
        bool editorShowsOriginal = openVm != null && ReferenceEquals(_state.DockedTransformSessionEdit, edit) && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified)
        {
            _host.ApplyLiveTransformOverride(new Scene3DLiveTransformOverride(
                edit.SourceFileName, edit.GameObjectPathId, edit.ComputeWorldMatrixRH(), edit.Current.IsActive));
        }
        else
        {
            _host.RemoveLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
        }

        if (openVm != null && ReferenceEquals(_state.DockedTransformSessionEdit, edit) && !_host.IsTransformGizmoDragging)
        {
            _host.SyncDockedTransformGizmo();
        }
    }

    public void OnTransformStateApplied(Scene3DTransformSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _host.DockedTransformEditorVm is { } vm && ReferenceEquals(_state.DockedTransformSessionEdit, edit))
        {
            ApplyTransformStateToEditor(vm, edit.Current);
        }

        SyncTransformRenderer(edit);
    }

    public void ForgetTransform(Scene3DTransformSessionEdit? edit)
    {
        if (edit == null) return;
        if (ReferenceEquals(_state.DockedTransformSessionEdit, edit)) _state.DockedTransformSessionEdit = null;
        _state.SessionEdits.RemoveTransform(edit);
        _host.RemoveLiveTransformOverride(edit.SourceFileName, edit.GameObjectPathId);
    }

    public void AttachSessionToMaterialEditor(
        MaterialEditorViewModel vm,
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName)
    {
        _state.DockedMaterialSessionEdit = null;
        if (!IsSessionEditingActive || string.IsNullOrWhiteSpace(sourcePath)) return;

        var sourceFile = resolvedMaterial.assetsFile ?? item.SourceFile;
        string keyFileName = serializedEntryName ?? sourceFile?.fileName ?? string.Empty;
        var edit = _state.SessionEdits.GetOrAddMaterial(
            materialDisplayName, keyFileName, item.PathID, sourcePath, item, resolvedMaterial);
        _state.DockedMaterialSessionEdit = edit;
        _state.SessionEdits.BreakUndoMerge();
        if (edit.IsModified)
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }
    }

    public void ApplyMaterialStateToEditor(MaterialEditorViewModel vm, Scene3DMaterialEditState state)
    {
        bool previous = _state.SuppressSessionCommit;
        _state.SuppressSessionCommit = true;
        try
        {
            vm.ResetAll();
            if (state.Spec != null) vm.ApplySpec(state.Spec);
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
            _state.SuppressSessionCommit = previous;
        }
    }

    public bool TryHandleMaterialSuppressed()
    {
        var edit = _state.DockedMaterialSessionEdit;
        if (edit == null || !_state.SuppressSessionCommit || !IsSessionEditingActive) return false;
        SyncMaterialRenderer(edit);
        return true;
    }

    public bool TryCommitMaterial(MaterialEditorViewModel vm, MaterialLivePreviewOverride liveOverride)
    {
        var edit = _state.DockedMaterialSessionEdit;
        if (edit == null || !IsSessionEditingActive) return false;

        if (!_state.SuppressSessionCommit)
        {
            var state = new Scene3DMaterialEditState(vm.BuildEditSpec(), vm.GetPendingLocalTextureReplacements(), liveOverride);
            _state.SessionEdits.CommitMaterialState(edit, state);
        }

        SyncMaterialRenderer(edit);
        return true;
    }

    public void SyncMaterialRenderer(Scene3DMaterialSessionEdit edit)
    {
        if (!_host.IsViewportAvailable) return;

        var openVm = _host.DockedMaterialEditorVm;
        bool editorShowsOriginal = openVm != null && ReferenceEquals(_state.DockedMaterialSessionEdit, edit) && !openVm.LivePreviewEnabled;

        if (!editorShowsOriginal && edit.IsModified && edit.Current.LiveOverride != null)
        {
            _host.SetSessionMaterialOverride(edit.Current.LiveOverride);
        }
        else
        {
            _host.RemoveSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
        }
    }

    public void OnMaterialStateApplied(Scene3DMaterialSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && _host.DockedMaterialEditorVm is { } vm && ReferenceEquals(_state.DockedMaterialSessionEdit, edit))
        {
            ApplyMaterialStateToEditor(vm, edit.Current);
        }

        SyncMaterialRenderer(edit);
    }

    public void ForgetMaterial(Scene3DMaterialSessionEdit? edit)
    {
        if (edit == null) return;
        if (ReferenceEquals(_state.DockedMaterialSessionEdit, edit)) _state.DockedMaterialSessionEdit = null;
        _state.SessionEdits.RemoveMaterial(edit);
        _host.RemoveSessionMaterialOverride(edit.Key.FileName, edit.Key.PathId);
    }

    public async Task<bool> ConfirmLeaveSessionAsync()
    {
        if (!_state.SessionEdits.HasPendingEdits) return true;

        if (!_host.IsWindowVisible || _host.IsClosingOrClosed)
        {
            DiscardSessionEdits();
            return true;
        }

        var choice = await _host.ShowLeaveSceneSessionPromptAsync(_state.SessionEdits.PendingCount);
        switch (choice)
        {
            case Scene3DLeavePromptChoice.SendToBatchQueue:
                return await QueueAllSessionEditsAsync(promptToOpenHub: false);
            case Scene3DLeavePromptChoice.Discard:
                DiscardSessionEdits();
                _host.StatusStripUpdate("Discarded unsaved scene edits.");
                return true;
            default:
                return false;
        }
    }

    public bool DeferUntilSessionResolved(Action continuation)
    {
        if (!IsSessionEditingActive || !_state.SessionEdits.HasPendingEdits) return false;
        if (_state.LeavePromptActive) return true;

        var capturedToken = _host.CaptureExecutionContextToken();
        _state.LeavePromptActive = true;
        _host.PostToUi(async () =>
        {
            try
            {
                if (await ConfirmLeaveSessionAsync()
                    && !_host.IsClosingOrClosed
                    && IsExecutionTokenCurrent(capturedToken))
                {
                    continuation();
                }
            }
            finally
            {
                _state.LeavePromptActive = false;
            }
        });
        return true;
    }

    public async Task<bool> QueueAllSessionEditsAsync(bool promptToOpenHub)
    {
        if (!_state.SessionEdits.HasPendingEdits) return true;

        _host.CloseAllDockedEditors(restoreLivePreview: true);
        string? projectRoot = _host.ResolveCurrentProjectRootForHistory();
        var staged = new List<(Scene3DSessionEditEntry Entry, List<ModBatchQueuedItem> Items)>();
        var reverted = new List<Scene3DSessionEditEntry>();

        try
        {
            foreach (var entry in _state.SessionEdits.AllEntries.ToArray())
            {
                if (!entry.IsPending) continue;
                if (!entry.IsModified)
                {
                    reverted.Add(entry);
                    continue;
                }

                var items = await BuildSessionQueueItemsAsync(entry, projectRoot);
                if (items == null) return false;
                if (items.Count > 0) staged.Add((entry, items));
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error preparing scene edits for the Batch Queue", ex);
            await _host.ShowErrorAsync("Send Scene Edits to Batch Queue", ex.Message);
            return false;
        }

        var batchQueue = _host.SessionModBatchQueue ?? ModBatchQueueService.Default;
        ApplyRevertedSessionEdits(reverted, batchQueue);
        int stagedCount = EnqueueStagedSessionEdits(staged, batchQueue);
        _state.SessionEdits.CompleteQueueRound();

        int totalQueued = batchQueue.Count;
        int distinctFiles = batchQueue.GroupBySourceFile().Count;
        _host.StatusStripUpdate($"Queued {stagedCount} edit(s) from {staged.Count} scene object(s) or asset(s) ({totalQueued} total across {distinctFiles} file(s)). They stay visible in the scene and are marked as in the queue.");

        if (promptToOpenHub && _host.IsWindowVisible
            && await _host.ShowOpenModdingHubAfterQueuePromptAsync(stagedCount, totalQueued, distinctFiles))
        {
            await _host.OpenModdingHubAsync(initialTabIndex: 2);
        }

        return true;
    }

    private void ApplyRevertedSessionEdits(List<Scene3DSessionEditEntry> reverted, ModBatchQueueService batchQueue)
    {
        foreach (var entry in reverted)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                batchQueue.Remove(id);
            }

            switch (entry)
            {
                case Scene3DTransformSessionEdit transform: ForgetTransform(transform); break;
                case Scene3DMaterialSessionEdit material: ForgetMaterial(material); break;
                case Scene3DAssetSessionEdit asset: _host.ForgetSessionAsset(asset); break;
            }
        }
    }

    private int EnqueueStagedSessionEdits(
        List<(Scene3DSessionEditEntry Entry, List<ModBatchQueuedItem> Items)> staged,
        ModBatchQueueService batchQueue)
    {
        int stagedCount = 0;
        foreach (var (entry, items) in staged)
        {
            foreach (var id in entry.QueuedBatchItemIds)
            {
                batchQueue.Remove(id);
            }

            var ids = new List<string>(items.Count);
            foreach (var item in items)
            {
                ids.Add(batchQueue.Enqueue(item, replaceExistingSameTarget: true).Id);
            }

            _state.SessionEdits.MarkQueued(entry, ids);
            stagedCount += items.Count;
        }
        return stagedCount;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildSessionQueueItemsAsync(Scene3DSessionEditEntry entry, string? projectRoot) =>
        entry switch
        {
            Scene3DTransformSessionEdit transform => BuildTransformQueueItems(transform, projectRoot),
            Scene3DMaterialSessionEdit material => await BuildMaterialQueueItemsAsync(material, projectRoot),
            Scene3DAssetSessionEdit asset => await BuildAssetQueueItemsAsync(asset, projectRoot),
            _ => new List<ModBatchQueuedItem>()
        };

    private List<ModBatchQueuedItem> BuildTransformQueueItems(Scene3DTransformSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>(2);
        string? catalogPath = _host.TryFindMatchingAddressablesCatalog(edit.SourcePath);
        var trSpec = edit.BuildTransformSpec();
        if (trSpec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "Transform", edit.ObjectName, edit.TransformPathId,
                _host.DescribeTransformSpecSummary(trSpec),
                new BatchTransformEdit(edit.SerializedEntryName, edit.TransformPathId, trSpec),
                projectRoot, catalogPath));
        }

        var goSpec = edit.BuildGameObjectSpec();
        if (goSpec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "GameObject", edit.ObjectName, edit.GameObjectPathId,
                _host.DescribeGameObjectSpecSummary(goSpec),
                new BatchGameObjectEdit(edit.SerializedEntryName, edit.GameObjectPathId, goSpec),
                projectRoot, catalogPath));
        }
        return items;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildMaterialQueueItemsAsync(Scene3DMaterialSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>();
        var spec = edit.Current.Spec;
        if (spec != null)
        {
            items.Add(ModBatchQueuedItem.Create(
                edit.SourcePath, edit.SerializedEntryName, "Material", edit.DisplayName, edit.MaterialPathId,
                _host.DescribeMaterialSpecSummary(spec),
                new BatchMaterialEdit(edit.SerializedEntryName, edit.MaterialPathId, spec),
                projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
        }

        foreach (var texEdit in edit.Current.LocalTextureEdits)
        {
            if (string.IsNullOrWhiteSpace(texEdit.LocalImageFilePath) || !File.Exists(texEdit.LocalImageFilePath))
            {
                await _host.ShowErrorAsync(
                    "Send Scene Edits to Batch Queue",
                    $"Replacement image file for slot '{texEdit.SlotPropertyName}' of Material '{edit.DisplayName}' was not found:\n{texEdit.LocalImageFilePath}");
                return null;
            }

            if (!_host.TryResolveLocalTextureEditTarget(
                    texEdit, edit.Material?.assetsFile ?? edit.Item.SourceFile, edit.SourcePath, edit.SerializedEntryName,
                    out string? targetDiskPath, out string? targetSerializedEntry)
                || string.IsNullOrWhiteSpace(targetDiskPath) || !File.Exists(targetDiskPath))
            {
                await _host.ShowErrorAsync(
                    "Send Scene Edits to Batch Queue",
                    $"Could not locate the source file on disk for Texture2D '{texEdit.TargetTextureName}' (slot {texEdit.SlotPropertyName} of Material '{edit.DisplayName}').");
                return null;
            }

            var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(
                texEdit.LocalImageFilePath, generateMipmaps: true, writeToStreamedResS: null));
            items.Add(ModBatchQueuedItem.Create(
                targetDiskPath, targetSerializedEntry, "Texture2D", texEdit.TargetTextureName, texEdit.TargetPathId,
                DescribeTextureQueueSummary(texSpec, texEdit.LocalImageFilePath, texEdit.SlotPropertyName),
                new BatchTexture2DEdit(targetSerializedEntry, texEdit.TargetPathId, texSpec),
                projectRoot, _host.TryFindMatchingAddressablesCatalog(targetDiskPath)));
        }

        return items;
    }

    private async Task<List<ModBatchQueuedItem>?> BuildAssetQueueItemsAsync(Scene3DAssetSessionEdit edit, string? projectRoot)
    {
        var items = new List<ModBatchQueuedItem>(1);
        switch (edit.Current)
        {
            case Scene3DTextureEditState { IsEmpty: false } texture:
            {
                string path = texture.ReplacementFilePath!;
                if (!File.Exists(path))
                {
                    await _host.ShowErrorAsync("Send Scene Edits to Batch Queue", $"Replacement image for Texture2D '{edit.DisplayName}' was not found:\n{path}");
                    return null;
                }

                var texSpec = await Task.Run(() => Texture2DImageLoader.LoadFromImageFile(path, generateMipmaps: texture.GenerateMipmaps, writeToStreamedResS: null));
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "Texture2D", edit.DisplayName, edit.PathId,
                    DescribeTextureQueueSummary(texSpec, path, null),
                    new BatchTexture2DEdit(edit.SerializedEntryName, edit.PathId, texSpec),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DMeshEditState { IsEmpty: false } mesh:
            {
                var spec = mesh.Spec!;
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "Mesh", edit.DisplayName, edit.PathId,
                    string.Create(CultureInfo.InvariantCulture, $"{spec.VertexCount:N0} verts, {spec.Indices.Length / 3:N0} tris, {spec.SubMeshes.Length} submesh(es) ({Path.GetFileName(mesh.ReplacementFilePath)})"),
                    new BatchMeshEdit(edit.SerializedEntryName, edit.PathId, spec),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
            case Scene3DMonoBehaviourEditState { IsEmpty: false } mb:
            {
                items.Add(ModBatchQueuedItem.Create(
                    edit.SourcePath, edit.SerializedEntryName, "MonoBehaviour", edit.DisplayName, edit.PathId,
                    string.Create(CultureInfo.InvariantCulture, $"{mb.Patches.Count} field patch(es)"),
                    new BatchMonoBehaviourEdit(edit.SerializedEntryName, edit.PathId, mb.Patches, edit.Context as TypeTree),
                    projectRoot, _host.TryFindMatchingAddressablesCatalog(edit.SourcePath)));
                break;
            }
        }

        return items;
    }

    private static string DescribeTextureQueueSummary(Texture2DReplacementSpec texSpec, string imagePath, string? slotName) =>
        string.IsNullOrWhiteSpace(slotName)
            ? string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)})")
            : string.Create(CultureInfo.InvariantCulture, $"{texSpec.Width}x{texSpec.Height} {texSpec.Format}, {texSpec.MipCount} mip(s) ({Path.GetFileName(imagePath)}) [{slotName}]");

    public void Dispose() => _state.Dispose();
}
