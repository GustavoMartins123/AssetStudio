#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using Avalonia.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private readonly MediaPreviewCoordinator _mediaPreview = new();
    private readonly ConcurrentDictionary<global::Avalonia.Media.Imaging.Bitmap, byte> _pendingPostedBitmaps = new(global::System.Collections.Generic.ReferenceEqualityComparer.Instance);
    private Sprite? _spriteDependenciesLoadedFor;

    private void DisposePendingPostedBitmaps()
    {
        foreach (var bitmap in _pendingPostedBitmaps.Keys)
        {
            if (_pendingPostedBitmaps.TryRemove(bitmap, out _))
            {
                try { bitmap.Dispose(); } catch { }
            }
        }
    }

    private void PreviewTexture2D(AssetItem assetItem, Texture2D m_Texture2D)
    {
        currentPreviewTexture = m_Texture2D;
        _mediaPreview.BeginTexturePreview(m_Texture2D, TextureMipmap);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Texture, assetItem, isLoading: true);
        UpdateImagePreview();
    }

    private void PreviewSprite(AssetItem assetItem, Sprite m_Sprite)
    {
        currentPreviewSprite = m_Sprite;
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Sprite, assetItem, isLoading: true);
        UpdateImagePreview();
    }

    private void PreviewFont(AssetItem assetItem, AssetStudio.Font m_Font)
    {
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Font, assetItem, isLoading: true);
        var token = BeginMediaPreviewRequest(out var requestId, out var previewVersion);
        ClearPreviewCacheBadge();
        StatusStripUpdate(m_Font.m_FontData is { Length: > 0 } ? "Rendering font preview..." : "Loading legacy font atlas & metadata...");
        MediaPreviewCoordinator.RunFontPreview(
            assetsManager, m_Font, MaxInlinePreviewTextureDimension, () => !IsPreviewRequestCurrent(requestId, previewVersion, token), token,
            assets => SetActivePreviewDependencyFiles(assets), (tex, maxDim) => LoadTexturePreviewThumbnail(tex, maxDim),
            ResolveSemanticRelationHandleForPreview, FindTextureForMaterial,
            (png, info, status) =>
            {
                try
                {
                    PostPreviewBitmap(requestId, previewVersion, token, CreateBitmapFromPngBytes(png), info, status, clearLoading: true);
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Warning, $"Font PNG preview conversion failed for {assetItem.Name}: {ex.Message}");
                    PostPreviewTextFallback(
                        requestId,
                        previewVersion,
                        token,
                        assetItem,
                        PreviewSurfaceKind.Font,
                        TruncatePreviewText(FontAssetPreviewRenderer.BuildFallbackText(m_Font, ex.Message)),
                        $"Unsupported font preview: {ex.Message}");
                }
            },
            (atlas, info, status) =>
            {
                try
                {
                    PostPreviewBitmap(requestId, previewVersion, token, CreateWriteableBitmapFromSKBitmap(atlas), info, status, clearLoading: true);
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Warning, $"Legacy font atlas conversion failed for {assetItem.Name}: {ex.Message}");
                    PostPreviewTextFallback(
                        requestId,
                        previewVersion,
                        token,
                        assetItem,
                        PreviewSurfaceKind.Font,
                        TruncatePreviewText(FontAssetPreviewRenderer.BuildLegacyFontFallbackText(m_Font, ex.Message)),
                        $"Legacy font preview error: {ex.Message}");
                }
            },
            (fallback, status) => PostPreviewTextFallback(requestId, previewVersion, token, assetItem, PreviewSurfaceKind.Font, fallback, status));
    }

    private Texture2D? ResolveTexturePPtrForOwnerPreview(AssetStudio.Object owner, PPtr<Texture> textureRef) => MediaPreviewCoordinator.ResolveTexturePPtrForOwnerPreview(assetsManager, owner, textureRef, ResolveSemanticRelationHandleForPreview);
    private static void ApplyPreviewChannelMask(SKBitmap image, bool[] channels, int validChannel) => MediaPreviewCoordinator.ApplyPreviewChannelMask(image, channels, validChannel);
    private static void MakeAlphaOnlyTextureVisible(SKBitmap image) => MediaPreviewCoordinator.MakeAlphaOnlyTextureVisible(image);
    private static bool LimitInlinePreviewImage(ref SKBitmap image) => LimitPreviewImage(ref image, MaxInlinePreviewTextureDimension);
    private static bool LimitPreviewImage(ref SKBitmap image, int maxDimension) => MediaPreviewCoordinator.LimitPreviewImage(ref image, maxDimension);
    private void UpdateGpuTextureInfo() { if (_mediaPreview.BuildGpuTextureInfoOverlay(textureChannels) is { } overlay) SetPreviewInfoOverlay(overlay); }
    private CancellationToken BeginMediaPreviewRequest(out long requestId, out long previewVersion) { Interlocked.Increment(ref texturePreviewIdCounter); return BeginAsyncPreviewRequest(out requestId, out previewVersion); }
    private void DispatchIfCurrent(long requestId, long previewVersion, CancellationToken token, Action action)
    {
        if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsWindowClosingOrClosed && IsPreviewRequestCurrent(requestId, previewVersion, token)) action();
        });
    }
    private static global::Avalonia.Media.Imaging.Bitmap CreateBitmapFromPngBytes(byte[] pngBytes) { using var ms = new ReadOnlyMemoryStream(pngBytes); return new global::Avalonia.Media.Imaging.Bitmap(ms); }
    public static unsafe void CopyBgraBitmapToFramebuffer(SKBitmap source, IntPtr destinationAddress, int destinationRowBytes) => MediaPreviewCoordinator.CopyBgraBitmapToFramebuffer(source, destinationAddress, destinationRowBytes);

    private void EnsureSpriteDependenciesInBackground(Sprite sprite, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(Volatile.Read(ref _spriteDependenciesLoadedFor), sprite)) return;
        EnsureSpritePreviewDependenciesLoaded(sprite, cancellationToken);
        Volatile.Write(ref _spriteDependenciesLoadedFor, sprite);
    }

    private void ShowTextureGpuError(string reason)
    {
        if (IsWindowClosingOrClosed) return;
        string message = $"GPU texture preview failed: {reason}";
        logger.Log(LoggerEvent.Warning, message);
        PreviewSession.IsLoading = false;
        TextureGLPreview.IsVisible = false; ImagePreviewBox.IsVisible = false;
        StatusStripUpdate(message); SetPreviewInfoOverlay(message);
    }

    private void UpdateImagePreview()
    {
        if (IsWindowClosingOrClosed) return;
        var tex = currentPreviewTexture; var mip = _mediaPreview.CurrentTextureMipLevel;
        var sprite = currentPreviewSprite; var texArray = _mediaPreview.CurrentTextureArray; var slice = _mediaPreview.CurrentTextureArraySlice;
        if (tex == null && sprite == null && texArray == null) return;
        var token = BeginMediaPreviewRequest(out var requestId, out var previewVersion);
        PreviewSession.SetChannels(textureChannels);
        var channelsSnapshot = (bool[])textureChannels.Clone();

        if (useGpuTexturePreview && TextureGLPreview != null)
        {
            var control = TextureGLPreview; HidePreviewSurfaces(hideTextureGl: false); control.IsVisible = true; StatusStripUpdate("Loading preview (GPU)...");
            _ = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) return;
                await MediaPreviewCoordinator.RunGpuTexturePreparationAsync(
                    control.GetBackendOnUiAsync, tex, mip, sprite, texArray, slice, EnsureSpriteDependenciesInBackground,
                    (t, caps, ct) => TextureGLPreviewControl.PrepareGpuTexturePayload(t, caps, ct),
                    (bmp, caps, ct) => TextureGLPreviewControl.PrepareGpuImagePayload(bmp, caps, ct),
                    (payload, info, backend) => DispatchIfCurrent(requestId, previewVersion, token, () => ApplyPreparedGpuTexture(control, payload, info, backend)),
                    err => DispatchIfCurrent(requestId, previewVersion, token, () => ShowTextureGpuError(err)), token);
            });
            return;
        }

        if (TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        StatusStripUpdate("Loading preview (CPU)...");
        MediaPreviewCoordinator.RunCpuImagePreview(
            tex, mip, sprite, texArray, slice, channelsSnapshot, MaxInlinePreviewTextureDimension,
            (t, d) => LoadTexturePreviewThumbnail(t, d), EnsureSpriteDependenciesInBackground, token,
            result =>
            {
                try
                {
                    PostPreviewBitmap(requestId, previewVersion, token, CreateWriteableBitmapFromSKBitmap(result.Image!), result.InfoText, result.StatusText, clearLoading: true, updateCacheBadge: true, fromCache: result.FromCache, sourceKind: result.SourceKind);
                }
                catch (Exception ex)
                {
                    logger.Log(LoggerEvent.Warning, $"CPU image preview conversion failed: {ex.Message}");
                    DispatchIfCurrent(requestId, previewVersion, token, () =>
                    {
                        PreviewSession.IsLoading = false;
                        ClearPreviewCacheBadge();
                        StatusStripUpdate($"Error generating preview: {ex.Message}");
                        ImagePreviewBox.IsVisible = false;
                        ClearPreviewInfoOverlay();
                    });
                }
            },
            reason => DispatchIfCurrent(requestId, previewVersion, token, () => { PreviewSession.IsLoading = false; ClearPreviewCacheBadge(); StatusStripUpdate(reason); ImagePreviewBox.IsVisible = false; ClearPreviewInfoOverlay(); }));
    }

    private void ApplyPreparedGpuTexture(TextureGLPreviewControl control, PreparedGpuTexturePayload payload, string infoText, string backendName)
    {
        if (IsWindowClosingOrClosed) return;
        try
        {
            HidePreviewSurfaces(hideTextureGl: false); control.IsVisible = true; control.Focus();
            control.SetPreparedTexture(payload); control.SetChannels(textureChannels);
            PreviewSession.IsLoading = false;
            _mediaPreview.SetGpuTextureInfo(infoText, backendName); UpdateGpuTextureInfo(); ClearPreviewCacheBadge();
            TryApplyPendingWorkspaceTabPostLoadState();
            StatusStripUpdate("'Ctrl'+'R'/'G'/'B'/'A' for Channel Toggle | Drag to Pan, Scroll to Zoom");
        }
        catch (Exception ex) { ShowTextureGpuError(ex.Message); }
    }

    private void HidePreviewSurfaces(bool hideTextureGl = true, bool clearInfo = false)
    {
        if (IsWindowClosingOrClosed) return;
        TextPreviewBox.IsVisible = false; ImagePreviewBox.IsVisible = false;
        if (GLPreviewControl != null) GLPreviewControl.IsVisible = false;
        if (hideTextureGl && TextureGLPreview != null) TextureGLPreview.IsVisible = false;
        PreviewLabel.IsVisible = false; if (clearInfo) ClearPreviewInfoOverlay();
    }

    private void PostPreviewBitmap(long requestId, long previewVersion, CancellationToken token, global::Avalonia.Media.Imaging.Bitmap bitmap,
        string infoText, string statusText, bool clearLoading = true, bool updateCacheBadge = false, bool fromCache = false, string? sourceKind = null)
    {
        if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) { bitmap.Dispose(); return; }
        _pendingPostedBitmaps[bitmap] = 0;
        if (IsWindowClosingOrClosed)
        {
            if (_pendingPostedBitmaps.TryRemove(bitmap, out _))
            {
                try { bitmap.Dispose(); } catch { }
            }
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_pendingPostedBitmaps.TryRemove(bitmap, out _))
            {
                return;
            }

            if (IsWindowClosingOrClosed || !IsPreviewRequestCurrent(requestId, previewVersion, token)) { bitmap.Dispose(); return; }
            if (clearLoading) PreviewSession.IsLoading = false;
            ReplaceImagePreviewBitmap(bitmap, showImageBox: true);
            TextPreviewBox.IsVisible = false; PreviewLabel.IsVisible = false;
            SetPreviewInfoOverlay(infoText); if (updateCacheBadge) UpdatePreviewCacheBadge(fromCache: fromCache, sourceKind: sourceKind);
            if (clearLoading) TryApplyPendingWorkspaceTabPostLoadState();
            StatusStripUpdate(statusText);
        });
    }

    private void PostPreviewTextFallback(long requestId, long previewVersion, CancellationToken token, AssetItem assetItem,
        PreviewSurfaceKind kind, string text, string statusText, bool monoFont = false) =>
        DispatchIfCurrent(requestId, previewVersion, token, () =>
        {
            PreviewSession.ShowTextPreview(text, kind, assetItem, truncate: false);
            if (monoFont) { TextPreviewBox.FontFamily = TextAssetMonoFontFamily; TextPreviewBox.FontSize = 13; }
            TextPreviewBox.Text = text; ImagePreviewBox.IsVisible = false; TextPreviewBox.IsVisible = true; PreviewLabel.IsVisible = false;
            ClearPreviewInfoOverlay(); StatusStripUpdate(statusText);
        });

    public static global::Avalonia.Media.Imaging.WriteableBitmap CreateWriteableBitmapFromSKBitmap(SKBitmap image)
    {
        using var converted = MediaPreviewCoordinator.ConvertToBgra8888IfNeeded(image, out var source);
        var alpha = source.AlphaType switch { SKAlphaType.Opaque => global::Avalonia.Platform.AlphaFormat.Opaque, SKAlphaType.Premul => global::Avalonia.Platform.AlphaFormat.Premul, _ => global::Avalonia.Platform.AlphaFormat.Unpremul };
        var wb = new global::Avalonia.Media.Imaging.WriteableBitmap(new global::Avalonia.PixelSize(source.Width, source.Height), new global::Avalonia.Vector(96, 96), global::Avalonia.Platform.PixelFormat.Bgra8888, alpha);
        try { using var fb = wb.Lock(); CopyBgraBitmapToFramebuffer(source, fb.Address, fb.RowBytes); return wb; }
        catch { wb.Dispose(); throw; }
    }
}
