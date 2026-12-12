#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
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

    private readonly object _readerLock = new();
    private readonly Dictionary<ReaderCacheKey, LinkedListNode<ReaderEntry>> _readers = new();
    private readonly LinkedList<ReaderEntry> _readerLru = new();
    private readonly ConcurrentDictionary<ReaderCacheKey, Lazy<ShaderPreviewReader>> _inFlightReaders = new();
    private readonly int _maxReaderEntries;
    private readonly long _maxReaderBytes;
    private long _readerBytes;
    private long _readerClearGeneration;

    private readonly object _textureLock = new();
    private readonly Dictionary<TextureCacheKey, LinkedListNode<TextureEntry>> _textures = new();
    private readonly LinkedList<TextureEntry> _textureLru = new();
    private readonly ConcurrentDictionary<TextureCacheKey, Lazy<ShaderPreviewTexture>> _inFlightTextures = new();
    private readonly int _maxTextureEntries;
    private readonly long _maxTextureBytes;
    private long _textureBytes;
    private long _textureUncompressedBytes;
    private int _compressedTextureCount;
    private int _rawTextureCount;
    private long _textureClearGeneration;

    internal ShaderPreviewSceneCache(
        int maxReaderEntries = DefaultMaxReaderEntries,
        int maxTextureEntries = DefaultMaxTextureEntries,
        long maxTextureBytes = DefaultMaxTextureBytes,
        long maxReaderBytes = DefaultMaxReaderBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReaderEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReaderBytes);

        _maxReaderEntries = maxReaderEntries;
        _maxTextureEntries = maxTextureEntries;
        _maxTextureBytes = maxTextureBytes;
        _maxReaderBytes = maxReaderBytes;
    }

    internal int ReaderCount
    {
        get
        {
            lock (_readerLock)
            {
                return _readers.Count;
            }
        }
    }

    internal long ReaderBytes
    {
        get
        {
            lock (_readerLock)
            {
                return _readerBytes;
            }
        }
    }

    internal long MaxReaderBytes => _maxReaderBytes;

    internal int TextureCount
    {
        get
        {
            lock (_textureLock)
            {
                return _textures.Count;
            }
        }
    }

    /// <summary>Total bytes currently stored in RAM by the texture cache (compressed + raw fallback).</summary>
    internal long TextureBytes
    {
        get
        {
            lock (_textureLock)
            {
                return _textureBytes;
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
            lock (_textureLock)
            {
                return _textureUncompressedBytes;
            }
        }
    }

    internal int CompressedTextureCount
    {
        get
        {
            lock (_textureLock)
            {
                return _compressedTextureCount;
            }
        }
    }

    internal int RawTextureCount
    {
        get
        {
            lock (_textureLock)
            {
                return _rawTextureCount;
            }
        }
    }

    internal long MaxTextureBytes => _maxTextureBytes;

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
        lock (_readerLock)
        {
            if (_readers.TryGetValue(key, out var node))
            {
                Promote(_readerLru, node);
                reader = node.Value.Reader;
                long currentBytes = EstimateReaderMemoryBytes(reader);
                if (currentBytes != node.Value.ByteSize)
                {
                    _readerBytes += currentBytes - node.Value.ByteSize;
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

        long generation = Volatile.Read(ref _readerClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewReader>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _inFlightReaders.GetOrAdd(key, createdLazy);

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
                _inFlightReaders.TryRemove(new KeyValuePair<ReaderCacheKey, Lazy<ShaderPreviewReader>>(key, createdLazy));
            }
        }
    }

    internal bool TryGetTexture(TextureCacheKey key, out ShaderPreviewTexture? texture) =>
        TryGetTextureCore(key, requiredDimension: null, out texture);

    private bool TryGetTextureCore(
        TextureCacheKey key,
        ShaderPreviewTextureDimension? requiredDimension,
        out ShaderPreviewTexture? texture)
    {
        TextureEntry entry;
        bool found;
        lock (_textureLock)
        {
            if (_textures.TryGetValue(key, out var node))
            {
                if (requiredDimension.HasValue && node.Value.Dimension != requiredDimension.Value)
                {
                    texture = null;
                    return false;
                }

                Promote(_textureLru, node);
                entry = node.Value;
                found = true;
            }
            else
            {
                entry = default;
                found = false;
            }
        }

        if (!found)
        {
            texture = null;
            return false;
        }

        texture = entry.Materialize();
        return true;
    }

    internal ShaderPreviewTexture GetOrAddTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ShaderPreviewService.ValidateTextureDimension(asset, dimension);

        bool effectiveLinear = linearColorSpace && IsSrgbAuthoredTexture(asset);
        if (!TryCreateTextureKey(asset, effectiveLinear, out var key))
        {
            return ShaderPreviewService.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey: null);
        }

        if (TryGetTextureCore(key, dimension, out var cached) && cached != null)
        {
            return cached;
        }

        string assetCacheKey = BuildTextureAssetCacheKey(key, dimension);
        var decoded = GetOrAddTexture(key, () => ShaderPreviewService.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey));
        return decoded.Dimension == dimension
            ? decoded
            : ShaderPreviewService.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey);
    }

    internal ShaderPreviewTexture GetOrAddTexture(TextureCacheKey key, Func<ShaderPreviewTexture> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (TryGetTexture(key, out var cached) && cached != null)
        {
            return cached;
        }

        long generation = Volatile.Read(ref _textureClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewTexture>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _inFlightTextures.GetOrAdd(key, createdLazy);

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
                _inFlightTextures.TryRemove(new KeyValuePair<TextureCacheKey, Lazy<ShaderPreviewTexture>>(key, createdLazy));
            }
        }
    }

    internal void Clear()
    {
        lock (_readerLock)
        {
            Interlocked.Increment(ref _readerClearGeneration);
            _readers.Clear();
            _readerLru.Clear();
            _readerBytes = 0;
        }
        _inFlightReaders.Clear();

        lock (_textureLock)
        {
            Interlocked.Increment(ref _textureClearGeneration);
            _textures.Clear();
            _textureLru.Clear();
            _textureBytes = 0;
            _textureUncompressedBytes = 0;
            _compressedTextureCount = 0;
            _rawTextureCount = 0;
        }
        _inFlightTextures.Clear();

        SerializedShaderPreview.ClearSharedSegmentCache();
    }

    private void StoreReader(ReaderCacheKey key, ShaderPreviewReader reader, long expectedGeneration)
    {
        long byteSize = EstimateReaderMemoryBytes(reader);
        if (byteSize > _maxReaderBytes)
        {
            return;
        }

        lock (_readerLock)
        {
            if (Volatile.Read(ref _readerClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_readers.TryGetValue(key, out var existing))
            {
                _readerBytes -= existing.Value.ByteSize;
                _readerLru.Remove(existing);
                _readers.Remove(key);
            }

            var node = new LinkedListNode<ReaderEntry>(new ReaderEntry(key, reader, byteSize));
            _readerLru.AddFirst(node);
            _readers.Add(key, node);
            _readerBytes += byteSize;

            EvictReadersToBudgetLocked(keepNode: node);
        }
    }

    private void EvictReadersToBudgetLocked(LinkedListNode<ReaderEntry>? keepNode)
    {
        while ((_readers.Count > _maxReaderEntries || _readerBytes > _maxReaderBytes) && _readerLru.Last is { } oldest)
        {
            if (ReferenceEquals(oldest, keepNode) && _readers.Count <= 1)
            {
                break;
            }

            if (ReferenceEquals(oldest, keepNode))
            {
                if (oldest.Previous is { } prior)
                {
                    _readerLru.Remove(prior);
                    _readers.Remove(prior.Value.Key);
                    _readerBytes -= prior.Value.ByteSize;
                    continue;
                }
                break;
            }

            _readerLru.RemoveLast();
            _readers.Remove(oldest.Value.Key);
            _readerBytes -= oldest.Value.ByteSize;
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

    private void StoreTexture(TextureCacheKey key, ShaderPreviewTexture texture, long expectedGeneration)
    {
        if (Volatile.Read(ref _textureClearGeneration) != expectedGeneration)
        {
            return;
        }

        var entry = CreateTextureEntry(key, texture);
        if (entry.StoredByteSize > _maxTextureBytes)
        {
            return;
        }

        lock (_textureLock)
        {
            if (Volatile.Read(ref _textureClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_textures.TryGetValue(key, out var existing))
            {
                RemoveTextureEntryStatsLocked(existing.Value);
                _textureLru.Remove(existing);
                _textures.Remove(key);
            }

            var node = new LinkedListNode<TextureEntry>(entry);
            _textureLru.AddFirst(node);
            _textures.Add(key, node);
            AddTextureEntryStatsLocked(entry);

            while ((_textures.Count > _maxTextureEntries || _textureBytes > _maxTextureBytes) && _textureLru.Last is { } oldest)
            {
                _textureLru.RemoveLast();
                _textures.Remove(oldest.Value.Key);
                RemoveTextureEntryStatsLocked(oldest.Value);
            }
        }
    }

    private void AddTextureEntryStatsLocked(in TextureEntry entry)
    {
        _textureBytes += entry.StoredByteSize;
        _textureUncompressedBytes += entry.RawPixelByteLength;
        if (entry.IsCompressed)
        {
            _compressedTextureCount++;
        }
        else
        {
            _rawTextureCount++;
        }
    }

    private void RemoveTextureEntryStatsLocked(in TextureEntry entry)
    {
        _textureBytes -= entry.StoredByteSize;
        _textureUncompressedBytes -= entry.RawPixelByteLength;
        if (entry.IsCompressed)
        {
            _compressedTextureCount--;
        }
        else
        {
            _rawTextureCount--;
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
