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

    private void PreviewShader(AssetItem item, Shader shader)
    {
        var shaderName = MaterialShaderPreviewCoordinator.ResolveShaderDisplayName(item, shader);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Shader, item, isLoading: true, loadingStatusText: "Loading shader preview...");
        if (!MaterialShaderPreviewCoordinator.UsesShaderPreview(shader.version)) { ShowShaderLabTextFallback(item, shader, shaderName, null); return; }

        var projectPipelineHint = GetDetectedProjectRenderPipelineHint();
        OpenMaterialShaderPreview(
            $"Shader: {shaderName}",
            token => MaterialShaderPreviewCoordinator.PrepareShaderScene(assetsManager, shader, null, EnsureIndexedExternalSourcesLoaded, ResolveSemanticRelationHandleForPreview, token, projectPipelineHint),
            shaderName: shaderName, unityVersion: shader.version, isMaterial: false,
            fallbackOnD3D11Error: error => ShowShaderLabTextFallback(item, shader, shaderName, error));
    }

    private void ShowShaderLabTextFallback(AssetItem item, Shader shader, string shaderName, string? d3d11FailureReason)
    {
        PreviewSession.SyncPreviewVersion(Interlocked.Increment(ref texturePreviewIdCounter));
        HideAnimationPlayback(); HidePreviewGeometryControls();
        _materialShaderPreviewCoordinator.ApplyShaderLabFallback(
            item, shader, shaderName, d3d11FailureReason, PreviewSession, hasGlControl: GLPreviewControl != null,
            renderPbrOnUi: (payload, overlayInfo, statusText) =>
            {
                _previewRequestCoordinator.CancelCurrent();
                if (GLPreviewControl != null) { GLPreviewControl.StopAnimation(); GLPreviewControl.SetMaterialPbrPreview(payload); GLPreviewControl.IsVisible = true; GLPreviewControl.Focus(); }
                TextPreviewBox.IsVisible = false; ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
                SetPreviewInfoOverlay(overlayInfo); StatusStripUpdate(statusText);
            },
            hideGlAndOverlayOnUi: () =>
            {
                GLPreviewControl?.StopAnimation(); if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
                ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false; ClearPreviewInfoOverlay();
            },
            beginAsyncRequest: () => { var tok = BeginAsyncPreviewRequest(out var rid, out var ver); return (rid, ver, tok); },
            isCurrent: IsPreviewRequestCurrent,
            isSelected: () => ReferenceEquals(AssetListDataGrid.SelectedItem, item),
            dispatchToUi: action => Dispatcher.UIThread.Post(action),
            applyTextOnUi: (text, status) => { TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; StatusStripUpdate(status); });
    }

    private void OpenMaterialShaderPreview(
        string info, Func<CancellationToken, ShaderPreviewScene> prepare,
        string? shaderName = null, int[]? unityVersion = null, bool isMaterial = false, Action<string>? fallbackOnD3D11Error = null)
    {
        _materialShaderPreviewCoordinator.BeginShaderPreviewSession(info, shaderName, unityVersion, isMaterial, fallbackOnD3D11Error);
        TextPreviewBox.IsVisible = false; ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        HidePreviewGeometryControls(); PreviewSession.ShaderPreview.Open(prepare); GLPreviewControl.IsVisible = true; GLPreviewControl.Focus();
    }

    private void OnMaterialShaderPreviewChanged(object? sender, PropertyChangedEventArgs e) =>
        _materialShaderPreviewCoordinator.HandleShaderPreviewChanged(
            PreviewSession, e.PropertyName, HideAnimationPlayback,
            stopAndHideGl: () => { GLPreviewControl.StopAnimation(); GLPreviewControl.IsVisible = false; },
            applyStatusUi: (overlay, status, reapplyDocked, startAnim, frames, fps) =>
            {
                SetPreviewInfoOverlay(overlay); if (reapplyDocked) ReapplyDockedMaterialEditorLivePreviewIfActive(); StatusStripUpdate(status);
                if (!startAnim) return;
                GLPreviewControl.StartMaterialShaderAnimation(frames, fps); ShowAnimationPlayback(frames);
                if (PreviewSession.IsDumpTabActive) GLPreviewControl.SuspendForHiddenTab();
            },
            applyErrorTextUi: (text, status) => { TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; StatusStripUpdate(status); });

    private RenderPipelineKind? GetDetectedProjectRenderPipelineHint()
    {
        var env = ViewModel.Scene3DPreview.CurrentSnapshot?.Environment;
        return MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: env != null, sceneUsesUniversalPipeline: env?.UsesUniversalPipeline == true,
            sceneActiveRenderPipeline: env?.ActiveRenderPipeline, projectSessionPipeline: ProjectSession.CurrentAnalysisReport?.RenderPipeline,
            currentAnalysisReportPipeline: CurrentProjectAnalysisReport?.RenderPipeline, currentAnalysisResultPipeline: CurrentProjectAnalysisResult?.Report.RenderPipeline);
    }
}
