#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    internal static class PreviewProviderSupport
    {
        public static bool[] ToChannelFlags(PreviewChannelMask mask) =>
        [
            (mask & PreviewChannelMask.Red) != 0,
            (mask & PreviewChannelMask.Green) != 0,
            (mask & PreviewChannelMask.Blue) != 0,
            (mask & PreviewChannelMask.Alpha) != 0
        ];

        public static PreviewChannelMask ParseChannelMask(
            IReadOnlyDictionary<string, object?>? parameters,
            PreviewChannelMask fallback = PreviewChannelMask.All)
        {
            if (parameters == null || parameters.Count == 0)
            {
                return fallback;
            }

            if (parameters.TryGetValue("ChannelMask", out var rawMask) || parameters.TryGetValue("Mask", out rawMask))
            {
                if (rawMask is PreviewChannelMask typed)
                {
                    return typed;
                }

                if (rawMask is int maskInt)
                {
                    return (PreviewChannelMask)maskInt;
                }

                if (rawMask is bool[] flags && flags.Length >= 4)
                {
                    return FlagsToMask(flags[0], flags[1], flags[2], flags[3]);
                }

                if (rawMask is string maskText && Enum.TryParse<PreviewChannelMask>(maskText, ignoreCase: true, out var parsed))
                {
                    return parsed;
                }
            }

            if (parameters.TryGetValue("Channels", out var rawChannels) && rawChannels is bool[] chFlags && chFlags.Length >= 4)
            {
                return FlagsToMask(chFlags[0], chFlags[1], chFlags[2], chFlags[3]);
            }

            return fallback;
        }

        public static bool TryReadIntParameter(
            IReadOnlyDictionary<string, object?>? parameters,
            out int value,
            params string[] keys)
        {
            value = 0;
            if (parameters == null || parameters.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < keys.Length; i++)
            {
                if (!parameters.TryGetValue(keys[i], out var raw) || raw == null)
                {
                    continue;
                }

                switch (raw)
                {
                    case int iv:
                        value = iv;
                        return true;
                    case long lv when lv is >= int.MinValue and <= int.MaxValue:
                        value = (int)lv;
                        return true;
                    case short sv:
                        value = sv;
                        return true;
                    case byte bv:
                        value = bv;
                        return true;
                    case string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                        value = parsed;
                        return true;
                }
            }

            return false;
        }

        public static SKBitmap? ApplyChannelMaskClone(SKBitmap? source, PreviewChannelMask mask)
        {
            if (source == null)
            {
                return null;
            }

            if (mask == PreviewChannelMask.All)
            {
                return source.Copy();
            }

            var clone = source.Copy();
            if (clone == null)
            {
                return null;
            }

            var flags = ToChannelFlags(mask);
            int validChannels = MediaPreviewCoordinator.CountActiveChannels(flags);
            if (validChannels != 4)
            {
                MediaPreviewCoordinator.ApplyPreviewChannelMask(clone, flags, validChannels);
            }

            return clone;
        }

        public static SKBitmap? CreateDisplayBitmap(SKBitmap? source, PreviewChannelMask mask, out bool ownsResult)
        {
            if (source == null)
            {
                ownsResult = false;
                return null;
            }

            if (mask == PreviewChannelMask.All)
            {
                ownsResult = false;
                return source;
            }

            ownsResult = true;
            return ApplyChannelMaskClone(source, mask);
        }

        public static long EstimateBitmapBytes(SKBitmap? bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return 0L;
            }

            long rowBytes = bitmap.RowBytes > 0 ? bitmap.RowBytes : (long)bitmap.Width * 4L;
            return Math.Max(0L, rowBytes * bitmap.Height);
        }

        public static string ResolveDisplayName(PreviewPipelineContext context, NamedObject? named = null)
        {
            if (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName))
            {
                return context.Request.Identity.DisplayName;
            }

            if (!string.IsNullOrWhiteSpace(context.Request.AssetItem?.Name))
            {
                return context.Request.AssetItem.Name;
            }

            if (!string.IsNullOrWhiteSpace(named?.m_Name))
            {
                return named.m_Name;
            }

            return context.CapabilityContext.EffectiveClassId.ToString();
        }

        public static void AddSourceFileIfPresent(HashSet<string> files, AssetStudio.Object? obj)
        {
            var fileName = obj?.assetsFile?.fileName;
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                files.Add(fileName);
            }
        }

        public static Texture2D? ResolveTextureFromMaterial(Material material)
        {
            if (material?.m_SavedProperties?.m_TexEnvs == null)
            {
                return null;
            }

            Texture2D? firstFallback = null;
            for (int i = 0; i < material.m_SavedProperties.m_TexEnvs.Length; i++)
            {
                var kvp = material.m_SavedProperties.m_TexEnvs[i];
                var texPtr = kvp.Value?.m_Texture;
                if (texPtr == null || texPtr.IsNull)
                {
                    continue;
                }

                if (texPtr.TryGet<Texture2D>(out var tex) && tex != null)
                {
                    if (string.Equals(kvp.Key, "_MainTex", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kvp.Key, "_BaseMap", StringComparison.OrdinalIgnoreCase))
                    {
                        return tex;
                    }

                    firstFallback ??= tex;
                }
            }

            return firstFallback;
        }

        private static PreviewChannelMask FlagsToMask(bool r, bool g, bool b, bool a)
        {
            var result = PreviewChannelMask.None;
            if (r) result |= PreviewChannelMask.Red;
            if (g) result |= PreviewChannelMask.Green;
            if (b) result |= PreviewChannelMask.Blue;
            if (a) result |= PreviewChannelMask.Alpha;
            return result;
        }
    }

    public sealed class TexturePreviewPayload : IDisposable
    {
        private int _disposed;

        public Texture2D? Texture { get; init; }
        public SKBitmap? Bitmap { get; init; }
        public bool OwnsBitmap { get; init; } = true;
        public int MipLevel { get; init; }
        public int TotalMipLevels { get; init; }
        public IReadOnlyList<TextureMipLevelInfo> MipChain { get; init; } = Array.Empty<TextureMipLevelInfo>();
        public PreviewChannelMask ChannelMask { get; init; } = PreviewChannelMask.All;
        public string InfoText { get; init; } = string.Empty;
        public bool IsHdr { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsBitmap)
            {
                Bitmap?.Dispose();
            }
        }
    }

    public sealed class TextureArrayPreviewPayload : IDisposable
    {
        private int _disposed;

        public Texture2DArrayConverter? Converter { get; init; }
        public SKBitmap? Bitmap { get; init; }
        public bool OwnsBitmap { get; init; } = true;
        public int SliceIndex { get; init; }
        public int SliceCount { get; init; }
        public int MipCount { get; init; }
        public bool IsCubemap { get; init; }
        public IReadOnlyList<string> FaceLabels { get; init; } = Array.Empty<string>();
        public string ActiveSliceLabel { get; init; } = string.Empty;
        public PreviewChannelMask ChannelMask { get; init; } = PreviewChannelMask.All;
        public string InfoText { get; init; } = string.Empty;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsBitmap)
            {
                Bitmap?.Dispose();
            }
        }
    }

    public sealed class SpritePreviewPayload : IDisposable
    {
        private int _disposed;

        public Sprite? Sprite { get; init; }
        public Texture2D? AtlasTexture { get; init; }
        public SpriteAtlas? SpriteAtlas { get; init; }
        public SKBitmap? Bitmap { get; init; }
        public bool OwnsBitmap { get; init; } = true;
        public PreviewChannelMask ChannelMask { get; init; } = PreviewChannelMask.All;
        public string InfoText { get; init; } = string.Empty;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsBitmap)
            {
                Bitmap?.Dispose();
            }
        }
    }

    public sealed record SpriteAtlasPackedSpriteInfo(
        int Index,
        string Name,
        long PathId,
        int PageIndex,
        float X,
        float Y,
        float Width,
        float Height,
        float DownscaleMultiplier,
        string PackingMode,
        string PackingRotation,
        bool IsPacked,
        bool HasAlphaTexture);

    public sealed record SpriteAtlasPageInfo(
        int PageIndex,
        string TextureName,
        long TexturePathId,
        int Width,
        int Height,
        string Format,
        int SpriteCount,
        Texture2D? Texture);

    public sealed class SpriteAtlasPreviewPayload : IDisposable
    {
        private int _disposed;

        public SpriteAtlas? Atlas { get; init; }
        public IReadOnlyList<SpriteAtlasPageInfo> Pages { get; init; } = Array.Empty<SpriteAtlasPageInfo>();
        public IReadOnlyList<SpriteAtlasPackedSpriteInfo> PackedSprites { get; init; } = Array.Empty<SpriteAtlasPackedSpriteInfo>();
        public int ActivePageIndex { get; init; }
        public int? SelectedSpriteIndex { get; init; }
        public SKBitmap? ActivePageBitmap { get; init; }
        public bool OwnsBitmap { get; init; } = true;
        public PreviewChannelMask ChannelMask { get; init; } = PreviewChannelMask.All;
        public string SummaryText { get; init; } = string.Empty;
        public bool HasVisualAtlas { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (OwnsBitmap)
            {
                ActivePageBitmap?.Dispose();
            }
        }
    }

    public sealed class Texture2DPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.texture2d";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.Texture2D };

        private sealed class ActiveTextureState : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private SKBitmap? _rawMipBitmap;
            private bool _ownsRawMipBitmap;
            private int _activeMipLevel;
            private PreviewChannelMask _channelMask;
            private long _estimatedBitmapBytes;
            private int _disposed;

            public ActiveTextureState(
                Texture2D? texture,
                IReadOnlyList<TextureMipLevelInfo> mipChain,
                SKBitmap? rawMipBitmap,
                bool ownsRawMipBitmap,
                int mipLevel,
                PreviewChannelMask channelMask,
                long estimatedBitmapBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                Texture = texture;
                MipChain = mipChain;
                _rawMipBitmap = rawMipBitmap;
                _ownsRawMipBitmap = ownsRawMipBitmap;
                _activeMipLevel = mipLevel;
                _channelMask = channelMask;
                _estimatedBitmapBytes = estimatedBitmapBytes;
                _surfaceHost = surfaceHost;
            }

            public Texture2D? Texture { get; }
            public IReadOnlyList<TextureMipLevelInfo> MipChain { get; }
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Texture;

            public int ActiveMipLevel
            {
                get { lock (_lock) { return _activeMipLevel; } }
            }

            public PreviewChannelMask ChannelMask
            {
                get { lock (_lock) { return _channelMask; } }
            }

            public SKBitmap? CreateMaskedFromCurrentRaw(PreviewChannelMask mask, out long rawBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _rawMipBitmap == null)
                    {
                        rawBytes = 0L;
                        return null;
                    }

                    rawBytes = PreviewProviderSupport.EstimateBitmapBytes(_rawMipBitmap);
                    return PreviewProviderSupport.ApplyChannelMaskClone(_rawMipBitmap, mask);
                }
            }

            public void UpdateState(int mipLevel, PreviewChannelMask mask, SKBitmap? nextRawBitmap, long bitmapBytes)
            {
                SKBitmap? previous = null;
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        nextRawBitmap?.Dispose();
                        return;
                    }

                    _activeMipLevel = mipLevel;
                    _channelMask = mask;
                    _estimatedBitmapBytes = Math.Max(0L, bitmapBytes);
                    if (nextRawBitmap != null && !ReferenceEquals(_rawMipBitmap, nextRawBitmap))
                    {
                        if (_ownsRawMipBitmap)
                        {
                            previous = _rawMipBitmap;
                        }

                        _rawMipBitmap = nextRawBitmap;
                        _ownsRawMipBitmap = true;
                    }
                }

                previous?.Dispose();
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, _estimatedBitmapBytes, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                SKBitmap? raw = null;
                lock (_lock)
                {
                    if (_ownsRawMipBitmap)
                    {
                        raw = _rawMipBitmap;
                    }

                    _rawMipBitmap = null;
                    _ownsRawMipBitmap = false;
                    _estimatedBitmapBytes = 0;
                }

                raw?.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Texture2D Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Texture,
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

            if (context.EffectiveClassId != ClassIDType.Texture2D && context.AssetObject is not Texture2D)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Texture2D.");
            }

            List<PreviewDiagnostic>? diagnostics = null;
            if (!context.RetainTextureData)
            {
                diagnostics =
                [
                    new PreviewDiagnostic(
                        Code: "TEXTURE_DATA_NOT_RETAINED",
                        Severity: PreviewDiagnosticSeverity.Info,
                        Stage: "VerifyingCapabilities",
                        ProviderId: DefaultProviderId,
                        Message: "Texture data retention is disabled; metadata preview will be displayed if pixel bytes are absent.")
                ];
            }

            int specificity = context.AssetObject is Texture2D { m_Width: > 0, m_Height: > 0 } ? 20 : 10;
            return PreviewCapabilityVerdict.Supported(
                specificity: specificity,
                reason: "Matched Texture2D asset.",
                fallbackAllowed: true,
                diagnostics: diagnostics);
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texture = context.Request.AssetObject as Texture2D ?? context.CapabilityContext.AssetObject as Texture2D;
            if (texture == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinnedFiles = new List<string>();
            if (!string.IsNullOrWhiteSpace(texture.assetsFile?.fileName))
            {
                pinnedFiles.Add(texture.assetsFile.fileName);
            }

            if (!string.IsNullOrWhiteSpace(texture.m_StreamData?.path))
            {
                pinnedFiles.Add(texture.m_StreamData.path);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { texture },
                pinnedSourceFiles: pinnedFiles));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texture = context.Request.AssetObject as Texture2D ?? context.CapabilityContext.AssetObject as Texture2D;
            var mipChain = TextureMipmapService.ComputeMipChain(texture);
            int requestedMip = 0;
            if (PreviewProviderSupport.TryReadIntParameter(context.Request.Options, out var parsedMip, "MipLevel", "MipIndex")
                && mipChain.Count > 0)
            {
                requestedMip = Math.Clamp(parsedMip, 0, mipChain.Count - 1);
            }

            SKBitmap? decodedBitmap = null;
            string? decodeWarning = null;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && texture != null;
            if (texture != null && !deferToInteractiveHost && context.CapabilityContext.RetainTextureData)
            {
                long dataLen = texture.image_data?.LongSize ?? 0L;
                if (dataLen > 0)
                {
                    decodedBitmap = MediaPreviewCoordinator.DecodeTextureMipForPreview(texture, requestedMip, flip: true);
                    if (decodedBitmap == null)
                    {
                        decodeWarning = $"Could not decode Texture2D format {texture.m_TextureFormat} at mip level {requestedMip}.";
                    }
                }
                else
                {
                    decodeWarning = "Texture2D has no inline or streamed image bytes; showing metadata.";
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var estimatedBytes = PreviewProviderSupport.EstimateBitmapBytes(decodedBitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Texture"] = texture,
                ["MipChain"] = mipChain,
                ["MipLevel"] = requestedMip,
                ["DecodeWarning"] = decodeWarning,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            string sourceKind = deferToInteractiveHost
                ? "texture-interactive-host"
                : (decodedBitmap != null ? "texture-cpu" : "texture-metadata");

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: decodedBitmap,
                formatName: texture?.m_TextureFormat.ToString(),
                fromCache: false,
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, estimatedBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texture = decoded.Metadata.TryGetValue("Texture", out var rawTex) ? rawTex as Texture2D : null;
            var mipChain = decoded.Metadata.TryGetValue("MipChain", out var rawChain) && rawChain is IReadOnlyList<TextureMipLevelInfo> chain
                ? chain
                : Array.Empty<TextureMipLevelInfo>();
            int mipLevel = decoded.Metadata.TryGetValue("MipLevel", out var rawMip) && rawMip is int ml ? ml : 0;
            var decodeWarning = decoded.Metadata.TryGetValue("DecodeWarning", out var rawWarn) ? rawWarn as string : null;
            bool deferredToHost = decoded.Metadata.TryGetValue("DeferredToHost", out var rawDeferred) && rawDeferred is true;
            var channelMask = PreviewProviderSupport.ParseChannelMask(context.Request.Options);

            var rawBitmap = decoded.Data as SKBitmap;
            var displayBitmap = PreviewProviderSupport.CreateDisplayBitmap(rawBitmap, channelMask, out bool ownsDisplayBitmap);
            var infoText = BuildInfoText(texture, mipLevel, channelMask, decodeWarning);
            bool isHdr = texture != null && HdrTextureExporter.IsHdrFormat(texture.m_TextureFormat);

            var payload = new TexturePreviewPayload
            {
                Texture = texture,
                Bitmap = displayBitmap,
                OwnsBitmap = ownsDisplayBitmap,
                MipLevel = mipLevel,
                TotalMipLevels = Math.Max(1, mipChain.Count),
                MipChain = mipChain,
                ChannelMask = channelMask,
                InfoText = infoText,
                IsHdr = isHdr
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(decodeWarning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "TEXTURE_DECODE_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: decodeWarning));
            }

            long rawBytes = PreviewProviderSupport.EstimateBitmapBytes(rawBitmap);
            long displayBytes = ownsDisplayBitmap ? PreviewProviderSupport.EstimateBitmapBytes(displayBitmap) : 0L;
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["RawMipBitmap"] = rawBitmap,
                ["DeferredToHost"] = deferredToHost
            };

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Texture,
                data: payload,
                fromCache: decoded.FromCache,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, rawBytes + displayBytes, 0, 0, 0, 0),
                metadata: metadata,
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TexturePreviewPayload
                ?? new TexturePreviewPayload { InfoText = "Texture2D metadata unavailable." };
            var texture = payload.Texture;
            bool deferredToHost = prepared.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var title = PreviewProviderSupport.ResolveDisplayName(context, texture);
            int width = texture?.m_Width ?? payload.Bitmap?.Width ?? 0;
            int height = texture?.m_Height ?? payload.Bitmap?.Height ?? 0;
            string formatLabel = texture != null ? texture.m_TextureFormat.ToString() : "Unknown";

            var badges = new List<string> { "Texture2D", formatLabel };
            if (payload.IsHdr)
            {
                badges.Add("HDR");
            }

            if (payload.TotalMipLevels > 1)
            {
                badges.Add($"{payload.TotalMipLevels} mips");
            }

            var props = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Width"] = width,
                ["Height"] = height,
                ["Format"] = formatLabel,
                ["IsHdr"] = payload.IsHdr,
                ["MipLevel"] = payload.MipLevel,
                ["MipCount"] = payload.TotalMipLevels,
                ["MipChain"] = payload.MipChain,
                ["ChannelMask"] = payload.ChannelMask,
                ["InfoText"] = payload.InfoText,
                ["HasBitmap"] = payload.Bitmap != null,
                ["DeferredToHost"] = deferredToHost,
                ["RawMipBitmap"] = prepared.Metadata.TryGetValue("RawMipBitmap", out var rawBmp) ? rawBmp : null
            };

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = width > 0 && height > 0 ? $"{width}x{height} • {formatLabel}" : formatLabel,
                MetadataSummary = payload.InfoText,
                TextContent = deferredToHost ? null : (payload.Bitmap == null ? payload.InfoText : null),
                FromCache = prepared.FromCache,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = props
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

            var payload = presentation.Payload as TexturePreviewPayload;
            var rawBitmap = presentation.Properties.TryGetValue("RawMipBitmap", out var rawObj) && rawObj is SKBitmap src
                ? src
                : payload?.Bitmap;

            return new ActiveTextureState(
                texture: payload?.Texture,
                mipChain: payload?.MipChain ?? Array.Empty<TextureMipLevelInfo>(),
                rawMipBitmap: rawBitmap,
                ownsRawMipBitmap: false,
                mipLevel: payload?.MipLevel ?? 0,
                channelMask: payload?.ChannelMask ?? PreviewChannelMask.All,
                estimatedBitmapBytes: presentation.EstimatedMemory.UnmanagedBitmapBytes,
                surfaceHost: surfaceHost);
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
            if (activeHandle is not ActiveTextureState state)
            {
                return false;
            }

            bool isMipUpdate = string.Equals(update.Kind, PreviewInteractiveUpdate.MipLevel, StringComparison.OrdinalIgnoreCase);
            bool isChannelUpdate = string.Equals(update.Kind, PreviewInteractiveUpdate.ChannelMask, StringComparison.OrdinalIgnoreCase);
            if (!isMipUpdate && !isChannelUpdate)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int targetMip = state.ActiveMipLevel;
            var targetMask = state.ChannelMask;
            SKBitmap? nextRaw = null;

            if (isMipUpdate)
            {
                if (!PreviewProviderSupport.TryReadIntParameter(update.Parameters, out var requestedMip, "MipLevel", "MipIndex", "Level"))
                {
                    return false;
                }

                if (state.MipChain.Count > 0)
                {
                    targetMip = Math.Clamp(requestedMip, 0, state.MipChain.Count - 1);
                }
                else
                {
                    targetMip = Math.Max(0, requestedMip);
                }

                if (state.Texture != null)
                {
                    nextRaw = MediaPreviewCoordinator.DecodeTextureMipForPreview(state.Texture, targetMip, flip: true);
                }
            }

            if (isChannelUpdate)
            {
                targetMask = PreviewProviderSupport.ParseChannelMask(update.Parameters, targetMask);
            }

            SKBitmap? maskedBitmap;
            bool ownsMasked;
            long rawBytes;
            if (nextRaw != null)
            {
                rawBytes = PreviewProviderSupport.EstimateBitmapBytes(nextRaw);
                maskedBitmap = PreviewProviderSupport.CreateDisplayBitmap(nextRaw, targetMask, out ownsMasked);
            }
            else
            {
                maskedBitmap = state.CreateMaskedFromCurrentRaw(targetMask, out rawBytes);
                ownsMasked = true;
            }

            var infoText = BuildInfoText(state.Texture, targetMip, targetMask, warning: null);
            var payload = new TexturePreviewPayload
            {
                Texture = state.Texture,
                Bitmap = maskedBitmap,
                OwnsBitmap = ownsMasked,
                MipLevel = targetMip,
                TotalMipLevels = Math.Max(1, state.MipChain.Count),
                MipChain = state.MipChain,
                ChannelMask = targetMask,
                InfoText = infoText,
                IsHdr = state.Texture != null && HdrTextureExporter.IsHdrFormat(state.Texture.m_TextureFormat)
            };

            long bitmapBytes = rawBytes + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(maskedBitmap) : 0L);

            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context, state.Texture),
                Subtitle = state.Texture != null
                    ? $"{state.Texture.m_Width}x{state.Texture.m_Height} • {state.Texture.m_TextureFormat}"
                    : "Texture2D",
                MetadataSummary = infoText,
                EstimatedMemory = new PreviewMemorySnapshot(0, bitmapBytes, 0, 0, 0, 0),
                Payload = payload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["MipLevel"] = targetMip,
                    ["MipCount"] = payload.TotalMipLevels,
                    ["ChannelMask"] = targetMask,
                    ["InfoText"] = infoText,
                    ["HasBitmap"] = maskedBitmap != null
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                nextRaw?.Dispose();
                return false;
            }

            state.UpdateState(targetMip, targetMask, nextRaw, bitmapBytes);
            bool presented = await state.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(state.CaptureMemorySnapshot());
            }

            return presented;
        }

        private static string BuildInfoText(Texture2D? texture, int mipLevel, PreviewChannelMask channelMask, string? warning)
        {
            var sb = new StringBuilder();
            if (texture != null)
            {
                sb.Append(MediaPreviewCoordinator.BuildTextureMipPreviewInfo(texture, mipLevel));
            }
            else
            {
                sb.Append("Texture2D");
            }

            sb.Append("\nChannels: ");
            sb.Append(MediaPreviewCoordinator.FormatActiveChannels(PreviewProviderSupport.ToChannelFlags(channelMask)));
            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.Append("\nNote: ");
                sb.Append(warning);
            }

            return sb.ToString();
        }
    }

    public sealed class Texture2DArrayPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.texture2darray";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.Texture2DArray };

        private sealed class ActiveTextureArrayState : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private SKBitmap? _rawSliceBitmap;
            private bool _ownsRawSliceBitmap;
            private int _activeSlice;
            private PreviewChannelMask _channelMask;
            private long _estimatedBytes;
            private int _disposed;

            public ActiveTextureArrayState(
                Texture2DArrayConverter? converter,
                SKBitmap? rawSliceBitmap,
                bool ownsRawSliceBitmap,
                int activeSlice,
                PreviewChannelMask channelMask,
                long estimatedBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                Converter = converter;
                _rawSliceBitmap = rawSliceBitmap;
                _ownsRawSliceBitmap = ownsRawSliceBitmap;
                _activeSlice = activeSlice;
                _channelMask = channelMask;
                _estimatedBytes = estimatedBytes;
                _surfaceHost = surfaceHost;
            }

            public Texture2DArrayConverter? Converter { get; }
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Texture;

            public int ActiveSlice
            {
                get { lock (_lock) { return _activeSlice; } }
            }

            public PreviewChannelMask ChannelMask
            {
                get { lock (_lock) { return _channelMask; } }
            }

            public SKBitmap? CreateMaskedFromCurrentRaw(PreviewChannelMask mask, out long rawBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _rawSliceBitmap == null)
                    {
                        rawBytes = 0L;
                        return null;
                    }

                    rawBytes = PreviewProviderSupport.EstimateBitmapBytes(_rawSliceBitmap);
                    return PreviewProviderSupport.ApplyChannelMaskClone(_rawSliceBitmap, mask);
                }
            }

            public void UpdateState(int slice, PreviewChannelMask mask, SKBitmap? nextRaw, long bytes)
            {
                SKBitmap? previous = null;
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        nextRaw?.Dispose();
                        return;
                    }

                    _activeSlice = slice;
                    _channelMask = mask;
                    _estimatedBytes = Math.Max(0L, bytes);
                    if (nextRaw != null && !ReferenceEquals(_rawSliceBitmap, nextRaw))
                    {
                        if (_ownsRawSliceBitmap)
                        {
                            previous = _rawSliceBitmap;
                        }

                        _rawSliceBitmap = nextRaw;
                        _ownsRawSliceBitmap = true;
                    }
                }

                previous?.Dispose();
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, _estimatedBytes, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                SKBitmap? raw = null;
                lock (_lock)
                {
                    if (_ownsRawSliceBitmap)
                    {
                        raw = _rawSliceBitmap;
                    }

                    _rawSliceBitmap = null;
                    _ownsRawSliceBitmap = false;
                    _estimatedBytes = 0;
                }

                raw?.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Texture2DArray Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Texture,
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

            if (context.EffectiveClassId != ClassIDType.Texture2DArray && context.AssetObject is not Texture2DArray)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Texture2DArray.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched Texture2DArray asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texArray = context.Request.AssetObject as Texture2DArray ?? context.CapabilityContext.AssetObject as Texture2DArray;
            if (texArray == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new List<string>();
            if (!string.IsNullOrWhiteSpace(texArray.assetsFile?.fileName))
            {
                pinned.Add(texArray.assetsFile.fileName);
            }

            if (!string.IsNullOrWhiteSpace(texArray.m_StreamData?.path))
            {
                pinned.Add(texArray.m_StreamData.path);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { texArray },
                pinnedSourceFiles: pinned));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texArray = context.Request.AssetObject as Texture2DArray ?? context.CapabilityContext.AssetObject as Texture2DArray;
            Texture2DArrayConverter? converter = texArray != null ? new Texture2DArrayConverter(texArray) : null;

            int sliceCount = converter?.SliceCount ?? 0;
            int sliceIndex = 0;
            if (PreviewProviderSupport.TryReadIntParameter(context.Request.Options, out var requestedSlice, "SliceIndex", "ArraySlice", "Slice")
                && sliceCount > 0)
            {
                sliceIndex = Math.Clamp(requestedSlice, 0, sliceCount - 1);
            }

            SKBitmap? sliceBitmap = null;
            string? warning = null;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && converter != null;
            if (converter != null && !deferToInteractiveHost && context.CapabilityContext.RetainTextureData)
            {
                sliceBitmap = MediaPreviewCoordinator.DecodeTextureArraySliceForPreview(converter, sliceIndex);
                if (sliceBitmap == null)
                {
                    warning = MediaPreviewCoordinator.DescribeTextureArrayFailure(converter);
                }
            }

            long estimatedBytes = PreviewProviderSupport.EstimateBitmapBytes(sliceBitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Converter"] = converter,
                ["SliceIndex"] = sliceIndex,
                ["Warning"] = warning,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            string sourceKind = deferToInteractiveHost
                ? "texture-array-interactive-host"
                : (sliceBitmap != null ? "texture-array-cpu" : "texture-array-metadata");

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: sliceBitmap,
                formatName: converter?.Format.ToString(),
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, estimatedBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var converter = decoded.Metadata.TryGetValue("Converter", out var rawConv) ? rawConv as Texture2DArrayConverter : null;
            int sliceIndex = decoded.Metadata.TryGetValue("SliceIndex", out var rawSlice) && rawSlice is int s ? s : 0;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            bool deferredToHost = decoded.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var channelMask = PreviewProviderSupport.ParseChannelMask(context.Request.Options);

            var rawBitmap = decoded.Data as SKBitmap;
            var masked = PreviewProviderSupport.CreateDisplayBitmap(rawBitmap, channelMask, out bool ownsMasked);
            var infoText = BuildInfoText(converter, sliceIndex, channelMask, warning);
            int sliceCount = converter?.SliceCount ?? 0;
            string sliceLabel = $"Slice {sliceIndex + 1} / {Math.Max(1, sliceCount)}";

            var payload = new TextureArrayPreviewPayload
            {
                Converter = converter,
                Bitmap = masked,
                OwnsBitmap = ownsMasked,
                SliceIndex = sliceIndex,
                SliceCount = sliceCount,
                MipCount = converter?.MipCount ?? 0,
                IsCubemap = false,
                ActiveSliceLabel = sliceLabel,
                ChannelMask = channelMask,
                InfoText = infoText
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "TEXTURE_ARRAY_DECODE_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long bytes = PreviewProviderSupport.EstimateBitmapBytes(rawBitmap)
                + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Texture,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RawSliceBitmap"] = rawBitmap,
                    ["DeferredToHost"] = deferredToHost
                },
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TextureArrayPreviewPayload ?? new TextureArrayPreviewPayload();
            var converter = payload.Converter;
            bool deferredToHost = prepared.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var title = PreviewProviderSupport.ResolveDisplayName(
                context,
                context.Request.AssetObject as NamedObject ?? context.CapabilityContext.AssetObject as NamedObject);
            int width = converter?.Width ?? 0;
            int height = converter?.Height ?? 0;
            string formatLabel = converter?.Format.ToString() ?? "Unknown";

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = $"{width}x{height} • {payload.SliceCount} slices • {formatLabel}",
                MetadataSummary = payload.InfoText,
                TextContent = deferredToHost ? null : (payload.Bitmap == null ? payload.InfoText : null),
                SourceKind = prepared.SourceKind,
                Badges = new[] { "Texture2DArray", formatLabel, $"{payload.SliceCount} slices" },
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsTextureArray"] = true,
                    ["IsCubemap"] = false,
                    ["Width"] = width,
                    ["Height"] = height,
                    ["Format"] = formatLabel,
                    ["SliceIndex"] = payload.SliceIndex,
                    ["SliceCount"] = payload.SliceCount,
                    ["MipCount"] = payload.MipCount,
                    ["ActiveSliceLabel"] = payload.ActiveSliceLabel,
                    ["ChannelMask"] = payload.ChannelMask,
                    ["InfoText"] = payload.InfoText,
                    ["HasBitmap"] = payload.Bitmap != null,
                    ["DeferredToHost"] = deferredToHost,
                    ["RawSliceBitmap"] = prepared.Metadata.TryGetValue("RawSliceBitmap", out var rawObj) ? rawObj : null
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
            var payload = presentation.Payload as TextureArrayPreviewPayload;
            var rawBitmap = presentation.Properties.TryGetValue("RawSliceBitmap", out var rawObj) && rawObj is SKBitmap bmp
                ? bmp
                : payload?.Bitmap;

            return new ActiveTextureArrayState(
                converter: payload?.Converter,
                rawSliceBitmap: rawBitmap,
                ownsRawSliceBitmap: false,
                activeSlice: payload?.SliceIndex ?? 0,
                channelMask: payload?.ChannelMask ?? PreviewChannelMask.All,
                estimatedBytes: presentation.EstimatedMemory.UnmanagedBitmapBytes,
                surfaceHost: surfaceHost);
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
            if (activeHandle is not ActiveTextureArrayState state)
            {
                return false;
            }

            bool isSlice = string.Equals(update.Kind, PreviewInteractiveUpdate.ArraySlice, StringComparison.OrdinalIgnoreCase);
            bool isChannel = string.Equals(update.Kind, PreviewInteractiveUpdate.ChannelMask, StringComparison.OrdinalIgnoreCase);
            if (!isSlice && !isChannel)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int targetSlice = state.ActiveSlice;
            var targetMask = state.ChannelMask;
            SKBitmap? nextRaw = null;

            if (isSlice)
            {
                if (!PreviewProviderSupport.TryReadIntParameter(update.Parameters, out var requestedSlice, "SliceIndex", "ArraySlice", "Slice"))
                {
                    return false;
                }

                int maxSlices = state.Converter?.SliceCount ?? 0;
                targetSlice = maxSlices > 0 ? Math.Clamp(requestedSlice, 0, maxSlices - 1) : Math.Max(0, requestedSlice);
                if (state.Converter != null)
                {
                    nextRaw = MediaPreviewCoordinator.DecodeTextureArraySliceForPreview(state.Converter, targetSlice);
                }
            }

            if (isChannel)
            {
                targetMask = PreviewProviderSupport.ParseChannelMask(update.Parameters, targetMask);
            }

            SKBitmap? masked;
            bool ownsMasked;
            long rawBytes;
            if (nextRaw != null)
            {
                rawBytes = PreviewProviderSupport.EstimateBitmapBytes(nextRaw);
                masked = PreviewProviderSupport.CreateDisplayBitmap(nextRaw, targetMask, out ownsMasked);
            }
            else
            {
                masked = state.CreateMaskedFromCurrentRaw(targetMask, out rawBytes);
                ownsMasked = true;
            }

            var infoText = BuildInfoText(state.Converter, targetSlice, targetMask, warning: null);
            int sliceCount = state.Converter?.SliceCount ?? 0;
            var payload = new TextureArrayPreviewPayload
            {
                Converter = state.Converter,
                Bitmap = masked,
                OwnsBitmap = ownsMasked,
                SliceIndex = targetSlice,
                SliceCount = sliceCount,
                MipCount = state.Converter?.MipCount ?? 0,
                IsCubemap = false,
                ActiveSliceLabel = $"Slice {targetSlice + 1} / {Math.Max(1, sliceCount)}",
                ChannelMask = targetMask,
                InfoText = infoText
            };

            long bytes = rawBytes + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context),
                Subtitle = state.Converter != null
                    ? $"{state.Converter.Width}x{state.Converter.Height} • {sliceCount} slices • {state.Converter.Format}"
                    : "Texture2DArray",
                MetadataSummary = infoText,
                EstimatedMemory = new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                Payload = payload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsTextureArray"] = true,
                    ["IsCubemap"] = false,
                    ["SliceIndex"] = targetSlice,
                    ["SliceCount"] = sliceCount,
                    ["ActiveSliceLabel"] = payload.ActiveSliceLabel,
                    ["ChannelMask"] = targetMask,
                    ["InfoText"] = infoText,
                    ["HasBitmap"] = masked != null
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                nextRaw?.Dispose();
                return false;
            }

            state.UpdateState(targetSlice, targetMask, nextRaw, bytes);
            bool presented = await state.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(state.CaptureMemorySnapshot());
            }

            return presented;
        }

        private static string BuildInfoText(
            Texture2DArrayConverter? converter,
            int sliceIndex,
            PreviewChannelMask channelMask,
            string? warning)
        {
            var sb = new StringBuilder();
            if (converter != null)
            {
                sb.Append(MediaPreviewCoordinator.BuildTextureArrayPreviewInfo(converter, sliceIndex));
            }
            else
            {
                sb.Append("Texture2DArray");
            }

            sb.Append("\nChannels: ");
            sb.Append(MediaPreviewCoordinator.FormatActiveChannels(PreviewProviderSupport.ToChannelFlags(channelMask)));
            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.Append("\nNote: ");
                sb.Append(warning);
            }

            return sb.ToString();
        }
    }

    public sealed class CubemapPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.cubemap";

        public static readonly IReadOnlyList<string> FaceLabels = ["+X", "-X", "+Y", "-Y", "+Z", "-Z"];

        public static readonly IReadOnlyList<string> FaceDisplayNames =
        [
            "+X (PositiveX / Right)",
            "-X (NegativeX / Left)",
            "+Y (PositiveY / Top)",
            "-Y (NegativeY / Bottom)",
            "+Z (PositiveZ / Front)",
            "-Z (NegativeZ / Back)"
        ];

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.Cubemap };

        private sealed class ActiveCubemapState : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private SKBitmap? _rawFaceBitmap;
            private bool _ownsRawFaceBitmap;
            private int _activeFace;
            private PreviewChannelMask _channelMask;
            private long _estimatedBytes;
            private int _disposed;

            public ActiveCubemapState(
                Texture2DArrayConverter? converter,
                SKBitmap? rawFaceBitmap,
                bool ownsRawFaceBitmap,
                int activeFace,
                PreviewChannelMask channelMask,
                long estimatedBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                Converter = converter;
                _rawFaceBitmap = rawFaceBitmap;
                _ownsRawFaceBitmap = ownsRawFaceBitmap;
                _activeFace = activeFace;
                _channelMask = channelMask;
                _estimatedBytes = estimatedBytes;
                _surfaceHost = surfaceHost;
            }

            public Texture2DArrayConverter? Converter { get; }
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Texture;

            public int ActiveFace
            {
                get { lock (_lock) { return _activeFace; } }
            }

            public PreviewChannelMask ChannelMask
            {
                get { lock (_lock) { return _channelMask; } }
            }

            public SKBitmap? CreateMaskedFromCurrentRaw(PreviewChannelMask mask, out long rawBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _rawFaceBitmap == null)
                    {
                        rawBytes = 0L;
                        return null;
                    }

                    rawBytes = PreviewProviderSupport.EstimateBitmapBytes(_rawFaceBitmap);
                    return PreviewProviderSupport.ApplyChannelMaskClone(_rawFaceBitmap, mask);
                }
            }

            public void UpdateState(int face, PreviewChannelMask mask, SKBitmap? nextRaw, long bytes)
            {
                SKBitmap? previous = null;
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        nextRaw?.Dispose();
                        return;
                    }

                    _activeFace = face;
                    _channelMask = mask;
                    _estimatedBytes = Math.Max(0L, bytes);
                    if (nextRaw != null && !ReferenceEquals(_rawFaceBitmap, nextRaw))
                    {
                        if (_ownsRawFaceBitmap)
                        {
                            previous = _rawFaceBitmap;
                        }

                        _rawFaceBitmap = nextRaw;
                        _ownsRawFaceBitmap = true;
                    }
                }

                previous?.Dispose();
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, _estimatedBytes, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                SKBitmap? raw = null;
                lock (_lock)
                {
                    if (_ownsRawFaceBitmap)
                    {
                        raw = _rawFaceBitmap;
                    }

                    _rawFaceBitmap = null;
                    _ownsRawFaceBitmap = false;
                    _estimatedBytes = 0;
                }

                raw?.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Cubemap Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Texture,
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

            if (context.EffectiveClassId != ClassIDType.Cubemap && context.AssetObject is not Cubemap)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Cubemap.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched Cubemap asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cubemap = context.Request.AssetObject as Cubemap ?? context.CapabilityContext.AssetObject as Cubemap;
            if (cubemap == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var pinned = new List<string>();
            if (!string.IsNullOrWhiteSpace(cubemap.assetsFile?.fileName))
            {
                pinned.Add(cubemap.assetsFile.fileName);
            }

            if (!string.IsNullOrWhiteSpace(cubemap.Image?.m_StreamData?.path))
            {
                pinned.Add(cubemap.Image.m_StreamData.path);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: new AssetStudio.Object[] { cubemap },
                pinnedSourceFiles: pinned));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cubemap = context.Request.AssetObject as Cubemap ?? context.CapabilityContext.AssetObject as Cubemap;
            Texture2DArrayConverter? converter = cubemap != null ? Texture2DArrayConverter.FromCubemap(cubemap) : null;
            int faceIndex = ParseFaceIndex(context.Request.Options, fallback: 0);

            SKBitmap? faceBitmap = null;
            string? warning = null;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && converter != null;
            if (converter != null && !deferToInteractiveHost && context.CapabilityContext.RetainTextureData)
            {
                faceBitmap = MediaPreviewCoordinator.DecodeTextureArraySliceForPreview(converter, faceIndex);
                if (faceBitmap == null)
                {
                    warning = cubemap?.IsTruncated == true
                        ? "Cubemap payload is truncated."
                        : MediaPreviewCoordinator.DescribeTextureArrayFailure(converter);
                }
            }

            long bytes = PreviewProviderSupport.EstimateBitmapBytes(faceBitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Converter"] = converter,
                ["FaceIndex"] = faceIndex,
                ["Warning"] = warning,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            string sourceKind = deferToInteractiveHost
                ? "cubemap-interactive-host"
                : (faceBitmap != null ? "cubemap-cpu" : "cubemap-metadata");

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: faceBitmap,
                formatName: converter?.Format.ToString(),
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var converter = decoded.Metadata.TryGetValue("Converter", out var rawConv) ? rawConv as Texture2DArrayConverter : null;
            int faceIndex = decoded.Metadata.TryGetValue("FaceIndex", out var rawFace) && rawFace is int fi ? Math.Clamp(fi, 0, 5) : 0;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            bool deferredToHost = decoded.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var channelMask = PreviewProviderSupport.ParseChannelMask(context.Request.Options);

            var rawBitmap = decoded.Data as SKBitmap;
            var masked = PreviewProviderSupport.CreateDisplayBitmap(rawBitmap, channelMask, out bool ownsMasked);
            var infoText = BuildCubemapInfoText(converter, faceIndex, channelMask, warning);

            var payload = new TextureArrayPreviewPayload
            {
                Converter = converter,
                Bitmap = masked,
                OwnsBitmap = ownsMasked,
                SliceIndex = faceIndex,
                SliceCount = FaceLabels.Count,
                MipCount = converter?.MipCount ?? 0,
                IsCubemap = true,
                FaceLabels = FaceLabels,
                ActiveSliceLabel = FaceLabels[faceIndex],
                ChannelMask = channelMask,
                InfoText = infoText
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "CUBEMAP_DECODE_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long bytes = PreviewProviderSupport.EstimateBitmapBytes(rawBitmap)
                + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Texture,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RawFaceBitmap"] = rawBitmap,
                    ["DeferredToHost"] = deferredToHost
                },
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TextureArrayPreviewPayload ?? new TextureArrayPreviewPayload
            {
                IsCubemap = true,
                SliceCount = FaceLabels.Count,
                FaceLabels = FaceLabels,
                ActiveSliceLabel = FaceLabels[0]
            };

            var converter = payload.Converter;
            bool deferredToHost = prepared.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            int width = converter?.Width ?? 0;
            int height = converter?.Height ?? 0;
            string formatLabel = converter?.Format.ToString() ?? "Unknown";
            var title = PreviewProviderSupport.ResolveDisplayName(
                context,
                context.Request.AssetObject as NamedObject ?? context.CapabilityContext.AssetObject as NamedObject);

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = $"{width}x{height} • Face {payload.ActiveSliceLabel} • {formatLabel}",
                MetadataSummary = payload.InfoText,
                TextContent = deferredToHost ? null : (payload.Bitmap == null ? payload.InfoText : null),
                SourceKind = prepared.SourceKind,
                Badges = new[] { "Cubemap", payload.ActiveSliceLabel, formatLabel },
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsTextureArray"] = true,
                    ["IsCubemap"] = true,
                    ["Width"] = width,
                    ["Height"] = height,
                    ["Format"] = formatLabel,
                    ["SliceIndex"] = payload.SliceIndex,
                    ["SliceCount"] = FaceLabels.Count,
                    ["FaceLabels"] = FaceLabels,
                    ["FaceDisplayNames"] = FaceDisplayNames,
                    ["ActiveFaceLabel"] = payload.ActiveSliceLabel,
                    ["ChannelMask"] = payload.ChannelMask,
                    ["InfoText"] = payload.InfoText,
                    ["HasBitmap"] = payload.Bitmap != null,
                    ["DeferredToHost"] = deferredToHost,
                    ["RawFaceBitmap"] = prepared.Metadata.TryGetValue("RawFaceBitmap", out var rawObj) ? rawObj : null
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
            var payload = presentation.Payload as TextureArrayPreviewPayload;
            var rawBitmap = presentation.Properties.TryGetValue("RawFaceBitmap", out var rawObj) && rawObj is SKBitmap bmp
                ? bmp
                : payload?.Bitmap;

            return new ActiveCubemapState(
                converter: payload?.Converter,
                rawFaceBitmap: rawBitmap,
                ownsRawFaceBitmap: false,
                activeFace: payload?.SliceIndex ?? 0,
                channelMask: payload?.ChannelMask ?? PreviewChannelMask.All,
                estimatedBytes: presentation.EstimatedMemory.UnmanagedBitmapBytes,
                surfaceHost: surfaceHost);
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
            if (activeHandle is not ActiveCubemapState state)
            {
                return false;
            }

            bool isFace = string.Equals(update.Kind, PreviewInteractiveUpdate.ArraySlice, StringComparison.OrdinalIgnoreCase);
            bool isChannel = string.Equals(update.Kind, PreviewInteractiveUpdate.ChannelMask, StringComparison.OrdinalIgnoreCase);
            if (!isFace && !isChannel)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            int targetFace = state.ActiveFace;
            var targetMask = state.ChannelMask;
            SKBitmap? nextRaw = null;

            if (isFace)
            {
                targetFace = ParseFaceIndex(update.Parameters, targetFace);
                if (state.Converter != null)
                {
                    nextRaw = MediaPreviewCoordinator.DecodeTextureArraySliceForPreview(state.Converter, targetFace);
                }
            }

            if (isChannel)
            {
                targetMask = PreviewProviderSupport.ParseChannelMask(update.Parameters, targetMask);
            }

            SKBitmap? masked;
            bool ownsMasked;
            long rawBytes;
            if (nextRaw != null)
            {
                rawBytes = PreviewProviderSupport.EstimateBitmapBytes(nextRaw);
                masked = PreviewProviderSupport.CreateDisplayBitmap(nextRaw, targetMask, out ownsMasked);
            }
            else
            {
                masked = state.CreateMaskedFromCurrentRaw(targetMask, out rawBytes);
                ownsMasked = true;
            }

            var infoText = BuildCubemapInfoText(state.Converter, targetFace, targetMask, warning: null);
            var payload = new TextureArrayPreviewPayload
            {
                Converter = state.Converter,
                Bitmap = masked,
                OwnsBitmap = ownsMasked,
                SliceIndex = targetFace,
                SliceCount = FaceLabels.Count,
                MipCount = state.Converter?.MipCount ?? 0,
                IsCubemap = true,
                FaceLabels = FaceLabels,
                ActiveSliceLabel = FaceLabels[targetFace],
                ChannelMask = targetMask,
                InfoText = infoText
            };

            long bytes = rawBytes + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Texture,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context),
                Subtitle = state.Converter != null
                    ? $"{state.Converter.Width}x{state.Converter.Height} • Face {FaceLabels[targetFace]} • {state.Converter.Format}"
                    : $"Cubemap • Face {FaceLabels[targetFace]}",
                MetadataSummary = infoText,
                EstimatedMemory = new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                Payload = payload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IsTextureArray"] = true,
                    ["IsCubemap"] = true,
                    ["SliceIndex"] = targetFace,
                    ["SliceCount"] = FaceLabels.Count,
                    ["FaceLabels"] = FaceLabels,
                    ["FaceDisplayNames"] = FaceDisplayNames,
                    ["ActiveFaceLabel"] = FaceLabels[targetFace],
                    ["ChannelMask"] = targetMask,
                    ["InfoText"] = infoText,
                    ["HasBitmap"] = masked != null
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                nextRaw?.Dispose();
                return false;
            }

            state.UpdateState(targetFace, targetMask, nextRaw, bytes);
            bool presented = await state.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(state.CaptureMemorySnapshot());
            }

            return presented;
        }

        private static int ParseFaceIndex(IReadOnlyDictionary<string, object?>? parameters, int fallback)
        {
            if (parameters == null || parameters.Count == 0)
            {
                return Math.Clamp(fallback, 0, 5);
            }

            if (PreviewProviderSupport.TryReadIntParameter(parameters, out var numeric, "FaceIndex", "SliceIndex", "ArraySlice", "Slice"))
            {
                return Math.Clamp(numeric, 0, 5);
            }

            if (parameters.TryGetValue("Face", out var rawFace) || parameters.TryGetValue("FaceLabel", out rawFace))
            {
                if (rawFace is string label)
                {
                    var trimmed = label.Trim();
                    for (int i = 0; i < FaceLabels.Count; i++)
                    {
                        if (string.Equals(trimmed, FaceLabels[i], StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }

                    return trimmed.ToLowerInvariant() switch
                    {
                        "positivex" or "right" => 0,
                        "negativex" or "left" => 1,
                        "positivey" or "top" => 2,
                        "negativey" or "bottom" => 3,
                        "positivez" or "front" => 4,
                        "negativez" or "back" => 5,
                        _ => Math.Clamp(fallback, 0, 5)
                    };
                }
            }

            return Math.Clamp(fallback, 0, 5);
        }

        private static string BuildCubemapInfoText(
            Texture2DArrayConverter? converter,
            int faceIndex,
            PreviewChannelMask channelMask,
            string? warning)
        {
            var clamped = Math.Clamp(faceIndex, 0, FaceLabels.Count - 1);
            var sb = new StringBuilder();
            if (converter != null)
            {
                sb.Append($"Width: {converter.Width}\nHeight: {converter.Height}\nFormat: {converter.Format}");
                sb.Append($"\nFace: {FaceDisplayNames[clamped]} ({clamped + 1} of 6)");
                sb.Append($"\nMip count: {converter.MipCount}");
            }
            else
            {
                sb.Append($"Cubemap Face: {FaceDisplayNames[clamped]}");
            }

            sb.Append("\nFaces: +X, -X, +Y, -Y, +Z, -Z");
            sb.Append("\nChannels: ");
            sb.Append(MediaPreviewCoordinator.FormatActiveChannels(PreviewProviderSupport.ToChannelFlags(channelMask)));
            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.Append("\nNote: ");
                sb.Append(warning);
            }

            return sb.ToString();
        }
    }

    public sealed class SpritePreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.sprite";
        public const string SpriteDependencyLoaderServiceKey = "SpriteDependencyLoader";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.Sprite };

        private sealed class ActiveSpriteState : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private SKBitmap? _rawBitmap;
            private bool _ownsRawBitmap;
            private PreviewChannelMask _channelMask;
            private long _estimatedBytes;
            private int _disposed;

            public ActiveSpriteState(
                Sprite? sprite,
                Texture2D? atlasTexture,
                SpriteAtlas? spriteAtlas,
                SKBitmap? rawBitmap,
                bool ownsRawBitmap,
                PreviewChannelMask channelMask,
                long estimatedBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                Sprite = sprite;
                AtlasTexture = atlasTexture;
                SpriteAtlas = spriteAtlas;
                _rawBitmap = rawBitmap;
                _ownsRawBitmap = ownsRawBitmap;
                _channelMask = channelMask;
                _estimatedBytes = estimatedBytes;
                _surfaceHost = surfaceHost;
            }

            public Sprite? Sprite { get; }
            public Texture2D? AtlasTexture { get; }
            public SpriteAtlas? SpriteAtlas { get; }
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Sprite;

            public PreviewChannelMask ChannelMask
            {
                get { lock (_lock) { return _channelMask; } }
            }

            public SKBitmap? CreateMaskedFromCurrentRaw(PreviewChannelMask mask, out long rawBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _rawBitmap == null)
                    {
                        rawBytes = 0L;
                        return null;
                    }

                    rawBytes = PreviewProviderSupport.EstimateBitmapBytes(_rawBitmap);
                    return PreviewProviderSupport.ApplyChannelMaskClone(_rawBitmap, mask);
                }
            }

            public void UpdateMask(PreviewChannelMask mask, long estimatedBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        return;
                    }

                    _channelMask = mask;
                    _estimatedBytes = Math.Max(0L, estimatedBytes);
                }
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, _estimatedBytes, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                SKBitmap? raw = null;
                lock (_lock)
                {
                    if (_ownsRawBitmap)
                    {
                        raw = _rawBitmap;
                    }

                    _rawBitmap = null;
                    _ownsRawBitmap = false;
                    _estimatedBytes = 0;
                }

                raw?.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Sprite Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Sprite,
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

            if (context.EffectiveClassId != ClassIDType.Sprite && context.AssetObject is not Sprite)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Sprite.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched Sprite asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sprite = context.Request.AssetObject as Sprite ?? context.CapabilityContext.AssetObject as Sprite;
            if (sprite == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            if (context.TryGetService<Action<Sprite, CancellationToken>>(SpriteDependencyLoaderServiceKey, out var loader) && loader != null)
            {
                loader(sprite, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var deps = new List<AssetStudio.Object> { sprite };
            var pinnedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, sprite);

            SpriteAtlas? resolvedAtlas = null;
            Texture2D? resolvedTexture = null;
            Texture2D? resolvedAlpha = null;

            if (sprite.m_SpriteAtlas != null && !sprite.m_SpriteAtlas.IsNull && sprite.m_SpriteAtlas.TryGet(out resolvedAtlas) && resolvedAtlas != null)
            {
                deps.Add(resolvedAtlas);
                PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, resolvedAtlas);
                if (resolvedAtlas.m_RenderDataMap != null
                    && resolvedAtlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out var atlasData)
                    && atlasData != null)
                {
                    if (atlasData.texture != null && atlasData.texture.TryGet(out var atlasTex) && atlasTex != null)
                    {
                        resolvedTexture = atlasTex;
                    }

                    if (atlasData.alphaTexture != null && atlasData.alphaTexture.TryGet(out var atlasAlpha) && atlasAlpha != null)
                    {
                        resolvedAlpha = atlasAlpha;
                    }
                }
            }

            if (resolvedTexture == null && sprite.m_RD?.texture != null && sprite.m_RD.texture.TryGet(out var directTex) && directTex != null)
            {
                resolvedTexture = directTex;
            }

            if (resolvedAlpha == null && sprite.m_RD?.alphaTexture != null && sprite.m_RD.alphaTexture.TryGet(out var directAlpha) && directAlpha != null)
            {
                resolvedAlpha = directAlpha;
            }

            if (resolvedTexture != null)
            {
                deps.Add(resolvedTexture);
                PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, resolvedTexture);
                if (!string.IsNullOrWhiteSpace(resolvedTexture.m_StreamData?.path))
                {
                    pinnedFiles.Add(resolvedTexture.m_StreamData.path);
                }
            }

            if (resolvedAlpha != null)
            {
                deps.Add(resolvedAlpha);
                PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, resolvedAlpha);
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["SpriteAtlas"] = resolvedAtlas,
                ["AtlasTexture"] = resolvedTexture,
                ["AlphaTexture"] = resolvedAlpha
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
            var sprite = context.Request.AssetObject as Sprite ?? context.CapabilityContext.AssetObject as Sprite;
            var atlas = dependencies.Metadata.TryGetValue("SpriteAtlas", out var rawAtlas) ? rawAtlas as SpriteAtlas : null;
            var atlasTexture = dependencies.Metadata.TryGetValue("AtlasTexture", out var rawTex) ? rawTex as Texture2D : null;

            SKBitmap? bitmap = null;
            string? warning = null;
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && sprite != null;
            if (sprite != null && !deferToInteractiveHost && context.CapabilityContext.RetainTextureData)
            {
                bitmap = sprite.GetImage();
                if (bitmap == null)
                {
                    warning = atlasTexture != null
                        ? $"Could not decode Sprite texture '{atlasTexture.m_Name}' ({atlasTexture.m_TextureFormat})."
                        : "Sprite backing texture could not be resolved; showing sprite metadata.";
                }
            }

            long estimatedBytes = PreviewProviderSupport.EstimateBitmapBytes(bitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Sprite"] = sprite,
                ["SpriteAtlas"] = atlas,
                ["AtlasTexture"] = atlasTexture,
                ["Warning"] = warning,
                ["DeferredToHost"] = deferToInteractiveHost
            };

            string sourceKind = deferToInteractiveHost
                ? "sprite-interactive-host"
                : (bitmap != null ? "sprite" : "sprite-metadata");

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: bitmap,
                formatName: atlasTexture?.m_TextureFormat.ToString(),
                sourceKind: sourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, estimatedBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sprite = decoded.Metadata.TryGetValue("Sprite", out var rawSprite) ? rawSprite as Sprite : null;
            var atlas = decoded.Metadata.TryGetValue("SpriteAtlas", out var rawAtlas) ? rawAtlas as SpriteAtlas : null;
            var atlasTexture = decoded.Metadata.TryGetValue("AtlasTexture", out var rawTex) ? rawTex as Texture2D : null;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            bool deferredToHost = decoded.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var channelMask = PreviewProviderSupport.ParseChannelMask(context.Request.Options);

            var rawBitmap = decoded.Data as SKBitmap;
            var masked = PreviewProviderSupport.CreateDisplayBitmap(rawBitmap, channelMask, out bool ownsMasked);
            var infoText = BuildSpriteInfoText(sprite, atlas, atlasTexture, masked, channelMask, warning);

            var payload = new SpritePreviewPayload
            {
                Sprite = sprite,
                AtlasTexture = atlasTexture,
                SpriteAtlas = atlas,
                Bitmap = masked,
                OwnsBitmap = ownsMasked,
                ChannelMask = channelMask,
                InfoText = infoText
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "SPRITE_DECODE_DEGRADED",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long bytes = PreviewProviderSupport.EstimateBitmapBytes(rawBitmap)
                + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Sprite,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RawSpriteBitmap"] = rawBitmap,
                    ["DeferredToHost"] = deferredToHost
                },
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as SpritePreviewPayload ?? new SpritePreviewPayload();
            var sprite = payload.Sprite;
            bool deferredToHost = prepared.Metadata.TryGetValue("DeferredToHost", out var rawDef) && rawDef is true;
            var title = PreviewProviderSupport.ResolveDisplayName(context, sprite);
            int width = payload.Bitmap?.Width ?? (int)MathF.Round(sprite?.m_Rect?.width ?? 0f);
            int height = payload.Bitmap?.Height ?? (int)MathF.Round(sprite?.m_Rect?.height ?? 0f);

            var badges = new List<string> { "Sprite" };
            if (payload.SpriteAtlas != null)
            {
                badges.Add("Atlas-Backed");
            }

            if (payload.AtlasTexture != null)
            {
                badges.Add(payload.AtlasTexture.m_TextureFormat.ToString());
            }

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Sprite,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = width > 0 && height > 0 ? $"{width}x{height} px" : "Sprite",
                MetadataSummary = payload.InfoText,
                TextContent = deferredToHost ? null : (payload.Bitmap == null ? payload.InfoText : null),
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Width"] = width,
                    ["Height"] = height,
                    ["HasSpriteAtlas"] = payload.SpriteAtlas != null,
                    ["AtlasTextureName"] = payload.AtlasTexture?.m_Name,
                    ["ChannelMask"] = payload.ChannelMask,
                    ["InfoText"] = payload.InfoText,
                    ["HasBitmap"] = payload.Bitmap != null,
                    ["DeferredToHost"] = deferredToHost,
                    ["RawSpriteBitmap"] = prepared.Metadata.TryGetValue("RawSpriteBitmap", out var rawObj) ? rawObj : null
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
            var payload = presentation.Payload as SpritePreviewPayload;
            var rawBitmap = presentation.Properties.TryGetValue("RawSpriteBitmap", out var rawObj) && rawObj is SKBitmap bmp
                ? bmp
                : payload?.Bitmap;

            return new ActiveSpriteState(
                sprite: payload?.Sprite,
                atlasTexture: payload?.AtlasTexture,
                spriteAtlas: payload?.SpriteAtlas,
                rawBitmap: rawBitmap,
                ownsRawBitmap: false,
                channelMask: payload?.ChannelMask ?? PreviewChannelMask.All,
                estimatedBytes: presentation.EstimatedMemory.UnmanagedBitmapBytes,
                surfaceHost: surfaceHost);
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
            if (activeHandle is not ActiveSpriteState state
                || !string.Equals(update.Kind, PreviewInteractiveUpdate.ChannelMask, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var targetMask = PreviewProviderSupport.ParseChannelMask(update.Parameters, state.ChannelMask);
            var masked = state.CreateMaskedFromCurrentRaw(targetMask, out long rawBytes);
            var infoText = BuildSpriteInfoText(state.Sprite, state.SpriteAtlas, state.AtlasTexture, masked, targetMask, warning: null);
            var payload = new SpritePreviewPayload
            {
                Sprite = state.Sprite,
                AtlasTexture = state.AtlasTexture,
                SpriteAtlas = state.SpriteAtlas,
                Bitmap = masked,
                OwnsBitmap = true,
                ChannelMask = targetMask,
                InfoText = infoText
            };

            long bytes = PreviewProviderSupport.EstimateBitmapBytes(masked) + rawBytes;
            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Sprite,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context, state.Sprite),
                Subtitle = masked != null ? $"{masked.Width}x{masked.Height} px" : "Sprite",
                MetadataSummary = infoText,
                EstimatedMemory = new PreviewMemorySnapshot(0, bytes, 0, 0, 0, 0),
                Payload = payload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["ChannelMask"] = targetMask,
                    ["InfoText"] = infoText,
                    ["HasBitmap"] = masked != null
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                return false;
            }

            state.UpdateMask(targetMask, bytes);
            bool presented = await state.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(state.CaptureMemorySnapshot());
            }

            return presented;
        }

        private static string BuildSpriteInfoText(
            Sprite? sprite,
            SpriteAtlas? atlas,
            Texture2D? atlasTexture,
            SKBitmap? bitmap,
            PreviewChannelMask channelMask,
            string? warning)
        {
            var sb = new StringBuilder();
            if (bitmap != null)
            {
                sb.AppendLine($"Width: {bitmap.Width}");
                sb.AppendLine($"Height: {bitmap.Height}");
            }
            else if (sprite?.m_Rect != null)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Rect: {sprite.m_Rect.x:0.##}, {sprite.m_Rect.y:0.##}, {sprite.m_Rect.width:0.##}x{sprite.m_Rect.height:0.##}"));
            }

            if (sprite != null)
            {
                if (sprite.m_PixelsToUnits > 0f)
                {
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Pixels Per Unit: {sprite.m_PixelsToUnits:0.##}"));
                }

                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Pivot: ({sprite.m_Pivot.X:0.###}, {sprite.m_Pivot.Y:0.###})"));
            }

            if (atlas != null && !string.IsNullOrWhiteSpace(atlas.m_Name))
            {
                sb.AppendLine($"SpriteAtlas: {atlas.m_Name}");
            }

            if (atlasTexture != null)
            {
                sb.AppendLine($"Source Texture: {atlasTexture.m_Name} ({atlasTexture.m_Width}x{atlasTexture.m_Height}, {atlasTexture.m_TextureFormat})");
            }

            sb.Append($"Channels: {MediaPreviewCoordinator.FormatActiveChannels(PreviewProviderSupport.ToChannelFlags(channelMask))}");
            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.AppendLine();
                sb.Append($"Note: {warning}");
            }

            return sb.ToString().TrimEnd();
        }
    }

    public sealed class SpriteAtlasPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.spriteatlas";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.SpriteAtlas };

        private sealed class ActiveSpriteAtlasState : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private readonly SpriteAtlasPageInfo[] _pages;
            private readonly PPtr<Texture2D>?[] _pageTexturePtrs;
            private SKBitmap? _rawPageBitmap;
            private bool _ownsRawPageBitmap;
            private int _activePageIndex;
            private int? _selectedSpriteIndex;
            private PreviewChannelMask _channelMask;
            private long _estimatedBytes;
            private int _disposed;

            public ActiveSpriteAtlasState(
                SpriteAtlas? atlas,
                IReadOnlyList<SpriteAtlasPageInfo> pages,
                IReadOnlyList<PPtr<Texture2D>?> pageTexturePtrs,
                IReadOnlyList<SpriteAtlasPackedSpriteInfo> packedSprites,
                SKBitmap? rawPageBitmap,
                bool ownsRawPageBitmap,
                int activePageIndex,
                int? selectedSpriteIndex,
                PreviewChannelMask channelMask,
                long estimatedBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                Atlas = atlas;
                _pages = pages is SpriteAtlasPageInfo[] arr ? arr : new List<SpriteAtlasPageInfo>(pages).ToArray();
                _pageTexturePtrs = pageTexturePtrs is PPtr<Texture2D>?[] ptrArr ? ptrArr : new List<PPtr<Texture2D>?>(pageTexturePtrs).ToArray();
                PackedSprites = packedSprites;
                _rawPageBitmap = rawPageBitmap;
                _ownsRawPageBitmap = ownsRawPageBitmap;
                _activePageIndex = activePageIndex;
                _selectedSpriteIndex = selectedSpriteIndex;
                _channelMask = channelMask;
                _estimatedBytes = estimatedBytes;
                _surfaceHost = surfaceHost;
            }

            public SpriteAtlas? Atlas { get; }
            public IReadOnlyList<SpriteAtlasPageInfo> Pages => _pages;
            public IReadOnlyList<SpriteAtlasPackedSpriteInfo> PackedSprites { get; }
            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.SpriteAtlas;

            public Texture2D? ResolvePageTexture(int pageIndex)
            {
                if ((uint)pageIndex >= (uint)_pages.Length)
                {
                    return null;
                }

                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        return null;
                    }

                    var existing = _pages[pageIndex].Texture;
                    if (existing != null)
                    {
                        return existing;
                    }
                }

                PPtr<Texture2D>? ptr = (uint)pageIndex < (uint)_pageTexturePtrs.Length
                    ? _pageTexturePtrs[pageIndex]
                    : null;
                if (ptr == null || ptr.IsNull || !ptr.TryGet(out var resolved) || resolved == null)
                {
                    return null;
                }

                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        return null;
                    }

                    var current = _pages[pageIndex];
                    _pages[pageIndex] = current with
                    {
                        TextureName = !string.IsNullOrWhiteSpace(resolved.m_Name)
                            ? resolved.m_Name
                            : current.TextureName,
                        Width = resolved.m_Width,
                        Height = resolved.m_Height,
                        Format = resolved.m_TextureFormat.ToString(),
                        Texture = resolved
                    };
                }

                return resolved;
            }

            public int ActivePageIndex
            {
                get { lock (_lock) { return _activePageIndex; } }
            }

            public int? SelectedSpriteIndex
            {
                get { lock (_lock) { return _selectedSpriteIndex; } }
            }

            public PreviewChannelMask ChannelMask
            {
                get { lock (_lock) { return _channelMask; } }
            }

            public SKBitmap? CreateMaskedFromCurrentRaw(PreviewChannelMask mask, out long rawBytes)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _rawPageBitmap == null)
                    {
                        rawBytes = 0L;
                        return null;
                    }

                    rawBytes = PreviewProviderSupport.EstimateBitmapBytes(_rawPageBitmap);
                    return PreviewProviderSupport.ApplyChannelMaskClone(_rawPageBitmap, mask);
                }
            }

            public void UpdateState(int pageIndex, int? spriteIndex, PreviewChannelMask mask, SKBitmap? nextRaw, long bytes)
            {
                SKBitmap? previous = null;
                lock (_lock)
                {
                    if (_disposed != 0)
                    {
                        nextRaw?.Dispose();
                        return;
                    }

                    _activePageIndex = pageIndex;
                    _selectedSpriteIndex = spriteIndex;
                    _channelMask = mask;
                    _estimatedBytes = Math.Max(0L, bytes);
                    if (nextRaw != null && !ReferenceEquals(_rawPageBitmap, nextRaw))
                    {
                        if (_ownsRawPageBitmap)
                        {
                            previous = _rawPageBitmap;
                        }

                        _rawPageBitmap = nextRaw;
                        _ownsRawPageBitmap = true;
                    }
                }

                previous?.Dispose();
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, _estimatedBytes, 0, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                SKBitmap? raw = null;
                lock (_lock)
                {
                    if (_ownsRawPageBitmap)
                    {
                        raw = _rawPageBitmap;
                    }

                    _rawPageBitmap = null;
                    _ownsRawPageBitmap = false;
                    _estimatedBytes = 0;
                }

                raw?.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "SpriteAtlas Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.SpriteAtlas,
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

            if (context.EffectiveClassId != ClassIDType.SpriteAtlas && context.AssetObject is not SpriteAtlas)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a SpriteAtlas.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 25, reason: "Matched SpriteAtlas asset.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var atlas = context.Request.AssetObject as SpriteAtlas ?? context.CapabilityContext.AssetObject as SpriteAtlas;
            if (atlas == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { atlas };
            var pinnedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, atlas);

            var pagePointers = CollectPageTexturePointers(atlas, out var totalPageCount);
            int requestedPage = 0;
            if (PreviewProviderSupport.TryReadIntParameter(context.Request.Options, out var optPage, "PageIndex", "ArraySlice", "Slice")
                && totalPageCount > 0)
            {
                requestedPage = Math.Clamp(optPage, 0, totalPageCount - 1);
            }

            var resolvedTextures = new Dictionary<(int FileId, long PathId), Texture2D>();
            if (pagePointers.Count > 0)
            {
                var activePtr = pagePointers[requestedPage];
                if (activePtr != null && !activePtr.IsNull)
                {
                    var key = (activePtr.m_FileID, activePtr.m_PathID);
                    if (activePtr.TryGet(out var activeTex) && activeTex != null)
                    {
                        resolvedTextures[key] = activeTex;
                        deps.Add(activeTex);
                        PreviewProviderSupport.AddSourceFileIfPresent(pinnedFiles, activeTex);
                        if (!string.IsNullOrWhiteSpace(activeTex.m_StreamData?.path))
                        {
                            pinnedFiles.Add(activeTex.m_StreamData.path);
                        }
                    }
                }
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["PageTexturePointers"] = pagePointers,
                ["ResolvedTextures"] = resolvedTextures,
                ["ActivePageIndex"] = requestedPage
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
            var atlas = context.Request.AssetObject as SpriteAtlas ?? context.CapabilityContext.AssetObject as SpriteAtlas;
            var pagePointers = dependencies.Metadata.TryGetValue("PageTexturePointers", out var rawPtrs) && rawPtrs is List<PPtr<Texture2D>?> ptrList
                ? ptrList
                : new List<PPtr<Texture2D>?>();
            var resolvedTextures = dependencies.Metadata.TryGetValue("ResolvedTextures", out var rawTextures) && rawTextures is Dictionary<(int FileId, long PathId), Texture2D> texMap
                ? texMap
                : new Dictionary<(int FileId, long PathId), Texture2D>();

            int requestedPage = dependencies.Metadata.TryGetValue("ActivePageIndex", out var rawRequestedPage) && rawRequestedPage is int rp
                ? rp
                : 0;
            if (PreviewProviderSupport.TryReadIntParameter(context.Request.Options, out var optPage, "PageIndex", "ArraySlice", "Slice"))
            {
                requestedPage = Math.Max(0, optPage);
            }

            var pages = new List<SpriteAtlasPageInfo>();
            var packedSprites = new List<SpriteAtlasPackedSpriteInfo>();
            var orderedPagePtrs = new List<PPtr<Texture2D>?>();
            if (atlas != null)
            {
                ExtractPagesAndSprites(atlas, pagePointers, resolvedTextures, requestedPage, pages, orderedPagePtrs, packedSprites, cancellationToken);
            }

            int pageIndex = pages.Count > 0 ? Math.Clamp(requestedPage, 0, pages.Count - 1) : 0;

            int? selectedSpriteIndex = null;
            if (PreviewProviderSupport.TryReadIntParameter(context.Request.Options, out var requestedSprite, "SelectedSpriteIndex", "SpriteIndex")
                && packedSprites.Count > 0)
            {
                selectedSpriteIndex = Math.Clamp(requestedSprite, 0, packedSprites.Count - 1);
            }

            SKBitmap? pageBitmap = null;
            string? warning = null;
            if (pages.Count > 0 && context.CapabilityContext.RetainTextureData)
            {
                var activePage = pages[pageIndex];
                if (activePage.Texture != null)
                {
                    pageBitmap = activePage.Texture.ConvertToImage(flip: true);
                    if (pageBitmap == null)
                    {
                        warning = $"Atlas texture page #{pageIndex} ('{activePage.TextureName}', {activePage.Format}) could not be decoded; displaying packed-sprite summary.";
                    }
                }
                else
                {
                    warning = $"Atlas texture page #{pageIndex} (PathID {activePage.TexturePathId}) is not loaded; displaying packed-sprite summary.";
                }
            }
            else if (pages.Count == 0)
            {
                warning = "SpriteAtlas has no packed texture pages available; displaying packed-sprite summary.";
            }

            long estimatedBytes = PreviewProviderSupport.EstimateBitmapBytes(pageBitmap);
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Atlas"] = atlas,
                ["Pages"] = pages,
                ["PageTexturePointers"] = orderedPagePtrs,
                ["PackedSprites"] = packedSprites,
                ["ActivePageIndex"] = pageIndex,
                ["SelectedSpriteIndex"] = selectedSpriteIndex,
                ["Warning"] = warning
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: pageBitmap,
                formatName: pages.Count > 0 ? pages[pageIndex].Format : "SpriteAtlas",
                sourceKind: pageBitmap != null ? "sprite-atlas-page" : "sprite-atlas-summary",
                estimatedMemory: new PreviewMemorySnapshot(0, estimatedBytes, 0, 0, 0, 0),
                metadata: metadata,
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var atlas = decoded.Metadata.TryGetValue("Atlas", out var rawAtlas) ? rawAtlas as SpriteAtlas : null;
            var pages = decoded.Metadata.TryGetValue("Pages", out var rawPages) && rawPages is IReadOnlyList<SpriteAtlasPageInfo> p
                ? p
                : Array.Empty<SpriteAtlasPageInfo>();
            var packedSprites = decoded.Metadata.TryGetValue("PackedSprites", out var rawSprites) && rawSprites is IReadOnlyList<SpriteAtlasPackedSpriteInfo> s
                ? s
                : Array.Empty<SpriteAtlasPackedSpriteInfo>();
            int activePageIndex = decoded.Metadata.TryGetValue("ActivePageIndex", out var rawIdx) && rawIdx is int idx ? idx : 0;
            int? selectedSpriteIndex = decoded.Metadata.TryGetValue("SelectedSpriteIndex", out var rawSel) && rawSel is int sel ? sel : null;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            var channelMask = PreviewProviderSupport.ParseChannelMask(context.Request.Options);

            var rawBitmap = decoded.Data as SKBitmap;
            var masked = PreviewProviderSupport.CreateDisplayBitmap(rawBitmap, channelMask, out bool ownsMasked);
            var summaryText = BuildAtlasSummaryText(atlas, pages, packedSprites, activePageIndex, selectedSpriteIndex, warning);

            var payload = new SpriteAtlasPreviewPayload
            {
                Atlas = atlas,
                Pages = pages,
                PackedSprites = packedSprites,
                ActivePageIndex = activePageIndex,
                SelectedSpriteIndex = selectedSpriteIndex,
                ActivePageBitmap = masked,
                OwnsBitmap = ownsMasked,
                ChannelMask = channelMask,
                SummaryText = summaryText,
                HasVisualAtlas = masked != null
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "SPRITE_ATLAS_TEXTURES_UNAVAILABLE",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            long bitmapBytes = PreviewProviderSupport.EstimateBitmapBytes(rawBitmap)
                + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            long managedBytes = (long)summaryText.Length * 2L + (long)packedSprites.Count * 128L;

            var pagePtrs = decoded.Metadata.TryGetValue("PageTexturePointers", out var rawPtrs) && rawPtrs is IReadOnlyList<PPtr<Texture2D>?> ptrs
                ? ptrs
                : Array.Empty<PPtr<Texture2D>?>();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.SpriteAtlas,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, bitmapBytes, 0, 0, 0, 0),
                metadata: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RawPageBitmap"] = rawBitmap,
                    ["PageTexturePointers"] = pagePtrs
                },
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as SpriteAtlasPreviewPayload ?? new SpriteAtlasPreviewPayload();
            var title = PreviewProviderSupport.ResolveDisplayName(context, payload.Atlas);
            var badges = new List<string>
            {
                "SpriteAtlas",
                $"{payload.Pages.Count} {(payload.Pages.Count == 1 ? "page" : "pages")}",
                $"{payload.PackedSprites.Count} sprites"
            };
            if (payload.Atlas?.m_IsVariant == true)
            {
                badges.Add("Variant");
            }

            if (!payload.HasVisualAtlas)
            {
                badges.Add("Metadata Summary");
            }

            string subtitle = payload.Pages.Count > 0 && payload.ActivePageIndex < payload.Pages.Count
                ? $"Page {payload.ActivePageIndex + 1}/{payload.Pages.Count} ({payload.Pages[payload.ActivePageIndex].Width}x{payload.Pages[payload.ActivePageIndex].Height}) • {payload.PackedSprites.Count} packed sprites"
                : $"{payload.PackedSprites.Count} packed sprites";

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.SpriteAtlas,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.SummaryText,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasVisualAtlas"] = payload.HasVisualAtlas,
                    ["Pages"] = payload.Pages,
                    ["PageCount"] = payload.Pages.Count,
                    ["ActivePageIndex"] = payload.ActivePageIndex,
                    ["PackedSprites"] = payload.PackedSprites,
                    ["PackedSpriteCount"] = payload.PackedSprites.Count,
                    ["SelectedSpriteIndex"] = payload.SelectedSpriteIndex,
                    ["IsVariant"] = payload.Atlas?.m_IsVariant ?? false,
                    ["ChannelMask"] = payload.ChannelMask,
                    ["RawPageBitmap"] = prepared.Metadata.TryGetValue("RawPageBitmap", out var rawObj) ? rawObj : null,
                    ["PageTexturePointers"] = prepared.Metadata.TryGetValue("PageTexturePointers", out var ptrsObj) ? ptrsObj : Array.Empty<PPtr<Texture2D>?>()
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
            var payload = presentation.Payload as SpriteAtlasPreviewPayload;
            var rawBitmap = presentation.Properties.TryGetValue("RawPageBitmap", out var rawObj) && rawObj is SKBitmap bmp
                ? bmp
                : payload?.ActivePageBitmap;

            var pageTexturePtrs = presentation.Properties.TryGetValue("PageTexturePointers", out var ptrsObj) && ptrsObj is IReadOnlyList<PPtr<Texture2D>?> ptrList
                ? ptrList
                : Array.Empty<PPtr<Texture2D>?>();

            return new ActiveSpriteAtlasState(
                atlas: payload?.Atlas,
                pages: payload?.Pages ?? Array.Empty<SpriteAtlasPageInfo>(),
                pageTexturePtrs: pageTexturePtrs,
                packedSprites: payload?.PackedSprites ?? Array.Empty<SpriteAtlasPackedSpriteInfo>(),
                rawPageBitmap: rawBitmap,
                ownsRawPageBitmap: false,
                activePageIndex: payload?.ActivePageIndex ?? 0,
                selectedSpriteIndex: payload?.SelectedSpriteIndex,
                channelMask: payload?.ChannelMask ?? PreviewChannelMask.All,
                estimatedBytes: presentation.EstimatedMemory.UnmanagedBitmapBytes,
                surfaceHost: surfaceHost);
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
            if (activeHandle is not ActiveSpriteAtlasState state)
            {
                return false;
            }

            bool isPage = string.Equals(update.Kind, PreviewInteractiveUpdate.ArraySlice, StringComparison.OrdinalIgnoreCase);
            bool isChannel = string.Equals(update.Kind, PreviewInteractiveUpdate.ChannelMask, StringComparison.OrdinalIgnoreCase);
            bool isDisplay = string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(update.Kind, "SelectedSprite", StringComparison.OrdinalIgnoreCase);
            if (!isPage && !isChannel && !isDisplay)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            int targetPage = state.ActivePageIndex;
            int? targetSprite = state.SelectedSpriteIndex;
            var targetMask = state.ChannelMask;
            SKBitmap? nextRaw = null;

            if (isPage && PreviewProviderSupport.TryReadIntParameter(update.Parameters, out var requestedPage, "PageIndex", "ArraySlice", "Slice"))
            {
                targetPage = state.Pages.Count > 0 ? Math.Clamp(requestedPage, 0, state.Pages.Count - 1) : 0;
                if (state.Pages.Count > 0)
                {
                    var pageTex = state.ResolvePageTexture(targetPage);
                    if (pageTex != null)
                    {
                        nextRaw = pageTex.ConvertToImage(flip: true);
                    }
                }
            }

            if (isDisplay && PreviewProviderSupport.TryReadIntParameter(update.Parameters, out var requestedSprite, "SelectedSpriteIndex", "SpriteIndex"))
            {
                targetSprite = state.PackedSprites.Count > 0 ? Math.Clamp(requestedSprite, 0, state.PackedSprites.Count - 1) : null;
                if (targetSprite.HasValue)
                {
                    int spritePage = state.PackedSprites[targetSprite.Value].PageIndex;
                    if (spritePage >= 0 && spritePage < state.Pages.Count && spritePage != targetPage)
                    {
                        targetPage = spritePage;
                        var pageTex = state.ResolvePageTexture(targetPage);
                        if (pageTex != null)
                        {
                            nextRaw = pageTex.ConvertToImage(flip: true);
                        }
                    }
                }
            }

            if (isChannel)
            {
                targetMask = PreviewProviderSupport.ParseChannelMask(update.Parameters, targetMask);
            }

            SKBitmap? masked;
            bool ownsMasked;
            long rawBytes;
            if (nextRaw != null)
            {
                rawBytes = PreviewProviderSupport.EstimateBitmapBytes(nextRaw);
                masked = PreviewProviderSupport.CreateDisplayBitmap(nextRaw, targetMask, out ownsMasked);
            }
            else
            {
                masked = state.CreateMaskedFromCurrentRaw(targetMask, out rawBytes);
                ownsMasked = true;
            }

            var summary = BuildAtlasSummaryText(state.Atlas, state.Pages, state.PackedSprites, targetPage, targetSprite, warning: null);
            var payload = new SpriteAtlasPreviewPayload
            {
                Atlas = state.Atlas,
                Pages = state.Pages,
                PackedSprites = state.PackedSprites,
                ActivePageIndex = targetPage,
                SelectedSpriteIndex = targetSprite,
                ActivePageBitmap = masked,
                OwnsBitmap = ownsMasked,
                ChannelMask = targetMask,
                SummaryText = summary,
                HasVisualAtlas = masked != null
            };

            long bitmapBytes = rawBytes + (ownsMasked ? PreviewProviderSupport.EstimateBitmapBytes(masked) : 0L);
            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.SpriteAtlas,
                ProviderId = DefaultProviderId,
                Title = PreviewProviderSupport.ResolveDisplayName(context, state.Atlas),
                Subtitle = state.Pages.Count > 0
                    ? $"Page {targetPage + 1}/{state.Pages.Count} • {state.PackedSprites.Count} packed sprites"
                    : $"{state.PackedSprites.Count} packed sprites",
                MetadataSummary = summary,
                TextContent = summary,
                EstimatedMemory = new PreviewMemorySnapshot(summary.Length * 2L, bitmapBytes, 0, 0, 0, 0),
                Payload = payload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasVisualAtlas"] = masked != null,
                    ["Pages"] = state.Pages,
                    ["PageCount"] = state.Pages.Count,
                    ["ActivePageIndex"] = targetPage,
                    ["PackedSprites"] = state.PackedSprites,
                    ["PackedSpriteCount"] = state.PackedSprites.Count,
                    ["SelectedSpriteIndex"] = targetSprite,
                    ["ChannelMask"] = targetMask
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                nextRaw?.Dispose();
                return false;
            }

            state.UpdateState(targetPage, targetSprite, targetMask, nextRaw, bitmapBytes);
            bool presented = await state.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            if (presented)
            {
                context.Session.RecordMemoryMetrics(state.CaptureMemorySnapshot());
            }

            return presented;
        }

        private static List<PPtr<Texture2D>?> CollectPageTexturePointers(SpriteAtlas atlas, out int pageCount)
        {
            var seen = new HashSet<(int FileId, long PathId)>();
            var pointers = new List<PPtr<Texture2D>?>();
            if (atlas.m_RenderDataMap != null)
            {
                foreach (var entry in atlas.m_RenderDataMap)
                {
                    var texPtr = entry.Value?.texture;
                    if (texPtr == null || texPtr.IsNull)
                    {
                        continue;
                    }

                    var key = (texPtr.m_FileID, texPtr.m_PathID);
                    if (seen.Add(key))
                    {
                        pointers.Add(texPtr);
                    }
                }
            }

            pageCount = pointers.Count;
            return pointers;
        }

        private static void ExtractPagesAndSprites(
            SpriteAtlas atlas,
            IReadOnlyList<PPtr<Texture2D>?> initialPagePointers,
            Dictionary<(int FileId, long PathId), Texture2D> resolvedTextures,
            int requestedActivePageIndex,
            List<SpriteAtlasPageInfo> pages,
            List<PPtr<Texture2D>?> orderedPagePtrs,
            List<SpriteAtlasPackedSpriteInfo> packedSprites,
            CancellationToken cancellationToken)
        {
            var pageIndexByKey = new Dictionary<(int FileId, long PathId), int>();
            var pageSpriteCounts = new List<int>();
            var pageMeta = new List<(int FileId, long PathId, PPtr<Texture2D>? Ptr)>();

            int InternPage(PPtr<Texture2D>? texPtr)
            {
                if (texPtr == null || texPtr.IsNull)
                {
                    return -1;
                }

                var key = (texPtr.m_FileID, texPtr.m_PathID);
                if (!pageIndexByKey.TryGetValue(key, out int pageIdx))
                {
                    pageIdx = pageMeta.Count;
                    pageIndexByKey[key] = pageIdx;
                    pageMeta.Add((key.m_FileID, key.m_PathID, texPtr));
                    pageSpriteCounts.Add(0);
                }

                return pageIdx;
            }

            // Pre-register render data pages in deterministic order so activePageIndex matches LoadDependenciesAsync.
            for (int i = 0; i < initialPagePointers.Count; i++)
            {
                InternPage(initialPagePointers[i]);
            }

            int clampedActivePage = pageMeta.Count > 0
                ? Math.Clamp(requestedActivePageIndex, 0, pageMeta.Count - 1)
                : 0;
            var activePageKey = pageMeta.Count > 0
                ? (pageMeta[clampedActivePage].FileId, pageMeta[clampedActivePage].PathId)
                : (-1, 0L);

            var spriteByKey = new Dictionary<KeyValuePair<Guid, long>, Sprite>();
            var matchedKeys = new HashSet<KeyValuePair<Guid, long>>();
            int spriteOrdinal = 0;

            if (atlas.m_PackedSprites != null)
            {
                for (int i = 0; i < atlas.m_PackedSprites.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var spritePtr = atlas.m_PackedSprites[i];
                    Sprite? sprite = null;
                    if (spritePtr != null && !spritePtr.IsNull)
                    {
                        // Sprite headers do not decode Texture2D pixels; keep off-page Texture2D pages deferred.
                        spritePtr.TryGet(out sprite);
                    }

                    SpriteAtlasData? atlasData = null;
                    if (sprite != null && atlas.m_RenderDataMap != null
                        && atlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out atlasData))
                    {
                        matchedKeys.Add(sprite.m_RenderDataKey);
                        spriteByKey.TryAdd(sprite.m_RenderDataKey, sprite);
                    }

                    var texPtrForSprite = atlasData?.texture ?? sprite?.m_RD?.texture;
                    int pageIdx = InternPage(texPtrForSprite);
                    if (pageIdx >= 0)
                    {
                        pageSpriteCounts[pageIdx]++;
                    }

                    var rect = atlasData?.textureRect ?? sprite?.m_RD?.textureRect ?? sprite?.m_Rect;
                    var settings = atlasData?.settingsRaw ?? sprite?.m_RD?.settingsRaw;
                    bool hasAlpha = (atlasData?.alphaTexture != null && !atlasData.alphaTexture.IsNull)
                        || (sprite?.m_RD?.alphaTexture != null && !sprite.m_RD.alphaTexture.IsNull);

                    packedSprites.Add(new SpriteAtlasPackedSpriteInfo(
                        Index: spriteOrdinal++,
                        Name: !string.IsNullOrWhiteSpace(sprite?.m_Name)
                            ? sprite.m_Name
                            : $"Sprite #{i} (PathID {spritePtr?.m_PathID ?? 0})",
                        PathId: sprite?.m_PathID ?? spritePtr?.m_PathID ?? 0,
                        PageIndex: pageIdx,
                        X: rect?.x ?? 0f,
                        Y: rect?.y ?? 0f,
                        Width: rect?.width ?? 0f,
                        Height: rect?.height ?? 0f,
                        DownscaleMultiplier: atlasData?.downscaleMultiplier ?? sprite?.m_RD?.downscaleMultiplier ?? 1f,
                        PackingMode: settings?.packingMode.ToString() ?? "Unknown",
                        PackingRotation: settings?.packingRotation.ToString() ?? "None",
                        IsPacked: (settings?.packed ?? 0) != 0,
                        HasAlphaTexture: hasAlpha));
                }
            }

            if (atlas.m_RenderDataMap != null)
            {
                foreach (var kvp in atlas.m_RenderDataMap)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (matchedKeys.Contains(kvp.Key))
                    {
                        continue;
                    }

                    var data = kvp.Value;
                    if (data == null)
                    {
                        continue;
                    }

                    spriteByKey.TryGetValue(kvp.Key, out var sprite);
                    int pageIdx = InternPage(data.texture);
                    if (pageIdx >= 0)
                    {
                        pageSpriteCounts[pageIdx]++;
                    }

                    var rect = data.textureRect;
                    var settings = data.settingsRaw;
                    packedSprites.Add(new SpriteAtlasPackedSpriteInfo(
                        Index: spriteOrdinal++,
                        Name: !string.IsNullOrWhiteSpace(sprite?.m_Name)
                            ? sprite.m_Name
                            : $"RenderData {kvp.Key.Key:N}:{kvp.Key.Value}",
                        PathId: sprite?.m_PathID ?? kvp.Key.Value,
                        PageIndex: pageIdx,
                        X: rect?.x ?? 0f,
                        Y: rect?.y ?? 0f,
                        Width: rect?.width ?? 0f,
                        Height: rect?.height ?? 0f,
                        DownscaleMultiplier: data.downscaleMultiplier,
                        PackingMode: settings?.packingMode.ToString() ?? "Unknown",
                        PackingRotation: settings?.packingRotation.ToString() ?? "None",
                        IsPacked: (settings?.packed ?? 0) != 0,
                        HasAlphaTexture: data.alphaTexture != null && !data.alphaTexture.IsNull));
                }
            }

            int finalActivePage = pageMeta.Count > 0 ? Math.Clamp(requestedActivePageIndex, 0, pageMeta.Count - 1) : 0;
            for (int i = 0; i < pageMeta.Count; i++)
            {
                var (fileId, pathId, texPtr) = pageMeta[i];
                orderedPagePtrs.Add(texPtr);
                Texture2D? tex = null;
                var key = (fileId, pathId);
                if (i == finalActivePage || key == activePageKey)
                {
                    if (!resolvedTextures.TryGetValue(key, out tex) && texPtr != null && !texPtr.IsNull)
                    {
                        texPtr.TryGet(out tex);
                    }
                }
                else if (texPtr != null && texPtr.m_FileID == 0 && atlas.assetsFile != null && atlas.assetsFile.TryGetObject(pathId, out var cachedObj))
                {
                    tex = cachedObj as Texture2D;
                }

                pages.Add(new SpriteAtlasPageInfo(
                    PageIndex: i,
                    TextureName: !string.IsNullOrWhiteSpace(tex?.m_Name)
                        ? tex.m_Name
                        : $"Texture2D (FileID={fileId}, PathID={pathId})",
                    TexturePathId: pathId,
                    Width: tex?.m_Width ?? 0,
                    Height: tex?.m_Height ?? 0,
                    Format: tex != null ? tex.m_TextureFormat.ToString() : "Deferred",
                    SpriteCount: pageSpriteCounts[i],
                    Texture: tex));
            }
        }

        private static string BuildAtlasSummaryText(
            SpriteAtlas? atlas,
            IReadOnlyList<SpriteAtlasPageInfo> pages,
            IReadOnlyList<SpriteAtlasPackedSpriteInfo> packedSprites,
            int activePageIndex,
            int? selectedSpriteIndex,
            string? warning)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"SpriteAtlas: {atlas?.m_Name ?? "SpriteAtlas"}");
            if (atlas != null)
            {
                sb.AppendLine($"PathID: {atlas.m_PathID}");
                sb.AppendLine($"Variant Atlas: {atlas.m_IsVariant}");
                sb.AppendLine($"Packed Sprites: {atlas.m_PackedSprites?.Length ?? 0} | RenderData Entries: {atlas.m_RenderDataMap?.Count ?? 0}");
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.AppendLine($"Note: {warning}");
            }

            sb.AppendLine();
            sb.AppendLine($"Atlas Pages ({pages.Count}):");
            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                string activeMarker = i == activePageIndex ? "*" : " ";
                sb.AppendLine($"  {activeMarker}[Page {p.PageIndex}] {p.TextureName} ({p.Width}x{p.Height}, {p.Format}) - {p.SpriteCount} sprites");
            }

            if (packedSprites.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Packed Sprite Rects ({packedSprites.Count}):");
                for (int i = 0; i < packedSprites.Count; i++)
                {
                    var sp = packedSprites[i];
                    string selMarker = selectedSpriteIndex == i ? ">" : " ";
                    sb.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"  {selMarker}[{sp.Index}] {sp.Name} | Page {sp.PageIndex} | Rect ({sp.X:0.##}, {sp.Y:0.##}, {sp.Width:0.##}x{sp.Height:0.##}) | {sp.PackingMode}/{sp.PackingRotation}"));
                }
            }

            return sb.ToString().TrimEnd();
        }
    }
}
