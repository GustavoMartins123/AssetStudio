#nullable enable
using System;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using System.Threading;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private bool TryPreviewTextAssetEmbeddedMedia(AssetItem assetItem, TextAsset m_TextAsset, byte[] data, TextAssetFormatDetectionResult detected, string fbxHeader)
    {
        switch (TextAssetMediaPreviewHelper.ClassifyEmbeddedMedia(detected))
        {
            case TextAssetEmbeddedDispatchKind.Video: PreviewTextAssetEmbeddedVideo(assetItem, m_TextAsset, data, detected); return true;
            case TextAssetEmbeddedDispatchKind.Audio: PreviewTextAssetEmbeddedAudio(assetItem, m_TextAsset, data, detected); return true;
            case TextAssetEmbeddedDispatchKind.Image: PreviewTextAssetEmbeddedImageAsync(assetItem, data, detected, fbxHeader); return true;
            case TextAssetEmbeddedDispatchKind.Font: PreviewTextAssetEmbeddedFontAsync(assetItem, data, detected, fbxHeader); return true;
            default: return false;
        }
    }

    private void PreviewTextAssetEmbeddedVideo(AssetItem assetItem, TextAsset m_TextAsset, byte[] data, TextAssetFormatDetectionResult detected)
    {
        var d = BuildTextAssetEmbeddedVideoDescriptor(assetItem, m_TextAsset, detected);
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        ClearPreviewInfoOverlay();
        PreviewEmbeddedVideoBytes(assetItem, d.Title, data, d.AssetIdKey, d.Extension, d.FormatLabel, d.ResolutionText, d.FrameRateText, d.AudioText, d.ReadyInfoText, defaultLoop: false);
        StatusStripUpdate($"Loaded embedded {detected.FormatName} TextAsset: {assetItem.Name} ({data.Length:N0} bytes)");
    }

    private void PreviewTextAssetEmbeddedAudio(AssetItem assetItem, TextAsset m_TextAsset, byte[] data, TextAssetFormatDetectionResult detected)
    {
        var plan = TextAssetMediaPreviewHelper.PrepareEmbeddedAudioPlan(assetItem, m_TextAsset, data, detected);
        HidePreviewSurfaces(clearInfo: true);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Audio, assetItem, title: plan.Title, metadataSummary: plan.MetadataSummary);
        AudioReset(); currentPreviewAudioClip = plan.SyntheticClip; EnsureAudioPlaybackService();
        MediaPlayback.SelectAudio(plan.Title, plan.InfoText); StatusStripUpdate(plan.StatusText);
    }

    private CancellationToken BeginEmbeddedMediaPreview(AssetItem assetItem, PreviewSurfaceKind kind, string loadingStatus, string stripStatus, out long requestId, out long previewVersion)
    {
        var token = BeginMediaPreviewRequest(out requestId, out previewVersion);
        PreviewSession.ActivateSurface(kind, assetItem, isLoading: true, loadingStatusText: loadingStatus);
        ClearPreviewCacheBadge(); StatusStripUpdate(stripStatus);
        return token;
    }

    private void PreviewTextAssetEmbeddedImageAsync(AssetItem assetItem, byte[] data, TextAssetFormatDetectionResult detected, string fbxHeader)
    {
        var token = BeginEmbeddedMediaPreview(assetItem, PreviewSurfaceKind.Texture,
            $"Loading embedded {detected.FormatId} image: {assetItem.Name}...", $"Loading embedded {detected.FormatName} TextAsset: {assetItem.Name}...", out var requestId, out var previewVersion);
        TextAssetMediaPreviewHelper.RunEmbeddedImagePreview(assetItem, data, detected, fbxHeader, MaxInlinePreviewTextureDimension, token,
            msg => logger.Log(LoggerEvent.Warning, msg),
            (bmp, overlay, status) =>
            {
                try
                {
                    PostPreviewBitmap(requestId, previewVersion, token, CreateWriteableBitmapFromSKBitmap(bmp), overlay, status, clearLoading: true);
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Warning, $"Embedded image preview conversion fallback for {assetItem.Name}: {ex.Message}");
                    var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
                    PostPreviewTextFallback(
                        requestId,
                        previewVersion,
                        token,
                        assetItem,
                        PreviewSurfaceKind.Text,
                        TruncatePreviewText(fallbackPreview.DetailsText),
                        $"TextAsset metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).",
                        monoFont: true);
                }
            },
            (fallback, status) => PostPreviewTextFallback(requestId, previewVersion, token, assetItem, PreviewSurfaceKind.Text, fallback, status, monoFont: true));
    }

    private void PreviewTextAssetEmbeddedFontAsync(AssetItem assetItem, byte[] data, TextAssetFormatDetectionResult detected, string fbxHeader)
    {
        var token = BeginEmbeddedMediaPreview(assetItem, PreviewSurfaceKind.Font,
            $"Rendering embedded {detected.FormatId} font: {assetItem.Name}...", $"Rendering embedded {detected.FormatName} TextAsset: {assetItem.Name}...", out var requestId, out var previewVersion);
        TextAssetMediaPreviewHelper.RunEmbeddedFontPreview(assetItem, data, detected, fbxHeader, () => !IsPreviewRequestCurrent(requestId, previewVersion, token), token,
            (png, overlay, status) =>
            {
                try
                {
                    PostPreviewBitmap(requestId, previewVersion, token, CreateBitmapFromPngBytes(png), overlay, status, clearLoading: true);
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Warning, $"Embedded font preview conversion fallback for {assetItem.Name}: {ex.Message}");
                    var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
                    PostPreviewTextFallback(
                        requestId,
                        previewVersion,
                        token,
                        assetItem,
                        PreviewSurfaceKind.Text,
                        TruncatePreviewText(fallbackPreview.DetailsText),
                        $"TextAsset font metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).",
                        monoFont: true);
                }
            },
            (fallback, status) => PostPreviewTextFallback(requestId, previewVersion, token, assetItem, PreviewSurfaceKind.Text, fallback, status, monoFont: true));
    }

    internal static (string Title, string AssetIdKey, string Extension, string FormatLabel, string ResolutionText, string FrameRateText, string AudioText, string ReadyInfoText)
        BuildTextAssetEmbeddedVideoDescriptor(AssetItem assetItem, TextAsset textAsset, TextAssetFormatDetectionResult detected) => TextAssetMediaPreviewHelper.BuildTextAssetEmbeddedVideoDescriptor(assetItem, textAsset, detected);
    internal static VideoClip CreateSyntheticVideoClipForTextAsset(TextAsset textAsset, string? displayName, byte[] videoBytes, TextAssetFormatDetectionResult detected) => TextAssetMediaPreviewHelper.CreateSyntheticVideoClipForTextAsset(textAsset, displayName, videoBytes, detected);
    internal static string BuildTextAssetEmbeddedAudioInfoText(TextAssetFormatDetectionResult detected) => TextAssetMediaPreviewHelper.BuildTextAssetEmbeddedAudioInfoText(detected);
    internal static AudioClip CreateSyntheticAudioClipForTextAsset(TextAsset textAsset, string? displayName, byte[] audioBytes, TextAssetFormatDetectionResult detected) => TextAssetMediaPreviewHelper.CreateSyntheticAudioClipForTextAsset(textAsset, displayName, audioBytes, detected);
    internal static SKBitmap? DecodeEmbeddedTextAssetImage(byte[] data, TextAssetFormatDetectionResult detected, string? assetName = null) => TextAssetMediaPreviewHelper.DecodeEmbeddedTextAssetImage(data, detected, assetName);
    internal static SKBitmap? TryDecodeDdsToSKBitmap(byte[] data, TextAssetFormatDetectionResult detected, string? assetName = null) => TextAssetMediaPreviewHelper.TryDecodeDdsToSKBitmap(data, detected, assetName);
}
