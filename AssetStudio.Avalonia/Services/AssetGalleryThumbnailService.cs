#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Models;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public sealed record AssetGalleryThumbnailResult(
    byte[]? PngBytes,
    string Subtitle,
    string? SwatchHex);

public sealed record ThumbnailDecodedPayload(
    ThumbnailMetadataEntry Metadata,
    byte[]? BgraPixels,
    int Width,
    int Height,
    byte[]? CompressedPngBytes,
    ThumbnailCacheKey? SharedSourceKey = null,
    string? SharedSourceAssetUniqueId = null,
    string? SharedSourceFileKey = null);

/// <summary>
/// Strictly bounded LRU thumbnail cache and on-demand decoder for the Asset List visual gallery.
/// Keeps encoded tiny PNG bytes capped at <see cref="Capacity"/> so memory stays bounded regardless of project size.
/// </summary>
public sealed class AssetGalleryThumbnailCache
{
    public const int DefaultMaxPngEntries = 192;
    public const int DefaultThumbnailSide = 96;

    private readonly object _gate = new();
    private int _maxEntries;
    private readonly Dictionary<string, LinkedListNode<(string Key, AssetGalleryThumbnailResult Value)>> _map;
    private readonly LinkedList<(string Key, AssetGalleryThumbnailResult Value)> _lru = new();

    private long _hits;
    private long _misses;
    private long _evictions;

    public AssetGalleryThumbnailCache(int maxEntries = DefaultMaxPngEntries)
    {
        _maxEntries = Math.Max(8, maxEntries);
        _map = new Dictionary<string, LinkedListNode<(string, AssetGalleryThumbnailResult)>>(_maxEntries, StringComparer.Ordinal);
    }

    public int Count
    {
        get { lock (_gate) { return _map.Count; } }
    }

    public int Capacity
    {
        get { lock (_gate) { return _maxEntries; } }
    }

