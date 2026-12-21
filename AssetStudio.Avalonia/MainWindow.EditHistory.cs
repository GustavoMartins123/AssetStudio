#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Scene3DAssetSessionEdit? _dockedAssetSessionEdit
    {
        get => _dockedEditorSessions.ActiveAssetSessionEdit;
        set => _dockedEditorSessions.ActiveAssetSessionEdit = value;
    }

    private int _scene3DMaterialEditRequestVersion
    {
        get => _dockedEditorSessions.Scene3DMaterialEditRequestVersion;
        set => _dockedEditorSessions.Scene3DMaterialEditRequestVersion = value;
    }

    private void InitializeEditHistoryHooks() => _editingCoordinator.InitializeEditHistoryHooks(this);

    private void RefreshActiveEditHistory()
        => ViewModel.EditHistory.Attach(
            _dockedEditorSessions.ResolveActiveHistory(IsScene3DSessionEditingActive, _scene3DSessionEdits.History));

    private void StopDockedEditorHistory(object? owner)
    {
        if (_dockedEditorSessions.StopDockedEditorHistory(owner)) RefreshActiveEditHistory();
    }

    private void ObserveDockedEditorState(object owner) => _dockedEditorSessions.ObserveDockedEditorState(owner);

    private void StartMaterialEditorHistory(MaterialEditorViewModel vm)
    {
        _dockedEditorSessions.StartMaterialEditorHistory(
            vm, IsScene3DSessionEditingActive, _dockedMaterialSessionEdit != null,
            state => ApplyMaterialStateToEditor(vm, state));
        RefreshActiveEditHistory();
    }

    private void StartAssetEditorHistory(
        Scene3DAssetEditKind kind, object vm, AssetItem item, string sourcePath, string? serializedEntryName, object? context,
        string description, Func<Scene3DAssetEditState> capture, Action<Scene3DAssetEditState> apply, Func<bool> livePreviewEnabled)
    {
        _dockedEditorSessions.StartAssetEditorHistory(
            kind, vm, IsScene3DSessionEditingActive, _scene3DSessionEdits, item, sourcePath,
            serializedEntryName, context, description, capture, apply, livePreviewEnabled, ApplyAssetStateToEditor);
        RefreshActiveEditHistory();
    }

    private void ApplyAssetStateToEditor(Scene3DAssetEditState state)
        => _dockedEditorSessions.ApplyAssetStateToEditor(state, () => _suppressScene3DSessionCommit, v => _suppressScene3DSessionCommit = v);

    private bool TryHandleScene3DSessionAssetChange(object vm)
    {
        if (!_dockedEditorSessions.TryHandleScene3DSessionAssetChange(
                vm, IsScene3DSessionEditingActive, _suppressScene3DSessionCommit, _scene3DSessionEdits, out var edit))
            return false;

        if (edit != null) SyncScene3DSessionAssetRenderer(edit);
        return true;
    }

    private void CloseScene3DSessionAssetEditor(object vm)
    {
        var edit = _dockedEditorSessions.CloseScene3DSessionAssetEditor(vm);
        RefreshActiveEditHistory();
        if (edit != null && !IsWindowClosingOrClosed) SyncScene3DSessionAssetRenderer(edit);
    }

    private void OnScene3DSessionAssetStateApplied(Scene3DAssetSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && ReferenceEquals(_dockedAssetSessionEdit, edit)) ApplyAssetStateToEditor(edit.Current);
        SyncScene3DSessionAssetRenderer(edit);
    }

    private void SyncScene3DSessionAssetRenderer(Scene3DAssetSessionEdit edit)
    {
        if (GLPreviewControl == null || edit.Kind == Scene3DAssetEditKind.MonoBehaviour) return;

        bool showOriginal = _dockedEditorSessions.IsEditorShowingOriginalAsset(edit);
        if (edit.Kind == Scene3DAssetEditKind.Texture2D)
        {
            if (showOriginal || edit.Current is not Scene3DTextureEditState { IsEmpty: false } tex)
                GLPreviewControl.RemoveScene3DSessionTextureOverride(edit.Key);
            else
                _ = ApplyScene3DTextureOverrideAsync(edit, tex);
            return;
        }

        if (showOriginal || edit.Current is not Scene3DMeshEditState { IsEmpty: false } mesh)
            GLPreviewControl.RemoveScene3DSessionMeshOverride(edit.Key);
        else
            _ = ApplyScene3DMeshOverrideAsync(edit, mesh);
    }

    private async Task ApplyScene3DTextureOverrideAsync(Scene3DAssetSessionEdit edit, Scene3DTextureEditState state)
    {
        var expectedToken = CaptureCurrentExecutionToken();
        var expectedSnapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        var result = await _editingCoordinator.BuildScene3DTextureOverridePayloadAsync(expectedSnapshot, edit, state);
        if (result == null
            || IsWindowClosingOrClosed
            || !ReferenceEquals(edit.Current, state)
            || GLPreviewControl == null
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || !ReferenceEquals(ViewModel.Scene3DPreview.CurrentSnapshot, expectedSnapshot)
            || !IsExecutionTokenCurrentForActiveContext(expectedToken))
        {
            return;
        }
        GLPreviewControl.SetScene3DSessionTextureOverride(edit.Key, result.TextureIndices, result.Payload);
    }

    private async Task ApplyScene3DMeshOverrideAsync(Scene3DAssetSessionEdit edit, Scene3DMeshEditState state)
    {
        var expectedToken = CaptureCurrentExecutionToken();
        var expectedSnapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        var payloads = await _editingCoordinator.BuildScene3DMeshOverridePayloadsAsync(expectedSnapshot, edit, state);
        if (payloads == null
            || IsWindowClosingOrClosed
            || !ReferenceEquals(edit.Current, state)
            || GLPreviewControl == null
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || !ReferenceEquals(ViewModel.Scene3DPreview.CurrentSnapshot, expectedSnapshot)
            || !IsExecutionTokenCurrentForActiveContext(expectedToken))
        {
            return;
        }
        GLPreviewControl.SetScene3DSessionMeshOverride(edit.Key, payloads);
    }

    private void ForgetScene3DSessionAsset(Scene3DAssetSessionEdit? edit)
    {
        if (edit == null) return;
        _dockedEditorSessions.ClearAssetSessionReference(edit);
        _scene3DSessionEdits.RemoveAsset(edit);
        GLPreviewControl?.RemoveScene3DSessionTextureOverride(edit.Key);
        GLPreviewControl?.RemoveScene3DSessionMeshOverride(edit.Key);
    }

    private void MarkScene3DSessionEntryQueued(Scene3DSessionEditEntry? entry, IEnumerable<string> batchItemIds)
    {
        if (entry == null) return;
        _editingCoordinator.MarkScene3DSessionEntryQueued(_scene3DSessionEdits, entry, batchItemIds);
        OnScene3DSessionEditsChanged();
    }

    private void OnDockedTexture2DEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Texture2DEditorViewModel.GenerateMipmaps)
            && sender is Texture2DEditorViewModel vm
            && ReferenceEquals(vm, _dockedEditorSessions.ActiveTexture2DEditorVm)
            && !IsWindowClosingOrClosed)
            TryHandleScene3DSessionAssetChange(vm);
    }

    private void OnDockedMonoBehaviourEditsChanged()
    {
        if (_dockedEditorSessions.ActiveMonoBehaviourEditorVm is { } vm && !IsWindowClosingOrClosed)
            TryHandleScene3DSessionAssetChange(vm);
    }

    private void UpdateSelectedItemEditBadge()
        => ViewModel.Scene3DPreview.SelectedItemEditBadge = _dockedEditorSessions.ComputeSelectedItemEditBadge(
            ViewModel.Scene3DPreview.SelectedItem, IsScene3DSessionEditingActive, _scene3DSessionEdits, ViewModel.Scene3DPreview.CurrentSnapshot);

    private void RetargetOpenMaterialEditor(Scene3DRenderItem item)
    {
        if (_dockedEditorSessions.ShouldRetargetOpenMaterialEditor(item, IsScene3DSessionEditingActive, _dockedMaterialSessionEdit))
            _ = EditScene3DMaterialAsync(item);
    }
}
