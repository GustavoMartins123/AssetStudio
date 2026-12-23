#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using K4os.Compression.LZ4;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Thread-safe, byte-bounded LRU cache for parsed <see cref="ShaderPreviewReader"/> programs
/// and LZ4-compressed <see cref="ShaderPreviewTexture"/> payloads shared across Scene 3D materials.
/// </summary>
internal sealed class ShaderPreviewSceneCache
{
    internal const int DefaultMaxReaderEntries = 128;
    internal const long DefaultMaxReaderBytes = 64L * 1024 * 1024;
    internal const int DefaultMaxTextureEntries = 1024;
    internal const long DefaultMaxTextureBytes = 128L * 1024 * 1024;
    internal const long SharedMaxReaderBytes = 32L * 1024 * 1024;
    internal const long SharedMaxTextureBytes = 64L * 1024 * 1024;
    internal const int MinLz4CompressionBytes = 256;
    internal const int Lz4MaxCompressedRatioPercent = 92;

    internal static ShaderPreviewSceneCache Shared { get; } = new(
        maxReaderEntries: DefaultMaxReaderEntries,
        maxTextureEntries: DefaultMaxTextureEntries,
        maxTextureBytes: SharedMaxTextureBytes,
        maxReaderBytes: SharedMaxReaderBytes);

    internal readonly record struct ReaderCacheKey(string SerializedFileName, long PathID);
    internal readonly record struct TextureCacheKey(string SerializedFileName, long PathID, bool LinearColorSpace);

    private readonly struct ReaderEntry(ReaderCacheKey key, ShaderPreviewReader reader, long byteSize)
    {
        public ReaderCacheKey Key { get; } = key;
        public ShaderPreviewReader Reader { get; } = reader;
        public long ByteSize { get; } = byteSize;
    }

    private readonly struct TextureEntry
    {
        private TextureEntry(
            TextureCacheKey key,
            ShaderPreviewTexture? rawTexture,
            byte[]? compressedPixels,
            int rawPixelByteLength,
            long storedByteSize,
            int width,
            int height,
            int mipCount,
            PreviewTextureFormat format,
            int bytesPerBlock,
            bool blockCompressed,
            int filter,
            int wrap,
            int anisotropy,
            float mipBias,
            int arraySize,
            bool comparison,
            int volumeDepth,
            ShaderPreviewTextureDimension dimension,
            bool srgb,
            int wrapV,
            int wrapW,
            string? assetCacheKey)
        {
            Key = key;
            RawTexture = rawTexture;
            CompressedPixels = compressedPixels;
            RawPixelByteLength = rawPixelByteLength;
            StoredByteSize = storedByteSize;
            Width = width;
            Height = height;
            MipCount = mipCount;
            Format = format;
            BytesPerBlock = bytesPerBlock;
            BlockCompressed = blockCompressed;
            Filter = filter;
            Wrap = wrap;
            Anisotropy = anisotropy;
            MipBias = mipBias;
            ArraySize = arraySize;
            Comparison = comparison;
            VolumeDepth = volumeDepth;
            Dimension = dimension;
            Srgb = srgb;
            WrapV = wrapV;
            WrapW = wrapW;
            AssetCacheKey = assetCacheKey;
        }

        public TextureCacheKey Key { get; }
        public ShaderPreviewTexture? RawTexture { get; }
        public byte[]? CompressedPixels { get; }
        public int RawPixelByteLength { get; }
        public long StoredByteSize { get; }
        public bool IsCompressed => CompressedPixels != null;

        public int Width { get; }
        public int Height { get; }
        public int MipCount { get; }
        public PreviewTextureFormat Format { get; }
        public int BytesPerBlock { get; }
        public bool BlockCompressed { get; }
        public int Filter { get; }
        public int Wrap { get; }
        public int Anisotropy { get; }
        public float MipBias { get; }
        public int ArraySize { get; }
        public bool Comparison { get; }
        public int VolumeDepth { get; }
        public ShaderPreviewTextureDimension Dimension { get; }
        public bool Srgb { get; }
        public int WrapV { get; }
        public int WrapW { get; }
        public string? AssetCacheKey { get; }

        public static TextureEntry CreateRaw(TextureCacheKey key, ShaderPreviewTexture texture, int rawLength) =>
            new(
                key,
                rawTexture: texture,
                compressedPixels: null,
                rawPixelByteLength: rawLength,
                storedByteSize: rawLength,
                texture.Width,
                texture.Height,
                texture.MipCount,
                texture.Format,
                texture.BytesPerBlock,
                texture.BlockCompressed,
                texture.Filter,
                texture.Wrap,
                texture.Anisotropy,
                texture.MipBias,
                texture.ArraySize,
                texture.Comparison,
                texture.VolumeDepth,
                texture.Dimension,
                texture.Srgb,
                texture.WrapV,
                texture.WrapW,
                texture.AssetCacheKey);

        public static TextureEntry CreateCompressed(TextureCacheKey key, ShaderPreviewTexture texture, byte[] compressedPixels, int rawLength) =>
            new(
                key,
                rawTexture: null,
                compressedPixels: compressedPixels,
                rawPixelByteLength: rawLength,
                storedByteSize: compressedPixels.LongLength,
                texture.Width,
                texture.Height,
                texture.MipCount,
                texture.Format,
                texture.BytesPerBlock,
                texture.BlockCompressed,
                texture.Filter,
                texture.Wrap,
                texture.Anisotropy,
                texture.MipBias,
                texture.ArraySize,
                texture.Comparison,
                texture.VolumeDepth,
                texture.Dimension,
                texture.Srgb,
                texture.WrapV,
                texture.WrapW,
                texture.AssetCacheKey);

        public ShaderPreviewTexture Materialize()
        {
            if (CompressedPixels == null)
            {
                return RawTexture!;
            }

            var pixels = RawPixelByteLength == 0 ? Array.Empty<byte>() : new byte[RawPixelByteLength];
            if (RawPixelByteLength > 0)
            {
                int decoded = LZ4Codec.Decode(CompressedPixels, 0, CompressedPixels.Length, pixels, 0, pixels.Length);
                if (decoded != pixels.Length)
                {
                    throw new InvalidDataException($"Cached LZ4 texture payload decoded {decoded} bytes, expected {pixels.Length}.");
                }
            }

            return new ShaderPreviewTexture(
                Width,
                Height,
                MipCount,
                Format,
                BytesPerBlock,
                BlockCompressed,
                pixels,
                Filter,
                Wrap,
                Anisotropy,
                MipBias,
                ArraySize,
                Comparison,
                VolumeDepth,
                Dimension,
                Srgb,
                WrapV,
                WrapW)
            {
                AssetCacheKey = AssetCacheKey
            };
        }
    }