    public void SetCapacity(int maxEntries)
    {
        int nextCapacity = Math.Max(8, maxEntries);
        int evicted;
        lock (_gate)
        {
            _maxEntries = nextCapacity;
            evicted = TrimToCountLocked(_maxEntries).EvictedCount;
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictions, evicted);
        }
    }

    public static int ComputeAdaptiveCapacity(
        int visibleRows,
        int columnsPerRow,
        long thumbnailBudgetBytes = 0,
        int thumbnailSide = DefaultThumbnailSide)
    {
        long visibleCards = (long)Math.Max(1, visibleRows) * Math.Max(1, columnsPerRow);
        long targetEntries = Math.Max(64L, visibleCards * 3L);

        if (thumbnailBudgetBytes > 0)
        {
            long estimatedEntryBytes = Math.Max(2048L, ((long)thumbnailSide * thumbnailSide) / 2L);
            long budgetEntries = Math.Max(16L, thumbnailBudgetBytes / estimatedEntryBytes);
            targetEntries = Math.Min(targetEntries, budgetEntries);
        }

        return (int)Math.Clamp(targetEntries, 8L, int.MaxValue);
    }

    public long Hits => Volatile.Read(ref _hits);
    public long Misses => Volatile.Read(ref _misses);
    public long Evictions => Volatile.Read(ref _evictions);

    public bool TryGet(string key, out AssetGalleryThumbnailResult result)
    {
        if (string.IsNullOrEmpty(key))
        {
            result = default!;
            return false;
        }

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                Interlocked.Increment(ref _hits);
                result = node.Value.Value;
                return true;
            }
        }

        Interlocked.Increment(ref _misses);
        result = default!;
        return false;
    }

    public void Put(string key, AssetGalleryThumbnailResult value)
    {
        if (string.IsNullOrEmpty(key) || value == null)
        {
            return;
        }

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            if (_map.Count >= _maxEntries && _lru.Last != null)
            {
                var victim = _lru.Last;
                _lru.RemoveLast();
                _map.Remove(victim.Value.Key);
                Interlocked.Increment(ref _evictions);
            }

            var added = new LinkedListNode<(string, AssetGalleryThumbnailResult)>((key, value));
            _lru.AddFirst(added);
            _map[key] = added;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    public int TrimToCount(int maxEntries) =>
        TrimToCountCore(maxEntries).EvictedCount;

    public int TrimToFraction(double retentionFactor) =>
        TrimToFractionCore(retentionFactor).EvictedCount;

    public int ClearAll() =>
        ClearAllCore().EvictedCount;

    public IMemoryRecoveryParticipant CreateRecoveryParticipant(string name = "AssetGalleryThumbnailCache")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new ThumbnailCacheRecoveryParticipant(this, name);
    }

    private (int EvictedCount, long ReclaimedBytes) TrimToCountCore(int maxEntries)
    {
        if (maxEntries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Maximum thumbnail entry count cannot be negative.");
        }

        (int evicted, long reclaimedBytes) result;
        lock (_gate)
        {
            result = TrimToCountLocked(maxEntries);
        }

        if (result.evicted > 0)
        {
            Interlocked.Add(ref _evictions, result.evicted);
        }

        return result;
    }

    private (int EvictedCount, long ReclaimedBytes) TrimToFractionCore(double retentionFactor)
    {
        if (!double.IsFinite(retentionFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(retentionFactor), retentionFactor, "Retention factor must be finite.");
        }

        double clamped = Math.Clamp(retentionFactor, 0.0, 1.0);
        if (clamped >= 1.0)
        {
            return (0, 0L);
        }

        (int evicted, long reclaimedBytes) result;
        lock (_gate)
        {
            int targetCount = clamped <= 0.0 ? 0 : (int)Math.Floor(_map.Count * clamped);
            result = TrimToCountLocked(targetCount);
        }

        if (result.evicted > 0)
        {
            Interlocked.Add(ref _evictions, result.evicted);
        }

        return result;
    }

    private (int EvictedCount, long ReclaimedBytes) TrimToCountLocked(int maxEntries)
    {
        int evicted = 0;
        long reclaimedBytes = 0L;
        while (_map.Count > maxEntries && _lru.Last != null)
        {
            var victim = _lru.Last;
            _lru.RemoveLast();
            _map.Remove(victim.Value.Key);
            reclaimedBytes = SaturatingAdd(reclaimedBytes, EstimateEntryBytes(victim.Value.Value));
            evicted++;
        }

        return (evicted, reclaimedBytes);
    }

    private (int EvictedCount, long ReclaimedBytes) ClearAllCore()
    {
        int evicted = 0;
        long reclaimedBytes = 0L;
        lock (_gate)
        {
            for (var node = _lru.First; node != null; node = node.Next)
            {
                reclaimedBytes = SaturatingAdd(reclaimedBytes, EstimateEntryBytes(node.Value.Value));
                evicted++;
            }

            _map.Clear();
            _lru.Clear();
        }

        if (evicted > 0)
        {
            Interlocked.Add(ref _evictions, evicted);
        }

        return (evicted, reclaimedBytes);
    }

    private static long EstimateEntryBytes(AssetGalleryThumbnailResult value) =>
        value.PngBytes?.LongLength ?? 0L;

    internal static long SaturatingAdd(long current, long delta) =>
        delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

    private sealed class ThumbnailCacheRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly AssetGalleryThumbnailCache _cache;

        public ThumbnailCacheRecoveryParticipant(AssetGalleryThumbnailCache cache, string name)
        {
            _cache = cache;
            Name = name;
        }

        public string Name { get; }
        public MemoryBudgetCategory Category => MemoryBudgetCategory.Thumbnails;
        public ResourcePriority Priority => ResourcePriority.Prefetch;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.ReleaseOffViewportThumbnails | MemoryRecoveryAction.ShrinkUnusedCaches;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.PressureLevel == MemoryPressureLevel.Critical && context.CacheRetentionFactor <= 0.0)
            {
                var (clearedCount, clearedBytes) = _cache.ClearAllCore();
                return new MemoryRecoveryResult(clearedBytes, clearedCount, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            double factor = double.IsFinite(context.CacheRetentionFactor)
                ? Math.Clamp(context.CacheRetentionFactor, 0.0, 1.0)
                : 1.0;
            var (evicted, reclaimed) = _cache.TrimToFractionCore(factor);
            return new MemoryRecoveryResult(reclaimed, evicted, SkippedPinnedItems: 0, SpilledToDisk: false);
        }
    }

    public static bool SupportsVisualThumbnail(ClassIDType type) =>
        type is ClassIDType.Texture2D or ClassIDType.Sprite or ClassIDType.Material;

    public static (string Badge, string AccentHex) GetTypeVisualBadge(ClassIDType type) => type switch
    {
        ClassIDType.Texture2D => ("TEX", "#2E7D9E"),
        ClassIDType.Sprite => ("SPR", "#388E6C"),
        ClassIDType.SpriteAtlas => ("ATL", "#2D7A5E"),
        ClassIDType.Material => ("MAT", "#9B59B6"),
        ClassIDType.Shader or ClassIDType.ComputeShader => ("SHDR", "#7D4C9E"),
        ClassIDType.Mesh => ("MESH", "#3B6EA5"),
        ClassIDType.AnimationClip or ClassIDType.Animator or ClassIDType.AnimatorController => ("ANIM", "#C06C2B"),
        ClassIDType.Avatar => ("RIG", "#B85C38"),
        ClassIDType.AudioClip => ("SFX", "#2E8B57"),
        ClassIDType.VideoClip => ("VID", "#B03A48"),
        ClassIDType.Font => ("FONT", "#6E7F91"),
        ClassIDType.TextAsset => ("TXT", "#5C768D"),
        ClassIDType.MonoScript or ClassIDType.MonoBehaviour => ("C#", "#4A7C59"),
        ClassIDType.GameObject => ("OBJ", "#4E6E8E"),
        ClassIDType.Cubemap or ClassIDType.RenderTexture => ("CUBE", "#2F6F8F"),
        _ => (ShortTypeTag(type), "#566170")
    };

    public static AssetGalleryThumbnailResult DecodeForObject(
        AssetStudio.Object? obj,
        int maxSide = DefaultThumbnailSide,
        CancellationToken cancellationToken = default)
    {
        if (obj == null)
        {
            return new AssetGalleryThumbnailResult(null, string.Empty, null);
        }

        cancellationToken.ThrowIfCancellationRequested();

        switch (obj)
        {
            case Texture2D tex:
            {
                var (bitmap, res) = AssetVisualReferencesService.DecodeThumbnailBitmap(
                    tex,
                    Math.Max(1, maxSide),
                    TextureThumbnailColorOptions.Default,
                    out _,
                    cancellationToken);
                byte[]? png = null;
                if (bitmap != null)
                {
                    using (bitmap)
                    {
                        png = ImageExtensions.EncodeFastPng(bitmap);
                    }
                }

                var fmt = tex.m_TextureFormat.ToString();
                var sub = !string.IsNullOrEmpty(res) ? $"{res} • {fmt}" : fmt;
                return new AssetGalleryThumbnailResult(png, sub, null);
            }

            case Sprite sprite:
            {
                int w = Math.Max(0, (int)Math.Round(sprite.m_Rect.width));
                int h = Math.Max(0, (int)Math.Round(sprite.m_Rect.height));
                string sub = w > 0 && h > 0 ? $"{w}×{h} • Sprite" : "Sprite";
                byte[]? png = DecodeSpriteThumbnailPng(sprite, maxSide, cancellationToken);
                return new AssetGalleryThumbnailResult(png, sub, null);
            }

            case Material mat:
                return DecodeMaterialThumbnail(mat, maxSide, cancellationToken);

            default:
                return new AssetGalleryThumbnailResult(null, string.Empty, null);
        }
    }

    public static ThumbnailDecodedPayload DecodeThumbnailPayload(
        AssetStudio.Object? obj,
        ThumbnailCacheKey key,
        CancellationToken cancellationToken = default) =>
        DecodeThumbnailPayload(obj, key, store: null, cancellationToken);

    public static ThumbnailDecodedPayload DecodeThumbnailPayload(
        AssetStudio.Object? obj,
        ThumbnailCacheKey key,
        MultiLevelThumbnailStore? store,
        CancellationToken cancellationToken = default,
        Func<SerializedFile?, string>? sourceFingerprintResolver = null)
    {
        if (obj == null)
        {
            return new ThumbnailDecodedPayload(
                new ThumbnailMetadataEntry(
                    AssetRevision: key.AssetRevision,
                    SourceFingerprint: key.SourceFingerprint,
                    DecoderVersion: key.DecoderVersion),
                BgraPixels: null,
                Width: 0,
                Height: 0,
                CompressedPngBytes: null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var colorOptions = ToColorOptions(key.ColorFlags);
        int side = Math.Max(1, key.TargetSideBucket);

        switch (obj)
        {
            case Texture2D tex:
                return DecodeTexturePayload(tex, key, side, colorOptions, cancellationToken);

            case Sprite sprite:
                return DecodeSpritePayload(sprite, key, side, colorOptions, store, cancellationToken);

            case Material mat:
                return DecodeMaterialPayload(mat, key, side, colorOptions, store, sourceFingerprintResolver, cancellationToken);

            default:
                return new ThumbnailDecodedPayload(
                    new ThumbnailMetadataEntry(
                        AssetRevision: key.AssetRevision,
                        SourceFingerprint: key.SourceFingerprint,
                        DecoderVersion: key.DecoderVersion),
                    BgraPixels: null,
                    Width: 0,
                    Height: 0,
                    CompressedPngBytes: null);
        }
    }

    public static byte[]? EncodeBgraToFastPng(byte[]? bgraPixels, int width, int height)
    {
        if (bgraPixels == null || width <= 0 || height <= 0)
        {
            return null;
        }

        long expectedBytes = (long)width * height * 4L;
        if (expectedBytes <= 0 || bgraPixels.Length < expectedBytes)
        {
            return null;
        }

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        var dstSpan = bitmap.GetWritablePixelSpan();
        int rowBytes = width * 4;
        if (bitmap.RowBytes == rowBytes && dstSpan.Length >= (int)expectedBytes)
        {
            bgraPixels.AsSpan(0, (int)expectedBytes).CopyTo(dstSpan);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                bgraPixels.AsSpan(y * rowBytes, rowBytes).CopyTo(dstSpan.Slice(y * bitmap.RowBytes, rowBytes));
            }
        }

        GC.KeepAlive(bitmap);
        return ImageExtensions.EncodeFastPng(bitmap);
    }

    internal static TextureThumbnailColorOptions ToColorOptions(ThumbnailColorFlags flags)
    {
        if (flags == ThumbnailColorFlags.None)
        {
            return TextureThumbnailColorOptions.Default;
        }

        byte channelMask = 0;
        if ((flags & ThumbnailColorFlags.ChannelR) != 0) channelMask |= 0x01;
        if ((flags & ThumbnailColorFlags.ChannelG) != 0) channelMask |= 0x02;
        if ((flags & ThumbnailColorFlags.ChannelB) != 0) channelMask |= 0x04;
        if ((flags & ThumbnailColorFlags.ChannelA) != 0) channelMask |= 0x08;
        if (channelMask == 0) channelMask = 0x0F;

        return new TextureThumbnailColorOptions(
            UnpackNormalMap: (flags & ThumbnailColorFlags.UnpackNormalMap) != 0,
            ForceNormalMapUnpack: (flags & ThumbnailColorFlags.ForceNormalMapUnpack) != 0,
            ApplyHdrToneMapping: (flags & ThumbnailColorFlags.HdrToneMap) != 0,
            ConvertLinearToSrgb: false,
            ExpandSingleChannelGrayscale: (flags & ThumbnailColorFlags.SingleChannelGrayscale) != 0,
            ChannelMask: channelMask);
    }

    private static ThumbnailDecodedPayload DecodeTexturePayload(
        Texture2D tex,
        ThumbnailCacheKey key,
        int side,
        TextureThumbnailColorOptions colorOptions,
        CancellationToken cancellationToken)
    {
        bool flip = (key.TransformFlags & ThumbnailTransformFlags.FlipY) != 0
            || key.TransformFlags == ThumbnailTransformFlags.None;
        var fmt = tex.m_TextureFormat.ToString();
        string res = tex.m_Width > 0 && tex.m_Height > 0 ? $"{tex.m_Width}×{tex.m_Height}" : string.Empty;
        string sub = !string.IsNullOrEmpty(res) ? $"{res} • {fmt}" : fmt;

        SKBitmap? bitmap = null;
        TextureThumbnailDecodeInfo decodeInfo = default;
        try
        {
            if (tex.m_Width > 0 && tex.m_Height > 0)
            {
                bitmap = tex.ConvertToThumbnailImage(side, flip, colorOptions, out decodeInfo, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            bitmap = null;
        }

        byte[]? bgra = null;
        int outW = 0;
        int outH = 0;
        if (bitmap != null)
        {
            using (bitmap)
            {
                bgra = ExtractBgraPixels(bitmap, out outW, out outH);
            }
        }

        var metadata = new ThumbnailMetadataEntry(
            SourceWidth: decodeInfo.SourceWidth > 0 ? decodeInfo.SourceWidth : Math.Max(0, tex.m_Width),
            SourceHeight: decodeInfo.SourceHeight > 0 ? decodeInfo.SourceHeight : Math.Max(0, tex.m_Height),
            DecodedWidth: outW,
            DecodedHeight: outH,
            TextureFormat: (int)tex.m_TextureFormat,
            MipCount: decodeInfo.TotalMipCount > 0 ? decodeInfo.TotalMipCount : Math.Max(0, tex.m_MipCount),
            SelectedMipLevel: decodeInfo.SelectedMipLevel,
            HasAlpha: decodeInfo.HasAlpha,
            ColorSpace: decodeInfo.ColorSpace,
            Subtitle: sub,
            SwatchHex: string.Empty,
            AtlasSourceKey: string.Empty,
            AssetRevision: key.AssetRevision,
            SourceFingerprint: key.SourceFingerprint,
            DecoderVersion: key.DecoderVersion);

        return new ThumbnailDecodedPayload(metadata, bgra, outW, outH, CompressedPngBytes: null);
    }

    private static ThumbnailDecodedPayload DecodeSpritePayload(
        Sprite sprite,
        ThumbnailCacheKey key,
        int side,
        TextureThumbnailColorOptions colorOptions,
        MultiLevelThumbnailStore? store,
        CancellationToken cancellationToken)
    {
        int rectW = Math.Max(0, (int)Math.Round(sprite.m_Rect.width));
        int rectH = Math.Max(0, (int)Math.Round(sprite.m_Rect.height));
        string sub = rectW > 0 && rectH > 0 ? $"{rectW}×{rectH} • Sprite" : "Sprite";

        string atlasUid = string.Empty;
        try
        {
            if (sprite.m_RD?.texture != null
                && !sprite.m_RD.texture.IsNull
                && sprite.m_RD.texture.TryGet(out var atlasTex)
                && atlasTex != null)
            {
                atlasUid = BuildObjectUniqueId(atlasTex);
                if (!string.IsNullOrEmpty(atlasUid) && !string.IsNullOrEmpty(key.AssetUniqueId))
                {
                    store?.RegisterAssetDependency(key.AssetUniqueId, atlasUid);
                }
            }

            if (sprite.m_RD?.alphaTexture != null
                && !sprite.m_RD.alphaTexture.IsNull
                && sprite.m_RD.alphaTexture.TryGet(out var alphaTex)
                && alphaTex != null)
            {
                string alphaUid = BuildObjectUniqueId(alphaTex);
                if (!string.IsNullOrEmpty(alphaUid) && !string.IsNullOrEmpty(key.AssetUniqueId))
                {
                    store?.RegisterAssetDependency(key.AssetUniqueId, alphaUid);
                }
            }

            if (sprite.m_SpriteAtlas != null
                && !sprite.m_SpriteAtlas.IsNull
                && sprite.m_SpriteAtlas.TryGet(out var spriteAtlas)
                && spriteAtlas != null)
            {
                string spriteAtlasUid = BuildObjectUniqueId(spriteAtlas);
                if (string.IsNullOrEmpty(atlasUid))
                {
                    atlasUid = spriteAtlasUid;
                }

                if (!string.IsNullOrEmpty(spriteAtlasUid) && !string.IsNullOrEmpty(key.AssetUniqueId))
                {
                    store?.RegisterAssetDependency(key.AssetUniqueId, spriteAtlasUid);
                }
            }
        }
        catch
        {
        }

        SKBitmap? bitmap = null;
        TextureThumbnailDecodeInfo decodeInfo = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            bitmap = sprite.GetThumbnailImage(side, colorOptions, out decodeInfo, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            bitmap = null;
        }

        byte[]? bgra = null;
        int outW = 0;
        int outH = 0;
        if (bitmap != null)
        {
            using (bitmap)
            {
                bgra = ExtractBgraPixels(bitmap, out outW, out outH);
            }
        }

        var metadata = new ThumbnailMetadataEntry(
            SourceWidth: decodeInfo.SourceWidth > 0 ? decodeInfo.SourceWidth : rectW,
            SourceHeight: decodeInfo.SourceHeight > 0 ? decodeInfo.SourceHeight : rectH,
            DecodedWidth: outW,
            DecodedHeight: outH,
            TextureFormat: 0,
            MipCount: decodeInfo.TotalMipCount,
            SelectedMipLevel: decodeInfo.SelectedMipLevel,
            HasAlpha: decodeInfo.HasAlpha,
            ColorSpace: decodeInfo.ColorSpace,
            Subtitle: sub,
            SwatchHex: string.Empty,
            AtlasSourceKey: atlasUid,
            AssetRevision: key.AssetRevision,
            SourceFingerprint: key.SourceFingerprint,
            DecoderVersion: key.DecoderVersion);

        return new ThumbnailDecodedPayload(metadata, bgra, outW, outH, CompressedPngBytes: null);
    }

    private static ThumbnailDecodedPayload DecodeMaterialPayload(
        Material mat,
        ThumbnailCacheKey key,
        int side,
        TextureThumbnailColorOptions colorOptions,
        MultiLevelThumbnailStore? store,
        Func<SerializedFile?, string>? sourceFingerprintResolver,
        CancellationToken cancellationToken)
    {
        try
        {
            var pbr = MaterialPbrApproximationResolver.Resolve(mat);
            string swatchHex = FormatColorHex(pbr.BaseColor.X, pbr.BaseColor.Y, pbr.BaseColor.Z);
            string shaderShort = string.IsNullOrWhiteSpace(pbr.ShaderName)
                ? "Material"
                : Path.GetFileName(pbr.ShaderName.Replace('\\', '/'));

            Texture2D? tex2d = null;
            var mainProp = pbr.BaseColorSlot?.PropertyName;
            if (!string.IsNullOrWhiteSpace(mainProp) && mat.m_SavedProperties?.m_TexEnvs != null)
            {
                foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                {
                    if (string.Equals(kv.Key, mainProp, StringComparison.Ordinal)
                        && kv.Value?.m_Texture != null
                        && !kv.Value.m_Texture.IsNull
                        && kv.Value.m_Texture.TryGet(out var texObj)
                        && texObj is Texture2D resolvedTex)
                    {
                        tex2d = resolvedTex;
                        break;
                    }
                }
            }

            if (tex2d == null)
            {
                var matOnlyMeta = new ThumbnailMetadataEntry(
                    Subtitle: shaderShort,
                    SwatchHex: swatchHex,
                    AssetRevision: key.AssetRevision,
                    SourceFingerprint: key.SourceFingerprint,
                    DecoderVersion: key.DecoderVersion);
                return new ThumbnailDecodedPayload(matOnlyMeta, null, 0, 0, null);
            }

            string texUid = BuildObjectUniqueId(tex2d);
            string texFileKey = BuildObjectSourceFileKey(tex2d);
            string texFingerprint = sourceFingerprintResolver != null
                ? sourceFingerprintResolver(tex2d.assetsFile)
                : (ReferenceEquals(tex2d.assetsFile, mat.assetsFile) && !string.IsNullOrEmpty(key.SourceFingerprint)
                    ? key.SourceFingerprint
                    : BuildDefaultSourceFingerprint(tex2d.assetsFile));
            long texRevision = store != null && !string.IsNullOrEmpty(texUid)
                ? store.GetAssetRevision(texUid)
                : 0L;

            if (!string.IsNullOrEmpty(texUid) && !string.IsNullOrEmpty(key.AssetUniqueId))
            {
                store?.RegisterAssetDependency(key.AssetUniqueId, texUid);
            }

            var sharedTexKey = new ThumbnailCacheKey(
                key.ProjectKey,
                texFileKey,
                texFingerprint,
                texUid,
                texRevision,
                side,
                key.FitMode,
                ThumbnailDecoderVersions.Texture2D,
                ThumbnailTransformFlags.DefaultTexture,
                key.ColorFlags);

            if (store != null)
            {
                bool foundCached = store.TryGetCompressed(sharedTexKey, out var cachedMeta, out var cachedPng)
                    && cachedPng is { Length: > 0 };
                if (!foundCached)
                {
                    foundCached = store.TryReadDiskCompressed(sharedTexKey, out cachedMeta, out cachedPng)
                        && cachedPng is { Length: > 0 };
                }

                if (foundCached && cachedPng is { Length: > 0 })
                {
                    var sharedMetadata = new ThumbnailMetadataEntry(
                        SourceWidth: cachedMeta?.SourceWidth ?? Math.Max(0, tex2d.m_Width),
                        SourceHeight: cachedMeta?.SourceHeight ?? Math.Max(0, tex2d.m_Height),
                        DecodedWidth: cachedMeta?.DecodedWidth ?? 0,
                        DecodedHeight: cachedMeta?.DecodedHeight ?? 0,
                        TextureFormat: cachedMeta?.TextureFormat ?? (int)tex2d.m_TextureFormat,
                        MipCount: cachedMeta?.MipCount ?? Math.Max(0, tex2d.m_MipCount),
                        SelectedMipLevel: cachedMeta?.SelectedMipLevel ?? 0,
                        HasAlpha: cachedMeta?.HasAlpha ?? false,
                        ColorSpace: cachedMeta?.ColorSpace ?? 0,
                        Subtitle: shaderShort,
                        SwatchHex: swatchHex,
                        AtlasSourceKey: texUid,
                        AssetRevision: key.AssetRevision,
                        SourceFingerprint: key.SourceFingerprint,
                        DecoderVersion: key.DecoderVersion);

                    return new ThumbnailDecodedPayload(
                        sharedMetadata,
                        BgraPixels: null,
                        Width: cachedMeta?.DecodedWidth ?? 0,
                        Height: cachedMeta?.DecodedHeight ?? 0,
                        CompressedPngBytes: cachedPng,
                        SharedSourceKey: sharedTexKey,
                        SharedSourceAssetUniqueId: texUid,
                        SharedSourceFileKey: texFileKey);
                }
            }

            var texPayload = DecodeTexturePayload(tex2d, sharedTexKey, side, colorOptions, cancellationToken);
            var metadata = texPayload.Metadata with
            {
                Subtitle = shaderShort,
                SwatchHex = swatchHex,
                AtlasSourceKey = texUid,
                AssetRevision = key.AssetRevision,
                SourceFingerprint = key.SourceFingerprint,
                DecoderVersion = key.DecoderVersion
            };

            return new ThumbnailDecodedPayload(
                metadata,
                texPayload.BgraPixels,
                texPayload.Width,
                texPayload.Height,
                texPayload.CompressedPngBytes,
                SharedSourceKey: sharedTexKey,
                SharedSourceAssetUniqueId: texUid,
                SharedSourceFileKey: texFileKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            var fallbackMeta = new ThumbnailMetadataEntry(
                Subtitle: "Material",
                AssetRevision: key.AssetRevision,
                SourceFingerprint: key.SourceFingerprint,
                DecoderVersion: key.DecoderVersion);
            return new ThumbnailDecodedPayload(fallbackMeta, null, 0, 0, null);
        }
    }

    private static byte[]? DecodeSpriteThumbnailPng(Sprite sprite, int maxSide, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var thumb = sprite.GetThumbnailImage(Math.Max(1, maxSide), TextureThumbnailColorOptions.Default, cancellationToken);
            if (thumb == null || thumb.Width <= 0 || thumb.Height <= 0)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ImageExtensions.EncodeFastPng(thumb);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static AssetGalleryThumbnailResult DecodeMaterialThumbnail(Material mat, int maxSide, CancellationToken cancellationToken)
    {
        try
        {
            var pbr = MaterialPbrApproximationResolver.Resolve(mat);
            string swatchHex = FormatColorHex(pbr.BaseColor.X, pbr.BaseColor.Y, pbr.BaseColor.Z);
            string shaderShort = string.IsNullOrWhiteSpace(pbr.ShaderName)
                ? "Material"
                : Path.GetFileName(pbr.ShaderName.Replace('\\', '/'));

            byte[]? png = null;
            var mainProp = pbr.BaseColorSlot?.PropertyName;
            if (!string.IsNullOrWhiteSpace(mainProp) && mat.m_SavedProperties?.m_TexEnvs != null)
            {
                foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                {
                    if (string.Equals(kv.Key, mainProp, StringComparison.Ordinal)
                        && kv.Value?.m_Texture != null
                        && !kv.Value.m_Texture.IsNull
                        && kv.Value.m_Texture.TryGet(out var texObj)
                        && texObj is Texture2D tex2d)
                    {
                        var (bitmap, _) = AssetVisualReferencesService.DecodeThumbnailBitmap(
                            tex2d,
                            Math.Max(1, maxSide),
                            TextureThumbnailColorOptions.Default,
                            out _,
                            cancellationToken);
                        if (bitmap != null)
                        {
                            using (bitmap)
                            {
                                png = ImageExtensions.EncodeFastPng(bitmap);
                            }
                        }

                        break;
                    }
                }
            }

            return new AssetGalleryThumbnailResult(png, shaderShort, swatchHex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new AssetGalleryThumbnailResult(null, "Material", null);
        }
    }

    private static byte[]? ExtractBgraPixels(SKBitmap bitmap, out int width, out int height)
    {
        width = bitmap.Width;
        height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            width = 0;
            height = 0;
            return null;
        }

        int rowBytes;
        int totalBytes;
        try
        {
            rowBytes = checked(width * 4);
            totalBytes = checked(rowBytes * height);
        }
        catch (OverflowException)
        {
            width = 0;
            height = 0;
            return null;
        }

        var pixels = new byte[totalBytes];
        if (bitmap.ColorType == SKColorType.Bgra8888 && bitmap.AlphaType == SKAlphaType.Unpremul)
        {
            IntPtr srcPtr = bitmap.GetPixels();
            if (srcPtr == IntPtr.Zero)
            {
                width = 0;
                height = 0;
                return null;
            }

            if (bitmap.RowBytes == rowBytes)
            {
                Marshal.Copy(srcPtr, pixels, 0, totalBytes);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(srcPtr, y * bitmap.RowBytes), pixels, y * rowBytes, rowBytes);
                }
            }

            return pixels;
        }

        var targetInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var srcPixmap = bitmap.PeekPixels();
        if (srcPixmap != null)
        {
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                if (srcPixmap.ReadPixels(targetInfo, handle.AddrOfPinnedObject(), rowBytes))
                {
                    return pixels;
                }
            }
            finally
            {
                handle.Free();
            }
        }

        using var converted = new SKBitmap(targetInfo);
        using (var canvas = new SKCanvas(converted))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(bitmap, 0, 0);
        }

        IntPtr convPtr = converted.GetPixels();
        if (convPtr == IntPtr.Zero)
        {
            width = 0;
            height = 0;
            return null;
        }

        if (converted.RowBytes == rowBytes)
        {
            Marshal.Copy(convPtr, pixels, 0, totalBytes);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(convPtr, y * converted.RowBytes), pixels, y * rowBytes, rowBytes);
            }
        }

        return pixels;
    }

    private static string BuildObjectUniqueId(AssetStudio.Object obj)
    {
        if (obj.assetsFile != null)
        {
            return AssetHandle.BuildUniqueID(obj.assetsFile, obj.m_PathID);
        }

        return obj.m_PathID.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string BuildObjectSourceFileKey(AssetStudio.Object obj)
    {
        if (obj.assetsFile == null)
        {
            return string.Empty;
        }

        return !string.IsNullOrEmpty(obj.assetsFile.originalPath)
            ? obj.assetsFile.originalPath
            : (!string.IsNullOrEmpty(obj.assetsFile.fullName)
                ? obj.assetsFile.fullName
                : (obj.assetsFile.fileName ?? string.Empty));
    }

    private static string BuildDefaultSourceFingerprint(SerializedFile? sf)
    {
        if (sf == null)
        {
            return string.Empty;
        }

        long fileSize = sf.header?.m_FileSize ?? 0L;
        long dataOffset = sf.header?.m_DataOffset ?? 0L;
        string sourcePath = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : sf.fullName;
        string sourceHash = AssetHandle.BuildSourceHash(sf.fileName, sourcePath);
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{fileSize}:{dataOffset}:{sf.unityVersion}:{sourceHash}");
    }

    private static string FormatColorHex(float r, float g, float b)
    {
        byte rb = (byte)Math.Clamp(MathF.Round((float.IsFinite(r) ? r : 0.8f) * 255f), 0f, 255f);
        byte gb = (byte)Math.Clamp(MathF.Round((float.IsFinite(g) ? g : 0.8f) * 255f), 0f, 255f);
        byte bb = (byte)Math.Clamp(MathF.Round((float.IsFinite(b) ? b : 0.8f) * 255f), 0f, 255f);
        return $"#{rb:X2}{gb:X2}{bb:X2}";
    }

    private static string ShortTypeTag(ClassIDType type)
    {
        var s = type.ToString();
        if (s.Length <= 4)
        {
            return s.ToUpperInvariant();
        }

        return s[..4].ToUpperInvariant();
    }
}

