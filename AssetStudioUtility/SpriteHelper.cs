using SkiaSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    public sealed class SpriteExtractionOptions
    {
        public bool PreserveOriginalRect { get; set; }
        public bool ApplyAlphaMask { get; set; } = true;
        public bool DrawBoundsAndNineSliceOverlay { get; set; }
    }

    public static class SpriteHelper
    {
        private const int DefaultMaxCachedAtlases = 4;
        private const long DefaultMaxCachedBytes = 256L * 1024L * 1024L;
        private const int DefaultMaxCachedThumbnailAtlases = 16;
        private const long DefaultMaxCachedThumbnailBytes = 32L * 1024L * 1024L;
        private static readonly TextureThumbnailColorOptions FullResSpriteColorOptions = new(
            UnpackNormalMap: false,
            ForceNormalMapUnpack: false,
            ApplyHdrToneMapping: false,
            ConvertLinearToSrgb: false,
            ExpandSingleChannelGrayscale: false,
            ChannelMask: 0x0F);
        private static readonly TextureThumbnailColorOptions SplitAlphaMaskColorOptions = new(
            UnpackNormalMap: false,
            ForceNormalMapUnpack: false,
            ApplyHdrToneMapping: false,
            ConvertLinearToSrgb: false,
            ExpandSingleChannelGrayscale: false,
            ChannelMask: 0x0F);

        private static readonly object _cacheLock = new object();
        private static readonly Dictionary<AtlasCacheKey, AtlasCacheEntry> _cacheByKey = new Dictionary<AtlasCacheKey, AtlasCacheEntry>();
        private static readonly LinkedList<AtlasCacheEntry> _lruList = new LinkedList<AtlasCacheEntry>();
        private static readonly Dictionary<AtlasCacheKey, InFlightDecode> _inFlight = new Dictionary<AtlasCacheKey, InFlightDecode>();
        private static long _currentCachedBytes;
        private static int _maxCachedAtlases = DefaultMaxCachedAtlases;
        private static long _maxCachedBytes = DefaultMaxCachedBytes;

        private static readonly Dictionary<AtlasCacheKey, AtlasCacheEntry> _alphaCacheByKey = new Dictionary<AtlasCacheKey, AtlasCacheEntry>();
        private static readonly LinkedList<AtlasCacheEntry> _alphaLruList = new LinkedList<AtlasCacheEntry>();
        private static readonly Dictionary<AtlasCacheKey, InFlightDecode> _alphaInFlight = new Dictionary<AtlasCacheKey, InFlightDecode>();
        private static long _currentAlphaCachedBytes;

        private static readonly Dictionary<AtlasCacheKey, AtlasCacheEntry> _thumbCacheByKey = new Dictionary<AtlasCacheKey, AtlasCacheEntry>();
        private static readonly LinkedList<AtlasCacheEntry> _thumbLruList = new LinkedList<AtlasCacheEntry>();
        private static readonly Dictionary<AtlasCacheKey, InFlightDecode> _thumbInFlight = new Dictionary<AtlasCacheKey, InFlightDecode>();
        private static long _currentThumbCachedBytes;
        private static int _maxCachedThumbAtlases = DefaultMaxCachedThumbnailAtlases;
        private static long _maxCachedThumbBytes = DefaultMaxCachedThumbnailBytes;

        private static readonly Dictionary<AtlasCacheKey, AtlasCacheEntry> _thumbAlphaCacheByKey = new Dictionary<AtlasCacheKey, AtlasCacheEntry>();
        private static readonly LinkedList<AtlasCacheEntry> _thumbAlphaLruList = new LinkedList<AtlasCacheEntry>();
        private static readonly Dictionary<AtlasCacheKey, InFlightDecode> _thumbAlphaInFlight = new Dictionary<AtlasCacheKey, InFlightDecode>();
        private static long _currentThumbAlphaCachedBytes;

        private static long _cacheGeneration;
        private static long _accessSequence;

        public static void ConfigureAtlasCacheBudget(int maxCachedAtlases, long maxCachedBytes)
        {
            List<AtlasCacheEntry>? toDispose = null;
            lock (_cacheLock)
            {
                _maxCachedAtlases = Math.Max(0, maxCachedAtlases);
                _maxCachedBytes = Math.Max(0L, maxCachedBytes);
                EvictCombinedOverflowLocked(isThumbnailPool: false, _maxCachedAtlases, _maxCachedBytes, ref toDispose);
            }
            DisposeEntries(toDispose);
        }

        public static void ConfigureThumbnailAtlasCacheBudget(int maxCachedAtlases, long maxCachedBytes)
        {
            List<AtlasCacheEntry>? toDispose = null;
            lock (_cacheLock)
            {
                _maxCachedThumbAtlases = Math.Max(0, maxCachedAtlases);
                _maxCachedThumbBytes = Math.Max(0L, maxCachedBytes);
                EvictCombinedOverflowLocked(isThumbnailPool: true, _maxCachedThumbAtlases, _maxCachedThumbBytes, ref toDispose);
            }
            DisposeEntries(toDispose);
        }

        public static void InvalidateTexture(Texture2D? texture)
        {
            if (texture == null)
            {
                return;
            }

            List<AtlasCacheEntry>? toDispose = null;
            lock (_cacheLock)
            {
                RemoveMatchingTextureLocked(_cacheByKey, _lruList, ref _currentCachedBytes, texture, ref toDispose);
                RemoveMatchingTextureLocked(_alphaCacheByKey, _alphaLruList, ref _currentAlphaCachedBytes, texture, ref toDispose);
                RemoveMatchingTextureLocked(_thumbCacheByKey, _thumbLruList, ref _currentThumbCachedBytes, texture, ref toDispose);
                RemoveMatchingTextureLocked(_thumbAlphaCacheByKey, _thumbAlphaLruList, ref _currentThumbAlphaCachedBytes, texture, ref toDispose);
            }
            DisposeEntries(toDispose);
        }

        public static void InvalidateSerializedFile(SerializedFile? file)
        {
            if (file == null)
            {
                return;
            }

            List<AtlasCacheEntry>? toDispose = null;
            lock (_cacheLock)
            {
                RemoveMatchingFileLocked(_cacheByKey, _lruList, ref _currentCachedBytes, file, ref toDispose);
                RemoveMatchingFileLocked(_alphaCacheByKey, _alphaLruList, ref _currentAlphaCachedBytes, file, ref toDispose);
                RemoveMatchingFileLocked(_thumbCacheByKey, _thumbLruList, ref _currentThumbCachedBytes, file, ref toDispose);
                RemoveMatchingFileLocked(_thumbAlphaCacheByKey, _thumbAlphaLruList, ref _currentThumbAlphaCachedBytes, file, ref toDispose);
            }
            DisposeEntries(toDispose);
        }

        public static void ClearAtlasCache()
        {
            List<AtlasCacheEntry>? toDispose = null;
            lock (_cacheLock)
            {
                _cacheGeneration++;
                ClearPoolLocked(_cacheByKey, _lruList, ref _currentCachedBytes, ref toDispose);
                ClearPoolLocked(_alphaCacheByKey, _alphaLruList, ref _currentAlphaCachedBytes, ref toDispose);
                ClearPoolLocked(_thumbCacheByKey, _thumbLruList, ref _currentThumbCachedBytes, ref toDispose);
                ClearPoolLocked(_thumbAlphaCacheByKey, _thumbAlphaLruList, ref _currentThumbAlphaCachedBytes, ref toDispose);
            }
            DisposeEntries(toDispose);
        }

        public static SKBitmap? GetImage(this Sprite m_Sprite)
        {
            return GetImage(m_Sprite, options: null);
        }

        public static SKBitmap? GetImage(this Sprite m_Sprite, SpriteExtractionOptions? options)
        {
            if (!TryResolveSpriteData(
                m_Sprite,
                out var texture,
                out var alphaTexture,
                out var textureRect,
                out var textureRectOffset,
                out float downscaleMultiplier,
                out var settingsRaw))
            {
                return null;
            }

            return CutImageCore(
                m_Sprite,
                texture!,
                alphaTexture,
                textureRect,
                textureRectOffset,
                downscaleMultiplier,
                settingsRaw,
                options);
        }

        public static SKBitmap? GetThumbnailImage(
            this Sprite sprite,
            int maxSide,
            TextureThumbnailColorOptions colorOptions = default,
            CancellationToken cancellationToken = default)
        {
            return GetThumbnailImage(sprite, maxSide, colorOptions, out _, cancellationToken);
        }

        public static SKBitmap? GetThumbnailImage(
            this Sprite sprite,
            int maxSide,
            TextureThumbnailColorOptions colorOptions,
            out TextureThumbnailDecodeInfo decodeInfo,
            CancellationToken cancellationToken = default)
        {
            decodeInfo = default;
            if (sprite == null)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!TryResolveSpriteData(
                sprite,
                out var texture,
                out var alphaTexture,
                out var textureRect,
                out var textureRectOffset,
                out float downscaleMultiplier,
                out var settingsRaw)
                || texture == null
                || textureRect == null
                || texture.m_Width <= 0
                || texture.m_Height <= 0
                || !float.IsFinite(textureRect.width)
                || !float.IsFinite(textureRect.height)
                || textureRect.width <= 0f
                || textureRect.height <= 0f)
            {
                return null;
            }

            int clampedMaxSide = Math.Max(1, maxSide);
            var effectiveOptions = Texture2DExtensions.NormalizeColorOptions(colorOptions);

            int effBaseW = texture.m_Width;
            int effBaseH = texture.m_Height;
            if (float.IsFinite(downscaleMultiplier) && downscaleMultiplier > 0f && downscaleMultiplier != 1f)
            {
                double scaledW = texture.m_Width / (double)downscaleMultiplier;
                double scaledH = texture.m_Height / (double)downscaleMultiplier;
                if (!double.IsFinite(scaledW) || !double.IsFinite(scaledH)
                    || scaledW < 1d || scaledH < 1d
                    || scaledW > int.MaxValue || scaledH > int.MaxValue)
                {
                    return null;
                }

                effBaseW = (int)scaledW;
                effBaseH = (int)scaledH;
            }

            bool isTight = settingsRaw != null && settingsRaw.packingMode == SpritePackingMode.Tight;
            int totalMipCount = Texture2DExtensions.ComputeEffectiveMipCount(texture);
            int selectedMip = 0;
            bool canUseFastPath = Texture2DExtensions.CanUseDeterministicMipFastPath(texture, out totalMipCount);
            if (!canUseFastPath)
            {
                totalMipCount = Texture2DExtensions.ComputeEffectiveMipCount(texture);
            }
            else
            {
                for (int level = 1; level < totalMipCount; level++)
                {
                    int mipW = SwitchTextureDeswizzler.ComputeMipDimension(texture.m_Width, level);
                    int mipH = SwitchTextureDeswizzler.ComputeMipDimension(texture.m_Height, level);
                    double scaleX = (double)mipW / effBaseW;
                    double scaleY = (double)mipH / effBaseH;
                    double scaledRectW = textureRect.width * scaleX;
                    double scaledRectH = textureRect.height * scaleY;
                    if (scaledRectW < 1d || scaledRectH < 1d || Math.Max(scaledRectW, scaledRectH) < clampedMaxSide)
                    {
                        break;
                    }

                    if (!Texture2DConverter.CreateForMipLevel(texture, level).CanDecode())
                    {
                        break;
                    }

                    selectedMip = level;
                }
            }

            bool hasSplitAlpha = alphaTexture != null && !ReferenceEquals(alphaTexture, texture);
            bool deferChannelMask = hasSplitAlpha && (effectiveOptions.ChannelMask & 0x0F) != 0x0F;
            var atlasColorOptions = deferChannelMask
                ? effectiveOptions with { ChannelMask = 0x0F }
                : effectiveOptions;

            SKBitmap? spriteImage = null;
            SKRectI rect;
            int atlasWidth;
            int atlasHeight;
            bool usedMipFastPath = false;
            double mipScaleX;
            double mipScaleY;
            Vector2 scaledOffset;

            using (var atlasLease = AcquireAtlasLease(
                texture,
                targetWidth: 0,
                targetHeight: 0,
                mipLevel: selectedMip,
                colorOptions: atlasColorOptions,
                isThumbnailPool: true,
                isAlphaMask: false,
                cancellationToken: cancellationToken))
            {
                AtlasLease activeLease = atlasLease;
                bool disposeFallbackLease = false;
                try
                {
                    if (activeLease.Entry == null && selectedMip > 0)
                    {
                        selectedMip = 0;
                        activeLease = AcquireAtlasLease(
                            texture,
                            targetWidth: 0,
                            targetHeight: 0,
                            mipLevel: 0,
                            colorOptions: atlasColorOptions,
                            isThumbnailPool: true,
                            isAlphaMask: false,
                            cancellationToken: cancellationToken);
                        disposeFallbackLease = true;
                    }

                    if (activeLease.Entry == null)
                    {
                        return null;
                    }

                    usedMipFastPath = selectedMip > 0;
                    atlasWidth = activeLease.Entry.Image.Width;
                    atlasHeight = activeLease.Entry.Image.Height;
                    mipScaleX = (double)atlasWidth / effBaseW;
                    mipScaleY = (double)atlasHeight / effBaseH;

                    scaledOffset = new Vector2(
                        (float)(textureRectOffset.X * mipScaleX),
                        (float)(textureRectOffset.Y * mipScaleY));

                    spriteImage = CropSpriteRegion(
                        activeLease.Entry,
                        (float)(textureRect.x * mipScaleX),
                        (float)(textureRect.y * mipScaleY),
                        (float)(textureRect.width * mipScaleX),
                        (float)(textureRect.height * mipScaleY),
                        out rect);
                    if (spriteImage == null)
                    {
                        return null;
                    }
                }
                finally
                {
                    if (disposeFallbackLease)
                    {
                        activeLease.Dispose();
                    }
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (hasSplitAlpha)
                {
                    ApplyAlphaTexture(
                        spriteImage,
                        alphaTexture!,
                        atlasWidth,
                        atlasHeight,
                        rect,
                        isThumbnailPool: true,
                        cancellationToken: cancellationToken);
                }

                if (deferChannelMask)
                {
                    Texture2DExtensions.ApplyChannelMaskToBitmap(spriteImage, effectiveOptions.ChannelMask);
                }

                ApplyPackingRotation(spriteImage, ref spriteImage, settingsRaw);

                if (isTight && sprite.m_RD != null)
                {
                    try
                    {
                        ApplyTightPolygonMask(spriteImage, sprite, scaledOffset, mipScaleX, mipScaleY);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to apply Tight packing mode for Sprite {sprite.m_Name}, falling back to Rectangle packing mode: {ex.Message}");
                    }
                }

                spriteImage.FlipVerticalInPlace();

                cancellationToken.ThrowIfCancellationRequested();
                bool hasAlpha = Texture2DExtensions.HasNonOpaqueAlpha(spriteImage);

                if (Math.Max(spriteImage.Width, spriteImage.Height) > clampedMaxSide)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    double scale = Math.Min((double)clampedMaxSide / spriteImage.Width, (double)clampedMaxSide / spriteImage.Height);
                    int targetW = Math.Max(1, (int)Math.Round(spriteImage.Width * scale));
                    int targetH = Math.Max(1, (int)Math.Round(spriteImage.Height * scale));
                    var resized = Texture2DExtensions.ResizeBitmapHighQuality(spriteImage, targetW, targetH, hasAlpha);
                    if (resized != null)
                    {
                        spriteImage.Dispose();
                        spriteImage = resized;
                    }
                }

                decodeInfo = new TextureThumbnailDecodeInfo(
                    SourceWidth: Math.Max(1, (int)Math.Round(textureRect.width)),
                    SourceHeight: Math.Max(1, (int)Math.Round(textureRect.height)),
                    DecodedWidth: spriteImage.Width,
                    DecodedHeight: spriteImage.Height,
                    SelectedMipLevel: selectedMip,
                    TotalMipCount: totalMipCount,
                    UsedMipFastPath: usedMipFastPath,
                    HasAlpha: hasAlpha,
                    ColorSpace: texture.m_ColorSpace);

                var result = spriteImage;
                spriteImage = null;
                return result;
            }
            finally
            {
                spriteImage?.Dispose();
            }
        }

        private static bool TryResolveSpriteData(
            Sprite? m_Sprite,
            out Texture2D? texture,
            out Texture2D? alphaTexture,
            out Rectf? textureRect,
            out Vector2 textureRectOffset,
            out float downscaleMultiplier,
            out SpriteSettings? settingsRaw)
        {
            texture = null;
            alphaTexture = null;
            textureRect = null;
            textureRectOffset = default;
            downscaleMultiplier = 0f;
            settingsRaw = null;

            if (m_Sprite == null)
            {
                return false;
            }

            if (m_Sprite.m_SpriteAtlas != null && m_Sprite.m_SpriteAtlas.TryGet(out var m_SpriteAtlas))
            {
                if (m_SpriteAtlas.m_RenderDataMap != null
                    && m_SpriteAtlas.m_RenderDataMap.TryGetValue(m_Sprite.m_RenderDataKey, out var spriteAtlasData)
                    && spriteAtlasData != null
                    && spriteAtlasData.texture != null
                    && spriteAtlasData.texture.TryGet(out var m_Texture2D))
                {
                    texture = m_Texture2D;
                    alphaTexture = ResolveAlphaTexture(
                        spriteAtlasData.alphaTexture,
                        spriteAtlasData.secondaryTextures,
                        m_Sprite.m_RD?.secondaryTextures);
                    textureRect = spriteAtlasData.textureRect;
                    textureRectOffset = spriteAtlasData.textureRectOffset;
                    downscaleMultiplier = spriteAtlasData.downscaleMultiplier;
                    settingsRaw = spriteAtlasData.settingsRaw;
                    return true;
                }
            }

            if (m_Sprite.m_RD != null && m_Sprite.m_RD.texture != null && m_Sprite.m_RD.texture.TryGet(out var directTexture))
            {
                texture = directTexture;
                alphaTexture = ResolveAlphaTexture(
                    m_Sprite.m_RD.alphaTexture,
                    m_Sprite.m_RD.secondaryTextures,
                    fallbackSecondaryTextures: null);
                textureRect = m_Sprite.m_RD.textureRect;
                textureRectOffset = m_Sprite.m_RD.textureRectOffset;
                downscaleMultiplier = m_Sprite.m_RD.downscaleMultiplier;
                settingsRaw = m_Sprite.m_RD.settingsRaw;
                return true;
            }

            return false;
        }

        private static void ApplyPackingRotation(SKBitmap current, ref SKBitmap target, SpriteSettings? settingsRaw)
        {
            if (settingsRaw == null || settingsRaw.packed != 1)
            {
                return;
            }

            switch (settingsRaw.packingRotation)
            {
                case SpritePackingRotation.FlipHorizontal:
                    FlipHorizontalInPlace(current);
                    break;
                case SpritePackingRotation.FlipVertical:
                    current.FlipVerticalInPlace();
                    break;
                case SpritePackingRotation.Rotate180:
                    Rotate180InPlace(current);
                    break;
                case SpritePackingRotation.Rotate90:
                {
                    var rotated = Rotate270Clockwise(current);
                    current.Dispose();
                    target = rotated;
                    break;
                }
            }
        }

        internal static bool IsSecondaryAlphaTextureName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            var trimmed = name.Trim();
            return trimmed.Equals("_AlphaTex", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("AlphaTex", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("_MaskTex", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Alpha", StringComparison.OrdinalIgnoreCase);
        }

        internal static Texture2D? ResolveAlphaTexture(
            PPtr<Texture2D>? directAlphaPtr,
            SecondarySpriteTexture[]? primarySecondaryTextures,
            SecondarySpriteTexture[]? fallbackSecondaryTextures)
        {
            if (directAlphaPtr != null && directAlphaPtr.TryGet(out var directAlpha) && directAlpha != null)
            {
                return directAlpha;
            }

            return ResolveSecondaryAlphaTexture(primarySecondaryTextures)
                ?? ResolveSecondaryAlphaTexture(fallbackSecondaryTextures);
        }

        private static Texture2D? ResolveSecondaryAlphaTexture(SecondarySpriteTexture[]? secondaryTextures)
        {
            if (secondaryTextures == null || secondaryTextures.Length == 0)
            {
                return null;
            }

            Texture2D? partialMatch = null;
            for (int i = 0; i < secondaryTextures.Length; i++)
            {
                var entry = secondaryTextures[i];
                if (entry == null || string.IsNullOrWhiteSpace(entry.name) || entry.texture == null)
                {
                    continue;
                }

                var name = entry.name.Trim();
                bool isExact = name.Equals("_AlphaTex", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("AlphaTex", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("_MaskTex", StringComparison.OrdinalIgnoreCase);

                if (isExact)
                {
                    if (entry.texture.TryGet(out var exactTex) && exactTex != null)
                    {
                        return exactTex;
                    }
                    continue;
                }

                if (partialMatch == null
                    && name.Contains("Alpha", StringComparison.OrdinalIgnoreCase)
                    && entry.texture.TryGet(out var alphaTex)
                    && alphaTex != null)
                {
                    partialMatch = alphaTex;
                }
            }

            return partialMatch;
        }

        private static SKBitmap? CutImage(Sprite m_Sprite, Texture2D m_Texture2D, Rectf textureRect, Vector2 textureRectOffset, float downscaleMultiplier, SpriteSettings settingsRaw)
        {
            return CutImageCore(m_Sprite, m_Texture2D, null, textureRect, textureRectOffset, downscaleMultiplier, settingsRaw, options: null);
        }

        private static SKBitmap? CutImageCore(
            Sprite m_Sprite,
            Texture2D m_Texture2D,
            Texture2D? alphaTexture,
            Rectf? textureRect,
            Vector2 textureRectOffset,
            float downscaleMultiplier,
            SpriteSettings? settingsRaw,
            SpriteExtractionOptions? options)
        {
            if (m_Texture2D == null || textureRect == null)
            {
                return null;
            }

            bool applyAlphaMask = options?.ApplyAlphaMask ?? true;
            bool preserveOriginalRect = options?.PreserveOriginalRect ?? false;
            bool drawOverlay = options?.DrawBoundsAndNineSliceOverlay ?? false;

            int targetWidth = 0;
            int targetHeight = 0;
            if (float.IsFinite(downscaleMultiplier) && downscaleMultiplier > 0f && downscaleMultiplier != 1f)
            {
                double scaledW = m_Texture2D.m_Width / (double)downscaleMultiplier;
                double scaledH = m_Texture2D.m_Height / (double)downscaleMultiplier;
                if (!double.IsFinite(scaledW) || !double.IsFinite(scaledH)
                    || scaledW < 1d || scaledH < 1d
                    || scaledW > int.MaxValue || scaledH > int.MaxValue)
                {
                    return null;
                }

                targetWidth = (int)scaledW;
                targetHeight = (int)scaledH;
                if (targetWidth <= 0 || targetHeight <= 0 || (long)targetWidth * targetHeight * 4L > int.MaxValue)
                {
                    return null;
                }
            }

            SKBitmap? spriteImage;
            SKRectI rect;
            int atlasWidth;
            int atlasHeight;
            using (var atlasLease = AcquireAtlasLease(
                m_Texture2D,
                targetWidth,
                targetHeight,
                mipLevel: 0,
                colorOptions: FullResSpriteColorOptions,
                isThumbnailPool: false,
                isAlphaMask: false,
                cancellationToken: CancellationToken.None))
            {
                if (atlasLease.Entry == null)
                {
                    return null;
                }

                atlasWidth = atlasLease.Entry.Image.Width;
                atlasHeight = atlasLease.Entry.Image.Height;
                spriteImage = CropSpriteRegion(atlasLease.Entry, textureRect, out rect);
                if (spriteImage == null)
                {
                    return null;
                }
            }

            try
            {
                if (applyAlphaMask && alphaTexture != null && !ReferenceEquals(alphaTexture, m_Texture2D))
                {
                    ApplyAlphaTexture(
                        spriteImage,
                        alphaTexture,
                        atlasWidth,
                        atlasHeight,
                        rect,
                        isThumbnailPool: false,
                        cancellationToken: CancellationToken.None);
                }

                ApplyPackingRotation(spriteImage, ref spriteImage, settingsRaw);

                //Tight
                if (settingsRaw != null && settingsRaw.packingMode == SpritePackingMode.Tight && m_Sprite.m_RD != null)
                {
                    try
                    {
                        ApplyTightPolygonMask(spriteImage, m_Sprite, textureRectOffset, 1.0, 1.0);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Failed to apply Tight packing mode for Sprite {m_Sprite.m_Name}, falling back to Rectangle packing mode: {ex.Message}");
                    }
                }

                // Convert from Unity bottom-up coordinates to top-down Skia coordinates.
                spriteImage.FlipVerticalInPlace();

                if (preserveOriginalRect)
                {
                    var padded = PadToOriginalRect(spriteImage, m_Sprite, textureRectOffset, 1.0, 1.0);
                    if (!ReferenceEquals(padded, spriteImage))
                    {
                        spriteImage.Dispose();
                        spriteImage = padded;
                    }
                }

                if (drawOverlay)
                {
                    DrawBoundsAndNineSliceOverlay(spriteImage, m_Sprite, preserveOriginalRect);
                }

                return spriteImage;
            }
            catch
            {
                spriteImage.Dispose();
                throw;
            }
        }

        private static void ApplyTightPolygonMask(
            SKBitmap spriteImage,
            Sprite m_Sprite,
            Vector2 textureRectOffset,
            double scaleX,
            double scaleY)
        {
            if (spriteImage.Width <= 0 || spriteImage.Height <= 0 || m_Sprite.m_Rect == null)
            {
                return;
            }

            var triangles = GetTriangles(m_Sprite.m_RD, m_Sprite.version);
            if (triangles.Length == 0)
            {
                return;
            }

            float scale = m_Sprite.m_PixelsToUnits;
            if (!float.IsFinite(scale) || scale <= 0f)
            {
                return;
            }

            float sx = float.IsFinite((float)scaleX) && scaleX > 0d ? (float)scaleX : 1f;
            float sy = float.IsFinite((float)scaleY) && scaleY > 0d ? (float)scaleY : 1f;
            float rectW = (float.IsFinite(m_Sprite.m_Rect.width) ? m_Sprite.m_Rect.width : spriteImage.Width / sx) * sx;
            float rectH = (float.IsFinite(m_Sprite.m_Rect.height) ? m_Sprite.m_Rect.height : spriteImage.Height / sy) * sy;
            float pivotX = float.IsFinite(m_Sprite.m_Pivot.X) ? m_Sprite.m_Pivot.X : 0.5f;
            float pivotY = float.IsFinite(m_Sprite.m_Pivot.Y) ? m_Sprite.m_Pivot.Y : 0.5f;
            float texOffX = float.IsFinite(textureRectOffset.X) ? textureRectOffset.X : 0f;
            float texOffY = float.IsFinite(textureRectOffset.Y) ? textureRectOffset.Y : 0f;

            float offsetX = rectW * pivotX - texOffX;
            float offsetY = rectH * pivotY - texOffY;
            if (!float.IsFinite(offsetX) || !float.IsFinite(offsetY))
            {
                return;
            }

            int maskWidth = spriteImage.Width;
            int maskHeight = spriteImage.Height;
            SkiaGraphicsLifecycle.MarkUsed();
            var maskInfo = new SKImageInfo(maskWidth, maskHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var mask = new SKBitmap(maskInfo);
            int validTriangles = 0;

            using (var canvas = new SKCanvas(mask))
            using (var paint = new SKPaint
            {
                Color = SKColors.White,
                Style = SKPaintStyle.Fill,
                IsAntialias = false
            })
            using (var path = new SKPath())
            {
                canvas.Clear(SKColors.Transparent);
                foreach (var triangle in triangles)
                {
                    if (triangle == null || triangle.Length < 3)
                    {
                        continue;
                    }

                    bool allFinite = true;
                    for (int i = 0; i < triangle.Length; i++)
                    {
                        float vx = triangle[i].X * scale * sx + offsetX;
                        float vy = triangle[i].Y * scale * sy + offsetY;
                        if (!float.IsFinite(vx) || !float.IsFinite(vy))
                        {
                            allFinite = false;
                            break;
                        }
                    }

                    if (!allFinite)
                    {
                        continue;
                    }

                    path.Rewind();
                    path.MoveTo(triangle[0].X * scale * sx + offsetX, triangle[0].Y * scale * sy + offsetY);
                    for (int i = 1; i < triangle.Length; i++)
                    {
                        path.LineTo(triangle[i].X * scale * sx + offsetX, triangle[i].Y * scale * sy + offsetY);
                    }
                    path.Close();
                    canvas.DrawPath(path, paint);
                    validTriangles++;
                }
                canvas.Flush();
            }

            if (validTriangles == 0)
            {
                return;
            }

            var maskPixels = mask.GetPixelSpan();
            var dstPixels = spriteImage.GetWritablePixelSpan();
            int maskRowBytes = mask.RowBytes;
            int dstRowBytes = spriteImage.RowBytes;
            int rowCopyBytes = maskWidth * 4;
            if (maskRowBytes < rowCopyBytes || dstRowBytes < rowCopyBytes)
            {
                return;
            }

            for (int y = 0; y < maskHeight; y++)
            {
                var maskRow = maskPixels.Slice(y * maskRowBytes, rowCopyBytes);
                var dstRow = dstPixels.Slice(y * dstRowBytes, rowCopyBytes);
                for (int x = 0; x < maskWidth; x++)
                {
                    int offset = x * 4;
                    if (maskRow[offset + 3] == 0)
                    {
                        dstRow[offset] = 0;
                        dstRow[offset + 1] = 0;
                        dstRow[offset + 2] = 0;
                        dstRow[offset + 3] = 0;
                    }
                }
            }
            GC.KeepAlive(mask);
            GC.KeepAlive(spriteImage);
        }

        private static SKBitmap PadToOriginalRect(
            SKBitmap spriteImage,
            Sprite sprite,
            Vector2 textureRectOffset,
            double scaleX,
            double scaleY)
        {
            if (sprite.m_Rect == null
                || !float.IsFinite(sprite.m_Rect.width)
                || !float.IsFinite(sprite.m_Rect.height)
                || sprite.m_Rect.width <= 0f
                || sprite.m_Rect.height <= 0f)
            {
                return spriteImage;
            }

            double sx = double.IsFinite(scaleX) && scaleX > 0d ? scaleX : 1d;
            double sy = double.IsFinite(scaleY) && scaleY > 0d ? scaleY : 1d;
            double ceilW = Math.Ceiling(sprite.m_Rect.width * sx);
            double ceilH = Math.Ceiling(sprite.m_Rect.height * sy);
            if (!double.IsFinite(ceilW) || !double.IsFinite(ceilH)
                || ceilW < 1d || ceilH < 1d
                || ceilW > int.MaxValue || ceilH > int.MaxValue)
            {
                return spriteImage;
            }

            int canvasWidth = (int)ceilW;
            int canvasHeight = (int)ceilH;
            if ((long)canvasWidth * canvasHeight * 4L > int.MaxValue)
            {
                return spriteImage;
            }

            int dstX = float.IsFinite(textureRectOffset.X) ? (int)Math.Round(textureRectOffset.X) : 0;
            int bottomOffsetY = float.IsFinite(textureRectOffset.Y) ? (int)Math.Round(textureRectOffset.Y) : 0;
            // Unity textureRectOffset.Y is measured upward from the bottom of m_Rect.
            // Convert to top-down Skia canvas Y coordinate.
            int dstY = canvasHeight - bottomOffsetY - spriteImage.Height;

            if (canvasWidth == spriteImage.Width && canvasHeight == spriteImage.Height && dstX == 0 && dstY == 0)
            {
                return spriteImage;
            }

            SkiaGraphicsLifecycle.MarkUsed();
            var canvasInfo = new SKImageInfo(canvasWidth, canvasHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var padded = new SKBitmap(canvasInfo);
            try
            {
                var dstPixels = padded.GetWritablePixelSpan();
                dstPixels.Clear();

                int srcStartX = Math.Max(0, -dstX);
                int srcStartY = Math.Max(0, -dstY);
                int dstStartX = Math.Max(0, dstX);
                int dstStartY = Math.Max(0, dstY);

                int copyWidth = Math.Min(spriteImage.Width - srcStartX, canvasWidth - dstStartX);
                int copyHeight = Math.Min(spriteImage.Height - srcStartY, canvasHeight - dstStartY);

                if (copyWidth > 0 && copyHeight > 0)
                {
                    var srcPixels = spriteImage.GetPixelSpan();
                    int srcRowBytes = spriteImage.RowBytes;
                    int dstRowBytes = padded.RowBytes;
                    int copyBytes = copyWidth * 4;
                    int srcXBytes = srcStartX * 4;
                    int dstXBytes = dstStartX * 4;

                    for (int y = 0; y < copyHeight; y++)
                    {
                        var srcRow = srcPixels.Slice((srcStartY + y) * srcRowBytes + srcXBytes, copyBytes);
                        var dstRow = dstPixels.Slice((dstStartY + y) * dstRowBytes + dstXBytes, copyBytes);
                        srcRow.CopyTo(dstRow);
                    }
                }

                GC.KeepAlive(spriteImage);
                GC.KeepAlive(padded);
                return padded;
            }
            catch
            {
                padded.Dispose();
                throw;
            }
        }

        public static void DrawBoundsAndNineSliceOverlay(SKBitmap bitmap, Sprite sprite, bool preserveOriginalRect)
        {
            if (bitmap == null || sprite == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return;
            }

            int width = bitmap.Width;
            int height = bitmap.Height;

            float rectW = (sprite.m_Rect != null && float.IsFinite(sprite.m_Rect.width) && sprite.m_Rect.width > 0f)
                ? sprite.m_Rect.width
                : width;
            float rectH = (sprite.m_Rect != null && float.IsFinite(sprite.m_Rect.height) && sprite.m_Rect.height > 0f)
                ? sprite.m_Rect.height
                : height;

            Vector2 texOffset = Vector2.Zero;
            if (!preserveOriginalRect)
            {
                if (sprite.m_SpriteAtlas != null
                    && sprite.m_SpriteAtlas.TryGet(out var atlas)
                    && atlas.m_RenderDataMap != null
                    && atlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out var atlasData)
                    && atlasData != null)
                {
                    texOffset = atlasData.textureRectOffset;
                }
                else if (sprite.m_RD != null)
                {
                    texOffset = sprite.m_RD.textureRectOffset;
                }
            }

            float offX = float.IsFinite(texOffset.X) ? texOffset.X : 0f;
            float offY = float.IsFinite(texOffset.Y) ? texOffset.Y : 0f;

            float ToCanvasX(float rectSpaceX) => preserveOriginalRect ? rectSpaceX : rectSpaceX - offX;
            float ToCanvasY(float rectSpaceYFromBottom) => preserveOriginalRect
                ? height - rectSpaceYFromBottom
                : (offY + height) - rectSpaceYFromBottom;

            using var canvas = new SKCanvas(bitmap);

            // Subtle outer sprite bounds rectangle
            if (width >= 2 && height >= 2)
            {
                using var boundsPaint = new SKPaint
                {
                    Color = new SKColor(0x64, 0xB5, 0xF6, 0xB0),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1f,
                    IsAntialias = false
                };
                canvas.DrawRect(new SKRect(0.5f, 0.5f, width - 0.5f, height - 0.5f), boundsPaint);
            }

            // 9-slice border guide lines (Unity m_Border: X=left, Y=bottom, Z=right, W=top)
            float left = float.IsFinite(sprite.m_Border.X) ? sprite.m_Border.X : 0f;
            float bottom = float.IsFinite(sprite.m_Border.Y) ? sprite.m_Border.Y : 0f;
            float right = float.IsFinite(sprite.m_Border.Z) ? sprite.m_Border.Z : 0f;
            float top = float.IsFinite(sprite.m_Border.W) ? sprite.m_Border.W : 0f;

            if (left > 0f || bottom > 0f || right > 0f || top > 0f)
            {
                using var slicePaint = new SKPaint
                {
                    Color = new SKColor(0x00, 0xE6, 0x76, 0xD8),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1f,
                    IsAntialias = false
                };

                if (left > 0f)
                {
                    float lx = ToCanvasX(left);
                    if (lx >= 0f && lx <= width)
                    {
                        float px = Math.Clamp(lx, 0.5f, Math.Max(0.5f, width - 0.5f));
                        canvas.DrawLine(px, 0f, px, height, slicePaint);
                    }
                }

                if (right > 0f)
                {
                    float rx = ToCanvasX(rectW - right);
                    if (rx >= 0f && rx <= width)
                    {
                        float px = Math.Clamp(rx, 0.5f, Math.Max(0.5f, width - 0.5f));
                        canvas.DrawLine(px, 0f, px, height, slicePaint);
                    }
                }

                if (bottom > 0f)
                {
                    float by = ToCanvasY(bottom);
                    if (by >= 0f && by <= height)
                    {
                        float py = Math.Clamp(by, 0.5f, Math.Max(0.5f, height - 0.5f));
                        canvas.DrawLine(0f, py, width, py, slicePaint);
                    }
                }

                if (top > 0f)
                {
                    float ty = ToCanvasY(rectH - top);
                    if (ty >= 0f && ty <= height)
                    {
                        float py = Math.Clamp(ty, 0.5f, Math.Max(0.5f, height - 0.5f));
                        canvas.DrawLine(0f, py, width, py, slicePaint);
                    }
                }
            }

            // Pivot crosshair (Unity m_Pivot: normalized [0..1] bottom-left origin relative to m_Rect)
            if (float.IsFinite(sprite.m_Pivot.X) && float.IsFinite(sprite.m_Pivot.Y))
            {
                float pivotX = ToCanvasX(rectW * sprite.m_Pivot.X);
                float pivotY = ToCanvasY(rectH * sprite.m_Pivot.Y);
                if (pivotX >= -1f && pivotX <= width + 1f && pivotY >= -1f && pivotY <= height + 1f)
                {
                    float cx = Math.Clamp(pivotX, 0.5f, Math.Max(0.5f, width - 0.5f));
                    float cy = Math.Clamp(pivotY, 0.5f, Math.Max(0.5f, height - 0.5f));
                    float arm = Math.Clamp(Math.Min(width, height) * 0.12f, 2f, 8f);

                    using var shadowPaint = new SKPaint
                    {
                        Color = new SKColor(0x00, 0x00, 0x00, 0xC0),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 3f,
                        IsAntialias = false
                    };
                    using var pivotPaint = new SKPaint
                    {
                        Color = new SKColor(0xFF, 0x52, 0x52, 0xF0),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1f,
                        IsAntialias = false
                    };

                    if (width == 1 && height == 1)
                    {
                        using var dotPaint = new SKPaint { Color = new SKColor(0xFF, 0x52, 0x52, 0xF0), Style = SKPaintStyle.Fill };
                        canvas.DrawPoint(0, 0, dotPaint);
                    }
                    else
                    {
                        canvas.DrawLine(cx - arm, cy, cx + arm, cy, shadowPaint);
                        canvas.DrawLine(cx, cy - arm, cx, cy + arm, shadowPaint);
                        canvas.DrawLine(cx - arm, cy, cx + arm, cy, pivotPaint);
                        canvas.DrawLine(cx, cy - arm, cx, cy + arm, pivotPaint);
                        if (width >= 6 && height >= 6)
                        {
                            canvas.DrawCircle(cx, cy, Math.Min(3f, arm * 0.5f), pivotPaint);
                        }
                    }
                }
            }

            canvas.Flush();
        }

        private static void FlipHorizontalInPlace(SKBitmap bitmap)
        {
            int width = bitmap.Width;
            int height = bitmap.Height;
            if (width <= 1 || height <= 0)
            {
                return;
            }

            TextureSimdKernels.FlipHorizontalBgra32InPlace(bitmap.GetWritablePixelSpan(), bitmap.RowBytes, width, height);
            GC.KeepAlive(bitmap);
        }

        private static void Rotate180InPlace(SKBitmap bitmap)
        {
            bitmap.FlipVerticalInPlace();
            FlipHorizontalInPlace(bitmap);
        }

        private static SKBitmap Rotate270Clockwise(SKBitmap source)
        {
            int srcWidth = source.Width;
            int srcHeight = source.Height;
            SkiaGraphicsLifecycle.MarkUsed();
            var dstInfo = new SKImageInfo(srcHeight, srcWidth, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var rotated = new SKBitmap(dstInfo);
            try
            {
                var srcPixels = source.GetPixelSpan();
                var dstPixels = rotated.GetWritablePixelSpan();
                int srcRowBytes = source.RowBytes;
                int dstRowBytes = rotated.RowBytes;

                if ((srcRowBytes & 3) == 0 && (dstRowBytes & 3) == 0)
                {
                    const int TileSize = 16;
                    int srcStride = srcRowBytes >> 2;
                    int dstStride = dstRowBytes >> 2;
                    ref uint srcBase = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(srcPixels));
                    ref uint dstBase = ref Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(dstPixels));

                    for (int ty = 0; ty < srcHeight; ty += TileSize)
                    {
                        int yEnd = Math.Min(ty + TileSize, srcHeight);
                        for (int tx = 0; tx < srcWidth; tx += TileSize)
                        {
                            int xEnd = Math.Min(tx + TileSize, srcWidth);
                            for (int y = ty; y < yEnd; y++)
                            {
                                nint srcRowOffset = (nint)y * srcStride;
                                for (int x = tx; x < xEnd; x++)
                                {
                                    Unsafe.Add(ref dstBase, (nint)(srcWidth - 1 - x) * dstStride + y) =
                                        Unsafe.Add(ref srcBase, srcRowOffset + x);
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (int y = 0; y < srcHeight; y++)
                    {
                        var srcRow = MemoryMarshal.Cast<byte, uint>(srcPixels.Slice(y * srcRowBytes, srcWidth * 4));
                        int dstX = y;
                        for (int x = 0; x < srcWidth; x++)
                        {
                            int dstY = srcWidth - 1 - x;
                            var dstRow = MemoryMarshal.Cast<byte, uint>(dstPixels.Slice(dstY * dstRowBytes, srcHeight * 4));
                            dstRow[dstX] = srcRow[x];
                        }
                    }
                }
                GC.KeepAlive(source);
                GC.KeepAlive(rotated);
                return rotated;
            }
            catch
            {
                rotated.Dispose();
                throw;
            }
        }

        private static SKBitmap? CropSpriteRegion(AtlasCacheEntry entry, Rectf textureRect, out SKRectI rect)
        {
            if (textureRect == null)
            {
                rect = default;
                return null;
            }

            return CropSpriteRegion(entry, textureRect.x, textureRect.y, textureRect.width, textureRect.height, out rect);
        }

        private static SKBitmap? CropSpriteRegion(AtlasCacheEntry entry, float srcX, float srcY, float srcWidth, float srcHeight, out SKRectI rect)
        {
            if (!float.IsFinite(srcX)
                || !float.IsFinite(srcY)
                || !float.IsFinite(srcWidth)
                || !float.IsFinite(srcHeight)
                || srcWidth <= 0f
                || srcHeight <= 0f)
            {
                rect = default;
                return null;
            }

            lock (entry.SyncRoot)
            {
                var originalImage = entry.Image;
                if (originalImage.Width <= 0 || originalImage.Height <= 0 || originalImage.BytesPerPixel != 4)
                {
                    rect = default;
                    return null;
                }

                double xFloor = Math.Floor(srcX);
                double yFloor = Math.Floor(srcY);
                double rightCeil = Math.Ceiling((double)srcX + srcWidth);
                double bottomCeil = Math.Ceiling((double)srcY + srcHeight);

                if (!double.IsFinite(xFloor) || !double.IsFinite(yFloor) || !double.IsFinite(rightCeil) || !double.IsFinite(bottomCeil))
                {
                    rect = default;
                    return null;
                }

                int rectX = (int)Math.Clamp(xFloor, 0d, originalImage.Width);
                int rectY = (int)Math.Clamp(yFloor, 0d, originalImage.Height);
                int rectRight = (int)Math.Clamp(rightCeil, 0d, originalImage.Width);
                int rectBottom = (int)Math.Clamp(bottomCeil, 0d, originalImage.Height);
                int rectWidth = rectRight - rectX;
                int rectHeight = rectBottom - rectY;
                if (rectWidth <= 0 || rectHeight <= 0 || (long)rectWidth * rectHeight * 4L > int.MaxValue)
                {
                    rect = default;
                    return null;
                }

                rect = SKRectI.Create(rectX, rectY, rectWidth, rectHeight);
                SkiaGraphicsLifecycle.MarkUsed();
                var info = new SKImageInfo(rectWidth, rectHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                var spriteImage = new SKBitmap(info);
                try
                {
                    var srcPixels = originalImage.GetPixelSpan();
                    var dstPixels = spriteImage.GetWritablePixelSpan();
                    int srcRowBytes = originalImage.RowBytes;
                    int dstRowBytes = spriteImage.RowBytes;
                    int copyBytes = rectWidth * 4;
                    int srcXBytes = rectX * 4;
                    for (int y = 0; y < rectHeight; y++)
                    {
                        var srcRow = srcPixels.Slice((rectY + y) * srcRowBytes + srcXBytes, copyBytes);
                        var dstRow = dstPixels.Slice(y * dstRowBytes, copyBytes);
                        srcRow.CopyTo(dstRow);
                    }
                    GC.KeepAlive(originalImage);
                    GC.KeepAlive(spriteImage);
                    return spriteImage;
                }
                catch
                {
                    spriteImage.Dispose();
                    throw;
                }
            }
        }

        private static int PackColorMode(TextureThumbnailColorOptions options)
        {
            int mask = options.ChannelMask & 0x0F;
            return (options.ApplyHdrToneMapping ? 1 : 0)
                | (options.ConvertLinearToSrgb ? 2 : 0)
                | (options.ExpandSingleChannelGrayscale ? 4 : 0)
                | (options.ForceNormalMapUnpack ? 8 : 0)
                | (mask << 4);
        }

        private static AtlasLease AcquireAtlasLease(
            Texture2D m_Texture2D,
            int targetWidth,
            int targetHeight,
            int mipLevel,
            TextureThumbnailColorOptions colorOptions,
            bool isThumbnailPool,
            bool isAlphaMask,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool matchByFile = isThumbnailPool && m_Texture2D.assetsFile != null;
            int scopeIdentity = matchByFile
                ? RuntimeHelpers.GetHashCode(m_Texture2D.assetsFile!)
                : RuntimeHelpers.GetHashCode(m_Texture2D);

            var key = new AtlasCacheKey(
                m_Texture2D.assetsFile?.fullName,
                m_Texture2D.m_PathID,
                scopeIdentity,
                m_Texture2D.m_Width,
                m_Texture2D.m_Height,
                m_Texture2D.m_TextureFormat,
                mipLevel,
                colorOptions.UnpackNormalMap,
                PackColorMode(colorOptions),
                targetWidth,
                targetHeight);

            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey;
            LinkedList<AtlasCacheEntry> lruList;
            Dictionary<AtlasCacheKey, InFlightDecode> inFlight;
            if (isThumbnailPool)
            {
                if (isAlphaMask)
                {
                    cacheByKey = _thumbAlphaCacheByKey;
                    lruList = _thumbAlphaLruList;
                    inFlight = _thumbAlphaInFlight;
                }
                else
                {
                    cacheByKey = _thumbCacheByKey;
                    lruList = _thumbLruList;
                    inFlight = _thumbInFlight;
                }
            }
            else if (isAlphaMask)
            {
                cacheByKey = _alphaCacheByKey;
                lruList = _alphaLruList;
                inFlight = _alphaInFlight;
            }
            else
            {
                cacheByKey = _cacheByKey;
                lruList = _lruList;
                inFlight = _inFlight;
            }

            while (true)
            {
                AtlasCacheEntry? cachedHit = null;
                InFlightDecode? flightToWait = null;
                InFlightDecode? flightToLead = null;
                long capturedGeneration = 0;
                bool bypassInFlight = false;
                List<AtlasCacheEntry>? toDispose = null;

                lock (_cacheLock)
                {
                    ref long currentBytes = ref GetPoolBytesRefLocked(isThumbnailPool, isAlphaMask);
                    PruneDeadEntriesLocked(cacheByKey, lruList, ref currentBytes, ref toDispose);

                    if (cacheByKey.TryGetValue(key, out var cached))
                    {
                        if (cached.Matches(m_Texture2D, matchByFile))
                        {
                            cached.AccessCount++;
                            if (cached.AccessCount >= 2 && !cached.IsProtected)
                            {
                                cached.IsProtected = true;
                                int maxCount = isThumbnailPool ? _maxCachedThumbAtlases : _maxCachedAtlases;
                                long configuredMaxBytes = isThumbnailPool ? _maxCachedThumbBytes : _maxCachedBytes;
                                DemoteExcessProtectedLocked(isThumbnailPool, maxCount, GetEffectiveByteBudgetLocked(configuredMaxBytes), cached);
                            }

                            if (cached.LruNode != null && cached.LruNode != lruList.First)
                            {
                                lruList.Remove(cached.LruNode);
                                lruList.AddFirst(cached.LruNode);
                            }
                            cached.LastAccessSequence = ++_accessSequence;
                            cached.AddRef();
                            cachedHit = cached;
                        }
                        else
                        {
                            RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, cached, ref toDispose);
                        }
                    }

                    if (cachedHit == null)
                    {
                        if (inFlight.TryGetValue(key, out var existingFlight))
                        {
                            if (existingFlight.Matches(m_Texture2D, matchByFile))
                            {
                                existingFlight.PendingWaiters++;
                                flightToWait = existingFlight;
                            }
                            else
                            {
                                bypassInFlight = true;
                            }
                        }
                        else
                        {
                            flightToLead = new InFlightDecode(m_Texture2D, matchByFile);
                            inFlight[key] = flightToLead;
                            capturedGeneration = _cacheGeneration;
                        }
                    }
                }

                DisposeEntries(toDispose);

                if (cachedHit != null)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Texture);
                    return new AtlasLease(cachedHit);
                }

                if (flightToWait != null)
                {
                    AtlasCacheEntry? awaited;
                    try
                    {
                        awaited = flightToWait.Completion.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        AtlasCacheEntry? disposeOnCancel = null;
                        bool retryBecauseLeaderCancelled;
                        lock (_cacheLock)
                        {
                            if (!flightToWait.IsPublished)
                            {
                                flightToWait.PendingWaiters--;
                                retryBecauseLeaderCancelled = false;
                            }
                            else
                            {
                                if (flightToWait.PublishedEntry != null && flightToWait.PublishedEntry.Release())
                                {
                                    disposeOnCancel = flightToWait.PublishedEntry;
                                }
                                retryBecauseLeaderCancelled = flightToWait.LeaderCancelled && !cancellationToken.IsCancellationRequested;
                            }
                        }
                        disposeOnCancel?.DisposeImage();
                        if (retryBecauseLeaderCancelled)
                        {
                            continue;
                        }
                        throw;
                    }

                    return awaited != null ? new AtlasLease(awaited) : default;
                }

                if (bypassInFlight)
                {
                    var directImage = DecodeAtlasImage(m_Texture2D, targetWidth, targetHeight, mipLevel, colorOptions, isThumbnailPool, cancellationToken);
                    if (directImage == null)
                    {
                        return default;
                    }

                    var directEntry = new AtlasCacheEntry(key, m_Texture2D, matchByFile, directImage, (long)directImage.Width * directImage.Height * 4L);
                    directEntry.InitializeRefCount(1);
                    return new AtlasLease(directEntry);
                }

                if (flightToLead == null)
                {
                    return default;
                }

                AtlasCacheEntry? decodedEntry = null;
                Exception? decodeException = null;
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Texture);
                try
                {
                    var decoded = DecodeAtlasImage(m_Texture2D, targetWidth, targetHeight, mipLevel, colorOptions, isThumbnailPool, cancellationToken);
                    if (decoded != null)
                    {
                        long estimatedBytes = (long)decoded.Width * decoded.Height * 4L;
                        decodedEntry = new AtlasCacheEntry(key, m_Texture2D, matchByFile, decoded, estimatedBytes);
                    }
                }
                catch (Exception ex)
                {
                    decodeException = ex;
                    throw;
                }
                finally
                {
                    List<AtlasCacheEntry>? evictedToDispose = null;
                    AtlasCacheEntry? orphanToDispose = null;
                    bool leaderCancelled = decodeException is OperationCanceledException;
                    lock (_cacheLock)
                    {
                        if (inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, flightToLead))
                        {
                            inFlight.Remove(key);
                        }

                        flightToLead.IsPublished = true;
                        flightToLead.LeaderCancelled = leaderCancelled;
                        flightToLead.PublishedEntry = decodeException == null ? decodedEntry : null;

                        if (decodedEntry != null && decodeException == null)
                        {
                            int initialRefs = flightToLead.PendingWaiters;
                            decodedEntry.InitializeRefCount(initialRefs);

                            int maxCount = isThumbnailPool ? _maxCachedThumbAtlases : _maxCachedAtlases;
                            long configuredMaxBytes = isThumbnailPool ? _maxCachedThumbBytes : _maxCachedBytes;
                            long effectiveMaxBytes = GetEffectiveByteBudgetLocked(configuredMaxBytes);

                            if (capturedGeneration == _cacheGeneration && maxCount > 0 && decodedEntry.EstimatedBytes <= effectiveMaxBytes)
                            {
                                ref long currentBytes = ref GetPoolBytesRefLocked(isThumbnailPool, isAlphaMask);
                                if (cacheByKey.TryGetValue(key, out var existing))
                                {
                                    RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, existing, ref evictedToDispose);
                                }

                                decodedEntry.AddRef();
                                decodedEntry.AccessCount = 1;
                                decodedEntry.IsProtected = false;
                                decodedEntry.LastAccessSequence = ++_accessSequence;
                                decodedEntry.LruNode = lruList.AddFirst(decodedEntry);
                                cacheByKey[key] = decodedEntry;
                                currentBytes += decodedEntry.EstimatedBytes;
                                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                                    AssetStudio.Caching.CacheCategory.Texture,
                                    null,
                                    decodedEntry.EstimatedBytes);

                                EvictCombinedOverflowLocked(isThumbnailPool, maxCount, configuredMaxBytes, ref evictedToDispose);
                            }
                            else if (initialRefs == 0)
                            {
                                orphanToDispose = decodedEntry;
                            }
                        }
                    }

                    if (leaderCancelled)
                    {
                        var cancelToken = cancellationToken.IsCancellationRequested
                            ? cancellationToken
                            : ((OperationCanceledException)decodeException!).CancellationToken;
                        flightToLead.Completion.TrySetCanceled(cancelToken);
                    }
                    else if (decodeException != null)
                    {
                        flightToLead.Completion.TrySetException(decodeException);
                        _ = flightToLead.Completion.Task.ContinueWith(
                            static t => _ = t.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }
                    else
                    {
                        flightToLead.Completion.TrySetResult(decodedEntry);
                    }

                    orphanToDispose?.DisposeImage();
                    DisposeEntries(evictedToDispose);
                }

                return decodedEntry != null ? new AtlasLease(decodedEntry) : default;
            }
        }

        private static ref long GetPoolBytesRefLocked(bool isThumbnailPool, bool isAlphaMask)
        {
            if (isThumbnailPool)
            {
                if (isAlphaMask)
                {
                    return ref _currentThumbAlphaCachedBytes;
                }

                return ref _currentThumbCachedBytes;
            }

            if (isAlphaMask)
            {
                return ref _currentAlphaCachedBytes;
            }

            return ref _currentCachedBytes;
        }

        private static long GetEffectiveByteBudgetLocked(long configuredMaxBytes)
        {
            if (configuredMaxBytes <= 0)
            {
                return 0;
            }

            var memInfo = GC.GetGCMemoryInfo();
            if (memInfo.HighMemoryLoadThresholdBytes <= 0)
            {
                return configuredMaxBytes;
            }

            double loadRatio = (double)memInfo.MemoryLoadBytes / memInfo.HighMemoryLoadThresholdBytes;
            if (loadRatio >= 0.95)
            {
                return Math.Max(1L, configuredMaxBytes / 4);
            }

            if (loadRatio >= 0.90)
            {
                return Math.Max(1L, configuredMaxBytes / 2);
            }

            return configuredMaxBytes;
        }

        private static SKBitmap? DecodeAtlasImage(
            Texture2D m_Texture2D,
            int targetWidth,
            int targetHeight,
            int mipLevel,
            TextureThumbnailColorOptions colorOptions,
            bool isThumbnailPool,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SKBitmap? originalImage;
            if (isThumbnailPool)
            {
                int effectiveMip = mipLevel;
                if (effectiveMip == 0 && targetWidth > 0 && targetHeight > 0)
                {
                    effectiveMip = Texture2DExtensions.SelectOptimalMipLevel(
                        m_Texture2D,
                        Math.Max(targetWidth, targetHeight),
                        out _,
                        out _);
                }

                originalImage = Texture2DExtensions.DecodeMipBitmapForThumbnail(
                    m_Texture2D,
                    effectiveMip,
                    colorOptions,
                    cancellationToken,
                    out _);
                if (originalImage == null && effectiveMip > 0)
                {
                    originalImage = Texture2DExtensions.DecodeMipBitmapForThumbnail(
                        m_Texture2D,
                        mipLevel: 0,
                        colorOptions,
                        cancellationToken,
                        out _);
                }
            }
            else
            {
                originalImage = m_Texture2D.ConvertToImage(
                    flip: false,
                    unpackNormalMap: colorOptions.UnpackNormalMap,
                    forceNormalMapUnpack: colorOptions.ForceNormalMapUnpack);
            }

            if (originalImage == null)
            {
                return null;
            }

            if (targetWidth > 0 && targetHeight > 0 && (originalImage.Width != targetWidth || originalImage.Height != targetHeight))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool hasAlpha = Texture2DExtensions.HasNonOpaqueAlpha(originalImage);
                    var resized = Texture2DExtensions.ResizeBitmapHighQuality(originalImage, targetWidth, targetHeight, hasAlpha);
                    originalImage.Dispose();
                    return resized;
                }
                catch
                {
                    originalImage.Dispose();
                    throw;
                }
            }

            return originalImage;
        }

        private static void ClearPoolLocked(
            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey,
            LinkedList<AtlasCacheEntry> lruList,
            ref long currentBytes,
            ref List<AtlasCacheEntry>? toDispose)
        {
            while (lruList.First != null)
            {
                RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, lruList.First.Value, ref toDispose);
            }
        }

        private static void PruneDeadEntriesLocked(
            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey,
            LinkedList<AtlasCacheEntry> lruList,
            ref long currentBytes,
            ref List<AtlasCacheEntry>? toDispose)
        {
            var node = lruList.First;
            while (node != null)
            {
                var next = node.Next;
                if (!node.Value.IsOwnerAlive)
                {
                    RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, node.Value, ref toDispose);
                }
                node = next;
            }
        }

        private static void RemoveMatchingTextureLocked(
            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey,
            LinkedList<AtlasCacheEntry> lruList,
            ref long currentBytes,
            Texture2D texture,
            ref List<AtlasCacheEntry>? toDispose)
        {
            var node = lruList.First;
            while (node != null)
            {
                var next = node.Next;
                var entry = node.Value;
                bool isDirectMatch = entry.TextureRef.TryGetTarget(out var target) && ReferenceEquals(target, texture);
                bool isFileScopedMatch = entry.FileRef != null
                    && texture.assetsFile != null
                    && entry.Key.PathId == texture.m_PathID
                    && entry.FileRef.TryGetTarget(out var entryFile)
                    && ReferenceEquals(entryFile, texture.assetsFile);
                if (isDirectMatch || isFileScopedMatch)
                {
                    RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, entry, ref toDispose);
                }
                node = next;
            }
        }

        private static void RemoveMatchingFileLocked(
            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey,
            LinkedList<AtlasCacheEntry> lruList,
            ref long currentBytes,
            SerializedFile file,
            ref List<AtlasCacheEntry>? toDispose)
        {
            var node = lruList.First;
            while (node != null)
            {
                var next = node.Next;
                var entry = node.Value;
                bool matchesFileRef = entry.FileRef != null
                    && entry.FileRef.TryGetTarget(out var entryFile)
                    && ReferenceEquals(entryFile, file);
                bool matchesTextureFile = entry.TextureRef.TryGetTarget(out var tex)
                    && ReferenceEquals(tex.assetsFile, file);
                if (matchesFileRef || matchesTextureFile)
                {
                    RemoveEntryLocked(cacheByKey, lruList, ref currentBytes, entry, ref toDispose);
                }
                node = next;
            }
        }

        private static void DemoteExcessProtectedLocked(
            bool isThumbnailPool,
            int maxCount,
            long effectiveMaxBytes,
            AtlasCacheEntry promoted)
        {
            var colorLru = isThumbnailPool ? _thumbLruList : _lruList;
            var alphaLru = isThumbnailPool ? _thumbAlphaLruList : _alphaLruList;
            int protectedCountLimit = maxCount <= 1 ? 0 : Math.Max(1, maxCount - Math.Max(1, maxCount / 4));
            long protectedByteLimit = effectiveMaxBytes <= 1 ? 0 : Math.Max(1L, effectiveMaxBytes - Math.Max(1L, effectiveMaxBytes / 4));

            while (true)
            {
                int protectedCount = 0;
                long protectedBytes = 0;
                AtlasCacheEntry? oldestProtected = null;

                CountProtectedEntriesLocked(colorLru, promoted, ref protectedCount, ref protectedBytes, ref oldestProtected);
                CountProtectedEntriesLocked(alphaLru, promoted, ref protectedCount, ref protectedBytes, ref oldestProtected);

                if ((protectedCount <= protectedCountLimit && protectedBytes <= protectedByteLimit) || oldestProtected == null)
                {
                    break;
                }

                oldestProtected.IsProtected = false;
                oldestProtected.AccessCount = 1;
            }
        }

        private static void CountProtectedEntriesLocked(
            LinkedList<AtlasCacheEntry> list,
            AtlasCacheEntry promoted,
            ref int protectedCount,
            ref long protectedBytes,
            ref AtlasCacheEntry? oldestProtected)
        {
            for (var node = list.First; node != null; node = node.Next)
            {
                var entry = node.Value;
                if (!entry.IsProtected)
                {
                    continue;
                }

                protectedCount++;
                protectedBytes += entry.EstimatedBytes;
                if (!ReferenceEquals(entry, promoted)
                    && (oldestProtected == null || entry.LastAccessSequence < oldestProtected.LastAccessSequence))
                {
                    oldestProtected = entry;
                }
            }
        }

        private static AtlasCacheEntry? FindOldestVictimLocked(LinkedList<AtlasCacheEntry> list, bool protectedOnly)
        {
            AtlasCacheEntry? victim = null;
            for (var node = list.Last; node != null; node = node.Previous)
            {
                var entry = node.Value;
                if (entry.IsProtected != protectedOnly)
                {
                    continue;
                }

                if (victim == null || entry.LastAccessSequence < victim.LastAccessSequence)
                {
                    victim = entry;
                }
            }

            return victim;
        }

        private static void EvictCombinedOverflowLocked(
            bool isThumbnailPool,
            int maxCount,
            long maxBytes,
            ref List<AtlasCacheEntry>? toDispose)
        {
            var colorCache = isThumbnailPool ? _thumbCacheByKey : _cacheByKey;
            var colorLru = isThumbnailPool ? _thumbLruList : _lruList;
            var alphaCache = isThumbnailPool ? _thumbAlphaCacheByKey : _alphaCacheByKey;
            var alphaLru = isThumbnailPool ? _thumbAlphaLruList : _alphaLruList;
            ref long colorBytes = ref _currentCachedBytes;
            ref long alphaBytes = ref _currentAlphaCachedBytes;
            if (isThumbnailPool)
            {
                colorBytes = ref _currentThumbCachedBytes;
                alphaBytes = ref _currentThumbAlphaCachedBytes;
            }

            long effectiveMaxBytes = GetEffectiveByteBudgetLocked(maxBytes);
            while (colorLru.Count + alphaLru.Count > maxCount || colorBytes + alphaBytes > effectiveMaxBytes)
            {
                AtlasCacheEntry? colorVictim = FindOldestVictimLocked(colorLru, protectedOnly: false);
                AtlasCacheEntry? alphaVictim = FindOldestVictimLocked(alphaLru, protectedOnly: false);

                if (colorVictim == null && alphaVictim == null)
                {
                    colorVictim = FindOldestVictimLocked(colorLru, protectedOnly: true);
                    alphaVictim = FindOldestVictimLocked(alphaLru, protectedOnly: true);
                }

                if (colorVictim == null && alphaVictim == null)
                {
                    break;
                }

                bool evictAlpha = colorVictim == null
                    || (alphaVictim != null && alphaVictim.LastAccessSequence < colorVictim.LastAccessSequence);
                if (evictAlpha)
                {
                    long evictedBytes = alphaVictim!.EstimatedBytes;
                    RemoveEntryLocked(alphaCache, alphaLru, ref alphaBytes, alphaVictim, ref toDispose);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(AssetStudio.Caching.CacheCategory.Texture, null, evictedBytes);
                }
                else
                {
                    long evictedBytes = colorVictim!.EstimatedBytes;
                    RemoveEntryLocked(colorCache, colorLru, ref colorBytes, colorVictim, ref toDispose);
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordEviction(AssetStudio.Caching.CacheCategory.Texture, null, evictedBytes);
                }
            }
        }

        private static void RemoveEntryLocked(
            Dictionary<AtlasCacheKey, AtlasCacheEntry> cacheByKey,
            LinkedList<AtlasCacheEntry> lruList,
            ref long currentBytes,
            AtlasCacheEntry entry,
            ref List<AtlasCacheEntry>? toDispose)
        {
            if (entry.LruNode == null)
            {
                return;
            }

            lruList.Remove(entry.LruNode);
            entry.LruNode = null;
            if (cacheByKey.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            {
                cacheByKey.Remove(entry.Key);
            }
            currentBytes = Math.Max(0L, currentBytes - entry.EstimatedBytes);
            if (entry.EstimatedBytes > 0)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(
                    AssetStudio.Caching.CacheCategory.Texture,
                    null,
                    -entry.EstimatedBytes);
            }

            if (entry.Release())
            {
                toDispose ??= new List<AtlasCacheEntry>();
                toDispose.Add(entry);
            }
        }

        private static void DisposeEntries(List<AtlasCacheEntry>? entries)
        {
            if (entries == null)
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                entries[i].DisposeImage();
            }
        }

        private readonly struct AtlasCacheKey : IEquatable<AtlasCacheKey>
        {
            public readonly string FileKey;
            public readonly long PathId;
            public readonly int ScopeIdentity;
            public readonly int Width;
            public readonly int Height;
            public readonly TextureFormat Format;
            public readonly int MipLevel;
            public readonly bool UnpackNormalMap;
            public readonly int ColorMode;
            public readonly int TargetWidth;
            public readonly int TargetHeight;

            public AtlasCacheKey(
                string? fileKey,
                long pathId,
                int scopeIdentity,
                int width,
                int height,
                TextureFormat format,
                int mipLevel,
                bool unpackNormalMap,
                int colorMode,
                int targetWidth,
                int targetHeight)
            {
                FileKey = fileKey ?? string.Empty;
                PathId = pathId;
                ScopeIdentity = scopeIdentity;
                Width = width;
                Height = height;
                Format = format;
                MipLevel = mipLevel;
                UnpackNormalMap = unpackNormalMap;
                ColorMode = colorMode;
                TargetWidth = targetWidth;
                TargetHeight = targetHeight;
            }

            public bool Equals(AtlasCacheKey other)
            {
                return PathId == other.PathId
                    && ScopeIdentity == other.ScopeIdentity
                    && Width == other.Width
                    && Height == other.Height
                    && Format == other.Format
                    && MipLevel == other.MipLevel
                    && UnpackNormalMap == other.UnpackNormalMap
                    && ColorMode == other.ColorMode
                    && TargetWidth == other.TargetWidth
                    && TargetHeight == other.TargetHeight
                    && string.Equals(FileKey, other.FileKey, StringComparison.Ordinal);
            }

            public override bool Equals(object? obj) => obj is AtlasCacheKey other && Equals(other);

            public override int GetHashCode()
            {
                var hc = new HashCode();
                hc.Add(FileKey, StringComparer.Ordinal);
                hc.Add(PathId);
                hc.Add(ScopeIdentity);
                hc.Add(Width);
                hc.Add(Height);
                hc.Add(Format);
                hc.Add(MipLevel);
                hc.Add(UnpackNormalMap);
                hc.Add(ColorMode);
                hc.Add(TargetWidth);
                hc.Add(TargetHeight);
                return hc.ToHashCode();
            }
        }

        private sealed class AtlasCacheEntry
        {
            public readonly AtlasCacheKey Key;
            public readonly WeakReference<Texture2D> TextureRef;
            public readonly WeakReference<SerializedFile>? FileRef;
            public readonly SKBitmap Image;
            public readonly long EstimatedBytes;
            public readonly object SyncRoot = new object();
            public LinkedListNode<AtlasCacheEntry>? LruNode;
            public long LastAccessSequence;
            public int AccessCount;
            public bool IsProtected;

            private int _refCount;

            public AtlasCacheEntry(AtlasCacheKey key, Texture2D texture, bool matchByFile, SKBitmap image, long estimatedBytes)
            {
                Key = key;
                TextureRef = new WeakReference<Texture2D>(texture);
                FileRef = matchByFile && texture.assetsFile != null
                    ? new WeakReference<SerializedFile>(texture.assetsFile)
                    : null;
                Image = image;
                EstimatedBytes = estimatedBytes;
            }

            public bool IsOwnerAlive => FileRef != null
                ? FileRef.TryGetTarget(out _)
                : TextureRef.TryGetTarget(out _);

            public bool Matches(Texture2D texture, bool matchByFile)
            {
                if (matchByFile && FileRef != null)
                {
                    return FileRef.TryGetTarget(out var file) && ReferenceEquals(file, texture.assetsFile);
                }

                return TextureRef.TryGetTarget(out var target) && ReferenceEquals(target, texture);
            }

            public void InitializeRefCount(int initialCount)
            {
                Volatile.Write(ref _refCount, initialCount);
            }

            public void AddRef()
            {
                Interlocked.Increment(ref _refCount);
            }

            public bool Release()
            {
                return Interlocked.Decrement(ref _refCount) == 0;
            }

            public void DisposeImage()
            {
                Image.Dispose();
            }
        }

        private sealed class InFlightDecode
        {
            public readonly WeakReference<Texture2D> TextureRef;
            public readonly WeakReference<SerializedFile>? FileRef;
            public readonly TaskCompletionSource<AtlasCacheEntry?> Completion = new TaskCompletionSource<AtlasCacheEntry?>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int PendingWaiters = 1;
            public bool IsPublished;
            public bool LeaderCancelled;
            public AtlasCacheEntry? PublishedEntry;

            public InFlightDecode(Texture2D texture, bool matchByFile)
            {
                TextureRef = new WeakReference<Texture2D>(texture);
                FileRef = matchByFile && texture.assetsFile != null
                    ? new WeakReference<SerializedFile>(texture.assetsFile)
                    : null;
            }

            public bool Matches(Texture2D texture, bool matchByFile)
            {
                if (matchByFile && FileRef != null)
                {
                    return FileRef.TryGetTarget(out var file) && ReferenceEquals(file, texture.assetsFile);
                }

                return TextureRef.TryGetTarget(out var target) && ReferenceEquals(target, texture);
            }
        }

        private readonly struct AtlasLease : IDisposable
        {
            public readonly AtlasCacheEntry? Entry;

            public AtlasLease(AtlasCacheEntry? entry)
            {
                Entry = entry;
            }

            public void Dispose()
            {
                if (Entry != null && Entry.Release())
                {
                    Entry.DisposeImage();
                }
            }
        }

        private static int GetSplitAlphaChannelIndex(TextureFormat format)
        {
            return format switch
            {
                TextureFormat.Alpha8 or
                TextureFormat.RGBA32 or
                TextureFormat.ARGB32 or
                TextureFormat.BGRA32 or
                TextureFormat.RGBA4444 or
                TextureFormat.ARGB4444 or
                TextureFormat.RGBA64 or
                TextureFormat.RGBAHalf or
                TextureFormat.RGBAFloat or
                TextureFormat.ARGBFloat or
                TextureFormat.DXT3 or
                TextureFormat.DXT5 or
                TextureFormat.DXT5Crunched or
                TextureFormat.BC7 or
                TextureFormat.ETC2_RGBA1 or
                TextureFormat.ETC2_RGBA8 or
                TextureFormat.ETC2_RGBA8Crunched or
                TextureFormat.ETC_RGBA8_3DS or
                TextureFormat.ATC_RGBA8 or
                TextureFormat.PVRTC_RGBA2 or
                TextureFormat.PVRTC_RGBA4 or
                TextureFormat.ASTC_RGBA_4x4 or
                TextureFormat.ASTC_RGBA_5x5 or
                TextureFormat.ASTC_RGBA_6x6 or
                TextureFormat.ASTC_RGBA_8x8 or
                TextureFormat.ASTC_RGBA_10x10 or
                TextureFormat.ASTC_RGBA_12x12 => 3,
                _ => 2
            };
        }

        private static void ApplyAlphaTexture(
            SKBitmap spriteImage,
            Texture2D alphaTexture,
            int atlasWidth,
            int atlasHeight,
            SKRectI rect,
            bool isThumbnailPool,
            CancellationToken cancellationToken)
        {
            if (spriteImage.Width <= 0 || spriteImage.Height <= 0 || atlasWidth <= 0 || atlasHeight <= 0)
            {
                return;
            }

            using var alphaLease = AcquireAtlasLease(
                alphaTexture,
                atlasWidth,
                atlasHeight,
                mipLevel: 0,
                colorOptions: SplitAlphaMaskColorOptions,
                isThumbnailPool: isThumbnailPool,
                isAlphaMask: true,
                cancellationToken: cancellationToken);
            if (alphaLease.Entry == null)
            {
                return;
            }

            int alphaChannelIndex = GetSplitAlphaChannelIndex(alphaTexture.m_TextureFormat);
            lock (alphaLease.Entry.SyncRoot)
            {
                var alphaImage = alphaLease.Entry.Image;
                if (rect.Left < 0 || rect.Top < 0 || rect.Left >= alphaImage.Width || rect.Top >= alphaImage.Height)
                {
                    return;
                }

                int copyWidth = Math.Min(spriteImage.Width, Math.Min(rect.Width, alphaImage.Width - rect.Left));
                int copyHeight = Math.Min(spriteImage.Height, Math.Min(rect.Height, alphaImage.Height - rect.Top));
                if (copyWidth <= 0 || copyHeight <= 0)
                {
                    return;
                }

                var alphaPixels = alphaImage.GetPixelSpan();
                var dstPixels = spriteImage.GetWritablePixelSpan();
                int alphaRowBytes = alphaImage.RowBytes;
                int dstRowBytes = spriteImage.RowBytes;
                int alphaXBytes = rect.Left * 4;
                int rowCopyBytes = copyWidth * 4;

                for (int y = 0; y < copyHeight; y++)
                {
                    var alphaRow = alphaPixels.Slice((rect.Top + y) * alphaRowBytes + alphaXBytes, rowCopyBytes);
                    var dstRow = dstPixels.Slice(y * dstRowBytes, rowCopyBytes);
                    TextureSimdKernels.ApplyAlphaChannelFromBgra(alphaRow, dstRow, alphaChannelIndex);
                }

                GC.KeepAlive(alphaImage);
                GC.KeepAlive(spriteImage);
            }
        }

        public static Vector2[][] GetTriangles(SpriteRenderData m_RD, int[]? version = null)
        {
            if (m_RD.vertices != null && m_RD.indices != null) //5.6 down
            {
                var vertices = m_RD.vertices.Select(x => (Vector2)x.pos).ToArray();
                var triangleCount = m_RD.indices.Length / 3;
                var triangles = new List<Vector2[]>(triangleCount);
                for (int i = 0; i < triangleCount; i++)
                {
                    var first = m_RD.indices[i * 3];
                    var second = m_RD.indices[i * 3 + 1];
                    var third = m_RD.indices[i * 3 + 2];
                    if (first < vertices.Length && second < vertices.Length && third < vertices.Length)
                    {
                        triangles.Add(new[] { vertices[first], vertices[second], vertices[third] });
                    }
                }
                return triangles.ToArray();
            }
            else if (m_RD.m_VertexData != null && m_RD.m_IndexBuffer != null && m_RD.m_SubMeshes != null) //5.6 and up
            {
                var m_VertexData = m_RD.m_VertexData;
                if (m_VertexData.m_Channels == null || m_VertexData.m_Channels.Length == 0
                    || m_VertexData.m_Streams == null || m_VertexData.m_DataSize == null)
                {
                    return Array.Empty<Vector2[]>();
                }

                var m_Channel = m_VertexData.m_Channels[0]; //kShaderChannelVertex
                if (m_Channel.dimension == 0 || m_Channel.stream >= m_VertexData.m_Streams.Length)
                {
                    return Array.Empty<Vector2[]>();
                }

                var m_Stream = m_VertexData.m_Streams[m_Channel.stream];
                var vertexFormat = ResolveVertexFormat(m_Channel.format, version);
                int componentSize = (int)MeshHelper.GetFormatSize(vertexFormat);
                uint stride = m_Stream.stride;
                if (stride == 0)
                {
                    stride = ComputeFallbackStreamStride(m_VertexData.m_Channels, m_Channel.stream, version);
                    if (stride == 0)
                    {
                        stride = (uint)(componentSize * Math.Max(2, (int)m_Channel.dimension));
                    }
                }

                long totalIndexCount = 0;
                foreach (var sm in m_RD.m_SubMeshes)
                {
                    totalIndexCount += sm.indexCount;
                }

                bool use32BitIndices = m_VertexData.m_VertexCount > ushort.MaxValue
                    || (totalIndexCount > 0
                        && m_RD.m_IndexBuffer.Length >= totalIndexCount * 4L
                        && m_RD.m_SubMeshes.All(sm => (long)sm.firstByte + (long)sm.indexCount * 4L <= m_RD.m_IndexBuffer.Length));
                int indexSize = use32BitIndices ? 4 : 2;

                var triangles = new List<Vector2[]>();
                ReadOnlySpan<byte> vertexBytes = m_VertexData.m_DataSize;
                ReadOnlySpan<byte> indexBytes = m_RD.m_IndexBuffer;

                foreach (var subMesh in m_RD.m_SubMeshes)
                {
                    if (subMesh.vertexCount == 0 || subMesh.indexCount < 3)
                    {
                        continue;
                    }

                    var vertices = new Vector2[subMesh.vertexCount];
                    for (uint v = 0; v < subMesh.vertexCount; v++)
                    {
                        long posOffset = m_Stream.offset + ((long)subMesh.firstVertex + v) * stride + m_Channel.offset;
                        if (posOffset < 0 || posOffset + componentSize * 2L > vertexBytes.Length)
                        {
                            break;
                        }

                        var elemSpan = vertexBytes.Slice((int)posOffset);
                        float x = ReadVertexComponent(elemSpan, 0, vertexFormat);
                        float y = ReadVertexComponent(elemSpan, componentSize, vertexFormat);
                        vertices[v] = new Vector2(x, y);
                    }

                    var triangleCount = subMesh.indexCount / 3u;
                    for (uint i = 0; i < triangleCount; i++)
                    {
                        long idxOffset = (long)subMesh.firstByte + (long)i * 3L * indexSize;
                        if (idxOffset < 0 || idxOffset + 3L * indexSize > indexBytes.Length)
                        {
                            break;
                        }

                        uint raw0, raw1, raw2;
                        if (use32BitIndices)
                        {
                            raw0 = BinaryPrimitives.ReadUInt32LittleEndian(indexBytes.Slice((int)idxOffset, 4));
                            raw1 = BinaryPrimitives.ReadUInt32LittleEndian(indexBytes.Slice((int)idxOffset + 4, 4));
                            raw2 = BinaryPrimitives.ReadUInt32LittleEndian(indexBytes.Slice((int)idxOffset + 8, 4));
                        }
                        else
                        {
                            raw0 = BinaryPrimitives.ReadUInt16LittleEndian(indexBytes.Slice((int)idxOffset, 2));
                            raw1 = BinaryPrimitives.ReadUInt16LittleEndian(indexBytes.Slice((int)idxOffset + 2, 2));
                            raw2 = BinaryPrimitives.ReadUInt16LittleEndian(indexBytes.Slice((int)idxOffset + 4, 2));
                        }

                        long first = (long)raw0 + subMesh.baseVertex - subMesh.firstVertex;
                        long second = (long)raw1 + subMesh.baseVertex - subMesh.firstVertex;
                        long third = (long)raw2 + subMesh.baseVertex - subMesh.firstVertex;

                        if ((ulong)first < (ulong)vertices.Length
                            && (ulong)second < (ulong)vertices.Length
                            && (ulong)third < (ulong)vertices.Length)
                        {
                            triangles.Add(new[] { vertices[first], vertices[second], vertices[third] });
                        }
                    }
                }
                return triangles.ToArray();
            }

            return Array.Empty<Vector2[]>();
        }

        private static MeshHelper.VertexFormat ResolveVertexFormat(byte format, int[]? version)
        {
            try
            {
                if (version != null && version.Length > 0)
                {
                    return MeshHelper.ToVertexFormat(format, version);
                }

                if (Enum.IsDefined(typeof(MeshHelper.VertexFormat), (int)format))
                {
                    return (MeshHelper.VertexFormat)format;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            return MeshHelper.VertexFormat.Float;
        }

        private static uint ComputeFallbackStreamStride(ChannelInfo[] channels, byte streamIndex, int[]? version)
        {
            uint maxEnd = 0;
            for (int i = 0; i < channels.Length; i++)
            {
                var ch = channels[i];
                if (ch.stream == streamIndex && ch.dimension > 0)
                {
                    var fmt = ResolveVertexFormat(ch.format, version);
                    uint end = ch.offset + MeshHelper.GetFormatSize(fmt) * ch.dimension;
                    if (end > maxEnd)
                    {
                        maxEnd = end;
                    }
                }
            }
            return maxEnd;
        }

        private static float ReadVertexComponent(ReadOnlySpan<byte> data, int byteOffset, MeshHelper.VertexFormat format)
        {
            var slice = data.Slice(byteOffset);
            return format switch
            {
                MeshHelper.VertexFormat.Float => BinaryPrimitives.ReadSingleLittleEndian(slice),
                MeshHelper.VertexFormat.Float16 => (float)BinaryPrimitives.ReadHalfLittleEndian(slice),
                MeshHelper.VertexFormat.UNorm8 => slice[0] / 255f,
                MeshHelper.VertexFormat.SNorm8 => Math.Max((sbyte)slice[0] / 127f, -1f),
                MeshHelper.VertexFormat.UNorm16 => BinaryPrimitives.ReadUInt16LittleEndian(slice) / 65535f,
                MeshHelper.VertexFormat.SNorm16 => Math.Max(BinaryPrimitives.ReadInt16LittleEndian(slice) / 32767f, -1f),
                MeshHelper.VertexFormat.UInt8 => slice[0],
                MeshHelper.VertexFormat.SInt8 => (sbyte)slice[0],
                MeshHelper.VertexFormat.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(slice),
                MeshHelper.VertexFormat.SInt16 => BinaryPrimitives.ReadInt16LittleEndian(slice),
                MeshHelper.VertexFormat.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(slice),
                MeshHelper.VertexFormat.SInt32 => BinaryPrimitives.ReadInt32LittleEndian(slice),
                _ => BinaryPrimitives.ReadSingleLittleEndian(slice)
            };
        }
    }
}