    private static readonly ShaderPreviewTextureDimension[] StubProbeDimensions =
    [
        ShaderPreviewTextureDimension.Texture2D,
        ShaderPreviewTextureDimension.Cube,
        ShaderPreviewTextureDimension.Texture2DArray,
        ShaderPreviewTextureDimension.Texture3D,
        ShaderPreviewTextureDimension.TextureCubeArray
    ];

    private sealed class CacheState
    {
        public readonly object ReaderLock = new();
        public readonly Dictionary<ReaderCacheKey, LinkedListNode<ReaderEntry>> Readers = new();
        public readonly LinkedList<ReaderEntry> ReaderLru = new();
        public readonly ConcurrentDictionary<ReaderCacheKey, Lazy<ShaderPreviewReader>> InFlightReaders = new();
        public readonly int MaxReaderEntries;
        public readonly long MaxReaderBytes;
        public long ReaderBytes;
        public long ReaderClearGeneration;

        public readonly object TextureLock = new();
        public readonly Dictionary<TextureCacheKey, LinkedListNode<TextureEntry>> Textures = new();
        public readonly LinkedList<TextureEntry> TextureLru = new();
        public readonly Dictionary<TextureCacheKey, WeakReference<ShaderPreviewTexture>> LiveTextures = new();
        public readonly ConcurrentDictionary<TextureCacheKey, Lazy<ShaderPreviewTexture>> InFlightTextures = new();
        public readonly int MaxTextureEntries;
        public readonly long MaxTextureBytes;
        public long TextureBytes;
        public long TextureUncompressedBytes;
        public int CompressedTextureCount;
        public int RawTextureCount;
        public long TextureClearGeneration;
        public int NextLiveTexturePruneCount;

        public CacheState(int maxReaderEntries, int maxTextureEntries, long maxTextureBytes, long maxReaderBytes)
        {
            MaxReaderEntries = maxReaderEntries;
            MaxTextureEntries = maxTextureEntries;
            MaxTextureBytes = maxTextureBytes;
            MaxReaderBytes = maxReaderBytes;
            NextLiveTexturePruneCount = Math.Max(256, maxTextureEntries * 2);
        }
    }