/// <summary>
/// Unified multi-tier thumbnail cache coordinating L1 metadata LRU, L2 persistent disk cache,
/// L3 compressed RAM LRU, L4/L5 ref-counted resident bitmap pool, asset edit revisions, and
/// reverse dependency invalidation.
/// </summary>
public sealed class MultiLevelThumbnailStore : IDisposable
{
    public const long DefaultMaxL1MetadataBytes = 8L * 1024L * 1024L;
    public const long DefaultMaxL3CompressedBytes = 32L * 1024L * 1024L;
    public const long DefaultMaxResidentBytes = ThumbnailResidencyPool.DefaultMaxResidentBytes;

    private readonly record struct L1Entry(ThumbnailCacheKey Key, ThumbnailMetadataEntry Metadata, long EstimatedBytes);
    private sealed class L3Node(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata, byte[] compressedBytes, long estimatedBytes)
    {
        public readonly ThumbnailCacheKey Key = key;
        public ThumbnailMetadataEntry Metadata = metadata;
        public byte[] CompressedBytes = compressedBytes;
        public long EstimatedBytes = estimatedBytes;
        public int AccessCount = 1;
        public bool InProtected;
        public LinkedListNode<L3Node>? ListNode;
    }

    private readonly object _gate = new();
    private readonly bool _ownsResidencyPool;
    private readonly string _ledgerScope;

