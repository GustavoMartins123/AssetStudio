using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview;

public enum TextAssetEmbeddedDispatchKind
{
    None = 0,
    Video = 1,
    Audio = 2,
    Image = 3,
    Font = 4
}

public readonly record struct RgbColor(byte R, byte G, byte B);

public sealed record DialogueThemeColorSpec(
    RgbColor ActiveBg,
    RgbColor InactiveBg,
    RgbColor InactiveFg,
    RgbColor NoteBg,
    RgbColor NoteBorder,
    RgbColor DialogueBg,
    RgbColor DialogueBorder,
    RgbColor TitleFg,
    RgbColor MetaFg,
    RgbColor BodyFg,
    RgbColor FooterFg);

public readonly record struct TextAssetDialogueCardData(
    string Title,
    string OffsetText,
    string BodyText,
    string FooterText,
    bool IsNote);

public sealed record TextAssetEmbeddedAudioPlan(
    AudioClip SyntheticClip,
    string Title,
    string InfoText,
    string MetadataSummary,
    string StatusText);

public sealed class TextAssetEmbeddedImageResult : IDisposable
{
    public TextAssetEmbeddedImageResult(
        SKBitmap? bitmap = null,
        string overlayText = "",
        string statusText = "",
        string? fallbackText = null,
        string? fallbackStatusText = null,
        string? warningLog = null)
    {
        Bitmap = bitmap;
        OverlayText = overlayText;
        StatusText = statusText;
        FallbackText = fallbackText;
        FallbackStatusText = fallbackStatusText;
        WarningLog = warningLog;
    }

    public SKBitmap? Bitmap { get; }
    public string OverlayText { get; }
    public string StatusText { get; }
    public string? FallbackText { get; }
    public string? FallbackStatusText { get; }
    public string? WarningLog { get; }

    public void Dispose()
    {
        Bitmap?.Dispose();
    }
}

public sealed record TextAssetEmbeddedFontResult(
    byte[]? PngBytes = null,
    string? OverlayText = null,
    string? StatusText = null,
    string? FallbackText = null,
    string? FallbackStatusText = null);

public sealed record TextAssetStandardPreviewResult(
    TextAssetPreviewResult? Preview,
    string? TruncatedDetails,
    string StatusText,
    string? ErrorText = null,
    string? ErrorLog = null);