    private readonly CacheState _state;
    private readonly Func<string, bool, ShaderPreviewTextureDimension?, ShaderPreviewTexture?>? _gpuResidentStubLookup;

    internal ShaderPreviewSceneCache(
        int maxReaderEntries = DefaultMaxReaderEntries,
        int maxTextureEntries = DefaultMaxTextureEntries,
        long maxTextureBytes = DefaultMaxTextureBytes,
        long maxReaderBytes = DefaultMaxReaderBytes,
        Func<string, bool, ShaderPreviewTextureDimension?, ShaderPreviewTexture?>? gpuResidentStubLookup = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReaderEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReaderBytes);

        _state = new CacheState(maxReaderEntries, maxTextureEntries, maxTextureBytes, maxReaderBytes);
        _gpuResidentStubLookup = gpuResidentStubLookup;
    }

    private ShaderPreviewSceneCache(
        CacheState state,
        Func<string, bool, ShaderPreviewTextureDimension?, ShaderPreviewTexture?>? gpuResidentStubLookup)
    {
        _state = state;
        _gpuResidentStubLookup = gpuResidentStubLookup;
    }

    /// <summary>
    /// Creates a lightweight scoped view over this cache's reader, LZ4 texture, and live-reference storage
    /// that consults <paramref name="gpuResidentStubLookup"/> first without mutating shared cache state.
    /// </summary>
    internal ShaderPreviewSceneCache CreateScopedView(
        Func<string, bool, ShaderPreviewTextureDimension?, ShaderPreviewTexture?>? gpuResidentStubLookup)
    {
        if (gpuResidentStubLookup == null && _gpuResidentStubLookup == null)
        {
            return this;
        }

        return new ShaderPreviewSceneCache(_state, gpuResidentStubLookup);
    }

    internal int ReaderCount
    {
        get
        {
            lock (_state.ReaderLock)
            {
                return _state.Readers.Count;
            }
        }
    }

    internal long ReaderBytes
    {
        get
        {
            lock (_state.ReaderLock)
            {
                return _state.ReaderBytes;
            }
        }
    }

    internal long MaxReaderBytes => _state.MaxReaderBytes;

    internal int TextureCount
    {
        get
        {
            lock (_state.TextureLock)
            {
                return _state.Textures.Count;
            }
        }
    }

    /// <summary>Total bytes currently stored in RAM by the texture cache (compressed + raw fallback).</summary>
    internal long TextureBytes
    {
        get
        {
            lock (_state.TextureLock)
            {
                return _state.TextureBytes;
            }
        }
    }

    /// <summary>Alias for <see cref="TextureBytes"/> representing actual stored cache bytes.</summary>
    internal long TextureCompressedBytes => TextureBytes;

    /// <summary>Total logical uncompressed pixel bytes represented by all entries currently in the texture cache.</summary>
    internal long TextureUncompressedBytes
    {
        get
        {
            lock (_state.TextureLock)
            {
                return _state.TextureUncompressedBytes;
            }
        }
    }

    internal int CompressedTextureCount
    {
        get
        {
            lock (_state.TextureLock)
            {
                return _state.CompressedTextureCount;
            }
        }
    }

    internal int RawTextureCount
    {
        get
        {
            lock (_state.TextureLock)
            {
                return _state.RawTextureCount;
            }
        }
    }

    internal long MaxTextureBytes => _state.MaxTextureBytes;

    internal static long EstimateReaderMemoryBytes(ShaderPreviewReader? reader)
    {
        if (reader == null)
        {
            return 0L;
        }

        long estimated = reader.EstimatedMemoryBytes;
        return estimated > 0L ? estimated : 1024L;
    }

    internal static string BuildSerializedFileKey(SerializedFile? file)
    {
        if (file == null)
        {
            return string.Empty;
        }

        string fileName = file.fileName ?? string.Empty;
        string sourcePath = !string.IsNullOrWhiteSpace(file.originalPath)
            ? file.originalPath
            : file.fullName;
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return $"{fileName}#mem:{RuntimeHelpers.GetHashCode(file):x8}";
        }

        return $"{fileName}#{AssetHandle.BuildSourceHash(fileName, sourcePath)}";
    }

    internal static bool TryCreateReaderKey(Shader shader, out ReaderCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (shader.assetsFile == null || shader.m_PathID == 0)
        {
            key = default;
            return false;
        }

        string fileKey = BuildSerializedFileKey(shader.assetsFile);
        if (string.IsNullOrEmpty(fileKey))
        {
            key = default;
            return false;
        }

        key = new ReaderCacheKey(fileKey, shader.m_PathID);
        return true;
    }

    internal static bool TryCreateTextureKey(Texture texture, bool linearColorSpace, out TextureCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (texture.assetsFile == null || texture.m_PathID == 0)
        {
            key = default;
            return false;
        }

        string fileKey = BuildSerializedFileKey(texture.assetsFile);
        if (string.IsNullOrEmpty(fileKey))
        {
            key = default;
            return false;
        }

        key = new TextureCacheKey(fileKey, texture.m_PathID, linearColorSpace);
        return true;
    }

    internal static string BuildTextureAssetCacheKey(TextureCacheKey key, ShaderPreviewTextureDimension dimension) =>
        $"{key.SerializedFileName}:{key.PathID}:{(int)dimension}";

    private static bool IsSrgbAuthoredTexture(Texture asset) => asset switch
    {
        Cubemap cubemap => cubemap.Image?.m_ColorSpace == 1,
        Texture2D texture2D => texture2D.m_ColorSpace == 1,
        Texture2DArray texture2DArray => texture2DArray.m_ColorSpace == 1,
        Texture3D texture3D => texture3D.m_ColorSpace == 1,
        _ => true
    };

    internal bool TryGetReader(ReaderCacheKey key, out ShaderPreviewReader? reader)
    {
        lock (_state.ReaderLock)
        {
            if (_state.Readers.TryGetValue(key, out var node))
            {
                Promote(_state.ReaderLru, node);
                reader = node.Value.Reader;
                long currentBytes = EstimateReaderMemoryBytes(reader);
                if (currentBytes != node.Value.ByteSize)
                {
                    _state.ReaderBytes += currentBytes - node.Value.ByteSize;
                    node.Value = new ReaderEntry(key, reader, currentBytes);
                    EvictReadersToBudgetLocked(keepNode: node);
                }
                return true;
            }
        }

        reader = null;
        return false;
    }

    internal static ShaderPreviewReader ReadForPreview(Shader shader)
    {
        if (shader.platforms != null && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.Vulkan) >= 0 &&
            (Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11) < 0 ||
             ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Vulkan))
            return ShaderPreviewReader.ReadVulkan(shader);
        return ShaderPreviewReader.Read(shader);
    }

    internal ShaderPreviewReader GetOrAddReader(Shader shader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (!TryCreateReaderKey(shader, out var key))
        {
            return ReadForPreview(shader);
        }

        return GetOrAddReader(key, () => ReadForPreview(shader));
    }

    internal ShaderPreviewReader GetOrAddReader(ReaderCacheKey key, Func<ShaderPreviewReader> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (TryGetReader(key, out var cached) && cached != null)
        {
            return cached;
        }

        long generation = Volatile.Read(ref _state.ReaderClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewReader>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _state.InFlightReaders.GetOrAdd(key, createdLazy);

        try
        {
            var reader = activeLazy.Value;
            if (ReferenceEquals(activeLazy, createdLazy))
            {
                StoreReader(key, reader, generation);
            }
            return reader;
        }
        finally
        {
            if (ReferenceEquals(activeLazy, createdLazy))
            {
                _state.InFlightReaders.TryRemove(new KeyValuePair<ReaderCacheKey, Lazy<ShaderPreviewReader>>(key, createdLazy));
            }
        }
    }

    internal bool TryGetTexture(TextureCacheKey key, out ShaderPreviewTexture? texture) =>
        TryGetTextureCore(key, requiredDimension: null, expectedSrgb: null, out texture);

    private bool TryGetGpuResidentStub(
        TextureCacheKey key,
        ShaderPreviewTextureDimension? requiredDimension,
        bool? expectedSrgb,
        out ShaderPreviewTexture? stub)
    {
        var lookup = _gpuResidentStubLookup;
        if (lookup == null)
        {
            stub = null;
            return false;
        }

        bool srgb = expectedSrgb ?? key.LinearColorSpace;
        if (requiredDimension.HasValue)
        {
            string assetCacheKey = BuildTextureAssetCacheKey(key, requiredDimension.Value);
            var candidate = lookup(assetCacheKey, srgb, requiredDimension.Value);
            if (candidate != null
                && candidate.IsGpuResidentStub
                && candidate.Dimension == requiredDimension.Value
                && candidate.Srgb == srgb)
            {
                stub = candidate;
                return true;
            }

            stub = null;
            return false;
        }

        for (int i = 0; i < StubProbeDimensions.Length; i++)
        {
            var dim = StubProbeDimensions[i];
            string assetCacheKey = BuildTextureAssetCacheKey(key, dim);
            var candidate = lookup(assetCacheKey, srgb, dim);
            if (candidate != null
                && candidate.IsGpuResidentStub
                && candidate.Dimension == dim
                && candidate.Srgb == srgb)
            {
                stub = candidate;
                return true;
            }
        }

        stub = null;
        return false;
    }

    private bool TryGetTextureCore(
        TextureCacheKey key,
        ShaderPreviewTextureDimension? requiredDimension,
        bool? expectedSrgb,
        out ShaderPreviewTexture? texture)
    {
        if (TryGetGpuResidentStub(key, requiredDimension, expectedSrgb, out var stub))
        {
            texture = stub;
            return true;
        }

        TextureEntry entry;
        bool found;
        long generation;
        lock (_state.TextureLock)
        {
            if (_state.LiveTextures.TryGetValue(key, out var weakRef))
            {
                if (weakRef.TryGetTarget(out var live) && live.Pixels.Length > 0)
                {
                    if (!requiredDimension.HasValue || live.Dimension == requiredDimension.Value)
                    {
                        if (_state.Textures.TryGetValue(key, out var liveNode))
                        {
                            Promote(_state.TextureLru, liveNode);
                        }

                        texture = live;
                        return true;
                    }
                }
                else
                {
                    _state.LiveTextures.Remove(key);
                }
            }

            if (_state.Textures.TryGetValue(key, out var node))
            {
                if (requiredDimension.HasValue && node.Value.Dimension != requiredDimension.Value)
                {
                    texture = null;
                    return false;
                }

                Promote(_state.TextureLru, node);
                entry = node.Value;
                generation = Volatile.Read(ref _state.TextureClearGeneration);
                found = true;
            }
            else
            {
                entry = default;
                generation = 0;
                found = false;
            }
        }

        if (!found)
        {
            texture = null;
            return false;
        }

        var materialized = entry.Materialize();
        if (materialized.Pixels.Length > 0)
        {
            lock (_state.TextureLock)
            {
                if (Volatile.Read(ref _state.TextureClearGeneration) == generation)
                {
                    RecordLiveTextureLocked(key, materialized);
                }
            }
        }

        texture = materialized;
        return true;
    }

    internal ShaderPreviewTexture GetOrAddTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ShaderPreviewService.ValidateTextureDimension(asset, dimension);

        bool effectiveLinear = linearColorSpace && IsSrgbAuthoredTexture(asset);
        if (!TryCreateTextureKey(asset, effectiveLinear, out var key))
        {
            return ShaderTextureDecoder.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey: null, allowDirectMobileCompressed: true);
        }

        bool expectedSrgb = ShaderPreviewService.ComputeExpectedTextureSrgb(asset, effectiveLinear);
        if (TryGetTextureCore(key, dimension, expectedSrgb, out var cached) && cached != null)
        {
            return cached;
        }

        string assetCacheKey = BuildTextureAssetCacheKey(key, dimension);
        var decoded = GetOrAddTextureCore(
            key,
            dimension,
            expectedSrgb,
            () => ShaderTextureDecoder.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey, allowDirectMobileCompressed: true));
        return decoded.Dimension == dimension
            ? decoded
            : ShaderTextureDecoder.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey, allowDirectMobileCompressed: true);
    }

    internal ShaderPreviewTexture GetOrAddTexture(TextureCacheKey key, Func<ShaderPreviewTexture> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return GetOrAddTextureCore(key, requiredDimension: null, expectedSrgb: null, factory);
    }

    private ShaderPreviewTexture GetOrAddTextureCore(
        TextureCacheKey key,
        ShaderPreviewTextureDimension? requiredDimension,
        bool? expectedSrgb,
        Func<ShaderPreviewTexture> factory)
    {
        if (TryGetTextureCore(key, requiredDimension, expectedSrgb, out var cached) && cached != null)
        {
            return cached;
        }

        long generation = Volatile.Read(ref _state.TextureClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewTexture>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _state.InFlightTextures.GetOrAdd(key, createdLazy);

        try
        {
            var texture = activeLazy.Value;
            if (ReferenceEquals(activeLazy, createdLazy))
            {
                StoreTexture(key, texture, generation);
            }
            return texture;
        }
        finally
        {
            if (ReferenceEquals(activeLazy, createdLazy))
            {
                _state.InFlightTextures.TryRemove(new KeyValuePair<TextureCacheKey, Lazy<ShaderPreviewTexture>>(key, createdLazy));
            }
        }
    }

    internal void Clear() => Clear(clearSharedSegmentCache: true);

    internal void Clear(bool clearSharedSegmentCache)
    {
        lock (_state.ReaderLock)
        {
            Interlocked.Increment(ref _state.ReaderClearGeneration);
            _state.Readers.Clear();
            _state.ReaderLru.Clear();
            _state.ReaderBytes = 0;
        }
        _state.InFlightReaders.Clear();

        lock (_state.TextureLock)
        {
            Interlocked.Increment(ref _state.TextureClearGeneration);
            _state.Textures.Clear();
            _state.TextureLru.Clear();
            _state.LiveTextures.Clear();
            _state.NextLiveTexturePruneCount = Math.Max(256, _state.MaxTextureEntries * 2);
            _state.TextureBytes = 0;
            _state.TextureUncompressedBytes = 0;
            _state.CompressedTextureCount = 0;
            _state.RawTextureCount = 0;
        }
        _state.InFlightTextures.Clear();

        if (clearSharedSegmentCache)
        {
            SerializedShaderPreview.ClearSharedSegmentCache();
        }
    }

    internal bool HasInFlightDecodes => !_state.InFlightReaders.IsEmpty || !_state.InFlightTextures.IsEmpty;

    public long TrimToFraction(double retentionFactor) =>
        TrimToFraction(retentionFactor, out _);

    internal long TrimToFraction(double retentionFactor, out int itemsEvicted)
    {
        if (!double.IsFinite(retentionFactor))
        {
            throw new ArgumentOutOfRangeException(nameof(retentionFactor), retentionFactor, "Retention factor must be finite.");
        }

        double clamped = Math.Clamp(retentionFactor, 0.0, 1.0);
        itemsEvicted = 0;
        if (clamped >= 1.0)
        {
            return 0L;
        }

        long reclaimedBytes = 0L;
        int evictedCount = 0;

        lock (_state.ReaderLock)
        {
            int targetCount = clamped <= 0.0 ? 0 : (int)Math.Floor(_state.Readers.Count * clamped);
            long targetBytes = clamped <= 0.0 ? 0L : (long)Math.Floor(Math.Max(0L, _state.ReaderBytes) * clamped);
            while (_state.ReaderLru.Last is { } oldest
                && (clamped <= 0.0 || _state.Readers.Count > targetCount || _state.ReaderBytes > targetBytes))
            {
                _state.ReaderLru.RemoveLast();
                _state.Readers.Remove(oldest.Value.Key);
                long entryBytes = Math.Max(0L, oldest.Value.ByteSize);
                _state.ReaderBytes = Math.Max(0L, _state.ReaderBytes - entryBytes);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, entryBytes);
                evictedCount++;
            }

            if (clamped <= 0.0)
            {
                _state.Readers.TrimExcess();
                Interlocked.Increment(ref _state.ReaderClearGeneration);
            }
        }

        lock (_state.TextureLock)
        {
            int targetCount = clamped <= 0.0 ? 0 : (int)Math.Floor(_state.Textures.Count * clamped);
            long targetBytes = clamped <= 0.0 ? 0L : (long)Math.Floor(Math.Max(0L, _state.TextureBytes) * clamped);
            while (_state.TextureLru.Last is { } oldest
                && (clamped <= 0.0 || _state.Textures.Count > targetCount || _state.TextureBytes > targetBytes))
            {
                _state.TextureLru.RemoveLast();
                _state.Textures.Remove(oldest.Value.Key);
                long entryBytes = Math.Max(0L, oldest.Value.StoredByteSize);
                RemoveTextureEntryStatsLocked(oldest.Value);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, entryBytes);
                evictedCount++;
            }

            if (clamped <= 0.0)
            {
                _state.Textures.TrimExcess();
                Interlocked.Increment(ref _state.TextureClearGeneration);
                PruneDeadLiveTexturesLocked();
            }
        }

        itemsEvicted = evictedCount;
        return reclaimedBytes;
    }

    private static long SaturatingAdd(long current, long delta) =>
        delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

    private void StoreReader(ReaderCacheKey key, ShaderPreviewReader reader, long expectedGeneration)
    {
        long byteSize = EstimateReaderMemoryBytes(reader);
        if (byteSize > _state.MaxReaderBytes)
        {
            return;
        }

        lock (_state.ReaderLock)
        {
            if (Volatile.Read(ref _state.ReaderClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_state.Readers.TryGetValue(key, out var existing))
            {
                _state.ReaderBytes -= existing.Value.ByteSize;
                _state.ReaderLru.Remove(existing);
                _state.Readers.Remove(key);
            }

            var node = new LinkedListNode<ReaderEntry>(new ReaderEntry(key, reader, byteSize));
            _state.ReaderLru.AddFirst(node);
            _state.Readers.Add(key, node);
            _state.ReaderBytes += byteSize;

            EvictReadersToBudgetLocked(keepNode: node);
        }
    }

    private void EvictReadersToBudgetLocked(LinkedListNode<ReaderEntry>? keepNode)
    {
        while ((_state.Readers.Count > _state.MaxReaderEntries || _state.ReaderBytes > _state.MaxReaderBytes) && _state.ReaderLru.Last is { } oldest)
        {
            if (ReferenceEquals(oldest, keepNode) && _state.Readers.Count <= 1)
            {
                break;
            }

            if (ReferenceEquals(oldest, keepNode))
            {
                if (oldest.Previous is { } prior)
                {
                    _state.ReaderLru.Remove(prior);
                    _state.Readers.Remove(prior.Value.Key);
                    _state.ReaderBytes -= prior.Value.ByteSize;
                    continue;
                }
                break;
            }

            _state.ReaderLru.RemoveLast();
            _state.Readers.Remove(oldest.Value.Key);
            _state.ReaderBytes -= oldest.Value.ByteSize;
        }
    }

    private static readonly object s_lz4ScratchLock = new();
    private static readonly List<WeakReference<byte[]>> s_lz4ScratchPool = new(4);
    private const int MaxPooledSohLz4ScratchBytes = 64 * 1024;
    private const int MaxPooledLohLz4ScratchBytes = 16 * 1024 * 1024;

    private static byte[] RentLz4EncodeScratch(int minLength, out bool fromSohPool)
    {
        if (minLength <= MaxPooledSohLz4ScratchBytes)
        {
            fromSohPool = true;
            return ArrayPool<byte>.Shared.Rent(minLength);
        }

        fromSohPool = false;
        if (minLength <= MaxPooledLohLz4ScratchBytes)
        {
            long maxAcceptable = (long)minLength * 2L;
            lock (s_lz4ScratchLock)
            {
                byte[]? best = null;
                int bestIdx = -1;
                for (int i = 0; i < s_lz4ScratchPool.Count; i++)
                {
                    if (!s_lz4ScratchPool[i].TryGetTarget(out var buf))
                    {
                        // Forward scan: any prior bestIdx is strictly < i, so removing i never shifts bestIdx.
                        s_lz4ScratchPool.RemoveAt(i);
                        i--;
                        continue;
                    }

                    if (buf.Length >= minLength && buf.Length <= maxAcceptable && (best == null || buf.Length < best.Length))
                    {
                        best = buf;
                        bestIdx = i;
                    }
                }

                if (best != null)
                {
                    s_lz4ScratchPool.RemoveAt(bestIdx);
                    return best;
                }
            }
        }

        return new byte[minLength];
    }

    private static void ReturnLz4EncodeScratch(byte[] buffer, bool fromSohPool)
    {
        if (fromSohPool)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            return;
        }

        if (buffer.Length > MaxPooledLohLz4ScratchBytes)
        {
            return;
        }

        lock (s_lz4ScratchLock)
        {
            for (int i = s_lz4ScratchPool.Count - 1; i >= 0; i--)
            {
                if (!s_lz4ScratchPool[i].TryGetTarget(out _))
                {
                    s_lz4ScratchPool.RemoveAt(i);
                }
            }

            if (s_lz4ScratchPool.Count < 4)
            {
                s_lz4ScratchPool.Add(new WeakReference<byte[]>(buffer));
            }
        }
    }

    private static TextureEntry CreateTextureEntry(TextureCacheKey key, ShaderPreviewTexture texture)
    {
        var rawPixels = texture.Pixels ?? Array.Empty<byte>();
        int rawLength = rawPixels.Length;

        if (rawLength >= MinLz4CompressionBytes)
        {
            int maxEncoded = LZ4Codec.MaximumOutputSize(rawLength);
            byte[] encodeBuffer = RentLz4EncodeScratch(maxEncoded, out bool fromSohPool);
            try
            {
                int encodedLen = LZ4Codec.Encode(rawPixels, 0, rawLength, encodeBuffer, 0, maxEncoded, LZ4Level.L00_FAST);
                if (encodedLen > 0 && (long)encodedLen * 100L < (long)rawLength * Lz4MaxCompressedRatioPercent)
                {
                    var compressed = new byte[encodedLen];
                    Buffer.BlockCopy(encodeBuffer, 0, compressed, 0, encodedLen);
                    return TextureEntry.CreateCompressed(key, texture, compressed, rawLength);
                }
            }
            finally
            {
                ReturnLz4EncodeScratch(encodeBuffer, fromSohPool);
            }
        }

        return TextureEntry.CreateRaw(key, texture, rawLength);
    }

    private void RecordLiveTextureLocked(TextureCacheKey key, ShaderPreviewTexture texture)
    {
        if (texture.Pixels.Length == 0)
        {
            return;
        }

        _state.LiveTextures[key] = new WeakReference<ShaderPreviewTexture>(texture);
        if (_state.LiveTextures.Count > _state.NextLiveTexturePruneCount)
        {
            PruneDeadLiveTexturesLocked();
            int baseThreshold = Math.Max(256, _state.MaxTextureEntries * 2);
            _state.NextLiveTexturePruneCount = Math.Max(baseThreshold, _state.LiveTextures.Count + baseThreshold);
        }
    }

    private void PruneDeadLiveTexturesLocked()
    {
        List<TextureCacheKey>? deadKeys = null;
        foreach (var (k, weakRef) in _state.LiveTextures)
        {
            if (!weakRef.TryGetTarget(out var target) || target.Pixels.Length == 0)
            {
                deadKeys ??= new List<TextureCacheKey>();
                deadKeys.Add(k);
            }
        }

        if (deadKeys != null)
        {
            for (int i = 0; i < deadKeys.Count; i++)
            {
                _state.LiveTextures.Remove(deadKeys[i]);
            }
        }
    }

    private void StoreTexture(TextureCacheKey key, ShaderPreviewTexture texture, long expectedGeneration)
    {
        if (Volatile.Read(ref _state.TextureClearGeneration) != expectedGeneration)
        {
            return;
        }

        if (texture.IsGpuResidentStub)
        {
            return;
        }

        if (texture.Pixels.Length > 0)
        {
            lock (_state.TextureLock)
            {
                if (Volatile.Read(ref _state.TextureClearGeneration) != expectedGeneration)
                {
                    return;
                }

                RecordLiveTextureLocked(key, texture);
            }
        }

        var entry = CreateTextureEntry(key, texture);
        if (entry.StoredByteSize > _state.MaxTextureBytes)
        {
            return;
        }

        lock (_state.TextureLock)
        {
            if (Volatile.Read(ref _state.TextureClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_state.Textures.TryGetValue(key, out var existing))
            {
                RemoveTextureEntryStatsLocked(existing.Value);
                _state.TextureLru.Remove(existing);
                _state.Textures.Remove(key);
            }

            var node = new LinkedListNode<TextureEntry>(entry);
            _state.TextureLru.AddFirst(node);
            _state.Textures.Add(key, node);
            AddTextureEntryStatsLocked(entry);

            while ((_state.Textures.Count > _state.MaxTextureEntries || _state.TextureBytes > _state.MaxTextureBytes) && _state.TextureLru.Last is { } oldest)
            {
                _state.TextureLru.RemoveLast();
                _state.Textures.Remove(oldest.Value.Key);
                RemoveTextureEntryStatsLocked(oldest.Value);
            }
        }
    }

    private void AddTextureEntryStatsLocked(in TextureEntry entry)
    {
        _state.TextureBytes += entry.StoredByteSize;
        _state.TextureUncompressedBytes += entry.RawPixelByteLength;
        if (entry.IsCompressed)
        {
            _state.CompressedTextureCount++;
        }
        else
        {
            _state.RawTextureCount++;
        }
    }

    private void RemoveTextureEntryStatsLocked(in TextureEntry entry)
    {
        _state.TextureBytes -= entry.StoredByteSize;
        _state.TextureUncompressedBytes -= entry.RawPixelByteLength;
        if (entry.IsCompressed)
        {
            _state.CompressedTextureCount--;
        }
        else
        {
            _state.RawTextureCount--;
        }
    }

    private static void Promote<T>(LinkedList<T> list, LinkedListNode<T> node)
    {
        if (!ReferenceEquals(list.First, node))
        {
            list.Remove(node);
            list.AddFirst(node);
        }
    }
}