    private readonly Dictionary<ThumbnailCacheKey, LinkedListNode<L1Entry>> _l1Map = new();
    private readonly LinkedList<L1Entry> _l1Lru = new();
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _l1ByAssetId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _l1BySourceFile = new(StringComparer.Ordinal);
    private long _maxL1Bytes;
    private long _l1Bytes;

    private readonly Dictionary<ThumbnailCacheKey, L3Node> _l3Map = new();
    private readonly LinkedList<L3Node> _l3Probation = new();
    private readonly LinkedList<L3Node> _l3Protected = new();
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _l3ByAssetId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ThumbnailCacheKey>> _l3BySourceFile = new(StringComparer.Ordinal);
    private long _maxL3Bytes;
    private long _l3Bytes;
    private long _l3ProtectedBytes;
    private long _reportedResidentBytes;

    private readonly Dictionary<string, long> _assetRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _dependentsBySource = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _sourcesByDependent = new(StringComparer.Ordinal);

    private PersistentThumbnailCache? _diskCache;
    private bool _ownsDiskCache;
    private ConsolidatedMemoryLedger? _ledger;
    private TrackedResourceHandle? _l3LedgerHandle;
    private long _l1Hits;
    private long _l1Misses;
    private long _l3Hits;
    private long _l3Misses;
    private int _disposed;

