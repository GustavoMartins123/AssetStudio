#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal async Task OpenStructuredInspectorCommandHandlerAsync()
    {
        if (IsWindowClosingOrClosed) return;
        var document = await StructuredPreview.PrepareStructuredInspectorDocumentAsync(CaptureStructuredInspectorSelection());
        if (document == null || IsWindowClosingOrClosed) return;
        StructuredInspectorViewModel? viewModel = null;
        viewModel = new StructuredInspectorViewModel(
            document: document, navigateToPPtrAsync: NavigateFromStructuredInspectorPPtrAsync,
            openWorkbenchAsync: () => OpenStructuredEditWorkbenchForInspectorAsync(viewModel?.Document ?? document),
            inspectReferenceAsync: refItem => StructuredPreview.BuildInspectorDocumentForReferenceAsync(refItem),
            revealReferenceInMainWindowAsync: RevealFromStructuredInspectorReferenceAsync,
            livePreviewChangedAsync: ApplyStructuredEditsLivePreviewAsync);
        var window = new StructuredInspectorWindow(viewModel);
        if (IsVisible) window.Show(this); else window.Show();
        StatusStripUpdate($"Opened Structured Inspector: {document.ObjectName} ({document.TotalFieldCount} fields, {document.TotalPPtrCount} PPtrs)");
    }

    private StructuredInspectorSelection CaptureStructuredInspectorSelection()
    {
        AssetReferenceItem? selectedRef = RightTabControl?.SelectedIndex == 2 ? (ReferencesListBox?.SelectedItem as AssetReferenceItem) ?? (ReferencedByListBox?.SelectedItem as AssetReferenceItem) : null;
        if (selectedRef != null && !selectedRef.IsNavigable) selectedRef = null;
        GameObjectNode? selectedSceneNode = selectedRef == null && LeftTabControl?.SelectedIndex == 0 ? SceneTreeView?.SelectedItem as GameObjectNode ?? SceneHierarchy.SelectedNode : null;
        AssetItem? selectedAssetItem = selectedRef == null && selectedSceneNode == null ? AssetListDataGrid?.SelectedItem as AssetItem : null;
        return new StructuredInspectorSelection(selectedRef, selectedSceneNode, selectedAssetItem);
    }

    private Task NavigateFromStructuredInspectorPPtrAsync(StructuredInspectorNode node) => node == null || !node.IsPPtrNavigable ? Task.CompletedTask : DispatchNavigateToReferenceAsync(node.ToReferenceItem());
    private Task RevealFromStructuredInspectorReferenceAsync(AssetReferenceItem referenceItem) => referenceItem == null || !referenceItem.IsNavigable ? Task.CompletedTask : DispatchNavigateToReferenceAsync(referenceItem);

    private Task DispatchNavigateToReferenceAsync(AssetReferenceItem? referenceItem) =>
        referenceItem == null || IsWindowClosingOrClosed ? Task.CompletedTask :
        (Dispatcher.UIThread.CheckAccess() ? NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true) : Dispatcher.UIThread.InvokeAsync(() => NavigateToReferencedAssetCoreAsync(referenceItem, recordHistory: true)));

    private async Task OpenStructuredEditWorkbenchForInspectorAsync(StructuredInspectorDocument document)
    {
        if (document == null || !document.HasSourceFilePath) { StatusStripUpdate("The selected inspector document has no source file path for editing."); return; }
        var viewModel = new StructuredEditWorkbenchViewModel(document.SourceFilePath, document.PathId, document.SerializedFileName);
        StatusStripUpdate($"Probing '{document.ObjectName}' in Structured Edit Workbench...");
        if (!await viewModel.ProbeContainerAsync()) { StatusStripUpdate("Structured edit workbench could not probe the inspector source file."); return; }
        void OnLivePreviewCommandsChanged(IReadOnlyList<AssetEditCommand> commands) => _ = ApplyStructuredEditsLivePreviewAsync(commands);
        viewModel.LivePreviewCommandsChanged += OnLivePreviewCommandsChanged;
        var window = new StructuredEditWorkbenchWindow(viewModel);
        try { if (IsVisible) await window.ShowDialog(this); else window.Show(); }
        finally { viewModel.LivePreviewCommandsChanged -= OnLivePreviewCommandsChanged; await ApplyStructuredEditsLivePreviewAsync(Array.Empty<AssetEditCommand>()); }
    }

    private async Task ApplyStructuredEditsLivePreviewAsync(IReadOnlyList<AssetEditCommand> stagedCommands)
    {
        if (IsWindowClosingOrClosed) return;

        var cts = new CancellationTokenSource();
        long version = Interlocked.Increment(ref _uiVirtualizationState.StructuredLivePreviewVersion);
        var previous = Interlocked.Exchange(ref _uiVirtualizationState.StructuredLivePreviewCts, cts);
        if (previous != null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
            finally { previous.Dispose(); }
        }

        try
        {
            var ct = cts.Token;
            StructuredLivePreviewOverrides overrides;
            if (stagedCommands == null || stagedCommands.Count == 0)
            {
                overrides = StructuredLivePreviewOverrides.Empty;
            }
            else
            {
                var computeTask = StructuredPreview.ComputeStructuredLivePreviewOverridesAsync(stagedCommands);
                _ = computeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                overrides = await computeTask.WaitAsync(ct);
            }

            if (IsWindowClosingOrClosed || ct.IsCancellationRequested || version != Interlocked.Read(ref _uiVirtualizationState.StructuredLivePreviewVersion))
            {
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsWindowClosingOrClosed || ct.IsCancellationRequested || version != Interlocked.Read(ref _uiVirtualizationState.StructuredLivePreviewVersion))
                {
                    return;
                }

                if (overrides.MaterialOverrides.Count == 0) { PreviewSession.ShaderPreview.ClearLiveMaterialOverride(); GLPreviewControl?.ClearScene3DLiveMaterialOverrides(); }
                else foreach (var liveMat in overrides.MaterialOverrides) { if (PreviewSession.ShaderPreview.IsActive) PreviewSession.ShaderPreview.ApplyLiveMaterialOverride(liveMat); GLPreviewControl?.ApplyScene3DLiveMaterialOverride(liveMat); }
                if (overrides.TransformOverrides.Count == 0) GLPreviewControl?.ClearScene3DLiveTransformOverrides();
                else foreach (var liveTr in overrides.TransformOverrides) GLPreviewControl?.ApplyScene3DLiveTransformOverride(liveTr);
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _uiVirtualizationState.StructuredLivePreviewCts, null, cts), cts))
            {
                try { cts.Dispose(); } catch (ObjectDisposedException) { }
            }
        }
    }
}
