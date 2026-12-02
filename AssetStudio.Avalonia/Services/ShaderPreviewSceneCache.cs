#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Thread-safe, bounded LRU cache for parsed <see cref="ShaderPreviewReader"/> programs
/// and decoded <see cref="ShaderPreviewTexture"/> payloads shared across Scene 3D materials.
/// </summary>
internal sealed class ShaderPreviewSceneCache
{
    internal const int DefaultMaxReaderEntries = 256;
    internal const int DefaultMaxTextureEntries = 512;
    internal const long DefaultMaxTextureBytes = 256L * 1024 * 1024;

    internal static ShaderPreviewSceneCache Shared { get; } = new();

    internal readonly record struct ReaderCacheKey(string SerializedFileName, long PathID);
    internal readonly record struct TextureCacheKey(string SerializedFileName, long PathID, bool LinearColorSpace);

    private readonly struct ReaderEntry(ReaderCacheKey key, ShaderPreviewReader reader)
    {
        public ReaderCacheKey Key { get; } = key;
        public ShaderPreviewReader Reader { get; } = reader;
    }

    private readonly struct TextureEntry(TextureCacheKey key, ShaderPreviewTexture texture, long byteSize)
    {
        public TextureCacheKey Key { get; } = key;
        public ShaderPreviewTexture Texture { get; } = texture;
        public long ByteSize { get; } = byteSize;
    }

    private readonly object _readerLock = new();
    private readonly Dictionary<ReaderCacheKey, LinkedListNode<ReaderEntry>> _readers = new();
    private readonly LinkedList<ReaderEntry> _readerLru = new();
    private readonly ConcurrentDictionary<ReaderCacheKey, Lazy<ShaderPreviewReader>> _inFlightReaders = new();
    private readonly int _maxReaderEntries;
    private long _readerClearGeneration;

    private readonly object _textureLock = new();
    private readonly Dictionary<TextureCacheKey, LinkedListNode<TextureEntry>> _textures = new();
    private readonly LinkedList<TextureEntry> _textureLru = new();
    private readonly ConcurrentDictionary<TextureCacheKey, Lazy<ShaderPreviewTexture>> _inFlightTextures = new();
    private readonly int _maxTextureEntries;
    private readonly long _maxTextureBytes;
    private long _textureBytes;
    private long _textureClearGeneration;

    internal ShaderPreviewSceneCache(
        int maxReaderEntries = DefaultMaxReaderEntries,
        int maxTextureEntries = DefaultMaxTextureEntries,
        long maxTextureBytes = DefaultMaxTextureBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReaderEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureEntries);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTextureBytes);

        _maxReaderEntries = maxReaderEntries;
        _maxTextureEntries = maxTextureEntries;
        _maxTextureBytes = maxTextureBytes;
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
        $"{key.SerializedFileName}:{key.PathID}:{(int)dimension}:{(key.LinearColorSpace ? 1 : 0)}";

    internal bool TryGetReader(ReaderCacheKey key, out ShaderPreviewReader? reader)
    {
        lock (_readerLock)
        {
            if (_readers.TryGetValue(key, out var node))
            {
                Promote(_readerLru, node);
                reader = node.Value.Reader;
                return true;
            }
        }

        reader = null;
        return false;
    }

    internal ShaderPreviewReader GetOrAddReader(Shader shader)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (!TryCreateReaderKey(shader, out var key))
        {
            return ShaderPreviewReader.Read(shader);
        }

        return GetOrAddReader(key, () => ShaderPreviewReader.Read(shader));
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

    internal bool TryGetTexture(TextureCacheKey key, out ShaderPreviewTexture? texture)
    {
        lock (_textureLock)
        {
            if (_textures.TryGetValue(key, out var node))
            {
                Promote(_textureLru, node);
                texture = node.Value.Texture;
                return true;
            }
        }

        texture = null;
        return false;
    }

    internal ShaderPreviewTexture GetOrAddTexture(Texture asset, ShaderPreviewTextureDimension dimension, bool linearColorSpace)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ShaderPreviewService.ValidateTextureDimension(asset, dimension);

        if (!TryCreateTextureKey(asset, linearColorSpace, out var key))
        {
            return ShaderPreviewService.ReadTextureUncached(asset, dimension, linearColorSpace, assetCacheKey: null);
        }

        if (TryGetTexture(key, out var cached) && cached != null && cached.Dimension == dimension)
        {
            return cached;
        }

        string assetCacheKey = BuildTextureAssetCacheKey(key, dimension);
        var decoded = GetOrAddTexture(key, () => ShaderPreviewService.ReadTextureUncached(asset, dimension, linearColorSpace, assetCacheKey));
        return decoded.Dimension == dimension
            ? decoded
            : ShaderPreviewService.ReadTextureUncached(asset, dimension, linearColorSpace, assetCacheKey);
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
        }
        _inFlightReaders.Clear();

        lock (_textureLock)
        {
            Interlocked.Increment(ref _textureClearGeneration);
            _textures.Clear();
            _textureLru.Clear();
            _textureBytes = 0;
        }
        _inFlightTextures.Clear();
    }

    private void StoreReader(ReaderCacheKey key, ShaderPreviewReader reader, long expectedGeneration)
    {
        lock (_readerLock)
        {
            if (Volatile.Read(ref _readerClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_readers.TryGetValue(key, out var existing))
            {
                _readerLru.Remove(existing);
                _readers.Remove(key);
            }

            var node = new LinkedListNode<ReaderEntry>(new ReaderEntry(key, reader));
            _readerLru.AddFirst(node);
            _readers.Add(key, node);

            while (_readers.Count > _maxReaderEntries && _readerLru.Last is { } oldest)
            {
                _readerLru.RemoveLast();
                _readers.Remove(oldest.Value.Key);
            }
        }
    }

    private void StoreTexture(TextureCacheKey key, ShaderPreviewTexture texture, long expectedGeneration)
    {
        long byteSize = Math.Max(0L, texture.Pixels?.LongLength ?? 0L);
        if (byteSize > _maxTextureBytes)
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
                _textureBytes -= existing.Value.ByteSize;
                _textureLru.Remove(existing);
                _textures.Remove(key);
            }

            var node = new LinkedListNode<TextureEntry>(new TextureEntry(key, texture, byteSize));
            _textureLru.AddFirst(node);
            _textures.Add(key, node);
            _textureBytes += byteSize;

            while ((_textures.Count > _maxTextureEntries || _textureBytes > _maxTextureBytes) && _textureLru.Last is { } oldest)
            {
                _textureLru.RemoveLast();
                _textures.Remove(oldest.Value.Key);
                _textureBytes -= oldest.Value.ByteSize;
            }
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