    public MultiLevelThumbnailStore(
        ThumbnailResidencyPool? residencyPool = null,
        Action<IReadOnlyList<object>>? disposeBitmapBatch = null,
        long maxL1MetadataBytes = DefaultMaxL1MetadataBytes,
        long maxL3CompressedBytes = DefaultMaxL3CompressedBytes,
        long maxResidentBytes = DefaultMaxResidentBytes,
        ConsolidatedMemoryLedger? ledger = null,
        MemoryBudgetTracker? budgetTracker = null,
        string ledgerScope = "MultiLevelThumbnailStore")
    {
        _ledgerScope = string.IsNullOrWhiteSpace(ledgerScope) ? "MultiLevelThumbnailStore" : ledgerScope;
        _maxL1Bytes = Math.Max(0L, maxL1MetadataBytes);
        _maxL3Bytes = Math.Max(0L, maxL3CompressedBytes);

        if (residencyPool != null)
        {
            ResidencyPool = residencyPool;
            _ownsResidencyPool = false;
            if (ledger != null)
            {
                ResidencyPool.AttachLedger(ledger);
            }
        }
        else
        {
            ResidencyPool = new ThumbnailResidencyPool(
                disposeBitmapBatch,
                maxResidentBytes,
                ledger,
                budgetTracker,
                $"{_ledgerScope}.Residency");
            _ownsResidencyPool = true;
        }

        if (ledger != null)
        {
            AttachMemoryLedger(ledger);
        }
    }

    public ThumbnailResidencyPool ResidencyPool { get; }

    public int MetadataCount
    {
        get { lock (_gate) { return _l1Map.Count; } }
    }

    public long MetadataBytes
    {
        get { lock (_gate) { return _l1Bytes; } }
    }

    public int CompressedCount
    {
        get { lock (_gate) { return _l3Map.Count; } }
    }

    public long CompressedBytes
    {
        get { lock (_gate) { return _l3Bytes; } }
    }

    public long MaxL1MetadataBytes
    {
        get { lock (_gate) { return _maxL1Bytes; } }
    }

    public long MaxL3CompressedBytes
    {
        get { lock (_gate) { return _maxL3Bytes; } }
    }

    public long L1Hits => Volatile.Read(ref _l1Hits);
    public long L1Misses => Volatile.Read(ref _l1Misses);
    public long L3Hits => Volatile.Read(ref _l3Hits);
    public long L3Misses => Volatile.Read(ref _l3Misses);

    public bool HasDiskCache
    {
        get { lock (_gate) { return _diskCache != null; } }
    }

    public int PendingDiskWriteCount
    {
        get { lock (_gate) { return _diskCache?.PendingWriteCount ?? 0; } }
    }

