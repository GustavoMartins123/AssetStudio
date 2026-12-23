#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Editing;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

public sealed record AssetGalleryThumbnailResult(
    byte[]? PngBytes,
    string Subtitle,
    string? SwatchHex);

/// <summary>
/// Strictly bounded, memory-less LRU thumbnail cache and on-demand decoder for the Asset List visual gallery.
/// Keeps encoded tiny 96x96 PNG bytes (~3-6 KB each) capped at <see cref="MaxPngEntries"/> so memory stays
/// under a few megabytes regardless of project size.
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

    private static long SaturatingAdd(long current, long delta) =>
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
                var (png, res) = AssetVisualReferencesService.DecodeThumbnailPng(tex, maxSide, cancellationToken);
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

    private static byte[]? DecodeSpriteThumbnailPng(Sprite sprite, int maxSide, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var full = sprite.GetImage();
            if (full == null || full.Width <= 0 || full.Height <= 0)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ResizeAndEncodePng(full, maxSide);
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

            // If the primary albedo texture is already resolvable, show its 96x96 thumbnail directly!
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
                        var (decoded, _) = AssetVisualReferencesService.DecodeThumbnailPng(tex2d, maxSide, cancellationToken);
                        png = decoded;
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

    private static byte[]? ResizeAndEncodePng(SKBitmap full, int maxSide)
    {
        int side = Math.Clamp(maxSide, 24, 160);
        int targetW;
        int targetH;
        if (full.Width <= side && full.Height <= side)
        {
            targetW = full.Width;
            targetH = full.Height;
        }
        else if (full.Width >= full.Height)
        {
            targetW = side;
            targetH = Math.Max(1, (int)Math.Round(full.Height * (double)side / full.Width));
        }
        else
        {
            targetH = side;
            targetW = Math.Max(1, (int)Math.Round(full.Width * (double)side / full.Height));
        }

        if (targetW == full.Width && targetH == full.Height)
        {
            using var img = SKImage.FromBitmap(full);
            using var data = img?.Encode(SKEncodedImageFormat.Png, 85);
            return data?.ToArray();
        }

        var targetInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var resized = full.Resize(targetInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        if (resized == null)
        {
            return null;
        }

        using var resizedImg = SKImage.FromBitmap(resized);
        using var encoded = resizedImg?.Encode(SKEncodedImageFormat.Png, 85);
        return encoded?.ToArray();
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