public static class TextAssetMediaPreviewHelper
{
    private static readonly PropertyInfo? VideoClipWidthProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_Width));
    private static readonly PropertyInfo? VideoClipHeightProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_Height));
    private static readonly PropertyInfo? VideoClipProxyWidthProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_ProxyWidth));
    private static readonly PropertyInfo? VideoClipProxyHeightProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_ProxyHeight));
    private static readonly PropertyInfo? VideoClipFrameRateProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_FrameRate));
    private static readonly PropertyInfo? VideoClipFrameCountProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_FrameCount));
    private static readonly PropertyInfo? VideoClipAudioChannelCountProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_AudioChannelCount));
    private static readonly PropertyInfo? VideoClipAudioSampleRateProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_AudioSampleRate));
    private static readonly PropertyInfo? VideoClipAudioLanguageProperty = typeof(VideoClip).GetProperty(nameof(VideoClip.m_AudioLanguage));

    public static TextAssetEmbeddedDispatchKind ClassifyEmbeddedMedia(TextAssetFormatDetectionResult detected)
    {
        if (detected.MediaKind == TextAssetEmbeddedMediaKind.Video && detected.IsPlayableVideo) return TextAssetEmbeddedDispatchKind.Video;
        if (detected.MediaKind == TextAssetEmbeddedMediaKind.Audio && detected.IsPlayableAudio) return TextAssetEmbeddedDispatchKind.Audio;
        if (detected.MediaKind == TextAssetEmbeddedMediaKind.Image && detected.IsPreviewableImage) return TextAssetEmbeddedDispatchKind.Image;
        if (detected.IsRenderableFont) return TextAssetEmbeddedDispatchKind.Font;
        return TextAssetEmbeddedDispatchKind.None;
    }

    public static TextAssetFormatDetectionResult? DetectEmbeddedMedia(AssetItem assetItem, byte[] data)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }

        return TextAssetBinaryFormatDetector.Detect(
            data,
            assetItem.Name,
            assetItem.Container,
            inspectArchiveEntries: false);
    }

    public static (
        string Title,
        string AssetIdKey,
        string Extension,
        string FormatLabel,
        string ResolutionText,
        string FrameRateText,
        string AudioText,
        string ReadyInfoText) BuildTextAssetEmbeddedVideoDescriptor(
        AssetItem assetItem,
        TextAsset textAsset,
        TextAssetFormatDetectionResult detected)
    {
        string rawName = !string.IsNullOrWhiteSpace(assetItem?.Name)
            ? assetItem.Name
            : (!string.IsNullOrWhiteSpace(textAsset?.m_Name) ? textAsset.m_Name : "TextAsset");
        string title = $"{rawName} (TextAsset {detected.FormatId})";
        string assetIdKey = textAsset != null ? BuildPreviewAssetId(textAsset) : (assetItem?.UniqueID ?? rawName);
        string extension = !string.IsNullOrWhiteSpace(detected.RecommendedExtension) ? detected.RecommendedExtension : ".avi";

        var formatSb = new StringBuilder($"Format: {detected.FormatId}");
        if (!string.IsNullOrWhiteSpace(detected.VideoCodec))
        {
            formatSb.Append($" | Video Codec: {detected.VideoCodec}");
        }

        formatSb.Append($" | Size: {detected.ByteSize:N0} bytes");

        string resolutionText = detected.Width > 0 && detected.Height > 0
            ? $"Resolution: {detected.Width}x{detected.Height}"
            : "Resolution: Embedded stream (probing via FFmpeg)";

        var frameSb = new StringBuilder();
        if (detected.FrameRate > 0)
        {
            frameSb.Append($"Frame Rate: {detected.FrameRate.ToString("F2", CultureInfo.InvariantCulture)} FPS");
        }
        else
        {
            frameSb.Append("Frame Rate: Probing...");
        }

        if (detected.TotalFrames > 0)
        {
            frameSb.Append($" | Frames: {detected.TotalFrames:N0}");
        }

        if (detected.DurationSeconds > 0)
        {
            frameSb.Append($" | Duration: {detected.DurationSeconds.ToString("F2", CultureInfo.InvariantCulture)}s");
        }

        string audioText = BuildEmbeddedVideoAudioText(detected);
        string readyInfoText = $"Embedded {detected.FormatName} inside Unity TextAsset. Ready to play or export ({extension}).";
        return (
            title,
            assetIdKey,
            extension,
            formatSb.ToString(),
            resolutionText,
            frameSb.ToString(),
            audioText,
            readyInfoText);
    }

    private static string BuildEmbeddedVideoAudioText(TextAssetFormatDetectionResult detected)
    {
        if (string.IsNullOrWhiteSpace(detected.AudioCodec) && detected.Channels <= 0)
        {
            return "Audio: no audio stream in header";
        }

        var audioSb = new StringBuilder("Audio: ");
        audioSb.Append(!string.IsNullOrWhiteSpace(detected.AudioCodec) ? detected.AudioCodec : "yes");
        if (detected.Channels > 0)
        {
            audioSb.Append($" | {detected.Channels}ch");
        }

        if (detected.SampleRate > 0)
        {
            audioSb.Append($" {detected.SampleRate}Hz");
        }

        if (detected.BitsPerSample > 0)
        {
            audioSb.Append($" ({detected.BitsPerSample}-bit)");
        }

        return audioSb.ToString();
    }

    public static VideoClip CreateSyntheticVideoClipForTextAsset(
        TextAsset textAsset,
        string? displayName,
        byte[] videoBytes,
        TextAssetFormatDetectionResult detected)
    {
        videoBytes ??= Array.Empty<byte>();
        string ext = !string.IsNullOrWhiteSpace(detected.RecommendedExtension) ? detected.RecommendedExtension : ".avi";
        string rawName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : (!string.IsNullOrWhiteSpace(textAsset?.m_Name) ? textAsset.m_Name : "TextAssetVideo");

        string baseName = StripDuplicateTrailingExtension(rawName, ext);

        var clip = (VideoClip)RuntimeHelpers.GetUninitializedObject(typeof(VideoClip));
        if (textAsset != null)
        {
            clip.assetsFile = textAsset.assetsFile;
            clip.m_PathID = textAsset.m_PathID;
            clip.version = textAsset.version;
            clip.platform = textAsset.platform;
        }

        clip.type = ClassIDType.VideoClip;
        clip.m_Name = baseName;
        clip.m_OriginalPath = baseName + ext;

        var extRes = (StreamedResource)RuntimeHelpers.GetUninitializedObject(typeof(StreamedResource));
        extRes.m_Source = string.Empty;
        extRes.m_Offset = 0;
        extRes.m_Size = videoBytes.Length;
        clip.m_ExternalResources = extRes;
        clip.m_VideoData = new ResourceReader(videoBytes);

        uint width = (uint)Math.Max(0, detected.Width);
        uint height = (uint)Math.Max(0, detected.Height);
        VideoClipWidthProperty?.SetValue(clip, width);
        VideoClipHeightProperty?.SetValue(clip, height);
        VideoClipProxyWidthProperty?.SetValue(clip, width);
        VideoClipProxyHeightProperty?.SetValue(clip, height);
        VideoClipFrameRateProperty?.SetValue(clip, Math.Max(0.0, detected.FrameRate));
        VideoClipFrameCountProperty?.SetValue(clip, (ulong)Math.Max(0, detected.TotalFrames));

        var channels = detected.Channels > 0 ? new[] { (ushort)detected.Channels } : Array.Empty<ushort>();
        var rates = detected.SampleRate > 0 ? new[] { (uint)detected.SampleRate } : Array.Empty<uint>();
        VideoClipAudioChannelCountProperty?.SetValue(clip, channels);
        VideoClipAudioSampleRateProperty?.SetValue(clip, rates);
        VideoClipAudioLanguageProperty?.SetValue(clip, Array.Empty<string>());

        return clip;
    }

    public static TextAssetEmbeddedAudioPlan PrepareEmbeddedAudioPlan(
        AssetItem assetItem,
        TextAsset textAsset,
        byte[] data,
        TextAssetFormatDetectionResult detected)
    {
        var clip = CreateSyntheticAudioClipForTextAsset(textAsset, assetItem.Name, data, detected);
        string infoText = BuildTextAssetEmbeddedAudioInfoText(detected);
        string title = $"{assetItem.Name} (TextAsset {detected.FormatId})";
        string statusText = $"Loaded embedded {detected.FormatName} TextAsset: {assetItem.Name} ({data.Length:N0} bytes)";
        return new TextAssetEmbeddedAudioPlan(clip, title, infoText, detected.SummaryText, statusText);
    }

    public static string BuildTextAssetEmbeddedAudioInfoText(TextAssetFormatDetectionResult detected)
    {
        var sb = new StringBuilder();
        sb.Append($"Embedded format: {detected.FormatName}");
        if (detected.Channels > 0)
        {
            sb.Append($" | {detected.Channels}ch");
        }

        if (detected.SampleRate > 0)
        {
            sb.Append($" | {detected.SampleRate} Hz");
        }

        if (detected.BitsPerSample > 0)
        {
            sb.Append($" | {detected.BitsPerSample}-bit");
        }

        if (detected.SubsoundCount > 1)
        {
            sb.Append($" | {detected.SubsoundCount} subsounds");
        }

        if (detected.DurationSeconds > 0)
        {
            sb.Append($" | {detected.DurationSeconds.ToString("F2", CultureInfo.InvariantCulture)}s");
        }

        return sb.ToString();
    }

    public static AudioClip CreateSyntheticAudioClipForTextAsset(
        TextAsset textAsset,
        string? displayName,
        byte[] audioBytes,
        TextAssetFormatDetectionResult detected)
    {
        audioBytes ??= Array.Empty<byte>();
        string rawName = !string.IsNullOrWhiteSpace(displayName)
            ? displayName
            : (!string.IsNullOrWhiteSpace(textAsset?.m_Name) ? textAsset.m_Name : "TextAssetAudio");

        var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
        if (textAsset != null)
        {
            clip.assetsFile = textAsset.assetsFile;
            clip.m_PathID = textAsset.m_PathID;
            clip.platform = textAsset.platform;
        }

        clip.type = ClassIDType.AudioClip;
        clip.m_Name = rawName;
        clip.m_Channels = detected.Channels;
        clip.m_Frequency = detected.SampleRate;
        clip.m_BitsPerSample = detected.BitsPerSample;
        clip.m_Length = (float)Math.Max(0.0, detected.DurationSeconds);
        clip.m_Size = audioBytes.Length;
        clip.m_AudioData = new ResourceReader(audioBytes);

        if (string.Equals(detected.FormatId, "AIFF", StringComparison.OrdinalIgnoreCase))
        {
            clip.version = [4, 0, 0, 0];
            clip.m_Type = FMODSoundType.AIFF;
        }
        else if (string.Equals(detected.FormatId, "WAV", StringComparison.OrdinalIgnoreCase))
        {
            clip.version = [4, 0, 0, 0];
            clip.m_Type = FMODSoundType.WAV;
        }
        else
        {
            clip.version = textAsset?.version is { Length: > 0 } ? textAsset.version : [2022, 3, 0, 0];
            clip.m_CompressionFormat = detected.FormatId switch
            {
                "MP3" => AudioCompressionFormat.MP3,
                "AAC" or "M4A" => AudioCompressionFormat.AAC,
                "OGG" or "Opus" => AudioCompressionFormat.Vorbis,
                _ => AudioCompressionFormat.PCM
            };
        }

        return clip;
    }

    public static SKBitmap? DecodeEmbeddedTextAssetImage(
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string? assetName = null)
    {
        if (data == null || data.Length == 0)
        {
            return null;
        }

        if (string.Equals(detected.FormatId, "DDS", StringComparison.OrdinalIgnoreCase))
        {
            return TryDecodeDdsToSKBitmap(data, detected, assetName);
        }

        return ImageExtensions.DecodeBgraUnpremul(data);
    }

    public static SKBitmap? TryDecodeDdsToSKBitmap(
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string? assetName = null)
    {
        if (data == null
            || detected.Width <= 0
            || detected.Height <= 0
            || !detected.DdsTextureFormat.HasValue
            || detected.DdsDataOffset <= 0
            || detected.DdsDataOffset >= data.Length)
        {
            return null;
        }

        int payloadLength = data.Length - detected.DdsDataOffset;
        var payload = new byte[payloadLength];
        Buffer.BlockCopy(data, detected.DdsDataOffset, payload, 0, payloadLength);

        var syntheticTex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        syntheticTex.m_Name = !string.IsNullOrWhiteSpace(assetName) ? assetName : "EmbeddedDDS";
        syntheticTex.m_PathID = 0;
        syntheticTex.version = [2022, 3, 10, 1];
        syntheticTex.platform = BuildTarget.StandaloneWindows64;
        syntheticTex.m_Width = detected.Width;
        syntheticTex.m_Height = detected.Height;
        syntheticTex.m_TextureFormat = detected.DdsTextureFormat.Value;
        syntheticTex.image_data = new ResourceReader(payload);

        try
        {
            return syntheticTex.ConvertToImage(flip: false, unpackNormalMap: false);
        }
        catch
        {
            return null;
        }
    }

    public static TextAssetEmbeddedImageResult PrepareEmbeddedImagePreview(
        AssetItem assetItem,
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string fbxHeader,
        int maxInlineDimension,
        CancellationToken token)
    {
        SKBitmap? skBitmap = null;
        try
        {
            token.ThrowIfCancellationRequested();
            skBitmap = DecodeEmbeddedTextAssetImage(data, detected, assetItem.Name);
            token.ThrowIfCancellationRequested();

            if (skBitmap == null || skBitmap.Width <= 0 || skBitmap.Height <= 0)
            {
                skBitmap?.Dispose();
                skBitmap = null;
                var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
                return new TextAssetEmbeddedImageResult(
                    fallbackText: PreviewSessionViewModel.TruncatePreviewText(fallbackPreview.DetailsText),
                    fallbackStatusText: $"TextAsset metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).");
            }

            int originalWidth = skBitmap.Width;
            int originalHeight = skBitmap.Height;
            bool downscaled = MediaPreviewCoordinator.LimitPreviewImage(ref skBitmap, maxInlineDimension);
            token.ThrowIfCancellationRequested();

            var infoSb = new StringBuilder();
            infoSb.AppendLine($"Embedded TextAsset: {detected.FormatName}");
            infoSb.AppendLine($"Width: {originalWidth}");
            infoSb.AppendLine($"Height: {originalHeight}");
            infoSb.AppendLine($"Size: {data.Length:N0} bytes");
            if (detected.MipMapCount > 1)
            {
                infoSb.AppendLine($"MipMaps: {detected.MipMapCount}");
            }

            if (downscaled)
            {
                infoSb.AppendLine($"Downscaled to: {skBitmap.Width}x{skBitmap.Height}");
            }

            var bitmap = skBitmap;
            skBitmap = null;
            return new TextAssetEmbeddedImageResult(
                bitmap: bitmap,
                overlayText: infoSb.ToString().TrimEnd(),
                statusText: $"Loaded embedded {detected.FormatName} ({originalWidth}x{originalHeight}, {data.Length:N0} bytes).");
        }
        catch (OperationCanceledException)
        {
            skBitmap?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            skBitmap?.Dispose();
            var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
            return new TextAssetEmbeddedImageResult(
                fallbackText: PreviewSessionViewModel.TruncatePreviewText(fallbackPreview.DetailsText),
                fallbackStatusText: $"TextAsset metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).",
                warningLog: $"Embedded image preview fallback for {assetItem.Name}: {ex.Message}");
        }
    }

    public static TextAssetEmbeddedFontResult PrepareEmbeddedFontPreview(
        AssetItem assetItem,
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string fbxHeader,
        Func<bool> isCancelled)
    {
        try
        {
            if (isCancelled())
            {
                throw new OperationCanceledException();
            }

            var pngBytes = FontAssetPreviewRenderer.RenderToPngBytes(
                $"{assetItem.Name} ({detected.FormatId})",
                data,
                isCancelled,
                out _);
            if (isCancelled())
            {
                throw new OperationCanceledException();
            }

            return new TextAssetEmbeddedFontResult(
                PngBytes: pngBytes,
                OverlayText: detected.SummaryText,
                StatusText: $"Loaded embedded {detected.FormatName}: {assetItem.Name} ({data.Length:N0} bytes).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
            return new TextAssetEmbeddedFontResult(
                FallbackText: PreviewSessionViewModel.TruncatePreviewText(fallbackPreview.DetailsText),
                FallbackStatusText: $"TextAsset font metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).");
        }
    }

    public static TextAssetStandardPreviewResult PrepareStandardTextAssetPreview(
        AssetItem assetItem,
        byte[] data,
        string fbxHeader,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var preview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
            token.ThrowIfCancellationRequested();

            if (preview.HasDialogueCards)
            {
                return new TextAssetStandardPreviewResult(
                    Preview: preview,
                    TruncatedDetails: null,
                    StatusText: $"TextAsset localized preview loaded ({preview.DialogueCards.Count:N0} dialogue-like strings, {data.Length:N0} bytes).");
            }

            string truncatedDetails = PreviewSessionViewModel.TruncatePreviewText(preview.DetailsText);
            string statusText = preview.DetectedFormat is { IsBinaryFormat: true } detectedBinary
                ? $"TextAsset preview loaded: {detectedBinary.FormatName} ({data.Length:N0} bytes)."
                : $"TextAsset preview loaded ({data.Length:N0} bytes).";
            return new TextAssetStandardPreviewResult(
                Preview: preview,
                TruncatedDetails: truncatedDetails,
                StatusText: statusText);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new TextAssetStandardPreviewResult(
                Preview: null,
                TruncatedDetails: null,
                StatusText: $"TextAsset preview error: {ex.Message}",
                ErrorText: PreviewSessionViewModel.TruncatePreviewText($"Failed to preview TextAsset {assetItem.Name}:{Environment.NewLine}{ex.Message}"),
                ErrorLog: $"TextAsset preview failed for {assetItem.Name}: {ex}");
        }
    }

    public static void RunEmbeddedImagePreview(
        AssetItem assetItem,
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string fbxHeader,
        int maxInlineDimension,
        CancellationToken token,
        Action<string> logWarning,
        Action<SKBitmap, string, string> onImageReady,
        Action<string, string> onFallback)
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var result = PrepareEmbeddedImagePreview(assetItem, data, detected, fbxHeader, maxInlineDimension, token);
                if (result.WarningLog != null)
                {
                    logWarning(result.WarningLog);
                }

                if (result.Bitmap != null)
                {
                    onImageReady(result.Bitmap, result.OverlayText, result.StatusText);
                }
                else
                {
                    onFallback(result.FallbackText ?? string.Empty, result.FallbackStatusText ?? string.Empty);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logWarning?.Invoke($"Embedded image preview fallback for {assetItem.Name}: {ex.Message}");
                string fallbackText;
                try
                {
                    var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(fallbackPreview.DetailsText);
                }
                catch
                {
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                        $"Failed to preview embedded {detected.FormatName} image {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                }

                onFallback(fallbackText, $"TextAsset metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).");
            }
        }, token);
    }

    public static void RunEmbeddedFontPreview(
        AssetItem assetItem,
        byte[] data,
        TextAssetFormatDetectionResult detected,
        string fbxHeader,
        Func<bool> isCancelled,
        CancellationToken token,
        Action<byte[], string, string> onPngReady,
        Action<string, string> onFallback)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var result = PrepareEmbeddedFontPreview(assetItem, data, detected, fbxHeader, isCancelled);
                if (result.PngBytes != null)
                {
                    onPngReady(result.PngBytes, result.OverlayText ?? string.Empty, result.StatusText ?? string.Empty);
                }
                else
                {
                    onFallback(result.FallbackText ?? string.Empty, result.FallbackStatusText ?? string.Empty);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Embedded font preview fallback for {assetItem.Name}: {ex.Message}");
                string fallbackText;
                try
                {
                    var fallbackPreview = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(fallbackPreview.DetailsText);
                }
                catch
                {
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                        $"Failed to preview embedded {detected.FormatName} font {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                }

                onFallback(fallbackText, $"TextAsset font metadata loaded: {detected.FormatName} ({data.Length:N0} bytes).");
            }
        }, token);
    }

    public static void RunStandardTextAssetPreview(
        AssetItem assetItem,
        byte[] data,
        string fbxHeader,
        CancellationToken token,
        Action<string> logError,
        Action<TextAssetPreviewResult, string> onDialogueCards,
        Action<string, string, bool> onTextResult)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var prepared = PrepareStandardTextAssetPreview(assetItem, data, fbxHeader, token);
                if (prepared.ErrorText != null)
                {
                    logError(prepared.ErrorLog ?? $"TextAsset preview failed for {assetItem.Name}");
                    onTextResult(prepared.ErrorText, prepared.StatusText, false);
                    return;
                }

                if (prepared.Preview is { HasDialogueCards: true } preview)
                {
                    onDialogueCards(preview, prepared.StatusText);
                    return;
                }

                onTextResult(prepared.TruncatedDetails ?? string.Empty, prepared.StatusText, true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"TextAsset preview failed for {assetItem.Name}: {ex}");
                string errorText = PreviewSessionViewModel.TruncatePreviewText(
                    $"Failed to preview TextAsset {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                onTextResult(errorText, $"TextAsset preview error: {ex.Message}", false);
            }
        }, token);
    }

    private static readonly DialogueThemeColorSpec DarkDialogueColors = new(
        ActiveBg: new(0x34, 0x50, 0x7A),
        InactiveBg: new(0x25, 0x2A, 0x31),
        InactiveFg: new(0xFF, 0xFF, 0xFF),
        NoteBg: new(0x23, 0x27, 0x2E),
        NoteBorder: new(0x5A, 0x6A, 0x7D),
        DialogueBg: new(0x20, 0x24, 0x2B),
        DialogueBorder: new(0x46, 0x67, 0x8E),
        TitleFg: new(0xFF, 0xFF, 0xFF),
        MetaFg: new(0x8F, 0x9A, 0xA8),
        BodyFg: new(0xF1, 0xF5, 0xFA),
        FooterFg: new(0x9D, 0xA8, 0xB5));

    private static readonly DialogueThemeColorSpec LightDialogueColors = new(
        ActiveBg: new(0x34, 0x50, 0x7A),
        InactiveBg: new(0xE2, 0xE8, 0xF0),
        InactiveFg: new(0x2D, 0x37, 0x48),
        NoteBg: new(0xF8, 0xFA, 0xFC),
        NoteBorder: new(0xCB, 0xD5, 0xE1),
        DialogueBg: new(0xF1, 0xF5, 0xF9),
        DialogueBorder: new(0x94, 0xA3, 0xB8),
        TitleFg: new(0x1E, 0x29, 0x3B),
        MetaFg: new(0x64, 0x74, 0x8B),
        BodyFg: new(0x0F, 0x17, 0x2A),
        FooterFg: new(0x47, 0x55, 0x69));

    public static DialogueThemeColorSpec GetDialogueThemeColors(bool isDark) =>
        isDark ? DarkDialogueColors : LightDialogueColors;

    public static TextAssetDialogueCardData[] BuildDialogueCardData(
        IReadOnlyList<TextAssetDialogueCard>? cards,
        CancellationToken cancellationToken = default)
    {
        if (cards == null || cards.Count == 0)
        {
            return Array.Empty<TextAssetDialogueCardData>();
        }

        var result = new TextAssetDialogueCardData[cards.Count];
        for (int i = 0; i < cards.Count; i++)
        {
            if ((i & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var card = cards[i];
            result[i] = new TextAssetDialogueCardData(
                Title: BuildTextAssetCardTitle(card, i + 1),
                OffsetText: FormatCardOffset(card.Offset),
                BodyText: card.Text,
                FooterText: BuildTextAssetCardFooter(card),
                IsNote: string.Equals(card.Kind, "Note", StringComparison.Ordinal));
        }

        return result;
    }

    public static string BuildTextAssetCardTitle(TextAssetDialogueCard card, int number)
    {
        var prefix = number.ToString("D3", CultureInfo.InvariantCulture);
        return !string.IsNullOrWhiteSpace(card.Label)
            ? $"{prefix} | {card.Label}"
            : $"{prefix} | {card.Kind}";
    }

    public static string BuildTextAssetCardFooter(TextAssetDialogueCard card)
    {
        var label = string.IsNullOrWhiteSpace(card.Label) ? "unlabeled" : card.Label;
        var speaker = string.IsNullOrWhiteSpace(card.Speaker) ? string.Empty : $" | speaker hint: {card.Speaker}";
        return $"{card.Kind} | {label}{speaker} | {card.Length:N0} bytes";
    }

    public static string FormatCardOffset(int offset)
    {
        return $"0x{offset.ToString("X6", CultureInfo.InvariantCulture)}";
    }

    public static string BuildPreviewAssetId(AssetStudio.Object asset)
    {
        var source = asset.assetsFile?.fullName ?? asset.assetsFile?.fileName ?? string.Empty;
        return string.Concat(source, "\u001f", asset.m_PathID.ToString(CultureInfo.InvariantCulture));
    }

    public static string StripDuplicateTrailingExtension(string name, string extension)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(extension))
        {
            return name ?? "unnamed";
        }

        if (name.Length > extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return name.Substring(0, name.Length - extension.Length);
        }

        return name;
    }
}