    public void AttachDiskCache(PersistentThumbnailCache? diskCache, bool ownsDiskCache = false)
    {
        PersistentThumbnailCache? previousToDispose = null;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                if (ownsDiskCache)
                {
                    previousToDispose = diskCache;
                }
            }
            else
            {
                if (_ownsDiskCache && !ReferenceEquals(_diskCache, diskCache))
                {
                    previousToDispose = _diskCache;
                }

                _diskCache = diskCache;
                _ownsDiskCache = ownsDiskCache && diskCache != null;
            }
        }

        previousToDispose?.Dispose();
    }

    public void AttachMemoryLedger(ConsolidatedMemoryLedger? ledger)
    {
        TrackedResourceHandle? oldHandle;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            if (ReferenceEquals(_ledger, ledger))
            {
                return;
            }

            oldHandle = _l3LedgerHandle;
            _ledger = ledger;
            _l3LedgerHandle = ledger != null
                ? ledger.Track(
                    new ResourceAccountingKey(_ledgerScope, "compressed-ram"),
                    MemoryBudgetCategory.Thumbnails,
                    ResourcePriority.Prefetch,
                    _l3Bytes,
                    startPinned: false)
                : null;
        }

        oldHandle?.Dispose();
        ResidencyPool.AttachLedger(ledger);
    }

    public void ConfigureBudgets(long maxL1MetadataBytes, long maxL3CompressedBytes, long maxResidentBytes)
    {
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _maxL1Bytes = Math.Max(0L, maxL1MetadataBytes);
            _maxL3Bytes = Math.Max(0L, maxL3CompressedBytes);
            if (_maxL1Bytes > 0L)
            {
                TrimL1ToBytesLocked(_maxL1Bytes);
            }

            if (_maxL3Bytes > 0L)
            {
                DemoteL3ProtectedOverflowLocked();
                TrimL3ToBytesLocked(_maxL3Bytes);
                _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            }
            SyncReportedResidentBytesLocked();
        }

        ResidencyPool.SetMaxResidentBytes(maxResidentBytes);
    }

    public void UpdateAdaptiveBudgetFromViewport(
        int visibleRows,
        int columnsPerRow,
        int targetSideBucket,
        long thumbnailBudgetBytes = 0)
    {
        int side = Math.Max(32, targetSideBucket);
        long visibleCards = (long)Math.Max(1, visibleRows) * Math.Max(1, columnsPerRow);
        long residentPerCard = Math.Max(8192L, ThumbnailResidencyPool.EstimateResidentBytes(side, side));
        long compressedPerCard = Math.Max(2048L, ((long)side * side) / 2L);

        long targetResident = Math.Max(visibleCards * residentPerCard * 3L, 8L * 1024L * 1024L);
        long targetCompressed = Math.Max(visibleCards * compressedPerCard * 8L, 4L * 1024L * 1024L);
        long targetMetadata = Math.Max(visibleCards * 256L * 16L, 2L * 1024L * 1024L);

        if (thumbnailBudgetBytes > 0)
        {
            long residentShare = Math.Max(visibleCards * residentPerCard, (long)Math.Floor(thumbnailBudgetBytes * 0.65));
            long compressedShare = Math.Max(1L, (long)Math.Floor(thumbnailBudgetBytes * 0.30));
            long metadataShare = Math.Max(1L, thumbnailBudgetBytes - Math.Min(thumbnailBudgetBytes, residentShare + compressedShare));
            targetResident = Math.Min(targetResident, residentShare);
            targetCompressed = Math.Min(targetCompressed, compressedShare);
            targetMetadata = Math.Min(targetMetadata, metadataShare);
        }

        ConfigureBudgets(targetMetadata, targetCompressed, targetResident);
    }

    public bool TryGetMetadata(ThumbnailCacheKey key, out ThumbnailMetadataEntry? metadata)
    {
        lock (_gate)
        {
            if (_disposed == 0 && _l1Map.TryGetValue(key, out var node))
            {
                _l1Lru.Remove(node);
                _l1Lru.AddFirst(node);
                metadata = node.Value.Metadata;
                Interlocked.Increment(ref _l1Hits);
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Thumbnail);
                return true;
            }
        }

        metadata = null;
        Interlocked.Increment(ref _l1Misses);
        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Thumbnail);
        return false;
    }

    public void PutMetadata(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            PutL1Locked(key, metadata);
        }
    }

    public bool TryReadDiskMetadata(ThumbnailCacheKey key, out ThumbnailMetadataEntry? metadata)
    {
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                metadata = null;
                return false;
            }

            disk = _diskCache;
        }

        if (disk == null || !disk.TryReadMetadata(key, out metadata) || metadata == null)
        {
            metadata = null;
            return false;
        }

        PutMetadata(key, metadata);
        return true;
    }

    public bool TryGetCompressed(
        ThumbnailCacheKey key,
        out ThumbnailMetadataEntry? metadata,
        out byte[]? compressedBytes)
    {
        lock (_gate)
        {
            if (_disposed == 0 && _l3Map.TryGetValue(key, out var node))
            {
                PromoteL3NodeLocked(node);
                metadata = node.Metadata;
                compressedBytes = node.CompressedBytes;
                Interlocked.Increment(ref _l3Hits);
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Thumbnail);
                return true;
            }
        }

        metadata = null;
        compressedBytes = null;
        Interlocked.Increment(ref _l3Misses);
        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Thumbnail);
        return false;
    }

    public void PutCompressed(
        ThumbnailCacheKey key,
        ThumbnailMetadataEntry metadata,
        byte[] compressedBytes,
        bool writeToDisk = true)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (compressedBytes == null || compressedBytes.Length == 0)
        {
            PutMetadata(key, metadata);
            return;
        }

        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            PutL1Locked(key, metadata);
            PutL3Locked(key, metadata, compressedBytes);
            disk = _diskCache;
        }

        if (writeToDisk && disk != null)
        {
            disk.EnqueueWrite(key, metadata, compressedBytes);
        }
    }

    public void PutDecodedPayload(
        ThumbnailCacheKey key,
        ThumbnailDecodedPayload payload,
        byte[]? encodedPngBytes = null,
        bool writeToDisk = true)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var bytes = encodedPngBytes is { Length: > 0 }
            ? encodedPngBytes
            : payload.CompressedPngBytes;

        if (bytes is not { Length: > 0 })
        {
            PutMetadata(key, payload.Metadata);
            return;
        }

        PutCompressed(key, payload.Metadata, bytes, writeToDisk);
        if (payload.SharedSourceKey.HasValue)
        {
            var sharedKey = payload.SharedSourceKey.Value;
            var sharedMeta = payload.Metadata with
            {
                Subtitle = string.Empty,
                SwatchHex = string.Empty,
                AtlasSourceKey = string.Empty,
                AssetRevision = sharedKey.AssetRevision,
                SourceFingerprint = sharedKey.SourceFingerprint,
                DecoderVersion = sharedKey.DecoderVersion
            };
            PutCompressed(sharedKey, sharedMeta, bytes, writeToDisk);
        }
    }

    public bool TryReadDiskCompressed(
        ThumbnailCacheKey key,
        out ThumbnailMetadataEntry? metadata,
        out byte[]? compressedBytes)
    {
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                metadata = null;
                compressedBytes = null;
                return false;
            }

            disk = _diskCache;
        }

        if (disk == null || !disk.TryRead(key, out var record) || record == null || record.CompressedBytes.Length == 0)
        {
            metadata = null;
            compressedBytes = null;
            return false;
        }

        lock (_gate)
        {
            if (_disposed == 0)
            {
                PutL1Locked(key, record.Metadata);
                PutL3Locked(key, record.Metadata, record.CompressedBytes);
            }
        }

        metadata = record.Metadata;
        compressedBytes = record.CompressedBytes;
        return true;
    }

    public async Task<PersistentThumbnailRecord?> TryReadDiskAsync(
        ThumbnailCacheKey key,
        CancellationToken cancellationToken = default)
    {
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return null;
            }

            disk = _diskCache;
        }

        if (disk == null)
        {
            return null;
        }

        var record = await disk.TryReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (record == null)
        {
            return null;
        }

        lock (_gate)
        {
            if (_disposed == 0)
            {
                PutL1Locked(key, record.Metadata);
                PutL3Locked(key, record.Metadata, record.CompressedBytes);
            }
        }

        return record;
    }

    public void EnqueueDiskWrite(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata, byte[] compressedBytes)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (compressedBytes == null || compressedBytes.Length == 0)
        {
            return;
        }

        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            disk = _diskCache;
        }

        disk?.EnqueueWrite(key, metadata, compressedBytes);
    }

    public Task FlushDiskAsync(CancellationToken cancellationToken = default)
    {
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            disk = _diskCache;
        }

        return disk?.FlushAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public bool TryAcquireResidentBitmap(ThumbnailCacheKey key, out object? bitmap) =>
        ResidencyPool.TryAcquire(key, out bitmap);

    public ThumbnailBitmapLease? TryAcquireResidentLease(ThumbnailCacheKey key) =>
        ResidencyPool.TryAcquireLease(key);

    public bool TryAcquireResidentLease(ThumbnailCacheKey key, out ThumbnailBitmapLease? lease) =>
        ResidencyPool.TryAcquireLease(key, out lease);

    public object? StoreAndAcquireResidentBitmap(ThumbnailCacheKey key, object bitmap, long estimatedResidentBytes) =>
        ResidencyPool.StoreAndAcquire(key, bitmap, estimatedResidentBytes);

    public ThumbnailBitmapLease? StoreAndAcquireResidentLease(ThumbnailCacheKey key, object bitmap, long estimatedResidentBytes) =>
        ResidencyPool.StoreAndAcquireLease(key, bitmap, estimatedResidentBytes);

    public void ReleaseResidentBitmap(ThumbnailCacheKey key) =>
        ResidencyPool.Release(key);

    public long GetAssetRevision(string assetUniqueId)
    {
        if (string.IsNullOrEmpty(assetUniqueId))
        {
            return 0L;
        }

        lock (_gate)
        {
            return _assetRevisions.TryGetValue(assetUniqueId, out var rev) ? rev : 0L;
        }
    }

    public void RegisterAssetDependency(string dependentAssetUniqueId, string sourceTextureUniqueId)
    {
        if (string.IsNullOrEmpty(dependentAssetUniqueId)
            || string.IsNullOrEmpty(sourceTextureUniqueId)
            || string.Equals(dependentAssetUniqueId, sourceTextureUniqueId, StringComparison.Ordinal))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            if (!_dependentsBySource.TryGetValue(sourceTextureUniqueId, out var dependents))
            {
                dependents = new HashSet<string>(StringComparer.Ordinal);
                _dependentsBySource[sourceTextureUniqueId] = dependents;
            }

            dependents.Add(dependentAssetUniqueId);

            if (!_sourcesByDependent.TryGetValue(dependentAssetUniqueId, out var sources))
            {
                sources = new HashSet<string>(StringComparer.Ordinal);
                _sourcesByDependent[dependentAssetUniqueId] = sources;
            }

            sources.Add(sourceTextureUniqueId);
        }
    }

    public IReadOnlyCollection<string> GetDependentAssets(string sourceTextureUniqueId)
    {
        if (string.IsNullOrEmpty(sourceTextureUniqueId))
        {
            return Array.Empty<string>();
        }

        lock (_gate)
        {
            if (!_dependentsBySource.TryGetValue(sourceTextureUniqueId, out var dependents) || dependents.Count == 0)
            {
                return Array.Empty<string>();
            }

            return new List<string>(dependents);
        }
    }

    public long BumpAssetRevision(string assetUniqueId)
    {
        if (string.IsNullOrEmpty(assetUniqueId))
        {
            return 0L;
        }

        long nextRevision;
        HashSet<string> affectedAssets;
        PersistentThumbnailCache? disk;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0L;
            }

            affectedAssets = CollectAffectedAssetsLocked(assetUniqueId);
            nextRevision = 0L;
            foreach (var uid in affectedAssets)
            {
                long updated = _assetRevisions.TryGetValue(uid, out var current) ? current + 1L : 1L;
                _assetRevisions[uid] = updated;
                if (string.Equals(uid, assetUniqueId, StringComparison.Ordinal))
                {
                    nextRevision = updated;
                }
            }

            RemoveAssetsFromL1Locked(affectedAssets);
            RemoveAssetsFromL3Locked(affectedAssets);
            _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            disk = _diskCache;
        }

        ResidencyPool.InvalidateByAssets(affectedAssets);
        disk?.InvalidateByAssets(affectedAssets);
        return nextRevision;
    }

    public int InvalidateByKey(ThumbnailCacheKey key)
    {
        int removed = 0;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            if (_l1Map.TryGetValue(key, out var l1Node))
            {
                RemoveL1NodeLocked(l1Node);
                removed++;
            }

            if (_l3Map.TryGetValue(key, out var l3Node))
            {
                RemoveL3NodeLocked(l3Node);
                _l3LedgerHandle?.UpdateBytes(_l3Bytes);
                removed++;
            }
        }

        removed += ResidencyPool.InvalidateByKey(key);
        return removed;
    }

    public int InvalidateByAsset(string assetUniqueId)
    {
        if (string.IsNullOrEmpty(assetUniqueId))
        {
            return 0;
        }

        HashSet<string> affectedAssets;
        int removed = 0;
        PersistentThumbnailCache? disk;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            affectedAssets = CollectAffectedAssetsLocked(assetUniqueId);
            removed += RemoveAssetsFromL1Locked(affectedAssets);
            removed += RemoveAssetsFromL3Locked(affectedAssets);
            _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            disk = _diskCache;
        }

        removed += ResidencyPool.InvalidateByAssets(affectedAssets);
        if (disk != null)
        {
            removed += disk.InvalidateByAssets(affectedAssets);
        }

        return removed;
    }

    public int InvalidateBySourceFile(string sourceFileKey)
    {
        if (string.IsNullOrEmpty(sourceFileKey))
        {
            return 0;
        }

        int removed = 0;
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            if (_disposed != 0)
            {
                return 0;
            }

            removed += RemoveBySourceFileFromL1Locked(sourceFileKey);
            removed += RemoveBySourceFileFromL3Locked(sourceFileKey);
            _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            disk = _diskCache;
        }

        removed += ResidencyPool.InvalidateBySourceFile(sourceFileKey);
        if (disk != null)
        {
            removed += disk.InvalidateBySourceFile(sourceFileKey);
        }

        return removed;
    }

    public void InvalidateAll()
    {
        ClearCaches(clearDisk: true, resetRevisionsAndDependencies: true);
    }

    public void ClearCaches(bool clearDisk = false, bool resetRevisionsAndDependencies = false)
    {
        PersistentThumbnailCache? disk;
        lock (_gate)
        {
            _l1Map.Clear();
            _l1Lru.Clear();
            _l1ByAssetId.Clear();
            _l1BySourceFile.Clear();
            _l1Bytes = 0L;

            _l3Map.Clear();
            _l3Probation.Clear();
            _l3Protected.Clear();
            _l3ByAssetId.Clear();
            _l3BySourceFile.Clear();
            _l3Bytes = 0L;
            _l3ProtectedBytes = 0L;
            _l3LedgerHandle?.UpdateBytes(0L);
            SyncReportedResidentBytesLocked();

            if (resetRevisionsAndDependencies)
            {
                _assetRevisions.Clear();
                _dependentsBySource.Clear();
                _sourcesByDependent.Clear();
            }

            disk = clearDisk ? _diskCache : null;
        }

        ResidencyPool.ClearAll();
        disk?.InvalidateAll();
    }

    public (int EvictedCount, long ReclaimedBytes) TrimMetadataToFraction(double retentionFactor)
    {
        double clamped = double.IsFinite(retentionFactor) ? Math.Clamp(retentionFactor, 0.0, 1.0) : 1.0;
        lock (_gate)
        {
            if (clamped >= 1.0)
            {
                return (0, 0L);
            }

            long targetBytes = clamped <= 0.0 ? 0L : (long)Math.Floor(_l1Bytes * clamped);
            return TrimL1ToBytesLocked(targetBytes);
        }
    }

    public (int EvictedCount, long ReclaimedBytes) TrimCompressedToBytes(long targetBytes)
    {
        long clamped = Math.Max(0L, targetBytes);
        lock (_gate)
        {
            var result = TrimL3ToBytesLocked(clamped);
            _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            return result;
        }
    }

    public (int EvictedCount, long ReclaimedBytes) TrimCompressedToFraction(double retentionFactor)
    {
        double clamped = double.IsFinite(retentionFactor) ? Math.Clamp(retentionFactor, 0.0, 1.0) : 1.0;
        lock (_gate)
        {
            if (clamped >= 1.0)
            {
                return (0, 0L);
            }

            long targetBytes = clamped <= 0.0 ? 0L : (long)Math.Floor(_l3Bytes * clamped);
            var result = TrimL3ToBytesLocked(targetBytes);
            _l3LedgerHandle?.UpdateBytes(_l3Bytes);
            return result;
        }
    }

    public IMemoryRecoveryParticipant CreateRecoveryParticipant(string name = "MultiLevelThumbnailStore")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new MultiLevelStoreRecoveryParticipant(this, name);
    }

    public void Dispose()
    {
        PersistentThumbnailCache? diskToDispose = null;
        TrackedResourceHandle? ledgerHandleToDispose;
        long maxL3Bytes;

        lock (_gate)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
            maxL3Bytes = _maxL3Bytes;
            _l1Map.Clear();
            _l1Lru.Clear();
            _l1ByAssetId.Clear();
            _l1BySourceFile.Clear();
            _l1Bytes = 0L;

            _l3Map.Clear();
            _l3Probation.Clear();
            _l3Protected.Clear();
            _l3ByAssetId.Clear();
            _l3BySourceFile.Clear();
            _l3Bytes = 0L;
            _l3ProtectedBytes = 0L;
            SyncReportedResidentBytesLocked();

            _assetRevisions.Clear();
            _dependentsBySource.Clear();
            _sourcesByDependent.Clear();

            ledgerHandleToDispose = _l3LedgerHandle;
            _l3LedgerHandle = null;
            _ledger = null;

            if (_ownsDiskCache)
            {
                diskToDispose = _diskCache;
                _diskCache = null;
                _ownsDiskCache = false;
            }
        }

        long restoreAtlasBytes = ComputeThumbnailAtlasBudgetBytes(ResidencyPool.MaxResidentBytes, maxL3Bytes);
        ledgerHandleToDispose?.Dispose();
        if (_ownsResidencyPool)
        {
            ResidencyPool.Dispose();
        }

        diskToDispose?.Dispose();
        SpriteHelper.ConfigureThumbnailAtlasCacheBudget(int.MaxValue, restoreAtlasBytes);
    }

    private long ComputeThumbnailAtlasBudgetBytes()
    {
        long maxL3Bytes;
        lock (_gate)
        {
            maxL3Bytes = _maxL3Bytes;
        }

        return ComputeThumbnailAtlasBudgetBytes(ResidencyPool.MaxResidentBytes, maxL3Bytes);
    }

    private static long ComputeThumbnailAtlasBudgetBytes(long maxResidentBytes, long maxL3Bytes)
    {
        if (maxResidentBytes > 0L)
        {
            return Math.Max(1L, maxResidentBytes / 2L);
        }

        return maxL3Bytes > 0L ? maxL3Bytes : long.MaxValue;
    }

    private HashSet<string> CollectAffectedAssetsLocked(string rootAssetUniqueId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootAssetUniqueId };
        var queue = new Queue<string>();
        queue.Enqueue(rootAssetUniqueId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (_dependentsBySource.TryGetValue(current, out var dependents))
            {
                foreach (var dep in dependents)
                {
                    if (visited.Add(dep))
                    {
                        queue.Enqueue(dep);
                    }
                }
            }
        }

        return visited;
    }

    private void PutL1Locked(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata)
    {
        long entryBytes = EstimateMetadataBytes(metadata);
        if (_l1Map.TryGetValue(key, out var existing))
        {
            long prevBytes = existing.Value.EstimatedBytes;
            _l1Bytes = prevBytes >= _l1Bytes ? 0L : _l1Bytes - prevBytes;
            existing.Value = new L1Entry(key, metadata, entryBytes);
            _l1Bytes = AssetGalleryThumbnailCache.SaturatingAdd(_l1Bytes, entryBytes);
            _l1Lru.Remove(existing);
            _l1Lru.AddFirst(existing);
        }
        else
        {
            var node = new LinkedListNode<L1Entry>(new L1Entry(key, metadata, entryBytes));
            _l1Lru.AddFirst(node);
            _l1Map[key] = node;
            _l1Bytes = AssetGalleryThumbnailCache.SaturatingAdd(_l1Bytes, entryBytes);
            AddKeyToIndex(_l1ByAssetId, key.AssetUniqueId, key);
            AddKeyToIndex(_l1BySourceFile, key.SourceFileKey, key);
        }

        if (_maxL1Bytes > 0L && _l1Bytes > _maxL1Bytes)
        {
            TrimL1ToBytesLocked(_maxL1Bytes);
        }
        SyncReportedResidentBytesLocked();
    }

    private void PutL3Locked(ThumbnailCacheKey key, ThumbnailMetadataEntry metadata, byte[] compressedBytes)
    {
        long entryBytes = compressedBytes.LongLength + EstimateMetadataBytes(metadata);
        if (_l3Map.TryGetValue(key, out var existing))
        {
            long prevBytes = existing.EstimatedBytes;
            _l3Bytes = prevBytes >= _l3Bytes ? 0L : _l3Bytes - prevBytes;
            if (existing.InProtected)
            {
                _l3ProtectedBytes = prevBytes >= _l3ProtectedBytes ? 0L : _l3ProtectedBytes - prevBytes;
            }
            existing.Metadata = metadata;
            existing.CompressedBytes = compressedBytes;
            existing.EstimatedBytes = entryBytes;
            _l3Bytes = AssetGalleryThumbnailCache.SaturatingAdd(_l3Bytes, entryBytes);
            if (existing.InProtected)
            {
                _l3ProtectedBytes = AssetGalleryThumbnailCache.SaturatingAdd(_l3ProtectedBytes, entryBytes);
                DemoteL3ProtectedOverflowLocked();
            }
            PromoteL3NodeLocked(existing);
        }
        else
        {
            var entry = new L3Node(key, metadata, compressedBytes, entryBytes);
            entry.ListNode = _l3Probation.AddFirst(entry);
            _l3Map[key] = entry;
            _l3Bytes = AssetGalleryThumbnailCache.SaturatingAdd(_l3Bytes, entryBytes);
            AddKeyToIndex(_l3ByAssetId, key.AssetUniqueId, key);
            AddKeyToIndex(_l3BySourceFile, key.SourceFileKey, key);
        }

        if (_maxL3Bytes > 0L && _l3Bytes > _maxL3Bytes)
        {
            TrimL3ToBytesLocked(_maxL3Bytes);
        }

        _l3LedgerHandle?.UpdateBytes(_l3Bytes);
        SyncReportedResidentBytesLocked();
    }

    private long ComputeL3ProtectedBudgetBytes() =>
        _maxL3Bytes <= 0L
            ? long.MaxValue
            : (_maxL3Bytes == 1L ? 0L : Math.Clamp((long)Math.Round(_maxL3Bytes * 0.75), 1L, _maxL3Bytes - 1L));

    private void PromoteL3NodeLocked(L3Node node)
    {
        node.AccessCount++;
        if (node.ListNode == null)
        {
            return;
        }

        if (!node.InProtected)
        {
            long protectedBudget = ComputeL3ProtectedBudgetBytes();
            if (node.AccessCount >= 2 && protectedBudget > 0L)
            {
                _l3Probation.Remove(node.ListNode);
                node.InProtected = true;
                _l3Protected.AddFirst(node.ListNode);
                _l3ProtectedBytes = AssetGalleryThumbnailCache.SaturatingAdd(_l3ProtectedBytes, node.EstimatedBytes);
                DemoteL3ProtectedOverflowLocked();
            }
            else if (!ReferenceEquals(_l3Probation.First, node.ListNode))
            {
                _l3Probation.Remove(node.ListNode);
                _l3Probation.AddFirst(node.ListNode);
            }
        }
        else if (!ReferenceEquals(_l3Protected.First, node.ListNode))
        {
            _l3Protected.Remove(node.ListNode);
            _l3Protected.AddFirst(node.ListNode);
        }
    }

    private void DemoteL3ProtectedOverflowLocked()
    {
        long protectedBudget = ComputeL3ProtectedBudgetBytes();
        if (protectedBudget == long.MaxValue)
        {
            return;
        }

        while (_l3ProtectedBytes > protectedBudget && _l3Protected.Last is { } demoteListNode)
        {
            var demoted = demoteListNode.Value;
            _l3Protected.RemoveLast();
            long bytes = demoted.EstimatedBytes;
            _l3ProtectedBytes = bytes >= _l3ProtectedBytes ? 0L : _l3ProtectedBytes - bytes;
            demoted.InProtected = false;
            _l3Probation.AddFirst(demoteListNode);
        }
    }

    private void SyncReportedResidentBytesLocked()
    {
        long current = AssetGalleryThumbnailCache.SaturatingAdd(_l1Bytes, _l3Bytes);
        long delta = current - _reportedResidentBytes;
        if (delta != 0L)
        {
            _reportedResidentBytes = current;
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Thumbnail, deltaBytes: delta);
        }
    }

    private (int EvictedCount, long ReclaimedBytes) TrimL1ToBytesLocked(long targetBytes)
    {
        int evicted = 0;
        long reclaimed = 0L;
        while (_l1Bytes > targetBytes && _l1Lru.Last != null)
        {
            var victim = _l1Lru.Last;
            long bytes = victim.Value.EstimatedBytes;
            reclaimed = AssetGalleryThumbnailCache.SaturatingAdd(reclaimed, bytes);
            RemoveL1NodeLocked(victim, syncTelemetry: false);
            evicted++;
            CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Thumbnail, reclaimedBytes: bytes);
        }

        SyncReportedResidentBytesLocked();
        return (evicted, reclaimed);
    }

    private (int EvictedCount, long ReclaimedBytes) TrimL3ToBytesLocked(long targetBytes)
    {
        int evicted = 0;
        long reclaimed = 0L;
        while (_l3Bytes > targetBytes)
        {
            L3Node? victim = (_l3Probation.Last ?? _l3Protected.Last)?.Value;
            if (victim == null)
            {
                break;
            }

            long bytes = victim.EstimatedBytes;
            reclaimed = AssetGalleryThumbnailCache.SaturatingAdd(reclaimed, bytes);
            RemoveL3NodeLocked(victim, syncTelemetry: false);
            evicted++;
            CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Thumbnail, reclaimedBytes: bytes);
        }

        SyncReportedResidentBytesLocked();
        return (evicted, reclaimed);
    }

    private void RemoveL1NodeLocked(LinkedListNode<L1Entry> node, bool syncTelemetry = true)
    {
        var key = node.Value.Key;
        long bytes = node.Value.EstimatedBytes;
        _l1Lru.Remove(node);
        _l1Map.Remove(key);
        RemoveKeyFromIndex(_l1ByAssetId, key.AssetUniqueId, key);
        RemoveKeyFromIndex(_l1BySourceFile, key.SourceFileKey, key);
        _l1Bytes = bytes >= _l1Bytes ? 0L : _l1Bytes - bytes;
        if (syncTelemetry)
        {
            SyncReportedResidentBytesLocked();
        }
    }

    private void RemoveL3NodeLocked(L3Node node, bool syncTelemetry = true)
    {
        var key = node.Key;
        long bytes = node.EstimatedBytes;
        if (node.ListNode != null)
        {
            if (node.InProtected)
            {
                _l3Protected.Remove(node.ListNode);
                _l3ProtectedBytes = bytes >= _l3ProtectedBytes ? 0L : _l3ProtectedBytes - bytes;
            }
            else
            {
                _l3Probation.Remove(node.ListNode);
            }
            node.ListNode = null;
        }
        _l3Map.Remove(key);
        RemoveKeyFromIndex(_l3ByAssetId, key.AssetUniqueId, key);
        RemoveKeyFromIndex(_l3BySourceFile, key.SourceFileKey, key);
        _l3Bytes = bytes >= _l3Bytes ? 0L : _l3Bytes - bytes;
        if (syncTelemetry)
        {
            SyncReportedResidentBytesLocked();
        }
    }

    private int RemoveAssetsFromL1Locked(HashSet<string> assetIds)
    {
        int removed = 0;
        foreach (var assetId in assetIds)
        {
            if (!_l1ByAssetId.TryGetValue(assetId, out var keys) || keys.Count == 0)
            {
                continue;
            }

            var copy = new List<ThumbnailCacheKey>(keys);
            for (int i = 0; i < copy.Count; i++)
            {
                if (_l1Map.TryGetValue(copy[i], out var node))
                {
                    RemoveL1NodeLocked(node);
                    removed++;
                }
            }
        }

        return removed;
    }

    private int RemoveAssetsFromL3Locked(HashSet<string> assetIds)
    {
        int removed = 0;
        foreach (var assetId in assetIds)
        {
            if (!_l3ByAssetId.TryGetValue(assetId, out var keys) || keys.Count == 0)
            {
                continue;
            }

            var copy = new List<ThumbnailCacheKey>(keys);
            for (int i = 0; i < copy.Count; i++)
            {
                if (_l3Map.TryGetValue(copy[i], out var node))
                {
                    RemoveL3NodeLocked(node);
                    removed++;
                }
            }
        }

        return removed;
    }

    private int RemoveBySourceFileFromL1Locked(string sourceFileKey)
    {
        if (!_l1BySourceFile.TryGetValue(sourceFileKey, out var keys) || keys.Count == 0)
        {
            return 0;
        }

        var copy = new List<ThumbnailCacheKey>(keys);
        int removed = 0;
        for (int i = 0; i < copy.Count; i++)
        {
            if (_l1Map.TryGetValue(copy[i], out var node))
            {
                RemoveL1NodeLocked(node);
                removed++;
            }
        }

        return removed;
    }

    private int RemoveBySourceFileFromL3Locked(string sourceFileKey)
    {
        if (!_l3BySourceFile.TryGetValue(sourceFileKey, out var keys) || keys.Count == 0)
        {
            return 0;
        }

        var copy = new List<ThumbnailCacheKey>(keys);
        int removed = 0;
        for (int i = 0; i < copy.Count; i++)
        {
            if (_l3Map.TryGetValue(copy[i], out var node))
            {
                RemoveL3NodeLocked(node);
                removed++;
            }
        }

        return removed;
    }

    private static long EstimateMetadataBytes(ThumbnailMetadataEntry entry)
    {
        long bytes = 128L;
        bytes += (entry.Subtitle?.Length ?? 0) * 2L;
        bytes += (entry.SwatchHex?.Length ?? 0) * 2L;
        bytes += (entry.AtlasSourceKey?.Length ?? 0) * 2L;
        bytes += (entry.SourceFingerprint?.Length ?? 0) * 2L;
        return bytes;
    }

    private static void AddKeyToIndex(
        Dictionary<string, HashSet<ThumbnailCacheKey>> index,
        string groupKey,
        ThumbnailCacheKey cacheKey)
    {
        if (string.IsNullOrEmpty(groupKey))
        {
            return;
        }

        if (!index.TryGetValue(groupKey, out var set))
        {
            set = new HashSet<ThumbnailCacheKey>();
            index[groupKey] = set;
        }

        set.Add(cacheKey);
    }

    private static void RemoveKeyFromIndex(
        Dictionary<string, HashSet<ThumbnailCacheKey>> index,
        string groupKey,
        ThumbnailCacheKey cacheKey)
    {
        if (string.IsNullOrEmpty(groupKey) || !index.TryGetValue(groupKey, out var set))
        {
            return;
        }

        set.Remove(cacheKey);
        if (set.Count == 0)
        {
            index.Remove(groupKey);
        }
    }

    private sealed class MultiLevelStoreRecoveryParticipant : IMemoryRecoveryParticipant
    {
        private readonly WeakReference<MultiLevelThumbnailStore> _storeRef;

        public MultiLevelStoreRecoveryParticipant(MultiLevelThumbnailStore store, string name)
        {
            _storeRef = new WeakReference<MultiLevelThumbnailStore>(store);
            Name = name;
        }

        public string Name { get; }
        public MemoryBudgetCategory Category => MemoryBudgetCategory.Thumbnails;
        public ResourcePriority Priority => ResourcePriority.Prefetch;
        public MemoryRecoveryAction SupportedActions =>
            MemoryRecoveryAction.ReleaseOffViewportThumbnails
            | MemoryRecoveryAction.ShrinkUnusedCaches
            | MemoryRecoveryAction.RemoveUnreferencedGraphicsResources;

        public MemoryRecoveryResult ExecuteRecovery(MemoryRecoveryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!_storeRef.TryGetTarget(out var store) || Volatile.Read(ref store._disposed) != 0)
            {
                return new MemoryRecoveryResult(0L, 0, SkippedPinnedItems: 0, SpilledToDisk: false);
            }

            double factor = double.IsFinite(context.CacheRetentionFactor)
                ? Math.Clamp(context.CacheRetentionFactor, 0.0, 1.0)
                : 1.0;

            var (resEvicted, resReclaimed, skippedPinned) = store.ResidencyPool.TrimOffViewportDetailed(factor);
            var (l3Evicted, l3Reclaimed) = store.TrimCompressedToFraction(factor);
            var (l1Evicted, l1Reclaimed) = store.TrimMetadataToFraction(factor);

            long baseAtlasBytes = store.ComputeThumbnailAtlasBudgetBytes();
            if (context.PressureLevel is MemoryPressureLevel.Elevated or MemoryPressureLevel.Critical && factor <= 0.5)
            {
                if (factor <= 0.0)
                {
                    SpriteHelper.ConfigureThumbnailAtlasCacheBudget(0, 0L);
                    SpriteHelper.ConfigureThumbnailAtlasCacheBudget(int.MaxValue, baseAtlasBytes);
                }
                else
                {
                    long targetAtlasBytes = baseAtlasBytes == long.MaxValue
                        ? long.MaxValue
                        : Math.Max(1L, (long)Math.Floor(baseAtlasBytes * factor));
                    SpriteHelper.ConfigureThumbnailAtlasCacheBudget(int.MaxValue, targetAtlasBytes);
                }
            }
            else
            {
                SpriteHelper.ConfigureThumbnailAtlasCacheBudget(int.MaxValue, baseAtlasBytes);
            }

            long totalReclaimed = AssetGalleryThumbnailCache.SaturatingAdd(
                AssetGalleryThumbnailCache.SaturatingAdd(resReclaimed, l3Reclaimed),
                l1Reclaimed);
            int totalEvicted = resEvicted + l3Evicted + l1Evicted;
            return new MemoryRecoveryResult(totalReclaimed, totalEvicted, skippedPinned, SpilledToDisk: false);
        }
    }
}
