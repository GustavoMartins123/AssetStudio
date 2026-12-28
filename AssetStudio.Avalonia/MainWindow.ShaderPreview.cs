#nullable enable
using System;
using System.ComponentModel;
using System.Threading;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly MaterialShaderPreviewCoordinator _materialShaderPreviewCoordinator = new();

    private void ClearMaterialShaderPreviewSession() =>
        _materialShaderPreviewCoordinator.BeginShaderPreviewSession(string.Empty, null, null, isMaterial: false, fallbackOnD3D11Error: null);

    private void PreviewShader(AssetItem item, Shader shader)
    {
        if (IsWindowClosingOrClosed) return;
        var shaderName = MaterialShaderPreviewCoordinator.ResolveShaderDisplayName(item, shader);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Shader, item, isLoading: true, loadingStatusText: "Loading shader preview...");
        if (!MaterialShaderPreviewCoordinator.UsesShaderPreview(shader.version)) { ShowShaderLabTextFallback(item, shader, shaderName, null); return; }

        var projectPipelineHint = ProjectSession.GetAssetPipelineHint(shader.assetsFile?.originalPath, () => GetDetectedProjectRenderPipelineHint(shader.assetsFile?.originalPath));
        OpenMaterialShaderPreview(
            $"Shader: {shaderName}",
            token => MaterialShaderPreviewCoordinator.PrepareShaderScene(assetsManager, shader, null, EnsureIndexedExternalSourcesLoaded, ResolveSemanticRelationHandleForPreview, token, projectPipelineHint),
            shaderName: shaderName, unityVersion: shader.version, isMaterial: false,
            fallbackOnD3D11Error: error => ShowShaderLabTextFallback(item, shader, shaderName, error));
    }

    private void ShowShaderLabTextFallback(AssetItem item, Shader shader, string shaderName, string? d3d11FailureReason)
    {
        if (IsWindowClosingOrClosed) return;
        var capturedContext = CaptureCurrentExecutionToken();
        PreviewSession.SyncPreviewVersion(Interlocked.Increment(ref texturePreviewIdCounter));
        HideAnimationPlayback(); HidePreviewGeometryControls();
        _materialShaderPreviewCoordinator.ApplyShaderLabFallback(
            item, shader, shaderName, d3d11FailureReason, PreviewSession, hasGlControl: GLPreviewControl != null,
            renderPbrOnUi: (payload, overlayInfo, statusText) =>
            {
                if (IsWindowClosingOrClosed) return;
                _previewRequestCoordinator.CancelCurrent();
                if (GLPreviewControl != null) { GLPreviewControl.StopAnimation(); GLPreviewControl.SetMaterialPbrPreview(payload); GLPreviewControl.IsVisible = true; GLPreviewControl.Focus(); }
                TextPreviewBox.IsVisible = false; ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
                SetPreviewInfoOverlay(overlayInfo); StatusStripUpdate(statusText);
            },
            hideGlAndOverlayOnUi: () =>
            {
                if (IsWindowClosingOrClosed) return;
                GLPreviewControl?.StopAnimation(); if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false; ClearPreviewInfoOverlay();
            },
            beginAsyncRequest: () => { var tok = BeginAsyncPreviewRequest(out var rid, out var ver); return (rid, ver, tok); },
            isCurrent: (rid, ver, tok) => !IsWindowClosingOrClosed && IsPreviewRequestCurrent(rid, ver, tok) && IsExecutionTokenCurrentForActiveContext(capturedContext),
            isSelected: () => !IsWindowClosingOrClosed && ReferenceEquals(AssetListDataGrid.SelectedItem, item),
            dispatchToUi: action =>
            {
                if (IsWindowClosingOrClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsExecutionTokenCurrentForActiveContext(capturedContext)) action();
                });
            },
            applyTextOnUi: (text, status) => { if (IsWindowClosingOrClosed) return; TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; StatusStripUpdate(status); });
    }

    private void OpenMaterialShaderPreview(
        string info, Func<CancellationToken, ShaderPreviewScene> prepare,
        string? shaderName = null, int[]? unityVersion = null, bool isMaterial = false, Action<string>? fallbackOnD3D11Error = null)
    {
        if (IsWindowClosingOrClosed) return;
        if (_compositionRoot?.SharedPreviewDevicePool is { IsDisposed: false } pool)
        {
            PreviewSession.ShaderPreview.SetDevicePool(pool);
        }
        _materialShaderPreviewCoordinator.BeginShaderPreviewSession(info, shaderName, unityVersion, isMaterial, fallbackOnD3D11Error);
        TextPreviewBox.IsVisible = false; ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        HidePreviewGeometryControls(); PreviewSession.ShaderPreview.Open(prepare); GLPreviewControl.IsVisible = true; GLPreviewControl.Focus();
    }

    private void OnMaterialShaderPreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsWindowClosingOrClosed) return;
        _materialShaderPreviewCoordinator.HandleShaderPreviewChanged(
            PreviewSession, e.PropertyName, HideAnimationPlayback,
            stopAndHideGl: () => { if (IsWindowClosingOrClosed) return; GLPreviewControl.StopAnimation(); GLPreviewControl.IsVisible = false; },
            applyStatusUi: (overlay, status, reapplyDocked, startAnim, frames, fps) =>
            {
                if (IsWindowClosingOrClosed) return;
                SetPreviewInfoOverlay(overlay); if (reapplyDocked) ReapplyDockedMaterialEditorLivePreviewIfActive();
                TryApplyPendingWorkspaceTabPostLoadState();
                StatusStripUpdate(status);
                if (!startAnim) return;
                GLPreviewControl.StartMaterialShaderAnimation(frames, fps); ShowAnimationPlayback(frames);
                if (PreviewSession.IsDumpTabActive) GLPreviewControl.SuspendForHiddenTab();
            },
            applyErrorTextUi: (text, status) => { if (IsWindowClosingOrClosed) return; TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; StatusStripUpdate(status); });
    }

    private RenderPipelineKind? GetDetectedProjectRenderPipelineHint() => GetDetectedProjectRenderPipelineHint(null);
    private RenderPipelineKind? GetDetectedProjectRenderPipelineHint(string? assetSourcePath)
    {
        var env = ViewModel.Scene3DPreview.CurrentSnapshot?.Environment;
        var report = ProjectSession.CurrentAnalysisReport ?? CurrentProjectAnalysisReport ?? CurrentProjectAnalysisResult?.Report;
        var projectDescriptor = report?.FindPlayerPipeline(assetSourcePath)?.Descriptor ?? (report is { PlayerPipelines.Count: 1 } ? report.PlayerPipelines[0].Descriptor : null);
        return MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: env != null, sceneUsesUniversalPipeline: env?.UsesUniversalPipeline == true,
            sceneActiveRenderPipeline: env?.ActiveRenderPipeline, projectSessionPipeline: ProjectSession.CurrentAnalysisReport?.RenderPipeline,
            currentAnalysisReportPipeline: CurrentProjectAnalysisReport?.RenderPipeline, currentAnalysisResultPipeline: CurrentProjectAnalysisResult?.Report.RenderPipeline,
            sceneDescriptor: env?.PipelineDescriptor, projectDescriptor: projectDescriptor,
            activeSceneSourcePath: ViewModel.Scene3DPreview.ActiveSourcePath, assetSourcePath: assetSourcePath);
    }
}
