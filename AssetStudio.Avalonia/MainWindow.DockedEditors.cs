#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Controls;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly ScopedAsyncGate _dockedTexturePreviewGate = new("docked-tex-preview");

    private IReadOnlyList<Scene3DResolvedSurface>? _lastPreviewMeshUnifiedSurfaces
    {
        get => _dockedEditorSessions.LastPreviewMeshUnifiedSurfaces;
        set => _dockedEditorSessions.LastPreviewMeshUnifiedSurfaces = value;
    }

    private SceneTransformEditorViewModel? _dockedTransformEditorVm => _dockedEditorSessions.ActiveTransformEditorVm;

    private static void MountDockedPanel(Control? panel, object? dataContext)
    {
        if (panel == null) return;
        panel.DataContext = dataContext;
        panel.IsVisible = dataContext != null;
    }

    internal void UpdateDockedEditorHostVisibility()
    {
        bool anyVisible = (DockedMaterialEditorPanel?.IsVisible == true) || (DockedMonoBehaviourEditorPanel?.IsVisible == true)
            || (DockedTexture2DEditorPanel?.IsVisible == true) || (DockedMeshEditorPanel?.IsVisible == true)
            || (DockedTransformEditorPanel?.IsVisible == true);
        if (DockedMaterialEditorHost != null) DockedMaterialEditorHost.IsVisible = anyVisible;
        if (DockedMaterialEditorSplitter != null) DockedMaterialEditorSplitter.IsVisible = anyVisible;
    }

    internal void CloseAllDockedEditors(bool restoreLivePreview = true, bool deferHostVisibilityUpdate = false)
    {
        CloseDockedMaterialEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedMonoBehaviourEditor(updateHostVisibility: false);
        CloseDockedTexture2DEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedMeshEditor(restoreLivePreview, updateHostVisibility: false);
        CloseDockedTransformEditor(restoreLivePreview, updateHostVisibility: false);
        if (IsWindowClosingOrClosed)
        {
            _dockedTexturePreviewGate.Dispose();
            _dockedEditorSessions.Dispose();
            _editingCoordinator.ClearPreviewCaches();
        }
        if (!deferHostVisibilityUpdate) UpdateDockedEditorHostVisibility();
    }

    private void ShowDockedEditorHost()
    {
        if (RightTabControl != null && RightTabControl.SelectedIndex != 0) RightTabControl.SelectedIndex = 0;
        UpdateDockedEditorHostVisibility();
    }

    private void OpenDockedMonoBehaviourEditor(
        AssetItem item, string scriptTitle, TypeTree typeTree,
        System.Collections.Specialized.OrderedDictionary parsedValues,
        string sourcePath, string? serializedEntryName, TypeTree? externalTypeTreeForBatch)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);
        var editorVm = _dockedEditorSessions.CreateAndBeginMonoBehaviourSession(
            item, scriptTitle, typeTree, parsedValues, sourcePath, serializedEntryName, externalTypeTreeForBatch);
        StartAssetEditorHistory(
            Scene3DAssetEditKind.MonoBehaviour, editorVm, item, sourcePath, serializedEntryName, externalTypeTreeForBatch,
            $"MonoBehaviour '{item.Name}'",
            () => EditingCoordinator.CaptureMonoBehaviourState(editorVm),
            state => EditingCoordinator.ApplyMonoBehaviourState(editorVm, state),
            static () => true);
        editorVm.EditsChanged += OnDockedMonoBehaviourEditsChanged;
        editorVm.RequestClose += OnDockedMonoBehaviourEditorRequestClose;

        MountDockedPanel(DockedMonoBehaviourEditorPanel, editorVm);
        ShowDockedEditorHost();
        StatusStripUpdate($"Editing MonoBehaviour '{item.Name}' fields (docked panel).");
    }

    internal void CloseDockedMonoBehaviourEditor(bool updateHostVisibility = true)
    {
        if (_dockedEditorSessions.CloseMonoBehaviourSession() is { } closingVm)
        {
            closingVm.RequestClose -= OnDockedMonoBehaviourEditorRequestClose;
            closingVm.EditsChanged -= OnDockedMonoBehaviourEditsChanged;
            CloseScene3DSessionAssetEditor(closingVm);
        }
        MountDockedPanel(DockedMonoBehaviourEditorPanel, null);
        if (updateHostVisibility) UpdateDockedEditorHostVisibility();
    }

    private void OnDockedMonoBehaviourEditorRequestClose(bool confirmed)
        => _editingCoordinator.HandleMonoBehaviourEditorCloseRequest(this, confirmed);

    private void OpenDockedTexture2DEditor(AssetItem item, Texture2D? resolvedTexture, string sourcePath, string? serializedEntryName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);
        var editorVm = _dockedEditorSessions.CreateAndBeginTexture2DSession(item, resolvedTexture, sourcePath, serializedEntryName);
        StartAssetEditorHistory(
            Scene3DAssetEditKind.Texture2D, editorVm, item, sourcePath, serializedEntryName, null,
            $"Texture2D '{editorVm.AssetName}'",
            () => EditingCoordinator.CaptureTextureState(editorVm),
            state => EditingCoordinator.ApplyTextureState(editorVm, state),
            () => editorVm.LivePreviewEnabled);
        editorVm.PropertyChanged += OnDockedTexture2DEditorPropertyChanged;
        editorVm.LivePreviewChanged += OnDockedTexture2DEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedTexture2DEditorRequestClose;

        MountDockedPanel(DockedTexture2DEditorPanel, editorVm);
        ShowDockedEditorHost();
        StatusStripUpdate($"Editing Texture2D '{editorVm.AssetName}' (docked live preview).");
        if (resolvedTexture != null)
            _dockedEditorSessions.StartTexture2DOriginalThumbnailHydration(
                resolvedTexture, editorVm, LoadTexturePreviewThumbnail, action => Dispatcher.UIThread.Post(action));
    }

    internal void CloseDockedTexture2DEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        _dockedTexturePreviewGate.CancelCurrent();
        var closed = _dockedEditorSessions.CloseTexture2DSession(restoreLivePreview, currentPreviewTexture != null);
        if (closed.ClosedVm != null)
        {
            closed.ClosedVm.LivePreviewChanged -= OnDockedTexture2DEditorLivePreviewChanged;
            closed.ClosedVm.RequestClose -= OnDockedTexture2DEditorRequestClose;
            closed.ClosedVm.PropertyChanged -= OnDockedTexture2DEditorPropertyChanged;
            CloseScene3DSessionAssetEditor(closed.ClosedVm);
        }
        MountDockedPanel(DockedTexture2DEditorPanel, null);
        if (updateHostVisibility) UpdateDockedEditorHostVisibility();
        if (closed.ShouldRestoreLivePreview && !IsWindowClosingOrClosed) UpdateImagePreview();
    }

    private void ApplyDockedTexture2DLivePreviewSurface(string filePath, int width, int height)
    {
        PreviewSession.IsLoading = false;
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        _dockedEditorSessions.Texture2DLivePreviewApplied = true;
        StatusStripUpdate($"Live Texture2D preview: {Path.GetFileName(filePath)} ({width}x{height}) — toggle Live Preview to compare before/after.");
    }

    private void OnDockedTexture2DEditorLivePreviewChanged()
    {
        var vm = _dockedEditorSessions.ActiveTexture2DEditorVm;
        if (vm == null || IsWindowClosingOrClosed) return;

        if (TryHandleScene3DSessionAssetChange(vm))
        {
            return;
        }

        if (!_dockedEditorSessions.TryGetLiveTexturePreviewReplacementPath(vm, out string filePath, out bool shouldRestore))
        {
            _dockedTexturePreviewGate.CancelCurrent();
            if (shouldRestore && currentPreviewTexture != null) UpdateImagePreview();
            return;
        }

        var scopeToken = CaptureCurrentExecutionToken();
        var (requestToken, decodeCt) = _dockedTexturePreviewGate.BeginNext(
            scopeToken,
            operationId: null,
            parentCancellationToken: _workspaceScope?.ActiveTabScope?.CancellationToken
                ?? _projectSessionScope?.CancellationToken
                ?? CancellationToken.None);

        bool useGpu = useGpuTexturePreview && TextureGLPreview != null;
        var glCaps = TextureGLPreview?.CurrentGlCapabilities ?? default;

        var decodeTask = Task.Run(() =>
        {
            try
            {
                if (decodeCt.IsCancellationRequested || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt))
                {
                    return;
                }

                using var decoded = DockedEditorSessionCoordinator.TryDecodeReplacementBitmap(filePath);
                if (decoded == null
                    || decodeCt.IsCancellationRequested
                    || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt))
                {
                    return;
                }

                int width = decoded.Width;
                int height = decoded.Height;

                if (useGpu)
                {
                    var prepared = TextureGLPreviewControl.PrepareGpuImagePayload(decoded, glCaps, decodeCt);
                    if (decodeCt.IsCancellationRequested || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt))
                    {
                        return;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsWindowClosingOrClosed
                            || decodeCt.IsCancellationRequested
                            || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt)
                            || !IsExecutionTokenCurrentForActiveContext(requestToken)
                            || !ReferenceEquals(_dockedEditorSessions.ActiveTexture2DEditorVm, vm)
                            || !vm.LivePreviewEnabled
                            || TextureGLPreview == null)
                        {
                            return;
                        }
                        try
                        {
                            ImagePreviewBox.IsVisible = false;
                            GLPreviewControl.IsVisible = false;
                            TextureGLPreview.IsVisible = true;
                            TextureGLPreview.SetPreparedTexture(prepared);
                            TextureGLPreview.SetChannels(textureChannels);
                            ApplyDockedTexture2DLivePreviewSurface(filePath, width, height);
                        }
                        catch (Exception ex)
                        {
                            logger.Log(LoggerEvent.Warning, $"Docked Texture2D GPU live preview failed for '{Path.GetFileName(filePath)}': {ex.Message}");
                            PreviewSession.IsLoading = false;
                            StatusStripUpdate($"Live Texture2D preview failed: {ex.Message}");
                        }
                    });
                }
                else
                {
                    var wb = CreateWriteableBitmapFromSKBitmap(decoded);
                    if (decodeCt.IsCancellationRequested || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt))
                    {
                        wb.Dispose();
                        return;
                    }

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsWindowClosingOrClosed
                            || decodeCt.IsCancellationRequested
                            || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt)
                            || !IsExecutionTokenCurrentForActiveContext(requestToken)
                            || !ReferenceEquals(_dockedEditorSessions.ActiveTexture2DEditorVm, vm)
                            || !vm.LivePreviewEnabled)
                        {
                            wb.Dispose();
                            return;
                        }
                        bool assigned = false;
                        try
                        {
                            if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
                            ReplaceImagePreviewBitmap(wb, showImageBox: true);
                            assigned = true;
                            ApplyDockedTexture2DLivePreviewSurface(filePath, width, height);
                        }
                        catch (Exception ex)
                        {
                            if (!assigned) wb.Dispose();
                            logger.Log(LoggerEvent.Warning, $"Docked Texture2D CPU live preview failed for '{Path.GetFileName(filePath)}': {ex.Message}");
                            PreviewSession.IsLoading = false;
                            StatusStripUpdate($"Live Texture2D preview failed: {ex.Message}");
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Log(LoggerEvent.Warning, $"Docked Texture2D live preview failed for '{Path.GetFileName(filePath)}': {ex.Message}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsWindowClosingOrClosed
                        || !_dockedTexturePreviewGate.IsCurrent(requestToken, decodeCt)
                        || !IsExecutionTokenCurrentForActiveContext(requestToken)
                        || !ReferenceEquals(_dockedEditorSessions.ActiveTexture2DEditorVm, vm))
                    {
                        return;
                    }
                    PreviewSession.IsLoading = false;
                    StatusStripUpdate($"Live Texture2D preview failed: {ex.Message}");
                });
            }
        }, decodeCt);
        TrackWindowInFlightTask(decodeTask, "docked-texture-live-preview");
    }

    private void OnDockedTexture2DEditorRequestClose(bool confirmed)
        => _editingCoordinator.HandleTexture2DEditorCloseRequest(this, confirmed);

    private void OpenDockedMeshEditor(AssetItem item, Mesh? resolvedMesh, string sourcePath, string? serializedEntryName)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);
        var editorVm = _dockedEditorSessions.CreateAndBeginMeshSession(item, resolvedMesh, sourcePath, serializedEntryName);
        StartAssetEditorHistory(
            Scene3DAssetEditKind.Mesh, editorVm, item, sourcePath, serializedEntryName, null,
            $"Mesh '{editorVm.AssetName}'",
            () => EditingCoordinator.CaptureMeshState(editorVm),
            state => EditingCoordinator.ApplyMeshState(editorVm, state),
            () => editorVm.LivePreviewEnabled);
        editorVm.LivePreviewChanged += OnDockedMeshEditorLivePreviewChanged;
        editorVm.RequestClose += OnDockedMeshEditorRequestClose;

        MountDockedPanel(DockedMeshEditorPanel, editorVm);
        ShowDockedEditorHost();
        StatusStripUpdate($"Editing Mesh '{editorVm.AssetName}' (docked live 3D preview).");
    }

    internal void CloseDockedMeshEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        var closed = _dockedEditorSessions.CloseMeshSession(restoreLivePreview);
        if (closed.ClosedVm != null)
        {
            closed.ClosedVm.LivePreviewChanged -= OnDockedMeshEditorLivePreviewChanged;
            closed.ClosedVm.RequestClose -= OnDockedMeshEditorRequestClose;
            CloseScene3DSessionAssetEditor(closed.ClosedVm);
        }
        MountDockedPanel(DockedMeshEditorPanel, null);
        if (updateHostVisibility) UpdateDockedEditorHostVisibility();
        if (closed.ShouldRestoreLivePreview && !IsWindowClosingOrClosed)
            PreviewMesh(closed.ItemToRestore!, closed.MeshToRestore!, rebuildCandidateControls: false, preferModelGroup: false);
    }

    private void OnDockedMeshEditorLivePreviewChanged()
    {
        var vm = _dockedEditorSessions.ActiveMeshEditorVm;
        if (vm == null || IsWindowClosingOrClosed || GLPreviewControl == null) return;

        if (TryHandleScene3DSessionAssetChange(vm))
        {
            return;
        }

        if (_dockedEditorSessions.TryTakeMeshLivePreviewRestoreTarget(vm, out var item, out var mesh))
        {
            if (item != null && mesh != null) PreviewMesh(item, mesh, rebuildCandidateControls: false, preferModelGroup: false);
            return;
        }

        var snapshot = UnifiedSingleAssetSceneBuilder.BuildFromReplacementSpec(
            vm.ReplacementSpec!, vm.AssetName, _dockedEditorSessions.ActiveMeshEditorOriginalSurfaces);
        GLPreviewControl.LoadUnifiedAssetScene(snapshot, preserveCamera: _dockedEditorSessions.MeshLivePreviewApplied);
        GLPreviewControl.IsVisible = true;
        TextPreviewBox.IsVisible = false;
        PreviewLabel.IsVisible = false;
        _dockedEditorSessions.MeshLivePreviewApplied = true;
        if (snapshot.UniqueTextureCount > 0)
        {
            var meshToken = CaptureCurrentExecutionToken();
            AsyncTaskObserver.Observe(
                Task.Run(() => StreamSnapshotTexturesToGpu(
                    snapshot,
                    shouldCancel: () => IsWindowClosingOrClosed
                        || !IsExecutionTokenCurrentForActiveContext(meshToken)
                        || !ReferenceEquals(_dockedEditorSessions.ActiveMeshEditorVm, vm))),
                "StreamSnapshotTexturesToGpu");
        }

        StatusStripUpdate($"Live Mesh preview: {vm.ReplacementFileName} ({vm.ReplacementStatsSummary}) — toggle Live Preview to compare before/after.");
    }

    private void OnDockedMeshEditorRequestClose(bool confirmed)
        => _editingCoordinator.HandleMeshEditorCloseRequest(this, confirmed);

    private void OnScene3DEditTransformRequested(Scene3DRenderItem item)
    { if (!IsWindowClosingOrClosed && item != null) _ = EditScene3DTransformAsync(item); }

    private async Task EditScene3DTransformAsync(Scene3DRenderItem item)
    {
        if (IsWindowClosingOrClosed || item == null || item.GameObjectPathId == 0) return;

        var expectedToken = CaptureCurrentExecutionToken();
        int requestVersion = ++_scene3DTransformEditRequestVersion;
        var prepared = await _editingCoordinator.ResolveAndPrepareScene3DTransformEditAsync(this, item);
        if (prepared == null
            || IsWindowClosingOrClosed
            || prepared.Target.GoPathId == 0
            || requestVersion != _scene3DTransformEditRequestVersion
            || !IsExecutionTokenCurrentForActiveContext(expectedToken))
        {
            return;
        }

        string sfKey = !string.IsNullOrWhiteSpace(item.SourceFileName) ? item.SourceFileName : (prepared.SerializedEntryName ?? string.Empty);
        OpenDockedTransformEditor(sfKey, prepared);
    }

    private void OpenDockedTransformEditor(string sourceFileName, PreparedScene3DTransformEdit prepared)
    {
        CloseAllDockedEditors(restoreLivePreview: true, deferHostVisibilityUpdate: true);
        var t = prepared.Target;
        var vm = _dockedEditorSessions.CreateAndBeginTransformSession(
            t.ObjectName, sourceFileName, t.GoPathId, t.TrPathId,
            t.InitPos, t.InitRot, t.InitScale, t.IsActive, t.Layer, t.ParentWorldLH,
            prepared.SourcePath, prepared.SerializedEntryName);
        AttachScene3DSessionToTransformEditor(vm, prepared.SourcePath, prepared.SerializedEntryName, t.InitPos, t.InitRot, t.InitScale, t.IsActive, t.Layer);

        vm.LivePreviewChanged += OnDockedTransformEditorLivePreviewChanged;
        vm.GizmoStateChanged += SyncDockedTransformGizmo;
        vm.RequestClose += OnDockedTransformEditorRequestClose;

        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DGizmoTransformUpdated += OnScene3DGizmoTransformUpdated;
            GLPreviewControl.Scene3DGizmoModeShortcutRequested += OnScene3DGizmoModeShortcutRequested;
            GLPreviewControl.Scene3DGizmoSpaceToggleRequested += OnScene3DGizmoSpaceToggleRequested;
        }

        MountDockedPanel(DockedTransformEditorPanel, vm);
        ShowDockedEditorHost();
        SyncDockedTransformGizmo();
        StatusStripUpdate($"Editing Transform & Visibility for '{t.ObjectName}' (drag XYZ gizmo in 3D or edit values).");
    }

    private void SyncDockedTransformGizmo()
    {
        var vm = _dockedEditorSessions.ActiveTransformEditorVm;
        if (vm == null || GLPreviewControl == null || IsWindowClosingOrClosed) return;

        if (!vm.CanEditTransform)
        {
            GLPreviewControl.DisableTransformGizmo();
            ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: false, vm.GizmoSpace);
            return;
        }

        _dockedEditorSessions.PreferredGizmoMode = vm.GizmoMode;
        _dockedEditorSessions.PreferredGizmoSpace = vm.GizmoSpace;
        ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: true, vm.GizmoSpace);
        GLPreviewControl.SetTransformGizmoState(
            true, vm.GizmoMode, vm.GizmoSpace, vm.ComputeLiveWorldMatrixRH(), vm.ParentWorldMatrixLH,
            vm.CurrentLocalPosition, vm.CurrentLocalRotation, vm.CurrentLocalScale);
    }

    private void OnScene3DGizmoTransformUpdated(System.Numerics.Vector3 pos, System.Numerics.Quaternion rot, System.Numerics.Vector3 scale)
    { if (!IsWindowClosingOrClosed) _dockedEditorSessions.ApplyGizmoTransform(pos, rot, scale); }

    private void OnScene3DGizmoModeShortcutRequested(Scene3DGizmoMode mode)
    { if (!IsWindowClosingOrClosed) _dockedEditorSessions.SetGizmoMode(mode); }

    private void OnScene3DGizmoSpaceToggleRequested()
    { if (!IsWindowClosingOrClosed) _dockedEditorSessions.ToggleGizmoSpace(); }

    private void OnScene3DGizmoSpaceChangedRequested(Scene3DGizmoSpace space)
    { if (!IsWindowClosingOrClosed) _dockedEditorSessions.SetGizmoSpace(space); else _dockedEditorSessions.PreferredGizmoSpace = space; }

    internal void CloseDockedTransformEditor(bool restoreLivePreview = true, bool updateHostVisibility = true)
    {
        var sessionEdit = _dockedTransformSessionEdit;
        _dockedTransformSessionEdit = null;
        var closed = _dockedEditorSessions.CloseTransformSession(restoreLivePreview);
        if (closed.ClosedVm != null)
        {
            closed.ClosedVm.LivePreviewChanged -= OnDockedTransformEditorLivePreviewChanged;
            closed.ClosedVm.GizmoStateChanged -= SyncDockedTransformGizmo;
            closed.ClosedVm.RequestClose -= OnDockedTransformEditorRequestClose;
        }

        if (GLPreviewControl != null)
        {
            GLPreviewControl.Scene3DGizmoTransformUpdated -= OnScene3DGizmoTransformUpdated;
            GLPreviewControl.Scene3DGizmoModeShortcutRequested -= OnScene3DGizmoModeShortcutRequested;
            GLPreviewControl.Scene3DGizmoSpaceToggleRequested -= OnScene3DGizmoSpaceToggleRequested;
            GLPreviewControl.DisableTransformGizmo();
        }
        ViewModel.Scene3DPreview.UpdateGizmoSpaceState(isActive: false, _dockedEditorSessions.PreferredGizmoSpace);

        MountDockedPanel(DockedTransformEditorPanel, null);
        if (updateHostVisibility) UpdateDockedEditorHostVisibility();

        if (sessionEdit != null)
        {
            if (!IsWindowClosingOrClosed) SyncScene3DSessionTransformRenderer(sessionEdit);
            return;
        }
        if (closed.ShouldRestoreLivePreview && !IsWindowClosingOrClosed)
            GLPreviewControl?.ClearScene3DLiveTransformOverrides();
    }

    internal Transform? ResolveGameObjectTransformTargeted(GameObject go)
        => _dockedEditorSessions.ResolveGameObjectTransformTargeted(go, assetsManager, TryFindIndexedHandle);

    internal System.Numerics.Matrix4x4? ResolveTransformParentWorldTargeted(Transform tr)
        => _dockedEditorSessions.ResolveTransformParentWorldTargeted(tr, assetsManager, TryFindIndexedHandle);

    internal bool TryMaterializeSingleObjectFromSerializedFile<T>(SerializedFile sf, long pathId, out T? resolved)
        where T : AssetStudio.Object
        => _dockedEditorSessions.TryMaterializeSingleObjectFromSerializedFile(sf, pathId, assetsManager, TryFindIndexedHandle, out resolved);

    private void OnDockedTransformEditorLivePreviewChanged()
    {
        var vm = _dockedEditorSessions.ActiveTransformEditorVm;
        if (vm == null || IsWindowClosingOrClosed || GLPreviewControl == null) return;
        if (TryHandleScene3DSessionTransformLivePreview(vm)) return;

        if (_dockedEditorSessions.TryClearTransformLivePreviewFlagIfDisabled(vm, out bool shouldClear))
        {
            if (shouldClear) GLPreviewControl.ClearScene3DLiveTransformOverrides();
            SyncDockedTransformGizmo();
            return;
        }

        GLPreviewControl.ApplyScene3DLiveTransformOverride(new Scene3DLiveTransformOverride(
            vm.SourceFileName, vm.GameObjectPathId, vm.ComputeLiveWorldMatrixRH(), vm.EffectiveLiveIsActive));
        _dockedEditorSessions.TransformLivePreviewApplied = true;
        SyncDockedTransformGizmo();
    }

    private void OnDockedTransformEditorRequestClose(bool confirmed)
        => _editingCoordinator.HandleTransformEditorCloseRequest(this, confirmed);

    private static string DescribeTransformSpecSummary(TransformEditSpec spec)
        => DockedEditorSessionCoordinator.DescribeTransformSpecSummary(spec);

    private static string DescribeGameObjectSpecSummary(GameObjectEditSpec spec)
        => DockedEditorSessionCoordinator.DescribeGameObjectSpecSummary(spec);
}
