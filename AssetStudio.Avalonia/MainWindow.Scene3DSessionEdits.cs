#nullable enable
using System;
using System.Numerics;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AssetStudio.Avalonia;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

public partial class MainWindow
{
    private bool _scene3DSessionHooksAttached;
    private Scene3DSessionEditStore? _wiredScene3DSessionEdits;

    private Scene3DSessionEditStore _scene3DSessionEdits => Scene3D.State.SessionEdits;

    private bool _suppressScene3DSessionCommit
    {
        get => Scene3D.State.SuppressSessionCommit;
        set => Scene3D.State.SuppressSessionCommit = value;
    }

    private Scene3DTransformSessionEdit? _dockedTransformSessionEdit
    {
        get => Scene3D.State.DockedTransformSessionEdit;
        set => Scene3D.State.DockedTransformSessionEdit = value;
    }

    private Scene3DMaterialSessionEdit? _dockedMaterialSessionEdit
    {
        get => Scene3D.State.DockedMaterialSessionEdit;
        set => Scene3D.State.DockedMaterialSessionEdit = value;
    }

    private int _scene3DTransformEditRequestVersion
    {
        get => Scene3D.State.TransformEditRequestVersion;
        set => Scene3D.State.TransformEditRequestVersion = value;
    }

    private bool IsScene3DSessionEditingActive => Scene3D.IsSessionEditingActive;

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
        var edits = Scene3D.State.SessionEdits;
        _wiredScene3DSessionEdits = edits;
        edits.Changed += OnScene3DSessionEditsChanged;
        edits.TransformStateApplied += OnScene3DTransformStateApplied;
        edits.MaterialStateApplied += OnScene3DMaterialStateApplied;
        ViewModel.Scene3DPreview.QueueAllEditsRequested += OnScene3DQueueAllEditsRequested;
        ViewModel.Scene3DPreview.LeaveSceneGuardAsync = ConfirmLeaveScene3DSessionAsync;
        AddHandler(KeyDownEvent, OnScene3DSessionKeyDown, RoutingStrategies.Tunnel);
        InitializeEditHistoryHooks();
    }

    private void UnwireScene3DSessionEditHooks()
    {
        if (!_scene3DSessionHooksAttached)
        {
            return;
        }

        _scene3DSessionHooksAttached = false;
        var edits = _wiredScene3DSessionEdits ?? _scene3DCoordinator?.State.SessionEdits;
        _wiredScene3DSessionEdits = null;
        if (edits != null)
        {
            edits.Changed -= OnScene3DSessionEditsChanged;
            edits.TransformStateApplied -= OnScene3DTransformStateApplied;
            edits.MaterialStateApplied -= OnScene3DMaterialStateApplied;
        }
        ViewModel.Scene3DPreview.QueueAllEditsRequested -= OnScene3DQueueAllEditsRequested;
        ViewModel.Scene3DPreview.LeaveSceneGuardAsync = null;
        RemoveHandler(KeyDownEvent, OnScene3DSessionKeyDown);
    }

    private void OnScene3DTransformStateApplied(Scene3DTransformSessionEdit edit, bool fromHistory) => _scene3DCoordinator?.OnTransformStateApplied(edit, fromHistory);
    private void OnScene3DMaterialStateApplied(Scene3DMaterialSessionEdit edit, bool fromHistory) => _scene3DCoordinator?.OnMaterialStateApplied(edit, fromHistory);
    private void OnScene3DQueueAllEditsRequested()
    {
        if (!IsWindowClosingOrClosed && _scene3DCoordinator is { } coordinator)
        {
            TrackWindowInFlightTask(coordinator.QueueAllSessionEditsAsync(promptToOpenHub: true), "scene3d-queue-all-edits");
        }
    }

    private void OnScene3DSessionEditsChanged() => Scene3D.OnSessionEditsChanged();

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

    private void ResetScene3DSessionEdits(bool stopShaderView = true) =>
        Scene3D.ResetSessionEdits(stopShaderView);

    private void AttachScene3DSessionToTransformEditor(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName,
        Vector3 initialLocalPos,
        Quaternion initialLocalRot,
        Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer) =>
        Scene3D.AttachSessionToTransformEditor(
            vm, sourcePath, serializedEntryName, initialLocalPos, initialLocalRot, initialLocalScale, initialIsActive, initialLayer);

    private bool TryHandleScene3DSessionTransformLivePreview(SceneTransformEditorViewModel vm) =>
        Scene3D.TryHandleTransformLivePreview(vm);

    private void SyncScene3DSessionTransformRenderer(Scene3DTransformSessionEdit edit) =>
        Scene3D.SyncTransformRenderer(edit);

    private void ForgetScene3DSessionTransform(Scene3DTransformSessionEdit? edit) =>
        Scene3D.ForgetTransform(edit);

    private void AttachScene3DSessionToMaterialEditor(
        MaterialEditorViewModel vm,
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName) =>
        Scene3D.AttachSessionToMaterialEditor(vm, item, resolvedMaterial, sourcePath, serializedEntryName, materialDisplayName);

    private void ApplyMaterialStateToEditor(MaterialEditorViewModel vm, Scene3DMaterialEditState state) =>
        Scene3D.ApplyMaterialStateToEditor(vm, state);

    private bool TryHandleScene3DSessionMaterialSuppressed() =>
        Scene3D.TryHandleMaterialSuppressed();

    private bool TryCommitScene3DSessionMaterial(MaterialEditorViewModel vm, MaterialLivePreviewOverride liveOverride) =>
        Scene3D.TryCommitMaterial(vm, liveOverride);

    private void SyncScene3DSessionMaterialRenderer(Scene3DMaterialSessionEdit edit) =>
        Scene3D.SyncMaterialRenderer(edit);

    private void ForgetScene3DSessionMaterial(Scene3DMaterialSessionEdit? edit) =>
        Scene3D.ForgetMaterial(edit);

    private Task<bool> ConfirmLeaveScene3DSessionAsync() =>
        Scene3D.ConfirmLeaveSessionAsync();

    private bool DeferUntilScene3DSessionResolved(Action continuation) =>
        Scene3D.DeferUntilSessionResolved(continuation);

    private async Task<Scene3DLeavePromptChoice> ShowScene3DLeavePromptDialogAsync(int pendingCount)
    {
        string prompt = pendingCount == 1
            ? "This scene has 1 edit that was not sent to the Batch Queue yet.\n\nWhat do you want to do with it?"
            : $"This scene has {pendingCount} edits that were not sent to the Batch Queue yet.\n\nWhat do you want to do with them?";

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
        return result switch
        {
            MessageBoxResult.Primary => Scene3DLeavePromptChoice.SendToBatchQueue,
            MessageBoxResult.Secondary => Scene3DLeavePromptChoice.Discard,
            _ => Scene3DLeavePromptChoice.Cancel
        };
    }

    private Task<bool> ShowOpenModdingHubAfterScene3DQueueDialogAsync(int stagedCount, int totalQueued, int distinctFiles) =>
        MessageBox.ShowConfirmationAsync(
            this,
            $"Sent {stagedCount} edit(s) from this scene to the Batch Queue.\n\n" +
            $"Queue total: {totalQueued} edit(s) across {distinctFiles} file(s).\n\n" +
            "Open Modding Hub now to review or execute the Batch Queue?",
            title: "Added to Batch Queue",
            confirmLabel: "Open Modding Hub",
            cancelLabel: "Keep Editing");
}
