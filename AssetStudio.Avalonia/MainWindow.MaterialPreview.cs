#nullable enable
using System;
using System.Threading;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private MaterialPreviewHostCallbacks CreateMaterialPreviewHostCallbacks() => new(
        assetsManager, _sqliteCache, currentScanResult, GetCurrentCacheFolderPath(), textureChannels,
        MaxCachedPreviewTextureDimension, EnsureMaterialPreviewDependenciesLoaded, ResolveMaterialForPreview,
        GetMaterialTextureSlot, FindTextureForMaterial, FindTextureHandleForPPtr, GetMaterialParentAssetIdForSemanticCache,
        EnqueueLazySemanticRelationsBackfill, SetActivePreviewDependencyFiles,
        TryLoadCachedTexturePreviewThumbnailByAssetId, LoadTexturePreviewThumbnail,
        ApplyPreviewChannelMask, MakeAlphaOnlyTextureVisible);

    private void PreviewMaterial(AssetItem assetItem, Material m_Material, bool forceInteractivePbrForLiveEdit = false)
    {
        if (IsWindowClosingOrClosed) return;
        HideAnimationPlayback();
        if (forceInteractivePbrForLiveEdit && PreviewSession.ShaderPreview.IsActive) PreviewSession.ShaderPreview.Clear();
        if (GLPreviewControl != null) { GLPreviewControl.StopAnimation(); GLPreviewControl.IsVisible = false; }
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        currentPreviewTexture = null;

        var currentId = Interlocked.Increment(ref texturePreviewIdCounter);
        var token = BeginAsyncPreviewRequest(out var requestId, out _);
        var capturedContext = CaptureCurrentExecutionToken();
        var initialText = $"Material: {m_Material.m_Name}\n\nLoading material preview...";
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Material, assetItem, isLoading: true, loadingStatusText: "Loading material preview...");
        PreviewSession.TextContent = initialText;
        TextPreviewBox.Text = initialText; TextPreviewBox.IsVisible = true;
        ImagePreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
        ClearPreviewInfoOverlay(); StatusStripUpdate("Loading material preview...");

        _materialShaderPreviewCoordinator.StartMaterialPreview(
            m_Material, forceInteractivePbrForLiveEdit, CreateMaterialPreviewHostCallbacks(),
            isRequestCurrent: () => !IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, currentId, token) && IsExecutionTokenCurrentForActiveContext(capturedContext),
            isAssetSelected: () => !IsWindowClosingOrClosed && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem),
            dispatchToUi: action =>
            {
                if (IsWindowClosingOrClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsExecutionTokenCurrentForActiveContext(capturedContext)) action();
                });
            },
            openShaderPreviewOnUi: prepared => OpenPreparedMaterialShaderPreviewOnUi(assetItem, m_Material, prepared),
            applyFallbackOnUi: result => ApplyMaterialFallbackResultOnUi(assetItem, m_Material, result, currentId, requestId, token),
            showErrorOnUi: ShowMaterialTextFallbackOnUi, token: token);
    }

    private void OpenPreparedMaterialShaderPreviewOnUi(AssetItem assetItem, Material m_Material, MaterialPreparationResult prepared)
    {
        if (IsWindowClosingOrClosed) return;
        var projectPipelineHint = ProjectSession.GetAssetPipelineHint(m_Material.assetsFile?.originalPath, () => GetDetectedProjectRenderPipelineHint(m_Material.assetsFile?.originalPath));
        var capturedContext = CaptureCurrentExecutionToken();
        var fallback = _materialShaderPreviewCoordinator.CreateD3D11MaterialFallbackHandler(
            m_Material, prepared, CreateMaterialPreviewHostCallbacks,
            beginFallbackRequest: () => { var fid = Interlocked.Increment(ref texturePreviewIdCounter); var tok = BeginAsyncPreviewRequest(out var rid, out _); return (fid, rid, tok); },
            isErrorTargetCurrent: (fid, rid, tok) => !IsWindowClosingOrClosed && !tok.IsCancellationRequested && (rid == 0 || _previewRequestCoordinator.IsCurrent(rid)) && fid == texturePreviewIdCounter && IsExecutionTokenCurrentForActiveContext(capturedContext) && ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem),
            dispatchToUi: action =>
            {
                if (IsWindowClosingOrClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsWindowClosingOrClosed && IsExecutionTokenCurrentForActiveContext(capturedContext)) action();
                });
            },
            applyFallbackOnUi: (res, fid, rid, tok) => ApplyMaterialFallbackResultOnUi(assetItem, m_Material, res, fid, rid, tok),
            showErrorOnUi: ShowMaterialTextFallbackOnUi);
        OpenMaterialShaderPreview(
            prepared.PreviewData.InfoText,
            shaderToken => MaterialShaderPreviewCoordinator.PrepareMaterialShaderScene(assetsManager, m_Material, EnsureIndexedExternalSourcesLoaded, ResolveSemanticRelationHandleForPreview, shaderToken, projectPipelineHint),
            shaderName: prepared.PreviewData.ResolvedShaderName, unityVersion: m_Material.version, isMaterial: true, fallbackOnD3D11Error: fallback);
    }

    private void ApplyMaterialFallbackResultOnUi(
        AssetItem assetItem, Material m_Material, MaterialFallbackPreviewResult result,
        long currentId, long requestId, CancellationToken cancellationToken)
    {
        if (IsWindowClosingOrClosed) return;
        if (result.Kind == MaterialFallbackRenderOutcomeKind.TextOnly)
        {
            if (currentId != texturePreviewIdCounter || !ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem)) return;
            PreviewSession.UpdateShaderPreviewDiagnostic(result.Diagnostic);
            ShowMaterialTextFallbackOnUi(result.Diagnostic.BuildOverlayHeader() + "\n\n" + result.InfoText, result.StatusText, clearLoading: true);
            return;
        }

        try
        {
            if (IsWindowClosingOrClosed || cancellationToken.IsCancellationRequested || (requestId != 0 && !_previewRequestCoordinator.IsCurrent(requestId)) || currentId != texturePreviewIdCounter
                || (!ReferenceEquals(AssetListDataGrid.SelectedItem, assetItem) && !ReferenceEquals(_dockedMaterialEditorItem, assetItem)))
                return;

            PreviewSession.IsLoading = false; PreviewSession.UpdateShaderPreviewDiagnostic(result.Diagnostic); currentPreviewTexture = result.PreviewTexture;
            if (result.Kind == MaterialFallbackRenderOutcomeKind.HdrpShaderScene && result.PbrPayload is { } hdrpPayload)
            {
                OpenMaterialShaderPreview(result.InfoText, _ => MaterialShaderPreviewCoordinator.CreateHdrpLitPreviewScene(hdrpPayload), hdrpPayload.Surface.ShaderName, m_Material.version, isMaterial: true);
                return;
            }
            if (GLPreviewControl != null && result.PbrPayload != null)
            {
                GLPreviewControl.SetMaterialPbrPreview(result.PbrPayload); GLPreviewControl.IsVisible = true;
                HidePreviewGeometryControls(); GLPreviewControl.Focus(); ReapplyDockedMaterialEditorLivePreviewIfActive(assetItem);
            }
            ImagePreviewBox.IsVisible = false; TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
            SetPreviewInfoOverlay(result.OverlayInfoText ?? string.Empty);
            if (result.PreviewTexture != null && !result.BaseDecodeUnavailable) UpdatePreviewCacheBadge(fromCache: result.MaterialPreviewFromCache, sourceKind: "material");
            else ClearPreviewCacheBadge();
            TryApplyPendingWorkspaceTabPostLoadState();
            StatusStripUpdate(result.StatusText);
        }
        catch (Exception ex)
        {
            logger.Log(LoggerEvent.Error, $"Material preview UI failed for {m_Material.m_Name}: {ex}");
            if (!IsWindowClosingOrClosed && currentId == texturePreviewIdCounter) ShowMaterialTextFallbackOnUi(result.InfoText + "\n[Error showing preview texture: " + ex.Message + "]", "Material preview UI error.", clearLoading: false);
        }
    }

    private void ShowMaterialTextFallbackOnUi(string text, string statusText, bool clearLoading)
    {
        if (IsWindowClosingOrClosed) return;
        if (clearLoading) PreviewSession.IsLoading = false;
        TextPreviewBox.Text = text; TextPreviewBox.IsVisible = true; ImagePreviewBox.IsVisible = false;
        ClearPreviewInfoOverlay(); if (GLPreviewControl != null) GLPreviewControl.IsVisible = false; ClearPreviewCacheBadge(); StatusStripUpdate(statusText);
    }
}
