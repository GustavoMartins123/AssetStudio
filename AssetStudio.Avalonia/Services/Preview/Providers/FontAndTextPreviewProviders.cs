#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class FontPreviewPayload : IDisposable
    {
        private int _disposed;

        public AssetStudio.Font? Font { get; init; }
        public byte[]? RenderedPngBytes { get; init; }
        public SKBitmap? AtlasBitmap { get; init; }
        public bool OwnsAtlasBitmap { get; init; } = true;
        public Texture2D? AtlasTexture { get; init; }
        public string InfoText { get; init; } = string.Empty;
        public string? FallbackText { get; init; }
        public bool IsEmbeddedTrueTypeOrOpenType { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsAtlasBitmap)
            {
                AtlasBitmap?.Dispose();
            }
        }
    }

    public sealed class TextAssetPreviewPayload : IDisposable
    {
        private int _disposed;

        public TextAsset? TextAsset { get; init; }
        public TextAssetEmbeddedDispatchKind EmbeddedKind { get; init; }
        public TextAssetFormatDetectionResult? DetectedFormat { get; init; }
        public TextAssetPreviewResult? StandardPreview { get; init; }
        public TextAssetDisplayMode DisplayMode { get; init; } = TextAssetDisplayMode.Text;
        public SKBitmap? EmbeddedImage { get; init; }
        public bool OwnsEmbeddedImage { get; init; } = true;
        public TextAssetEmbeddedAudioPlan? EmbeddedAudioPlan { get; init; }
        public VideoClip? SyntheticVideoClip { get; init; }
        public byte[]? EmbeddedFontPngBytes { get; init; }
        public string FullText { get; init; } = string.Empty;
        public string InfoText { get; init; } = string.Empty;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsEmbeddedImage)
            {
                EmbeddedImage?.Dispose();
            }
        }
    }

    public enum TmpAssetKind
    {
        Unknown = 0,
        FontAsset = 1,
        SpriteAsset = 2,
        SceneTextComponent = 3
    }

    public sealed record TmpSpriteGlyphMetric(
        int Index,
        string Name,
        uint Unicode,
        float X,
        float Y,
        float Width,
        float Height,
        float Scale);

    public sealed class TmpSpriteAssetInfo
    {
        public string AssetName { get; init; } = string.Empty;
        public TmpPPtrRef? SpriteSheetRef { get; init; }
        public TmpPPtrRef? MaterialRef { get; init; }
        public IReadOnlyList<TmpSpriteGlyphMetric> Glyphs { get; init; } = Array.Empty<TmpSpriteGlyphMetric>();
        public int FallbackCount { get; init; }

        public string FormatInfoOverlay(Texture2D? resolvedSheet)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Type: TextMeshPro Sprite Asset (TMP_SpriteAsset)");
            if (!string.IsNullOrWhiteSpace(AssetName))
            {
                sb.AppendLine($"Asset: {AssetName}");
            }

            if (resolvedSheet != null)
            {
                sb.AppendLine($"Sprite Sheet: {resolvedSheet.m_Name} ({resolvedSheet.m_Width}x{resolvedSheet.m_Height}, {resolvedSheet.m_TextureFormat})");
            }

            sb.AppendLine($"Sprite Glyphs: {Glyphs.Count:N0}");
            if (FallbackCount > 0)
            {
                sb.AppendLine($"Fallback Sprite Assets: {FallbackCount:N0}");
            }

            if (Glyphs.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Glyph Metrics:");
                for (int i = 0; i < Glyphs.Count; i++)
                {
                    var g = Glyphs[i];
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  [{g.Index}] {g.Name} (U+{g.Unicode:X4}) rect=({g.X:0.##},{g.Y:0.##},{g.Width:0.##}x{g.Height:0.##}) scale={g.Scale:0.##}"));
                }
            }

            return sb.ToString().TrimEnd();
        }
    }

    public sealed class TmpSceneTextInfo
    {
        public string ComponentClassName { get; init; } = string.Empty;
        public string GameObjectName { get; init; } = string.Empty;
        public string Text { get; init; } = string.Empty;
        public float FontSize { get; init; }
        public string ColorHex { get; init; } = string.Empty;
        public bool RichText { get; init; }
        public bool WordWrapping { get; init; }
        public bool IsUgui { get; init; }
        public string FontAssetName { get; init; } = string.Empty;

        public string FormatSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Type: TextMeshPro Scene Component ({ComponentClassName})");
            if (!string.IsNullOrWhiteSpace(GameObjectName))
            {
                sb.AppendLine($"GameObject: {GameObjectName}");
            }

            if (!string.IsNullOrWhiteSpace(FontAssetName))
            {
                sb.AppendLine($"Font Asset: {FontAssetName}");
            }

            if (FontSize > 0f)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Font Size: {FontSize:0.##}"));
            }

            if (!string.IsNullOrWhiteSpace(ColorHex))
            {
                sb.AppendLine($"Color: {ColorHex}");
            }

            sb.AppendLine($"Rich Text: {RichText} | Word Wrapping: {WordWrapping}");
            if (!string.IsNullOrEmpty(Text))
            {
                sb.AppendLine();
                sb.AppendLine("Text Content:");
                sb.AppendLine(Text);
            }

            return sb.ToString().TrimEnd();
        }
    }

    public sealed class TextMeshProPreviewPayload : IDisposable
    {
        private int _disposed;

        public TmpAssetKind Kind { get; init; }
        public MonoBehaviour? MonoBehaviour { get; init; }
        public TmpFontAssetInfo? FontInfo { get; init; }
        public TmpSpriteAssetInfo? SpriteInfo { get; init; }
        public TmpSceneTextInfo? SceneTextInfo { get; init; }
        public Texture2D? AtlasTexture { get; init; }
        public SKBitmap? AtlasBitmap { get; init; }
        public bool OwnsAtlasBitmap { get; init; } = true;
        public MonoBehaviourTreeBuildResult? FallbackTree { get; init; }
        public string InfoText { get; init; } = string.Empty;
        public string? FallbackJson { get; init; }
        public bool DegradedToMonoBehaviourTree { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsAtlasBitmap)
            {
                AtlasBitmap?.Dispose();
            }
        }
    }

    public sealed class FontPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.font";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.Font };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Font Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Font,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.Font && context.AssetObject is not AssetStudio.Font)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Font.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched Font asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var font = context.Request.AssetObject as AssetStudio.Font ?? context.CapabilityContext.AssetObject as AssetStudio.Font;
            if (font == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { font };
            var pinnedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, font);

            Texture2D? atlasTexture = null;
            if (font.m_FontData == null || font.m_FontData.Length == 0)
            {
                if (font.m_Texture != null && !font.m_Texture.IsNull && font.m_Texture.TryGet<Texture2D>(out var directTex) && directTex != null)
                {
                    atlasTexture = directTex;
                }
                else if (font.m_DefaultMaterial != null && !font.m_DefaultMaterial.IsNull && font.m_DefaultMaterial.TryGet(out var mat) && mat != null)
                {
                    deps.Add(mat);
                    PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, mat);
                    atlasTexture = PreviewProviderSupport.ResolveTextureFromMaterial(mat);
                }

                if (atlasTexture != null)
                {
                    deps.Add(atlasTexture);
                    PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, atlasTexture);
                }
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinnedFiles),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal) { ["AtlasTexture"] = atlasTexture }));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var font = context.Request.AssetObject as AssetStudio.Font ?? context.CapabilityContext.AssetObject as AssetStudio.Font;
            var atlasTexture = dependencies.Metadata.TryGetValue("AtlasTexture", out var rawAtlas) ? rawAtlas as Texture2D : null;

            byte[]? pngBytes = null;
            SKBitmap? atlasBitmap = null;
            string infoText = string.Empty;
            string? fallbackText = null;
            string? warning = null;
            bool isEmbedded = font?.m_FontData is { Length: > 0 };

            if (font != null)
            {
                if (isEmbedded)
                {
                    try
                    {
                        pngBytes = FontAssetPreviewRenderer.RenderToPngBytes(
                            font.m_Name ?? "Font",
                            font.m_FontData!,
                            () => cancellationToken.IsCancellationRequested,
                            out infoText);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        warning = ex.Message;
                        fallbackText = FontAssetPreviewRenderer.BuildFallbackText(font, ex.Message);
                    }
                }
                else if (atlasTexture != null && context.CapabilityContext.RetainTextureData)
                {
                    atlasBitmap = atlasTexture.ConvertToImage(flip: true);
                    if (atlasBitmap != null)
                    {
                        FontAssetPreviewRenderer.EnhanceFontAtlasVisibility(atlasBitmap);
                        infoText = FontAssetPreviewRenderer.BuildLegacyFontInfoText(font, atlasTexture);
                    }
                    else
                    {
                        warning = $"Atlas texture '{atlasTexture.m_Name}' ({atlasTexture.m_TextureFormat}) could not be decoded.";
                        fallbackText = FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font, warning);
                    }
                }
                else
                {
                    fallbackText = FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font);
                    infoText = FontAssetPreviewRenderer.BuildLegacyFontInfoText(font, atlasTexture: null);
                }
            }

            long managedBytes = pngBytes?.LongLength ?? 0L;
            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(atlasBitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Font"] = font,
                ["PngBytes"] = pngBytes,
                ["AtlasTexture"] = atlasTexture,
                ["InfoText"] = infoText,
                ["FallbackText"] = fallbackText,
                ["Warning"] = warning,
                ["IsEmbedded"] = isEmbedded
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: atlasBitmap,
                formatName: isEmbedded ? FontAssetPreviewRenderer.DetectFontFormat(font?.m_FontData) : "Legacy Bitmap Font",
                sourceKind: pngBytes != null ? "font-embedded" : (atlasBitmap != null ? "font-atlas" : "font-metadata"),
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var font = decoded.Metadata.TryGetValue("Font", out var rawFont) ? rawFont as AssetStudio.Font : null;
            var pngBytes = decoded.Metadata.TryGetValue("PngBytes", out var rawPng) ? rawPng as byte[] : null;
            var atlasTexture = decoded.Metadata.TryGetValue("AtlasTexture", out var rawTex) ? rawTex as Texture2D : null;
            var infoText = decoded.Metadata.TryGetValue("InfoText", out var rawInfo) && rawInfo is string s ? s : string.Empty;
            var fallbackText = decoded.Metadata.TryGetValue("FallbackText", out var rawFallback) ? rawFallback as string : null;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            bool isEmbedded = decoded.Metadata.TryGetValue("IsEmbedded", out var rawEmb) && rawEmb is true;

            var atlasBitmap = decoded.Data as SKBitmap;
            var payload = new FontPreviewPayload
            {
                Font = font,
                RenderedPngBytes = pngBytes,
                AtlasBitmap = atlasBitmap,
                OwnsAtlasBitmap = false,
                AtlasTexture = atlasTexture,
                InfoText = infoText,
                FallbackText = fallbackText,
                IsEmbeddedTrueTypeOrOpenType = isEmbedded
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "FONT_PREVIEW_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            var surfaceKind = (pngBytes != null || atlasBitmap != null)
                ? PreviewSurfaceKind.Font
                : PreviewSurfaceKind.Text;

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: surfaceKind,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as FontPreviewPayload ?? new FontPreviewPayload();
            var title = PreviewProviderSupport.ResolveDisplayName(context, payload.Font);
            bool hasVisual = payload.RenderedPngBytes != null || payload.AtlasBitmap != null;
            string fontFormat = payload.IsEmbeddedTrueTypeOrOpenType
                ? FontAssetPreviewRenderer.DetectFontFormat(payload.Font?.m_FontData)
                : (payload.AtlasBitmap != null ? "Legacy Bitmap Atlas" : "System/Custom Font");

            return new PreviewPresentationModel
            {
                SurfaceKind = prepared.SurfaceKind,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = fontFormat,
                MetadataSummary = payload.InfoText,
                TextContent = hasVisual ? null : (payload.FallbackText ?? payload.InfoText),
                SourceKind = prepared.SourceKind,
                Badges = new[] { "Font", fontFormat },
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasVisualPreview"] = hasVisual,
                    ["HasEmbeddedData"] = payload.IsEmbeddedTrueTypeOrOpenType,
                    ["HasAtlasBitmap"] = payload.AtlasBitmap != null,
                    ["PngByteLength"] = payload.RenderedPngBytes?.Length ?? 0,
                    ["InfoText"] = payload.InfoText
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(
                DefaultProviderId,
                presentation.SurfaceKind,
                captureMemory: () => memory);
        }

        public ValueTask<PreviewPresentationModel?> TryRecoverAsync(
            PreviewPipelineContext context,
            string failedStage,
            Exception exception,
            CancellationToken cancellationToken)
        {
            var font = context.Request.AssetObject as AssetStudio.Font ?? context.CapabilityContext.AssetObject as AssetStudio.Font;
            if (font == null)
            {
                return ValueTask.FromResult<PreviewPresentationModel?>(null);
            }

            var fallback = font.m_FontData is { Length: > 0 }
                ? FontAssetPreviewRenderer.BuildFallbackText(font, exception.Message)
                : FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font, exception.Message);

            return ValueTask.FromResult<PreviewPresentationModel?>(new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context, font),
                Subtitle = "Font Metadata Fallback",
                MetadataSummary = fallback,
                TextContent = fallback,
                Badges = new[] { "Font", "Fallback" },
                Diagnostics =
                [
                    new PreviewDiagnostic(
                        Code: "FONT_RECOVERY_FALLBACK",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: failedStage,
                        ProviderId: DefaultProviderId,
                        Message: exception.Message)
                ]
            });
        }
    }

    public sealed class TextAssetPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.textasset";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.TextAsset };

        private sealed class ActiveTextAssetState : IPreviewActiveHandle
        {
            private readonly IPreviewSurfaceHost _surfaceHost;
            private readonly TextAssetPreviewPayload _payload;
            private readonly PreviewPresentationModel _basePresentation;
            private TextAssetDisplayMode _displayMode;

            public ActiveTextAssetState(
                TextAssetPreviewPayload payload,
                PreviewPresentationModel basePresentation,
                IPreviewSurfaceHost surfaceHost)
            {
                _payload = payload;
                _basePresentation = basePresentation;
                _displayMode = payload.DisplayMode;
                _surfaceHost = surfaceHost;
            }

            public TextAssetPreviewPayload Payload => _payload;
            public PreviewPresentationModel BasePresentation => _basePresentation;
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public TextAssetDisplayMode DisplayMode => _displayMode;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => _basePresentation.SurfaceKind;

            public void SetDisplayMode(TextAssetDisplayMode mode) => _displayMode = mode;
            public void Suspend() { }
            public void Resume() { }
            public PreviewMemorySnapshot CaptureMemorySnapshot() => _basePresentation.EstimatedMemory;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "TextAsset Preview",
            Priority: 80,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Text,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.TextAsset && context.AssetObject is not TextAsset)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a TextAsset.");
            }

            return PreviewCapabilityVerdict.Supported(
                specificity: 10,
                reason: "Matched TextAsset (yields to higher-priority specialized providers such as UI Toolkit, Live2D, ExternalMiddleware, and SDK plugins).");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var textAsset = context.Request.AssetObject as TextAsset ?? context.CapabilityContext.AssetObject as TextAsset;
            if (textAsset == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new List<string>();
            if (!string.IsNullOrWhiteSpace(textAsset.assetsFile?.fileName))
            {
                pinned.Add(textAsset.assetsFile.fileName);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { textAsset },
                pinnedSourceFiles: pinned));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var textAsset = context.Request.AssetObject as TextAsset ?? context.CapabilityContext.AssetObject as TextAsset;
            var data = textAsset?.m_Script
                ?? (!context.CapabilityContext.HeaderBytes.IsEmpty
                    ? context.CapabilityContext.HeaderBytes.ToArray()
                    : Array.Empty<byte>());
            var displayName = PreviewProviderSupport.ResolveDisplayName(context, textAsset);
            var containerPath = context.Request.Identity.ContainerPath ?? context.Request.AssetItem?.Container;

            var detected = TextAssetBinaryFormatDetector.Detect(
                data,
                displayName,
                containerPath,
                inspectArchiveEntries: true);
            var embeddedKind = TextAssetMediaPreviewHelper.ClassifyEmbeddedMedia(detected);

            SKBitmap? embeddedImage = null;
            byte[]? embeddedFontPng = null;
            TextAssetEmbeddedAudioPlan? audioPlan = null;
            VideoClip? syntheticVideo = null;
            string infoText = detected.SummaryText;
            string? decodeWarning = null;

            if (embeddedKind == TextAssetEmbeddedDispatchKind.Image)
            {
                embeddedImage = TextAssetMediaPreviewHelper.DecodeEmbeddedTextAssetImage(data, detected, displayName);
                if (embeddedImage == null)
                {
                    decodeWarning = $"Embedded image ({detected.FormatName}) could not be decoded; falling back to structured binary inspection.";
                    embeddedKind = TextAssetEmbeddedDispatchKind.None;
                }
            }
            else if (embeddedKind == TextAssetEmbeddedDispatchKind.Audio && textAsset != null)
            {
                var syntheticItem = context.Request.AssetItem ?? new AssetItem(textAsset);
                audioPlan = TextAssetMediaPreviewHelper.PrepareEmbeddedAudioPlan(syntheticItem, textAsset, data, detected);
                infoText = audioPlan.InfoText;
            }
            else if (embeddedKind == TextAssetEmbeddedDispatchKind.Video && textAsset != null)
            {
                var syntheticItem = context.Request.AssetItem ?? new AssetItem(textAsset);
                var descriptor = TextAssetMediaPreviewHelper.BuildTextAssetEmbeddedVideoDescriptor(syntheticItem, textAsset, detected);
                syntheticVideo = TextAssetMediaPreviewHelper.CreateSyntheticVideoClipForTextAsset(textAsset, displayName, data, detected);
                infoText = $"{descriptor.FormatLabel}\n{descriptor.ResolutionText}\n{descriptor.FrameRateText}\n{descriptor.AudioText}\n{descriptor.ReadyInfoText}";
            }
            else if (embeddedKind == TextAssetEmbeddedDispatchKind.Font)
            {
                try
                {
                    embeddedFontPng = FontAssetPreviewRenderer.RenderToPngBytes(
                        displayName,
                        data,
                        () => cancellationToken.IsCancellationRequested,
                        out infoText);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    decodeWarning = $"Embedded font ({detected.FormatName}) render failed: {ex.Message}";
                    embeddedKind = TextAssetEmbeddedDispatchKind.None;
                }
            }

            long managedBytes = data.LongLength + (embeddedFontPng?.LongLength ?? 0L);
            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(embeddedImage);

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["TextAsset"] = textAsset,
                ["RawBytes"] = data,
                ["DetectedFormat"] = detected,
                ["EmbeddedKind"] = embeddedKind,
                ["AudioPlan"] = audioPlan,
                ["SyntheticVideo"] = syntheticVideo,
                ["EmbeddedFontPng"] = embeddedFontPng,
                ["InfoText"] = infoText,
                ["Warning"] = decodeWarning
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: embeddedImage,
                formatName: detected.FormatName,
                sourceKind: embeddedKind == TextAssetEmbeddedDispatchKind.None ? "text-asset" : $"text-asset-{embeddedKind.ToString().ToLowerInvariant()}",
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var textAsset = decoded.Metadata.TryGetValue("TextAsset", out var rawTa) ? rawTa as TextAsset : null;
            var data = decoded.Metadata.TryGetValue("RawBytes", out var rawBytes) && rawBytes is byte[] b ? b : Array.Empty<byte>();
            var detected = decoded.Metadata.TryGetValue("DetectedFormat", out var rawDet) ? rawDet as TextAssetFormatDetectionResult : null;
            var embeddedKind = decoded.Metadata.TryGetValue("EmbeddedKind", out var rawKind) && rawKind is TextAssetEmbeddedDispatchKind ek
                ? ek
                : TextAssetEmbeddedDispatchKind.None;
            var audioPlan = decoded.Metadata.TryGetValue("AudioPlan", out var rawAudio) ? rawAudio as TextAssetEmbeddedAudioPlan : null;
            var syntheticVideo = decoded.Metadata.TryGetValue("SyntheticVideo", out var rawVideo) ? rawVideo as VideoClip : null;
            var fontPng = decoded.Metadata.TryGetValue("EmbeddedFontPng", out var rawFont) ? rawFont as byte[] : null;
            var infoText = decoded.Metadata.TryGetValue("InfoText", out var rawInfo) && rawInfo is string s ? s : string.Empty;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;

            TextAssetPreviewResult? standardPreview = null;
            string fullText = string.Empty;
            var displayMode = TextAssetDisplayMode.Text;
            var surfaceKind = PreviewSurfaceKind.Text;

            switch (embeddedKind)
            {
                case TextAssetEmbeddedDispatchKind.Image:
                    surfaceKind = PreviewSurfaceKind.Texture;
                    break;
                case TextAssetEmbeddedDispatchKind.Audio:
                    surfaceKind = PreviewSurfaceKind.Audio;
                    break;
                case TextAssetEmbeddedDispatchKind.Video:
                    surfaceKind = PreviewSurfaceKind.Video;
                    break;
                case TextAssetEmbeddedDispatchKind.Font:
                    surfaceKind = PreviewSurfaceKind.Font;
                    break;
                default:
                {
                    var assetItem = context.Request.AssetItem
                        ?? (textAsset != null ? new AssetItem(textAsset) : null);
                    var fbxHeader = assetItem != null ? PreviewCoordinator.BuildFbxSubAssetHeader(assetItem) : string.Empty;
                    standardPreview = BuildFullStandardPreview(assetItem, data, fbxHeader, detected, cancellationToken);
                    displayMode = standardPreview.HasDialogueCards ? TextAssetDisplayMode.Cards : TextAssetDisplayMode.Text;
                    fullText = standardPreview.HasDialogueCards ? standardPreview.PlainTextScript : standardPreview.DetailsText;
                    infoText = standardPreview.FormatName;
                    surfaceKind = PreviewSurfaceKind.Text;
                    break;
                }
            }

            var embeddedImage = decoded.Data as SKBitmap;
            var payload = new TextAssetPreviewPayload
            {
                TextAsset = textAsset,
                EmbeddedKind = embeddedKind,
                DetectedFormat = detected,
                StandardPreview = standardPreview,
                DisplayMode = displayMode,
                EmbeddedImage = embeddedImage,
                OwnsEmbeddedImage = false,
                EmbeddedAudioPlan = audioPlan,
                SyntheticVideoClip = syntheticVideo,
                EmbeddedFontPngBytes = fontPng,
                FullText = fullText,
                InfoText = infoText
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "TEXTASSET_EMBEDDED_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long managedBytes = decoded.EstimatedMemory.ManagedBytes + (long)fullText.Length * 2L;
            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(embeddedImage);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: surfaceKind,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TextAssetPreviewPayload ?? new TextAssetPreviewPayload();
            var title = PreviewProviderSupport.ResolveDisplayName(context, payload.TextAsset);
            var formatName = payload.DetectedFormat?.FormatName ?? payload.StandardPreview?.FormatName ?? "TextAsset";
            var badges = new List<string> { "TextAsset", formatName };
            if (payload.EmbeddedKind != TextAssetEmbeddedDispatchKind.None)
            {
                badges.Add($"Embedded {payload.EmbeddedKind}");
            }

            if (payload.StandardPreview?.HasDialogueCards == true)
            {
                badges.Add($"{payload.StandardPreview.DialogueCards.Count} dialogue cards");
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = prepared.SurfaceKind,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = $"{formatName} • {payload.TextAsset?.m_Script?.Length ?? 0:N0} bytes",
                MetadataSummary = payload.InfoText,
                TextContent = prepared.SurfaceKind == PreviewSurfaceKind.Text ? payload.FullText : null,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["EmbeddedKind"] = payload.EmbeddedKind,
                    ["FormatId"] = payload.DetectedFormat?.FormatId ?? string.Empty,
                    ["FormatName"] = formatName,
                    ["DisplayMode"] = payload.DisplayMode,
                    ["HasDialogueCards"] = payload.StandardPreview?.HasDialogueCards ?? false,
                    ["DialogueCardCount"] = payload.StandardPreview?.DialogueCards.Count ?? 0,
                    ["HasEmbeddedImage"] = payload.EmbeddedImage != null,
                    ["HasEmbeddedAudio"] = payload.EmbeddedAudioPlan != null,
                    ["HasEmbeddedVideo"] = payload.SyntheticVideoClip != null,
                    ["HasEmbeddedFont"] = payload.EmbeddedFontPngBytes != null
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var payload = presentation.Payload as TextAssetPreviewPayload ?? new TextAssetPreviewPayload();
            return new ActiveTextAssetState(payload, presentation, surfaceHost);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (activeHandle is not ActiveTextAssetState state
                || !string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (update.Parameters == null
                || !update.Parameters.TryGetValue("Mode", out var rawMode))
            {
                return false;
            }

            TextAssetDisplayMode nextMode;
            if (rawMode is TextAssetDisplayMode typed)
            {
                nextMode = typed;
            }
            else if (rawMode is string modeText && Enum.TryParse<TextAssetDisplayMode>(modeText, ignoreCase: true, out var parsed))
            {
                nextMode = parsed;
            }
            else
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            state.SetDisplayMode(nextMode);
            var preview = state.Payload.StandardPreview;
            string textForMode = nextMode switch
            {
                TextAssetDisplayMode.Info => preview?.DetailsText ?? state.Payload.InfoText,
                TextAssetDisplayMode.Text => preview?.PlainTextScript ?? state.Payload.FullText,
                _ => preview?.PlainTextScript ?? state.Payload.FullText
            };

            var updatedPresentation = new PreviewPresentationModel
            {
                SurfaceKind = state.BasePresentation.SurfaceKind,
                ProviderId = DefaultProviderId,
                Title = state.BasePresentation.Title,
                Subtitle = state.BasePresentation.Subtitle,
                MetadataSummary = state.BasePresentation.MetadataSummary,
                TextContent = textForMode,
                Badges = state.BasePresentation.Badges,
                EstimatedMemory = state.BasePresentation.EstimatedMemory,
                Payload = state.Payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["DisplayMode"] = nextMode,
                    ["HasDialogueCards"] = preview?.HasDialogueCards ?? false,
                    ["DialogueCardCount"] = preview?.DialogueCards.Count ?? 0
                }
            };

            return await state.SurfaceHost.PresentAsync(context.Session, updatedPresentation, cancellationToken).ConfigureAwait(false);
        }

        private static TextAssetPreviewResult BuildFullStandardPreview(
            AssetItem? assetItem,
            byte[] data,
            string fbxHeader,
            TextAssetFormatDetectionResult? detected,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            data ??= Array.Empty<byte>();

            if (assetItem == null)
            {
                return BuildStandaloneStandardPreview(data, fbxHeader, detected);
            }

            var built = TextAssetPreviewBuilder.BuildPreview(assetItem, data, fbxHeader);
            if (built.HasDialogueCards)
            {
                return built;
            }

            var effectiveDetected = built.DetectedFormat ?? detected;
            if (effectiveDetected != null && !effectiveDetected.IsBinaryFormat)
            {
                if (effectiveDetected.FormatId is "UTF-16LE" or "UTF-16BE")
                {
                    string decodedUtf16 = DecodeFullUtf16(data, effectiveDetected.FormatId == "UTF-16BE");
                    string full = string.IsNullOrEmpty(fbxHeader) ? decodedUtf16 : fbxHeader + decodedUtf16;
                    return new TextAssetPreviewResult(full, effectiveDetected.FormatName, 0, built.DialogueCards, full, effectiveDetected);
                }

                if (IsPlainUtf8WithoutNul(data))
                {
                    string decodedUtf8 = Encoding.UTF8.GetString(data);
                    string full = string.IsNullOrEmpty(fbxHeader) ? decodedUtf8 : fbxHeader + decodedUtf8;
                    return new TextAssetPreviewResult(full, effectiveDetected.FormatName, 0, built.DialogueCards, full, effectiveDetected);
                }
            }

            return built;
        }

        private static TextAssetPreviewResult BuildStandaloneStandardPreview(
            byte[] data,
            string fbxHeader,
            TextAssetFormatDetectionResult? detected)
        {
            var effectiveDetected = detected ?? TextAssetBinaryFormatDetector.Detect(data, null, null, inspectArchiveEntries: true);
            if (effectiveDetected.FormatId is "UTF-16LE" or "UTF-16BE")
            {
                string decodedUtf16 = DecodeFullUtf16(data, effectiveDetected.FormatId == "UTF-16BE");
                string full = string.IsNullOrEmpty(fbxHeader) ? decodedUtf16 : fbxHeader + decodedUtf16;
                return new TextAssetPreviewResult(full, effectiveDetected.FormatName, 0, Array.Empty<TextAssetDialogueCard>(), full, effectiveDetected);
            }

            if (!effectiveDetected.IsBinaryFormat && IsPlainUtf8WithoutNul(data))
            {
                string decodedUtf8 = Encoding.UTF8.GetString(data);
                string full = string.IsNullOrEmpty(fbxHeader) ? decodedUtf8 : fbxHeader + decodedUtf8;
                return new TextAssetPreviewResult(full, effectiveDetected.FormatName, 0, Array.Empty<TextAssetDialogueCard>(), full, effectiveDetected);
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(fbxHeader))
            {
                sb.Append(fbxHeader);
            }

            sb.AppendLine($"Bytes: {data.Length:N0}");
            sb.AppendLine($"Detected format: {effectiveDetected.FormatName}");
            if (!string.IsNullOrWhiteSpace(effectiveDetected.SummaryText))
            {
                sb.AppendLine(effectiveDetected.SummaryText);
            }
            else if (data.Length > 0)
            {
                sb.AppendLine();
                sb.Append(BitConverter.ToString(data, 0, Math.Min(data.Length, 512)));
            }

            string report = sb.ToString();
            return new TextAssetPreviewResult(report, effectiveDetected.FormatName, 0, Array.Empty<TextAssetDialogueCard>(), report, effectiveDetected);
        }

        private static string DecodeFullUtf16(byte[] data, bool isBigEndian)
        {
            var encoding = isBigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
            int bomOffset = data.Length >= 2
                && ((isBigEndian && data[0] == 0xFE && data[1] == 0xFF)
                    || (!isBigEndian && data[0] == 0xFF && data[1] == 0xFE))
                ? 2
                : 0;
            int aligned = (data.Length - bomOffset) & ~1;
            return aligned > 0 ? encoding.GetString(data, bomOffset, aligned) : string.Empty;
        }

        private static bool IsPlainUtf8WithoutNul(byte[] data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == 0)
                {
                    return false;
                }
            }

            try
            {
                var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                _ = strict.GetCharCount(data);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }
    }

    public sealed class TextMeshProPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.textmeshpro";
        public const string SerializedFieldsPropertyKey = "SerializedFields";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.MonoBehaviour };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "TextMeshPro Preview",
            Priority: 120,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Texture,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.MonoBehaviour && context.AssetObject is not MonoBehaviour)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a MonoBehaviour.");
            }

            var kind = DetectTmpKind(context, out var scriptName);
            if (kind == TmpAssetKind.Unknown)
            {
                return PreviewCapabilityVerdict.Unsupported("MonoBehaviour is not a TextMeshPro asset or component.");
            }

            int specificity = kind switch
            {
                TmpAssetKind.FontAsset => 35,
                TmpAssetKind.SpriteAsset => 35,
                TmpAssetKind.SceneTextComponent => 30,
                _ => 20
            };

            return PreviewCapabilityVerdict.Supported(
                specificity: specificity,
                reason: $"Matched TextMeshPro {kind} ({scriptName ?? "fields"}).");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            var fields = TryReadFields(context, mono);
            var kind = DetectTmpKind(context.CapabilityContext, out var scriptName, fields);

            var deps = new List<AssetStudio.Object>();
            var pinnedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (mono != null)
            {
                deps.Add(mono);
                PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, mono);
            }

            TmpFontAssetInfo? fontInfo = null;
            TmpSpriteAssetInfo? spriteInfo = null;
            TmpSceneTextInfo? sceneInfo = null;
            Texture2D? resolvedAtlas = null;
            var resolvedAtlases = new List<Texture2D>();
            var fallbackFontNames = new List<string>();

            if (kind == TmpAssetKind.FontAsset)
            {
                if (TmpFontPreviewService.TryExtract(mono, fields, out fontInfo, scriptName) && fontInfo != null)
                {
                    resolvedAtlases = ResolveAllAtlasTextures(mono, fontInfo.AtlasTextureRefs, fontInfo.MaterialRef);
                    if (resolvedAtlases.Count > 0)
                    {
                        resolvedAtlas = resolvedAtlases[0];
                        for (int i = 0; i < resolvedAtlases.Count; i++)
                        {
                            deps.Add(resolvedAtlases[i]);
                            PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, resolvedAtlases[i]);
                        }
                    }

                    if (mono?.assetsFile != null)
                    {
                        for (int i = 0; i < fontInfo.FallbackFontRefs.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var fbRef = fontInfo.FallbackFontRefs[i];
                            var fbName = TryResolveObjectName(mono.assetsFile, fbRef.FileId, fbRef.PathId);
                            if (!string.IsNullOrWhiteSpace(fbName))
                            {
                                fallbackFontNames.Add(fbName);
                            }
                        }
                    }
                }
            }
            else if (kind == TmpAssetKind.SpriteAsset)
            {
                spriteInfo = ExtractSpriteAssetInfo(mono, fields);
                var refs = spriteInfo.SpriteSheetRef is { IsValid: true } sr
                    ? new[] { sr }
                    : Array.Empty<TmpPPtrRef>();
                resolvedAtlas = ResolveAtlasTexture(mono, refs, spriteInfo.MaterialRef);
                if (resolvedAtlas != null)
                {
                    resolvedAtlases.Add(resolvedAtlas);
                    deps.Add(resolvedAtlas);
                    PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, resolvedAtlas);
                }
            }
            else if (kind == TmpAssetKind.SceneTextComponent)
            {
                sceneInfo = ExtractSceneTextInfo(mono, fields, scriptName);
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Kind"] = kind,
                ["Fields"] = fields,
                ["FontInfo"] = fontInfo,
                ["SpriteInfo"] = spriteInfo,
                ["SceneTextInfo"] = sceneInfo,
                ["AtlasTexture"] = resolvedAtlas,
                ["AtlasTextures"] = resolvedAtlases,
                ["FallbackFontNames"] = fallbackFontNames
            };

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinnedFiles),
                metadata: metadata));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = dependencies.Metadata.TryGetValue("Kind", out var rawKind) && rawKind is TmpAssetKind k
                ? k
                : TmpAssetKind.Unknown;
            var atlasTexture = dependencies.Metadata.TryGetValue("AtlasTexture", out var rawAtlas) ? rawAtlas as Texture2D : null;

            SKBitmap? atlasBitmap = null;
            string? warning = null;
            if (kind is TmpAssetKind.FontAsset or TmpAssetKind.SpriteAsset)
            {
                if (atlasTexture != null && context.CapabilityContext.RetainTextureData)
                {
                    atlasBitmap = atlasTexture.ConvertToImage(flip: true);
                    if (atlasBitmap != null && kind == TmpAssetKind.FontAsset)
                    {
                        FontAssetPreviewRenderer.EnhanceFontAtlasVisibility(atlasBitmap);
                    }
                    else if (atlasBitmap == null)
                    {
                        warning = $"TMP atlas texture '{atlasTexture.m_Name}' ({atlasTexture.m_TextureFormat}) could not be decoded; degrading to MonoBehaviour property tree.";
                    }
                }
                else
                {
                    warning = kind == TmpAssetKind.FontAsset
                        ? "TMP_FontAsset atlas texture is missing or unresolved; degrading to MonoBehaviour property tree."
                        : "TMP_SpriteAsset sprite sheet texture is missing or unresolved; degrading to MonoBehaviour property tree.";
                }
            }

            var metadata = new Dictionary<string, object?>(dependencies.Metadata, StringComparer.Ordinal)
            {
                ["Warning"] = warning
            };

            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(atlasBitmap);
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: atlasBitmap,
                formatName: kind.ToString(),
                sourceKind: atlasBitmap != null ? "tmp-atlas" : "tmp-metadata",
                estimatedMemory: new PreviewMemorySnapshot(0, bitmapBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = context.Request.AssetObject as MonoBehaviour ?? context.CapabilityContext.AssetObject as MonoBehaviour;
            var kind = decoded.Metadata.TryGetValue("Kind", out var rawKind) && rawKind is TmpAssetKind k ? k : TmpAssetKind.Unknown;
            var fields = decoded.Metadata.TryGetValue("Fields", out var rawFields) ? rawFields as OrderedDictionary : null;
            var fontInfo = decoded.Metadata.TryGetValue("FontInfo", out var rawFont) ? rawFont as TmpFontAssetInfo : null;
            var spriteInfo = decoded.Metadata.TryGetValue("SpriteInfo", out var rawSprite) ? rawSprite as TmpSpriteAssetInfo : null;
            var sceneInfo = decoded.Metadata.TryGetValue("SceneTextInfo", out var rawScene) ? rawScene as TmpSceneTextInfo : null;
            var atlasTexture = decoded.Metadata.TryGetValue("AtlasTexture", out var rawAtlas) ? rawAtlas as Texture2D : null;
            var fallbackNames = decoded.Metadata.TryGetValue("FallbackFontNames", out var rawFb) && rawFb is IReadOnlyList<string> fb ? fb : Array.Empty<string>();
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;

            var atlasBitmap = decoded.Data as SKBitmap;
            var diagnostics = new List<PreviewDiagnostic>();
            var pptrResolver = StructuredMonoBehaviourSupport.ResolvePPtrResolver(context, mono);

            PreviewSurfaceKind surfaceKind;
            string infoText;
            MonoBehaviourTreeBuildResult? fallbackTree = null;
            string? fallbackJson = null;
            bool degraded = false;

            if (kind == TmpAssetKind.SceneTextComponent)
            {
                surfaceKind = PreviewSurfaceKind.UiCanvas;
                infoText = sceneInfo?.FormatSummary() ?? "TextMeshPro Scene Component";
                if (fields != null)
                {
                    fallbackTree = MonoBehaviourTreeBuilder.Build(
                        fields,
                        pptrResolver: pptrResolver,
                        scriptTitle: sceneInfo?.ComponentClassName ?? kind.ToString(),
                        options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                        cancellationToken: cancellationToken);
                    using var sw = new StringWriter(CultureInfo.InvariantCulture);
                    TypeTreeJsonWriter.Write(sw, fields, cancellationToken, maxExpansionBytes: long.MaxValue);
                    fallbackJson = sw.ToString();
                }
            }
            else if (atlasBitmap != null)
            {
                surfaceKind = PreviewSurfaceKind.Texture;
                infoText = kind == TmpAssetKind.FontAsset
                    ? (fontInfo?.FormatInfoOverlay(atlasTexture, fallbackNames) ?? "TMP_FontAsset")
                    : (spriteInfo?.FormatInfoOverlay(atlasTexture) ?? "TMP_SpriteAsset");
            }
            else
            {
                degraded = true;
                surfaceKind = PreviewSurfaceKind.MonoBehaviour;
                infoText = kind == TmpAssetKind.FontAsset
                    ? (fontInfo?.FormatInfoOverlay(null, fallbackNames) ?? "TMP_FontAsset")
                    : (spriteInfo?.FormatInfoOverlay(null) ?? "TMP_SpriteAsset");

                if (fields != null)
                {
                    fallbackTree = MonoBehaviourTreeBuilder.Build(
                        fields,
                        pptrResolver: pptrResolver,
                        scriptTitle: kind.ToString(),
                        options: StructuredMonoBehaviourSupport.UnrestrictedTreeOptions,
                        cancellationToken: cancellationToken);
                    using var sw = new StringWriter(CultureInfo.InvariantCulture);
                    TypeTreeJsonWriter.Write(sw, fields, cancellationToken, maxExpansionBytes: long.MaxValue);
                    fallbackJson = sw.ToString();
                }

                if (!string.IsNullOrWhiteSpace(warning))
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: kind == TmpAssetKind.FontAsset ? "TMP_ATLAS_MISSING" : "TMP_SPRITE_SHEET_MISSING",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "PreparingData",
                        ProviderId: DefaultProviderId,
                        Message: warning));
                }
            }

            var payload = new TextMeshProPreviewPayload
            {
                Kind = kind,
                MonoBehaviour = mono,
                FontInfo = fontInfo,
                SpriteInfo = spriteInfo,
                SceneTextInfo = sceneInfo,
                AtlasTexture = atlasTexture,
                AtlasBitmap = atlasBitmap,
                OwnsAtlasBitmap = false,
                FallbackTree = fallbackTree,
                InfoText = infoText,
                FallbackJson = fallbackJson,
                DegradedToMonoBehaviourTree = degraded
            };

            long managedBytes = (long)(infoText.Length + (fallbackJson?.Length ?? 0)) * 2L;
            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(atlasBitmap);

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: surfaceKind,
                data: payload,
                sourceKind: degraded ? "tmp-monobehaviour-fallback" : decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TextMeshProPreviewPayload ?? new TextMeshProPreviewPayload();
            string title = payload.Kind switch
            {
                TmpAssetKind.FontAsset when !string.IsNullOrWhiteSpace(payload.FontInfo?.DisplayName) => payload.FontInfo.DisplayName,
                TmpAssetKind.SpriteAsset when !string.IsNullOrWhiteSpace(payload.SpriteInfo?.AssetName) => payload.SpriteInfo.AssetName,
                TmpAssetKind.SceneTextComponent when !string.IsNullOrWhiteSpace(payload.SceneTextInfo?.GameObjectName) => payload.SceneTextInfo.GameObjectName,
                _ => PreviewProviderSupport.ResolveDisplayName(context)
            };

            var badges = new List<string> { "TextMeshPro", payload.Kind.ToString() };
            if (payload.DegradedToMonoBehaviourTree)
            {
                badges.Add("MonoBehaviour Fallback");
            }

            string subtitle = payload.Kind switch
            {
                TmpAssetKind.FontAsset when payload.FontInfo != null =>
                    $"{payload.FontInfo.GlyphCount:N0} glyphs • {payload.FontInfo.CharacterCount:N0} chars",
                TmpAssetKind.SpriteAsset when payload.SpriteInfo != null =>
                    $"{payload.SpriteInfo.Glyphs.Count:N0} sprite glyphs",
                TmpAssetKind.SceneTextComponent when payload.SceneTextInfo != null =>
                    payload.SceneTextInfo.ComponentClassName,
                _ => "TextMeshPro"
            };

            return new PreviewPresentationModel
            {
                SurfaceKind = prepared.SurfaceKind,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.InfoText,
                TextContent = payload.DegradedToMonoBehaviourTree ? (payload.FallbackJson ?? payload.InfoText) : payload.InfoText,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["TmpKind"] = payload.Kind,
                    ["HasAtlasBitmap"] = payload.AtlasBitmap != null,
                    ["DegradedToMonoBehaviourTree"] = payload.DegradedToMonoBehaviourTree,
                    ["GlyphCount"] = payload.FontInfo?.GlyphCount ?? payload.SpriteInfo?.Glyphs.Count ?? 0,
                    ["CharacterCount"] = payload.FontInfo?.CharacterCount ?? 0,
                    ["FallbackTree"] = payload.FallbackTree,
                    ["InfoText"] = payload.InfoText
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(
                DefaultProviderId,
                presentation.SurfaceKind,
                captureMemory: () => memory);
        }

        public static bool IsTmpSpriteAssetScriptName(string? scriptClassName)
        {
            if (string.IsNullOrWhiteSpace(scriptClassName))
            {
                return false;
            }

            var trimmed = StripNamespacePrefix(scriptClassName);
            return string.Equals(trimmed, "TMP_SpriteAsset", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsTmpSceneTextScriptName(string? scriptClassName)
        {
            if (string.IsNullOrWhiteSpace(scriptClassName))
            {
                return false;
            }

            var trimmed = StripNamespacePrefix(scriptClassName);
            return string.Equals(trimmed, "TextMeshProUGUI", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "TextMeshPro", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "TMP_Text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "TMP_SubMesh", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "TMP_SubMeshUI", StringComparison.OrdinalIgnoreCase);
        }

        private static TmpAssetKind DetectTmpKind(
            PreviewCapabilityContext context,
            out string? scriptName,
            OrderedDictionary? preloadedFields = null)
        {
            scriptName = context.ScriptClassName;
            var mono = context.AssetObject as MonoBehaviour;
            if (string.IsNullOrWhiteSpace(scriptName)
                && mono?.m_Script != null
                && !mono.m_Script.IsNull
                && mono.m_Script.TryGet(out var script)
                && script != null)
            {
                scriptName = script.m_ClassName;
            }

            if (TmpFontPreviewService.IsTmpFontScriptName(scriptName))
            {
                return TmpAssetKind.FontAsset;
            }

            if (IsTmpSpriteAssetScriptName(scriptName))
            {
                return TmpAssetKind.SpriteAsset;
            }

            if (IsTmpSceneTextScriptName(scriptName))
            {
                return TmpAssetKind.SceneTextComponent;
            }

            var fields = preloadedFields;
            if (fields == null && context.Properties.TryGetValue(SerializedFieldsPropertyKey, out var rawFields))
            {
                fields = rawFields as OrderedDictionary;
            }

            if (fields == null && mono?.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
            {
                try
                {
                    fields = mono.ToType();
                }
                catch
                {
                    fields = null;
                }
            }

            if (fields != null)
            {
                if (TmpFontPreviewService.IsTmpFontAssetFields(fields))
                {
                    return TmpAssetKind.FontAsset;
                }

                if (IsTmpSpriteAssetFields(fields))
                {
                    return TmpAssetKind.SpriteAsset;
                }
            }

            return TmpAssetKind.Unknown;
        }

        private static bool IsTmpSpriteAssetFields(IDictionary fields)
        {
            bool hasSheet = ContainsKeyIgnoreCase(fields, "spriteSheet")
                || ContainsKeyIgnoreCase(fields, "m_SpriteSheet");
            if (!hasSheet)
            {
                return false;
            }

            return ContainsKeyIgnoreCase(fields, "m_SpriteGlyphTable")
                || ContainsKeyIgnoreCase(fields, "m_SpriteCharacterTable")
                || ContainsKeyIgnoreCase(fields, "spriteInfoList");
        }

        private static OrderedDictionary? TryReadFields(PreviewPipelineContext context, MonoBehaviour? mono)
        {
            if (context.CapabilityContext.Properties.TryGetValue(SerializedFieldsPropertyKey, out var raw)
                && raw is OrderedDictionary preloaded)
            {
                return preloaded;
            }

            if (mono?.serializedType?.m_Type?.m_Nodes is { Count: > 0 })
            {
                try
                {
                    return mono.ToType();
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static TmpSpriteAssetInfo ExtractSpriteAssetInfo(MonoBehaviour? mono, IDictionary? fields)
        {
            var assetName = ReadString(fields, "m_Name");
            if (string.IsNullOrWhiteSpace(assetName))
            {
                assetName = mono?.m_Name ?? "TMP_SpriteAsset";
            }

            TmpPPtrRef? sheetRef = null;
            if (TryReadPPtr(fields, "spriteSheet", out var s1) && s1.IsValid)
            {
                sheetRef = s1;
            }
            else if (TryReadPPtr(fields, "m_SpriteSheet", out var s2) && s2.IsValid)
            {
                sheetRef = s2;
            }

            TmpPPtrRef? matRef = null;
            if (TryReadPPtr(fields, "material", out var m1) && m1.IsValid)
            {
                matRef = m1;
            }
            else if (TryReadPPtr(fields, "m_Material", out var m2) && m2.IsValid)
            {
                matRef = m2;
            }

            var glyphs = new List<TmpSpriteGlyphMetric>();
            var glyphTable = ReadEnumerable(fields, "m_SpriteGlyphTable") ?? ReadEnumerable(fields, "spriteInfoList");
            if (glyphTable != null)
            {
                int idx = 0;
                foreach (var item in glyphTable)
                {
                    if (item is not IDictionary gd)
                    {
                        continue;
                    }

                    string name = ReadString(gd, "name");
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        name = $"Glyph_{idx}";
                    }

                    uint unicode = (uint)Math.Max(0, ReadInt(gd, "unicode"));
                    float scale = ReadFloat(gd, "m_Scale", fallback: ReadFloat(gd, "scale", fallback: 1f));
                    float x = ReadFloat(gd, "x");
                    float y = ReadFloat(gd, "y");
                    float width = ReadFloat(gd, "width");
                    float height = ReadFloat(gd, "height");
                    if (TryGetDict(gd, "m_GlyphRect", out var rectDict) && rectDict != null)
                    {
                        x = ReadFloat(rectDict, "m_X");
                        y = ReadFloat(rectDict, "m_Y");
                        width = ReadFloat(rectDict, "m_Width");
                        height = ReadFloat(rectDict, "m_Height");
                    }

                    glyphs.Add(new TmpSpriteGlyphMetric(idx++, name, unicode, x, y, width, height, scale));
                }
            }

            int fallbackCount = 0;
            var fallbacks = ReadEnumerable(fields, "fallbackSpriteAssets");
            if (fallbacks != null)
            {
                foreach (var _ in fallbacks)
                {
                    fallbackCount++;
                }
            }

            return new TmpSpriteAssetInfo
            {
                AssetName = assetName,
                SpriteSheetRef = sheetRef,
                MaterialRef = matRef,
                Glyphs = glyphs,
                FallbackCount = fallbackCount
            };
        }

        private static TmpSceneTextInfo ExtractSceneTextInfo(MonoBehaviour? mono, IDictionary? fields, string? scriptName)
        {
            string className = !string.IsNullOrWhiteSpace(scriptName) ? StripNamespacePrefix(scriptName) : "TMP_Text";
            string goName = string.Empty;
            if (mono?.m_GameObject != null && !mono.m_GameObject.IsNull && mono.m_GameObject.TryGet(out var go) && go != null)
            {
                goName = go.m_Name ?? string.Empty;
            }

            string text = ReadString(fields, "m_text");
            float fontSize = ReadFloat(fields, "m_fontSize");
            bool richText = ReadBool(fields, "m_isRichText", fallback: true);
            bool wordWrap = ReadBool(fields, "m_enableWordWrapping", fallback: true);
            string colorHex = string.Empty;
            if (TryGetDict(fields, "m_fontColor", out var colorDict) && colorDict != null)
            {
                byte r = (byte)Math.Clamp((int)MathF.Round(ReadFloat(colorDict, "r", 1f) * 255f), 0, 255);
                byte g = (byte)Math.Clamp((int)MathF.Round(ReadFloat(colorDict, "g", 1f) * 255f), 0, 255);
                byte b = (byte)Math.Clamp((int)MathF.Round(ReadFloat(colorDict, "b", 1f) * 255f), 0, 255);
                byte a = (byte)Math.Clamp((int)MathF.Round(ReadFloat(colorDict, "a", 1f) * 255f), 0, 255);
                colorHex = $"#{r:X2}{g:X2}{b:X2}{a:X2}";
            }

            string fontAssetName = string.Empty;
            if (mono?.assetsFile != null && TryReadPPtr(fields, "m_fontAsset", out var fontPtr) && fontPtr.IsValid)
            {
                fontAssetName = TryResolveObjectName(mono.assetsFile, fontPtr.FileId, fontPtr.PathId) ?? $"PathID {fontPtr.PathId}";
            }

            return new TmpSceneTextInfo
            {
                ComponentClassName = className,
                GameObjectName = goName,
                Text = text,
                FontSize = fontSize,
                ColorHex = colorHex,
                RichText = richText,
                WordWrapping = wordWrap,
                IsUgui = string.Equals(className, "TextMeshProUGUI", StringComparison.OrdinalIgnoreCase),
                FontAssetName = fontAssetName
            };
        }

        private static Texture2D? ResolveAtlasTexture(
            MonoBehaviour? mono,
            IReadOnlyList<TmpPPtrRef> textureRefs,
            TmpPPtrRef? materialRef)
        {
            var all = ResolveAllAtlasTextures(mono, textureRefs, materialRef);
            return all.Count > 0 ? all[0] : null;
        }

        private static List<Texture2D> ResolveAllAtlasTextures(
            MonoBehaviour? mono,
            IReadOnlyList<TmpPPtrRef> textureRefs,
            TmpPPtrRef? materialRef)
        {
            var results = new List<Texture2D>();
            var seen = new HashSet<(SerializedFile?, long)>();
            var sourceFile = mono?.assetsFile;
            if (sourceFile == null)
            {
                return results;
            }

            for (int i = 0; i < textureRefs.Count; i++)
            {
                var tr = textureRefs[i];
                if (!tr.IsValid)
                {
                    continue;
                }

                var ptr = new PPtr<Texture>(tr.FileId, tr.PathId, sourceFile);
                if (ptr.TryGet<Texture2D>(out var tex) && tex != null && seen.Add((tex.assetsFile, tex.m_PathID)))
                {
                    results.Add(tex);
                }
            }

            if (results.Count == 0 && materialRef is { IsValid: true } mr)
            {
                var matPtr = new PPtr<Material>(mr.FileId, mr.PathId, sourceFile);
                if (matPtr.TryGet(out var mat) && mat != null)
                {
                    var matTex = PreviewProviderSupport.ResolveTextureFromMaterial(mat);
                    if (matTex != null && seen.Add((matTex.assetsFile, matTex.m_PathID)))
                    {
                        results.Add(matTex);
                    }
                }
            }

            return results;
        }

        private static string? TryResolveObjectName(SerializedFile sourceFile, int fileId, long pathId)
        {
            if (pathId == 0)
            {
                return null;
            }

            var ptr = new PPtr<AssetStudio.Object>(fileId, pathId, sourceFile);
            if (!ptr.TryGet(out var obj) || obj == null)
            {
                return null;
            }

            return obj switch
            {
                MonoBehaviour mb when !string.IsNullOrWhiteSpace(mb.m_Name) => mb.m_Name,
                NamedObject named when !string.IsNullOrWhiteSpace(named.m_Name) => named.m_Name,
                _ => null
            };
        }

        private static string StripNamespacePrefix(string name)
        {
            var trimmed = name.Trim();
            int dot = trimmed.LastIndexOf('.');
            return dot >= 0 && dot + 1 < trimmed.Length ? trimmed.Substring(dot + 1) : trimmed;
        }

        private static bool ContainsKeyIgnoreCase(IDictionary? dict, string key) =>
            TryGetValueIgnoreCase(dict, key, out _);

        private static bool TryGetValueIgnoreCase(IDictionary? dict, string key, out object? value)
        {
            value = null;
            if (dict == null || string.IsNullOrEmpty(key))
            {
                return false;
            }

            if (dict.Contains(key))
            {
                value = dict[key];
                return true;
            }

            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key is string k && string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetDict(IDictionary? dict, string key, out IDictionary? nested)
        {
            nested = null;
            if (TryGetValueIgnoreCase(dict, key, out var raw) && raw is IDictionary d)
            {
                nested = d;
                return true;
            }

            return false;
        }

        private static bool TryReadPPtr(IDictionary? dict, string key, out TmpPPtrRef ptr)
        {
            ptr = default;
            if (!TryGetDict(dict, key, out var pptrDict) || pptrDict == null || !ContainsKeyIgnoreCase(pptrDict, "m_PathID"))
            {
                return false;
            }

            int fileId = ReadInt(pptrDict, "m_FileID");
            long pathId = ReadLong(pptrDict, "m_PathID");
            ptr = new TmpPPtrRef(fileId, pathId);
            return pathId != 0;
        }

        private static IEnumerable? ReadEnumerable(IDictionary? dict, string key)
        {
            if (!TryGetValueIgnoreCase(dict, key, out var raw) || raw == null || raw is string)
            {
                return null;
            }

            if (raw is IDictionary wrapper && TryGetValueIgnoreCase(wrapper, "Array", out var inner) && inner is IEnumerable innerEnum)
            {
                return innerEnum;
            }

            return raw as IEnumerable;
        }

        private static string ReadString(IDictionary? dict, string key) =>
            TryGetValueIgnoreCase(dict, key, out var raw) && raw is string s ? s : string.Empty;

        private static int ReadInt(IDictionary? dict, string key)
        {
            if (!TryGetValueIgnoreCase(dict, key, out var raw) || raw == null)
            {
                return 0;
            }

            return raw switch
            {
                int i => i,
                uint ui => unchecked((int)ui),
                short s => s,
                ushort us => us,
                byte b => b,
                long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
                _ => 0
            };
        }

        private static long ReadLong(IDictionary? dict, string key)
        {
            if (!TryGetValueIgnoreCase(dict, key, out var raw) || raw == null)
            {
                return 0;
            }

            return raw switch
            {
                long l => l,
                int i => i,
                uint ui => ui,
                ulong ul => unchecked((long)ul),
                _ => 0
            };
        }

        private static float ReadFloat(IDictionary? dict, string key, float fallback = 0f)
        {
            if (!TryGetValueIgnoreCase(dict, key, out var raw) || raw == null)
            {
                return fallback;
            }

            return raw switch
            {
                float f when float.IsFinite(f) => f,
                double d when double.IsFinite(d) => (float)d,
                int i => i,
                long l => l,
                _ => fallback
            };
        }

        private static bool ReadBool(IDictionary? dict, string key, bool fallback = false)
        {
            if (!TryGetValueIgnoreCase(dict, key, out var raw) || raw == null)
            {
                return fallback;
            }

            return raw switch
            {
                bool b => b,
                byte u8 => u8 != 0,
                int i => i != 0,
                _ => fallback
            };
        }
    }
}
