#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private const int Scene3DTexturePreviewCacheLimit = 16;

    private UndoRedoHistory? _dockedEditorHistory;
    private object? _dockedEditorHistoryOwner;
    private Action? _observeDockedEditorState;
    private Scene3DAssetSessionEdit? _dockedAssetSessionEdit;
    private Func<Scene3DAssetEditState>? _dockedAssetCapture;
    private Action<Scene3DAssetEditState>? _dockedAssetApply;
    private Func<bool>? _dockedAssetLivePreviewEnabled;
    private int _scene3DMaterialEditRequestVersion;
    private readonly Dictionary<string, MaterialLiveTexturePayload?> _scene3DTexturePreviewCache = new(StringComparer.OrdinalIgnoreCase);

    private void InitializeEditHistoryHooks()
    {
        ViewModel.EditHistory.Applied += message => StatusStripUpdate(message);
        ViewModel.Scene3DPreview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Scene3DPreviewViewModel.IsSceneModeActive))
            {
                RefreshActiveEditHistory();
            }
            else if (e.PropertyName == nameof(Scene3DPreviewViewModel.SelectedItem))
            {
                UpdateSelectedItemEditBadge();
            }
        };
        ViewModel.Scene3DPreview.EditMeshRequested += item => _ = EditScene3DMeshAsync(item);
        ViewModel.Scene3DPreview.EditTextureRequested += item => _ = EditScene3DTextureAsync(item);
        ViewModel.Scene3DPreview.EditScriptRequested += item => _ = EditScene3DScriptAsync(item);
        ViewModel.Scene3DPreview.ScriptChoiceSelected += choice => _ = EditScene3DScriptChoiceAsync(choice);
        _scene3DSessionEdits.AssetStateApplied += OnScene3DSessionAssetStateApplied;
        RefreshActiveEditHistory();
    }

    private void RefreshActiveEditHistory()
    {
        var history = IsScene3DSessionEditingActive ? _scene3DSessionEdits.History : _dockedEditorHistory;
        ViewModel.EditHistory.Attach(history);
    }

    private void StartDockedEditorHistory<TState>(
        object owner,
        string description,
        Func<TState> capture,
        Func<TState, TState, bool> equals,
        Action<TState> apply)
    {
        if (IsScene3DSessionEditingActive)
        {
            _dockedEditorHistory = null;
            _dockedEditorHistoryOwner = owner;
            _observeDockedEditorState = null;
            RefreshActiveEditHistory();
            return;
        }

        var history = new UndoRedoHistory();
        var tracker = new SnapshotUndoTracker<TState>(history, description, capture(), equals, apply);
        _dockedEditorHistory = history;
        _dockedEditorHistoryOwner = owner;
        _observeDockedEditorState = () => tracker.Observe(capture());
        RefreshActiveEditHistory();
    }

    private void StopDockedEditorHistory(object? owner)
    {
        if (owner != null && !ReferenceEquals(owner, _dockedEditorHistoryOwner))
        {
            return;
        }

        _dockedEditorHistory = null;
        _dockedEditorHistoryOwner = null;
        _observeDockedEditorState = null;
        RefreshActiveEditHistory();
    }

    private void ObserveDockedEditorState(object owner)
    {
        if (ReferenceEquals(owner, _dockedEditorHistoryOwner))
        {
            _observeDockedEditorState?.Invoke();
        }
    }

    private void StartMaterialEditorHistory(MaterialEditorViewModel vm)
    {
        if (_dockedMaterialSessionEdit != null)
        {
            StartDockedEditorHistory<Scene3DMaterialEditState>(vm, string.Empty, () => Scene3DMaterialEditState.Empty, static (_, _) => true, static _ => { });
            return;
        }

        StartDockedEditorHistory(
            vm,
            $"Material '{vm.MaterialName}'",
            () => new Scene3DMaterialEditState(vm.BuildEditSpec(), vm.GetPendingLocalTextureReplacements(), null),
            static (a, b) => a.IsEquivalentTo(b),
            state => ApplyMaterialStateToEditor(vm, state));
    }

    private static Scene3DTextureEditState CaptureTextureState(Texture2DEditorViewModel vm)
        => new(vm.ReplacementFilePath, vm.ReplacementWidth, vm.ReplacementHeight, vm.ReplacementThumbnailPngBytes, vm.GenerateMipmaps);

    private static void ApplyTextureState(Texture2DEditorViewModel vm, Scene3DAssetEditState state)
    {
        if (state is not Scene3DTextureEditState texture || texture.IsEmpty)
        {
            vm.ClearReplacementImage();
            return;
        }

        vm.GenerateMipmaps = texture.GenerateMipmaps;
        vm.SetReplacementImage(texture.ReplacementFilePath!, texture.Width, texture.Height, texture.ThumbnailPng);
    }

    private static Scene3DMeshEditState CaptureMeshState(MeshEditorViewModel vm)
        => new(vm.ReplacementFilePath, vm.ReplacementSpec);

    private static void ApplyMeshState(MeshEditorViewModel vm, Scene3DAssetEditState state)
    {
        if (state is not Scene3DMeshEditState mesh || mesh.IsEmpty || string.IsNullOrWhiteSpace(mesh.ReplacementFilePath))
        {
            vm.ClearReplacementMesh();
            return;
        }

        vm.SetReplacementMesh(mesh.ReplacementFilePath!, mesh.Spec!);
    }

    private static Scene3DMonoBehaviourEditState CaptureMonoBehaviourState(MonoBehaviourEditorViewModel vm)
        => new(vm.BuildPatches());

    private static void ApplyMonoBehaviourState(MonoBehaviourEditorViewModel vm, Scene3DAssetEditState state)
    {
        vm.ResetAll();
        if (state is Scene3DMonoBehaviourEditState mb && !mb.IsEmpty)
        {
            vm.ApplyPatches(mb.Patches);
        }
    }

    private void StartAssetEditorHistory(
        Scene3DAssetEditKind kind,
        object vm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        object? context,
        string description,
        Func<Scene3DAssetEditState> capture,
        Action<Scene3DAssetEditState> apply,
        Func<bool> livePreviewEnabled)
    {
        _dockedAssetSessionEdit = null;
        _dockedAssetCapture = null;
        _dockedAssetApply = null;
        _dockedAssetLivePreviewEnabled = null;

        if (IsScene3DSessionEditingActive && !string.IsNullOrWhiteSpace(sourcePath))
        {
            string keyFileName = serializedEntryName ?? item.SourceFile?.fileName ?? item.Handle?.SerializedFileName ?? string.Empty;
            var edit = _scene3DSessionEdits.GetOrAddAsset(kind, item.Name, keyFileName, item.PathID, sourcePath, serializedEntryName, item, context);
            _dockedAssetSessionEdit = edit;
            _dockedAssetCapture = capture;
            _dockedAssetApply = apply;
            _dockedAssetLivePreviewEnabled = livePreviewEnabled;
            _scene3DSessionEdits.BreakUndoMerge();
            if (edit.IsModified)
            {
                ApplyAssetStateToEditor(edit.Current);
            }

            StartDockedEditorHistory<Scene3DAssetEditState>(vm, string.Empty, capture, static (_, _) => true, static _ => { });
            return;
        }

        StartDockedEditorHistory(vm, description, capture, static (a, b) => a.IsEquivalentTo(b), apply);
    }

    private void ApplyAssetStateToEditor(Scene3DAssetEditState state)
    {
        var apply = _dockedAssetApply;
        if (apply == null)
        {
            return;
        }

        bool previous = _suppressScene3DSessionCommit;
        _suppressScene3DSessionCommit = true;
        try
        {
            apply(state);
        }
        finally
        {
            _suppressScene3DSessionCommit = previous;
        }
    }

    private bool TryHandleScene3DSessionAssetChange(object vm)
    {
        var edit = _dockedAssetSessionEdit;
        if (edit == null || !IsScene3DSessionEditingActive || !ReferenceEquals(vm, _dockedEditorHistoryOwner))
        {
            ObserveDockedEditorState(vm);
            return false;
        }

        if (!_suppressScene3DSessionCommit && _dockedAssetCapture != null)
        {
            _scene3DSessionEdits.CommitAssetState(edit, _dockedAssetCapture());
        }

        SyncScene3DSessionAssetRenderer(edit);
        return true;
    }

    private void CloseScene3DSessionAssetEditor(object vm)
    {
        var edit = _dockedAssetSessionEdit;
        if (ReferenceEquals(vm, _dockedEditorHistoryOwner))
        {
            _dockedAssetSessionEdit = null;
            _dockedAssetCapture = null;
            _dockedAssetApply = null;
            _dockedAssetLivePreviewEnabled = null;
        }

        StopDockedEditorHistory(vm);
        if (edit != null && !IsWindowClosingOrClosed)
        {
            SyncScene3DSessionAssetRenderer(edit);
        }
    }

    private void OnScene3DSessionAssetStateApplied(Scene3DAssetSessionEdit edit, bool fromHistory)
    {
        if (fromHistory && ReferenceEquals(_dockedAssetSessionEdit, edit))
        {
            ApplyAssetStateToEditor(edit.Current);
        }

        SyncScene3DSessionAssetRenderer(edit);
    }

    private void SyncScene3DSessionAssetRenderer(Scene3DAssetSessionEdit edit)
    {
        if (GLPreviewControl == null || edit.Kind == Scene3DAssetEditKind.MonoBehaviour)
        {
            return;
        }

        bool editorShowsOriginal = ReferenceEquals(_dockedAssetSessionEdit, edit)
            && _dockedAssetLivePreviewEnabled != null
            && !_dockedAssetLivePreviewEnabled();

        if (edit.Kind == Scene3DAssetEditKind.Texture2D)
        {
            if (editorShowsOriginal || edit.Current is not Scene3DTextureEditState { IsEmpty: false } texture)
            {
                GLPreviewControl.RemoveScene3DSessionTextureOverride(edit.Key);
                return;
            }

            _ = ApplyScene3DTextureOverrideAsync(edit, texture);
            return;
        }

        if (editorShowsOriginal || edit.Current is not Scene3DMeshEditState { IsEmpty: false } mesh)
        {
            GLPreviewControl.RemoveScene3DSessionMeshOverride(edit.Key);
            return;
        }

        _ = ApplyScene3DMeshOverrideAsync(edit, mesh);
    }

    private async Task ApplyScene3DTextureOverrideAsync(Scene3DAssetSessionEdit edit, Scene3DTextureEditState state)
    {
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        if (snapshot == null)
        {
            return;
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
            return;
        }

        string path = state.ReplacementFilePath!;
        if (!_scene3DTexturePreviewCache.TryGetValue(path, out var payload))
        {
            payload = await Task.Run(() => MaterialLivePreviewService.TryDecodeImageFileToLivePayload(path));
            if (_scene3DTexturePreviewCache.Count >= Scene3DTexturePreviewCacheLimit)
            {
                _scene3DTexturePreviewCache.Clear();
            }
            _scene3DTexturePreviewCache[path] = payload;
        }

        if (payload == null || IsWindowClosingOrClosed || !ReferenceEquals(edit.Current, state) || GLPreviewControl == null)
        {
            return;
        }

        GLPreviewControl.SetScene3DSessionTextureOverride(edit.Key, indices.ToArray(), payload);
    }

    private async Task ApplyScene3DMeshOverrideAsync(Scene3DAssetSessionEdit edit, Scene3DMeshEditState state)
    {
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        if (snapshot == null)
        {
            return;
        }

        var targets = snapshot.UniqueMeshes
            .Where(um => Scene3DEditKey.Create(um.MeshSourceFileName, um.MeshPathId) == edit.Key)
            .Select(um => (um.MeshIndex, um.FirstSubMesh, um.SubMeshCount))
            .ToArray();
        if (targets.Length == 0)
        {
            return;
        }

        var spec = state.Spec!;
        var payloads = await Task.Run(() =>
        {
            var map = new Dictionary<int, Scene3DMeshGeometryPayload>(targets.Length);
            foreach (var target in targets)
            {
                map[target.MeshIndex] = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(spec, target.FirstSubMesh, target.SubMeshCount);
            }
            return (IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>)map;
        });

        if (IsWindowClosingOrClosed || !ReferenceEquals(edit.Current, state) || GLPreviewControl == null)
        {
            return;
        }

        GLPreviewControl.SetScene3DSessionMeshOverride(edit.Key, payloads);
    }

    private void ForgetScene3DSessionAsset(Scene3DAssetSessionEdit? edit)
    {
        if (edit == null)
        {
            return;
        }

        if (ReferenceEquals(_dockedAssetSessionEdit, edit))
        {
            _dockedAssetSessionEdit = null;
        }

        _scene3DSessionEdits.RemoveAsset(edit);
        GLPreviewControl?.RemoveScene3DSessionTextureOverride(edit.Key);
        GLPreviewControl?.RemoveScene3DSessionMeshOverride(edit.Key);
    }

    private void MarkScene3DSessionEntryQueued(Scene3DSessionEditEntry? entry, IEnumerable<string> batchItemIds)
    {
        if (entry == null)
        {
            return;
        }

        var newIds = new HashSet<string>(batchItemIds, StringComparer.OrdinalIgnoreCase);
        foreach (var oldId in entry.QueuedBatchItemIds)
        {
            if (!newIds.Contains(oldId))
            {
                ModBatchQueueService.Default.Remove(oldId);
            }
        }

        _scene3DSessionEdits.MarkQueued(entry, newIds);
        _scene3DSessionEdits.ClearHistoryFor(entry);
        OnScene3DSessionEditsChanged();
    }

    private void OnDockedTexture2DEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Texture2DEditorViewModel.GenerateMipmaps)
            && sender is Texture2DEditorViewModel vm
            && ReferenceEquals(vm, _dockedTexture2DEditorVm)
            && !IsWindowClosingOrClosed)
        {
            TryHandleScene3DSessionAssetChange(vm);
        }
    }

    private void OnDockedMonoBehaviourEditsChanged()
    {
        var vm = _dockedMonoBehaviourEditorVm;
        if (vm != null && !IsWindowClosingOrClosed)
        {
            TryHandleScene3DSessionAssetChange(vm);
        }
    }

    private void UpdateSelectedItemEditBadge()
    {
        var item = ViewModel.Scene3DPreview.SelectedItem;
        if (item == null || !IsScene3DSessionEditingActive)
        {
            ViewModel.Scene3DPreview.SelectedItemEditBadge = string.Empty;
            return;
        }

        bool pending = false;
        bool queued = false;
        void Inspect(Scene3DSessionEditEntry? entry)
        {
            if (entry == null)
            {
                return;
            }

            pending |= entry.IsPending;
            queued |= entry.IsQueued;
        }

        if (_scene3DSessionEdits.TryGetTransform(Scene3DEditKey.Create(item.SourceFileName, item.GameObjectPathId), out var transform))
        {
            Inspect(transform);
        }
        if (item.MaterialPathId != 0 && _scene3DSessionEdits.TryGetMaterial(Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId), out var material))
        {
            Inspect(material);
        }
        if (item.MeshPathId != 0 && _scene3DSessionEdits.TryGetAsset(Scene3DAssetEditKind.Mesh, Scene3DEditKey.Create(item.MeshSourceFileName, item.MeshPathId), out var mesh))
        {
            Inspect(mesh);
        }
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        if (snapshot != null
            && (uint)item.TextureIndex < (uint)snapshot.UniqueTextures.Count
            && Scene3DSceneBuilder.TrySplitAssetUniqueId(snapshot.UniqueTextures[item.TextureIndex].AssetUniqueId, out var texFile, out var texPathId)
            && _scene3DSessionEdits.TryGetAsset(Scene3DAssetEditKind.Texture2D, Scene3DEditKey.Create(texFile, texPathId), out var texture))
        {
            Inspect(texture);
        }

        ViewModel.Scene3DPreview.SelectedItemEditBadge = pending ? "Edited" : queued ? "In Batch Queue" : string.Empty;
    }

    private void RetargetOpenMaterialEditor(Scene3DRenderItem item)
    {
        if (_dockedMaterialEditorVm == null
            || item == null
            || item.IsCollider
            || !IsScene3DSessionEditingActive
            || (item.MaterialPathId == 0 && string.IsNullOrWhiteSpace(item.MaterialName)))
        {
            return;
        }

        var current = _dockedMaterialSessionEdit;
        if (item.MaterialPathId != 0
            && current != null
            && Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId) == current.Key)
        {
            return;
        }

        if (item.MaterialPathId != 0 && _dockedMaterialEditorItem?.PathID == item.MaterialPathId && current == null)
        {
            return;
        }

        _ = EditScene3DMaterialAsync(item);
    }

    private async Task EditScene3DMeshAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.MeshPathId == 0)
        {
            return;
        }

        StatusStripUpdate($"Resolving Mesh for '{item.Name}'...");
        var meshItem = await ResolveScene3DAssetItemAsync(item.MeshSourceFileName, item.MeshPathId, ClassIDType.Mesh, item.Name);
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (meshItem == null)
        {
            StatusStripUpdate($"Could not locate the Mesh of '{item.Name}' for editing.");
            return;
        }

        await EditMeshCopyForItemAsync(meshItem);
    }

    private async Task EditScene3DTextureAsync(Scene3DRenderItem item)
    {
        var snapshot = ViewModel.Scene3DPreview.CurrentSnapshot;
        if (IsWindowClosingOrClosed
            || item == null
            || snapshot == null
            || (uint)item.TextureIndex >= (uint)snapshot.UniqueTextures.Count
            || !Scene3DSceneBuilder.TrySplitAssetUniqueId(snapshot.UniqueTextures[item.TextureIndex].AssetUniqueId, out var fileName, out var pathId))
        {
            StatusStripUpdate("The selected object has no texture that can be edited.");
            return;
        }

        StatusStripUpdate($"Resolving Texture2D for '{item.Name}'...");
        var textureItem = await ResolveScene3DAssetItemAsync(fileName, pathId, ClassIDType.Texture2D, null);
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (textureItem == null)
        {
            StatusStripUpdate($"Could not locate the Texture2D of '{item.Name}' for editing.");
            return;
        }

        await EditTexture2DCopyForItemAsync(textureItem);
    }

    private async Task EditScene3DScriptAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.GameObjectPathId == 0)
        {
            return;
        }

        StatusStripUpdate($"Resolving scripts on '{item.Name}'...");
        var goItem = await ResolveScene3DAssetItemAsync(item.SourceFileName, item.GameObjectPathId, ClassIDType.GameObject, item.Name);
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        var choices = goItem == null
            ? new List<Scene3DScriptChoice>()
            : await Task.Run(() => CollectScene3DScriptChoices(goItem));
        if (IsWindowClosingOrClosed || !ReferenceEquals(ViewModel.Scene3DPreview.SelectedItem, item))
        {
            return;
        }

        if (choices.Count == 0)
        {
            StatusStripUpdate($"No editable MonoBehaviour scripts were found on '{item.Name}'.");
            return;
        }

        if (choices.Count == 1)
        {
            await EditScene3DScriptChoiceAsync(choices[0]);
            return;
        }

        ViewModel.Scene3DPreview.SetScriptChoices(choices);
        StatusStripUpdate($"'{item.Name}' has {choices.Count} scripts. Pick one in the list next to Edit Script.");
    }

    private List<Scene3DScriptChoice> CollectScene3DScriptChoices(AssetItem goItem)
    {
        var choices = new List<Scene3DScriptChoice>();
        var go = goItem.Asset as GameObject ?? ResolveAssetForPreview(goItem) as GameObject;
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
                TryMaterializeSingleObjectFromSerializedFile(sf, componentPtr.m_PathID, out mb);
            }

            if (mb == null)
            {
                continue;
            }

            string name = mb.m_Script != null && mb.m_Script.TryGet(out var script) && !string.IsNullOrWhiteSpace(script?.m_ClassName)
                ? script!.m_ClassName
                : !string.IsNullOrWhiteSpace(mb.m_Name) ? mb.m_Name : $"MonoBehaviour #{mb.m_PathID}";
            choices.Add(new Scene3DScriptChoice(name, mb.assetsFile?.fileName ?? string.Empty, mb.m_PathID));
        }

        return choices;
    }

    private async Task EditScene3DScriptChoiceAsync(Scene3DScriptChoice choice)
    {
        if (IsWindowClosingOrClosed || choice == null)
        {
            return;
        }

        var mbItem = await ResolveScene3DAssetItemAsync(choice.SourceFileName, choice.PathId, ClassIDType.MonoBehaviour, choice.Name);
        if (IsWindowClosingOrClosed)
        {
            return;
        }

        if (mbItem == null)
        {
            StatusStripUpdate($"Could not locate script '{choice.Name}' for editing.");
            return;
        }

        await EditMonoBehaviourCopyForItemAsync(mbItem);
    }
}
