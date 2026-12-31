#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Textures;
using AssetStudio.Caching;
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
    internal const long SharedMaxTextureBytes = 64L * 1024 * 1024;
    internal const int MinLz4CompressionBytes = 256;
    internal const int Lz4MaxCompressedRatioPercent = 92;

    internal static ShaderPreviewSceneCache Shared { get; } = CreateSessionCache();

    internal static ShaderPreviewSceneCache CreateSessionCache(
        long maxTextureBytes = SharedMaxTextureBytes,
        int maxTextureEntries = DefaultMaxTextureEntries) =>
        new(
            maxReaderEntries: int.MaxValue,
            maxTextureEntries: maxTextureEntries,
            maxTextureBytes: maxTextureBytes,
            maxReaderBytes: long.MaxValue);

    internal readonly record struct ReaderCacheKey(
        string SerializedFileName,
        long PathID,
        ShaderPreviewBackendKind Backend = ShaderPreviewBackendKind.Direct3D11);
    internal readonly record struct TextureCacheKey(
        string SerializedFileName,
        long PathID,
        bool LinearColorSpace,
        ShaderPreviewTextureDimension Dimension = ShaderPreviewTextureDimension.Texture2D);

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
            int unityTextureUsage,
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
            UnityTextureUsage = unityTextureUsage;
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
        public int UnityTextureUsage { get; }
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
                texture.UnityTextureUsage,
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
                texture.UnityTextureUsage,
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
                UnityTextureUsage = UnityTextureUsage,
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

    private sealed class SlruEntry<T>(T value)
    {
        public T Value = value;
        public int AccessCount;
        public bool InProtected;
        public LinkedListNode<SlruEntry<T>>? ListNode;
    }

    private sealed class CacheState
    {
        private const double ProbationRatio = 0.25;

        public readonly object ReaderLock = new();
        public readonly Dictionary<ReaderCacheKey, SlruEntry<ReaderEntry>> Readers = new();
        public readonly LinkedList<SlruEntry<ReaderEntry>> ReaderProbation = new();
        public readonly LinkedList<SlruEntry<ReaderEntry>> ReaderProtected = new();
        public readonly ConcurrentDictionary<ReaderCacheKey, Lazy<ShaderPreviewReader>> InFlightReaders = new();
        public readonly ConcurrentDictionary<(string FileKey, long PathId), byte> VulkanOnlyShaders = new();
        public readonly int MaxReaderEntries;
        public readonly long MaxReaderBytes;
        public readonly int ReaderProtectedMaxEntries;
        public readonly long ReaderProtectedMaxBytes;
        public long ReaderBytes;
        public long ReaderProtectedBytes;
        public long ReaderClearGeneration;
        public long ReaderHits;
        public long ReaderMisses;
        public long ReaderInFlightCoalesced;
        public long ReaderEvictions;

        public readonly object TextureLock = new();
        public readonly Dictionary<TextureCacheKey, SlruEntry<TextureEntry>> Textures = new();
        public readonly LinkedList<SlruEntry<TextureEntry>> TextureProbation = new();
        public readonly LinkedList<SlruEntry<TextureEntry>> TextureProtected = new();
        public readonly Dictionary<TextureCacheKey, WeakReference<ShaderPreviewTexture>> LiveTextures = new();
        public readonly ConcurrentDictionary<TextureCacheKey, Lazy<ShaderPreviewTexture>> InFlightTextures = new();
        public readonly int MaxTextureEntries;
        public readonly long MaxTextureBytes;
        public readonly int TextureProtectedMaxEntries;
        public readonly long TextureProtectedMaxBytes;
        public long TextureBytes;
        public long TextureProtectedBytes;
        public long TextureUncompressedBytes;
        public int CompressedTextureCount;
        public int RawTextureCount;
        public long TextureClearGeneration;
        public int NextLiveTexturePruneCount;
        public long TextureHits;
        public long TextureMisses;
        public long TextureInFlightCoalesced;
        public long TextureEvictions;

        public CacheState(int maxReaderEntries, int maxTextureEntries, long maxTextureBytes, long maxReaderBytes)
        {
            MaxReaderEntries = maxReaderEntries;
            MaxTextureEntries = maxTextureEntries;
            MaxTextureBytes = maxTextureBytes;
            MaxReaderBytes = maxReaderBytes;
            ReaderProtectedMaxEntries = maxReaderEntries < 4
                ? 0
                : Math.Clamp(maxReaderEntries - Math.Max(1, maxReaderEntries / 4), 1, maxReaderEntries - 1);
            ReaderProtectedMaxBytes = maxReaderEntries < 4 || maxReaderBytes <= 1
                ? 0
                : Math.Clamp(maxReaderBytes - Math.Max(1L, maxReaderBytes / 4L), 1L, maxReaderBytes - 1L);
            TextureProtectedMaxEntries = maxTextureEntries < 4 ? 0 : Math.Clamp((int)Math.Round(maxTextureEntries * (1.0 - ProbationRatio)), 1, maxTextureEntries - 1);
            TextureProtectedMaxBytes = maxTextureEntries < 4 || maxTextureBytes <= 1 ? 0 : Math.Clamp((long)Math.Round(maxTextureBytes * (1.0 - ProbationRatio)), 1L, maxTextureBytes - 1L);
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
    /// Creates a lightweight scoped view over this cache's reader, existing LZ4 texture, and live-reference storage
    /// that consults <paramref name="gpuResidentStubLookup"/> first without mutating shared cache state or LZ4-encoding
    /// newly decoded textures owned by the GPU worker.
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
    internal long ReaderHits => Interlocked.Read(ref _state.ReaderHits);
    internal long ReaderMisses => Interlocked.Read(ref _state.ReaderMisses);
    internal long ReaderInFlightCoalesced => Interlocked.Read(ref _state.ReaderInFlightCoalesced);
    internal long ReaderEvictions => Interlocked.Read(ref _state.ReaderEvictions);
    internal long TextureHits => Interlocked.Read(ref _state.TextureHits);
    internal long TextureMisses => Interlocked.Read(ref _state.TextureMisses);
    internal long TextureInFlightCoalesced => Interlocked.Read(ref _state.TextureInFlightCoalesced);
    internal long TextureEvictions => Interlocked.Read(ref _state.TextureEvictions);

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

    internal ShaderPreviewBackendKind ResolveEffectiveBackendForKey(
        string fileKey,
        long pathId,
        ShaderPreviewBackendKind requestedBackend) =>
        requestedBackend != ShaderPreviewBackendKind.Direct3D12 &&
        _state.VulkanOnlyShaders.ContainsKey((fileKey, pathId))
            ? ShaderPreviewBackendKind.Vulkan
            : requestedBackend;

    internal void MarkVulkanOnly(string fileKey, long pathId)
    {
        if (!string.IsNullOrEmpty(fileKey))
        {
            _state.VulkanOnlyShaders[(fileKey, pathId)] = 1;
        }
    }

    internal void TryAddReaderAlias(ReaderCacheKey key, ShaderPreviewReader reader)
    {
        long generation = Volatile.Read(ref _state.ReaderClearGeneration);
        lock (_state.ReaderLock)
        {
            if (Volatile.Read(ref _state.ReaderClearGeneration) != generation || _state.Readers.ContainsKey(key))
            {
                return;
            }
        }
        StoreReader(key, reader, generation);
    }

    internal static ShaderPreviewBackendKind ResolveRequestedBackend(ShaderPreviewBackendKind? preferredBackend = null) =>
        (preferredBackend ?? ShaderPreviewRendererFactory.Default.PreferredBackend) switch
        {
            ShaderPreviewBackendKind.Vulkan => ShaderPreviewBackendKind.Vulkan,
            ShaderPreviewBackendKind.Direct3D12 when GraphicsRouting.Current.RequestsSource && D3D12ShaderCompiler.IsAvailable =>
                ShaderPreviewBackendKind.Vulkan,
            ShaderPreviewBackendKind.Direct3D12 => ShaderPreviewBackendKind.Direct3D12,
            ShaderPreviewBackendKind.Direct3D11 when GraphicsRouting.Current.RequestsSource =>
                ShaderPreviewBackendKind.Vulkan,
            ShaderPreviewBackendKind.OpenGL when ShaderPreviewRendererFactory.Default.UsesOpenGlSpirvSource =>
                ShaderPreviewBackendKind.Vulkan,
            _ => ShaderPreviewBackendKind.Direct3D11
        };

    internal static bool SelectDirect3D12(ShaderCompilerPlatform[]? platforms)
    {
        if (platforms == null || Array.IndexOf(platforms, ShaderCompilerPlatform.D3D12) < 0) return false;
        bool hasSpirv = Array.IndexOf(platforms, ShaderCompilerPlatform.Vulkan) >= 0;
        if (!hasSpirv && Array.IndexOf(platforms, ShaderCompilerPlatform.D3D11) < 0) return true;
        var route = GraphicsRouting.Current;
        return route.Backend == ShaderPreviewBackendKind.Direct3D12 &&
            !(hasSpirv && route.RequestsSource && D3D12ShaderCompiler.IsAvailable);
    }

    internal static ShaderPreviewBackendKind ResolveEffectiveReaderBackend(
        Shader shader,
        ShaderPreviewBackendKind? preferredBackend = null)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (shader.platforms != null
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.Vulkan) >= 0
            && (Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11) < 0
                || ResolveRequestedBackend(preferredBackend) == ShaderPreviewBackendKind.Vulkan))
        {
            return ShaderPreviewBackendKind.Vulkan;
        }

        return ShaderPreviewBackendKind.Direct3D11;
    }

    internal static bool TryCreateReaderKey(Shader shader, out ReaderCacheKey key) =>
        TryCreateReaderKey(shader, preferredBackend: null, out key);

    internal static bool TryCreateReaderKey(Shader shader, ShaderPreviewBackendKind? preferredBackend, out ReaderCacheKey key)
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

        key = new ReaderCacheKey(fileKey, shader.m_PathID, ResolveEffectiveReaderBackend(shader, preferredBackend));
        return true;
    }

    internal static bool TryCreateTextureKey(Texture texture, bool linearColorSpace, out TextureCacheKey key) =>
        TryCreateTextureKey(texture, linearColorSpace, InferTextureDimension(texture), out key);

    internal static bool TryCreateTextureKey(
        Texture texture,
        bool linearColorSpace,
        ShaderPreviewTextureDimension dimension,
        out TextureCacheKey key)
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

        key = new TextureCacheKey(fileKey, texture.m_PathID, linearColorSpace, dimension);
        return true;
    }

    private static ShaderPreviewTextureDimension InferTextureDimension(Texture texture) => texture switch
    {
        Cubemap => ShaderPreviewTextureDimension.Cube,
        Texture2DArray => ShaderPreviewTextureDimension.Texture2DArray,
        Texture3D => ShaderPreviewTextureDimension.Texture3D,
        _ => ShaderPreviewTextureDimension.Texture2D
    };

    internal static string BuildTextureAssetCacheKey(TextureCacheKey key, ShaderPreviewTextureDimension dimension) =>
        $"{key.SerializedFileName}:{key.PathID}:{(int)dimension}";

    private static bool IsSrgbAuthoredTexture(Texture asset) =>
        ShaderTextureDecoder.IsSrgbAuthoredTexture(asset);

    internal bool TryGetReader(ReaderCacheKey key, out ShaderPreviewReader? reader)
    {
        long start = Stopwatch.GetTimestamp();
        if (TryGetReaderCore(key, out reader))
        {
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.Parsing,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return true;
        }

        Interlocked.Increment(ref _state.ReaderMisses);
        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
        return false;
    }

    private bool TryGetReaderCore(ReaderCacheKey key, out ShaderPreviewReader? reader)
    {
        lock (_state.ReaderLock)
        {
            if (_state.Readers.TryGetValue(key, out var entry))
            {
                long oldBytes = entry.Value.ByteSize;
                PromoteReaderLocked(entry);
                reader = entry.Value.Reader;
                long currentBytes = EstimateReaderMemoryBytes(reader);
                if (currentBytes != oldBytes)
                {
                    long delta = currentBytes - oldBytes;
                    _state.ReaderBytes += delta;
                    if (entry.InProtected)
                    {
                        _state.ReaderProtectedBytes += delta;
                    }
                    entry.Value = new ReaderEntry(key, reader, currentBytes);
                    CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: delta);
                    EvictReadersToBudgetLocked(keepNode: entry);
                }
                Interlocked.Increment(ref _state.ReaderHits);
                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Shader);
                return true;
            }
        }

        reader = null;
        return false;
    }

    internal static ShaderPreviewReader ReadForPreview(Shader shader) =>
        ReadForPreview(shader, ResolveEffectiveReaderBackend(shader));

    internal static ShaderPreviewReader ReadForPreview(Shader shader, ShaderPreviewBackendKind backend)
    {
        ArgumentNullException.ThrowIfNull(shader);
        if (shader.platforms != null
            && Array.IndexOf(shader.platforms, ShaderCompilerPlatform.Vulkan) >= 0
            && (Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11) < 0
                || backend == ShaderPreviewBackendKind.Vulkan))
        {
            return ShaderPreviewReader.ReadVulkan(shader);
        }

        return ShaderPreviewReader.Read(shader);
    }

    internal ShaderPreviewReader GetOrAddReader(Shader shader) =>
        GetOrAddReader(shader, preferredBackend: null);

    internal ShaderPreviewReader GetOrAddReader(Shader shader, ShaderPreviewBackendKind? preferredBackend)
    {
        ArgumentNullException.ThrowIfNull(shader);
        var effectiveBackend = ResolveEffectiveReaderBackend(shader, preferredBackend);
        if (!TryCreateReaderKey(shader, effectiveBackend, out var key))
        {
            return ReadForPreview(shader, effectiveBackend);
        }

        return GetOrAddReader(key, () => ReadForPreview(shader, effectiveBackend));
    }

    internal ShaderPreviewReader GetOrAddReader(ReaderCacheKey key, Func<ShaderPreviewReader> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        long start = Stopwatch.GetTimestamp();

        if (TryGetReaderCore(key, out var cached) && cached != null)
        {
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.Parsing,
                Stopwatch.GetTimestamp() - start,
                cacheHit: true);
            return cached;
        }

        long generation = Volatile.Read(ref _state.ReaderClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewReader>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _state.InFlightReaders.GetOrAdd(key, createdLazy);
        bool isOwner = ReferenceEquals(activeLazy, createdLazy);
        if (isOwner)
        {
            Interlocked.Increment(ref _state.ReaderMisses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Shader);
        }
        else
        {
            Interlocked.Increment(ref _state.ReaderInFlightCoalesced);
        }

        try
        {
            var reader = activeLazy.Value;
            if (isOwner)
            {
                StoreReader(key, reader, generation);
            }
            ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                ShaderPipelineStage.Parsing,
                Stopwatch.GetTimestamp() - start,
                cacheHit: false,
                coalesced: !isOwner);
            return reader;
        }
        finally
        {
            if (isOwner)
            {
                _state.InFlightReaders.TryRemove(new KeyValuePair<ReaderCacheKey, Lazy<ShaderPreviewReader>>(key, createdLazy));
            }
        }
    }

    internal bool TryGetTexture(TextureCacheKey key, out ShaderPreviewTexture? texture)
    {
        if (TryGetTextureCore(key, requiredDimension: null, expectedSrgb: null, out texture))
        {
            Interlocked.Increment(ref _state.TextureHits);
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Scene3D);
            return true;
        }

        Interlocked.Increment(ref _state.TextureMisses);
        CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Scene3D);
        return false;
    }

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
        ShaderPreviewTextureDimension targetDim = requiredDimension ?? key.Dimension;
        string assetCacheKey = BuildTextureAssetCacheKey(key, targetDim);
        var candidate = lookup(assetCacheKey, srgb, targetDim);
        if (candidate != null
            && candidate.IsGpuResidentStub
            && candidate.Dimension == targetDim
            && candidate.Srgb == srgb)
        {
            stub = candidate;
            return true;
        }

        if (!requiredDimension.HasValue)
        {
            for (int i = 0; i < StubProbeDimensions.Length; i++)
            {
                var dim = StubProbeDimensions[i];
                if (dim == targetDim)
                {
                    continue;
                }
                string probeAssetKey = BuildTextureAssetCacheKey(key, dim);
                var probeCandidate = lookup(probeAssetKey, srgb, dim);
                if (probeCandidate != null
                    && probeCandidate.IsGpuResidentStub
                    && probeCandidate.Dimension == dim
                    && probeCandidate.Srgb == srgb)
                {
                    stub = probeCandidate;
                    return true;
                }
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
                    if ((!requiredDimension.HasValue || live.Dimension == requiredDimension.Value)
                        && (!expectedSrgb.HasValue || live.Srgb == expectedSrgb.Value))
                    {
                        if (_state.Textures.TryGetValue(key, out var liveEntry))
                        {
                            PromoteTextureLocked(liveEntry);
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
                if ((requiredDimension.HasValue && node.Value.Dimension != requiredDimension.Value)
                    || (expectedSrgb.HasValue && node.Value.Srgb != expectedSrgb.Value))
                {
                    texture = null;
                    return false;
                }

                PromoteTextureLocked(node);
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
        if (!TryCreateTextureKey(asset, effectiveLinear, dimension, out var key))
        {
            return ShaderTextureDecoder.ReadTextureUncached(asset, dimension, effectiveLinear, assetCacheKey: null, allowDirectMobileCompressed: true);
        }

        bool expectedSrgb = ShaderPreviewService.ComputeExpectedTextureSrgb(asset, effectiveLinear);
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
            Interlocked.Increment(ref _state.TextureHits);
            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Scene3D);
            return cached;
        }

        long generation = Volatile.Read(ref _state.TextureClearGeneration);
        var createdLazy = new Lazy<ShaderPreviewTexture>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        var activeLazy = _state.InFlightTextures.GetOrAdd(key, createdLazy);
        bool isOwner = ReferenceEquals(activeLazy, createdLazy);
        if (isOwner)
        {
            Interlocked.Increment(ref _state.TextureMisses);
            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Scene3D);
        }
        else
        {
            Interlocked.Increment(ref _state.TextureInFlightCoalesced);
        }

        try
        {
            var texture = activeLazy.Value;
            if (isOwner)
            {
                StoreTexture(key, texture, generation);
            }
            return texture;
        }
        finally
        {
            if (isOwner)
            {
                _state.InFlightTextures.TryRemove(new KeyValuePair<TextureCacheKey, Lazy<ShaderPreviewTexture>>(key, createdLazy));
            }
        }
    }

    internal long ClearReaders(bool clearSharedSegmentCache = false)
    {
        long reclaimedBytes;
        lock (_state.ReaderLock)
        {
            Interlocked.Increment(ref _state.ReaderClearGeneration);
            reclaimedBytes = _state.ReaderBytes;
            _state.Readers.Clear();
            _state.ReaderProbation.Clear();
            _state.ReaderProtected.Clear();
            _state.ReaderBytes = 0;
            _state.ReaderProtectedBytes = 0;
            _state.Readers.TrimExcess();
            if (reclaimedBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: -reclaimedBytes);
            }
        }
        if (clearSharedSegmentCache)
        {
            SerializedShaderPreview.ClearSharedSegmentCache();
        }

        return reclaimedBytes;
    }

    internal void Clear() => Clear(clearSharedSegmentCache: true);

    internal void Clear(bool clearSharedSegmentCache)
    {
        lock (_state.ReaderLock)
        {
            Interlocked.Increment(ref _state.ReaderClearGeneration);
            long prevBytes = _state.ReaderBytes;
            _state.Readers.Clear();
            _state.ReaderProbation.Clear();
            _state.ReaderProtected.Clear();
            _state.ReaderBytes = 0;
            _state.ReaderProtectedBytes = 0;
            if (prevBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: -prevBytes);
            }
        }
        _state.InFlightReaders.Clear();
        _state.VulkanOnlyShaders.Clear();

        lock (_state.TextureLock)
        {
            Interlocked.Increment(ref _state.TextureClearGeneration);
            long prevBytes = _state.TextureBytes;
            _state.Textures.Clear();
            _state.TextureProbation.Clear();
            _state.TextureProtected.Clear();
            _state.LiveTextures.Clear();
            _state.NextLiveTexturePruneCount = Math.Max(256, _state.MaxTextureEntries * 2);
            _state.TextureBytes = 0;
            _state.TextureProtectedBytes = 0;
            _state.TextureUncompressedBytes = 0;
            _state.CompressedTextureCount = 0;
            _state.RawTextureCount = 0;
            if (prevBytes > 0L)
            {
                CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -prevBytes);
            }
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
            while (_state.Readers.Count > 0
                && (clamped <= 0.0 || _state.Readers.Count > targetCount || _state.ReaderBytes > targetBytes))
            {
                var victim = (_state.ReaderProbation.Last ?? _state.ReaderProtected.Last)?.Value;
                if (victim == null)
                {
                    break;
                }

                long entryBytes = Math.Max(0L, victim.Value.ByteSize);
                RemoveReaderEntryLocked(victim, isEviction: true);
                reclaimedBytes = SaturatingAdd(reclaimedBytes, entryBytes);
                evictedCount++;
            }

            if (clamped <= 0.0)
            {
                _state.Readers.TrimExcess();
                Interlocked.Increment(ref _state.ReaderClearGeneration);
            }
        }

        if (clamped <= 0.0)
        {
            _state.VulkanOnlyShaders.Clear();
        }
        else if (!_state.VulkanOnlyShaders.IsEmpty)
        {
            int targetVulkanOnly = (int)Math.Floor(_state.VulkanOnlyShaders.Count * clamped);
            int toRemove = _state.VulkanOnlyShaders.Count - targetVulkanOnly;
            if (toRemove > 0)
            {
                foreach (var k in _state.VulkanOnlyShaders.Keys)
                {
                    if (_state.VulkanOnlyShaders.TryRemove(k, out _) && --toRemove <= 0)
                    {
                        break;
                    }
                }
            }
        }

        lock (_state.TextureLock)
        {
            int targetCount = clamped <= 0.0 ? 0 : (int)Math.Floor(_state.Textures.Count * clamped);
            long targetBytes = clamped <= 0.0 ? 0L : (long)Math.Floor(Math.Max(0L, _state.TextureBytes) * clamped);
            while (_state.Textures.Count > 0
                && (clamped <= 0.0 || _state.Textures.Count > targetCount || _state.TextureBytes > targetBytes))
            {
                var victim = (_state.TextureProbation.Last ?? _state.TextureProtected.Last)?.Value;
                if (victim == null)
                {
                    break;
                }

                long entryBytes = Math.Max(0L, victim.Value.StoredByteSize);
                RemoveTextureEntryLocked(victim, isEviction: true);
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
        lock (_state.ReaderLock)
        {
            if (Volatile.Read(ref _state.ReaderClearGeneration) != expectedGeneration)
            {
                return;
            }

            if (_state.Readers.TryGetValue(key, out var existing))
            {
                RemoveReaderEntryLocked(existing, isEviction: false);
            }

            var slruEntry = new SlruEntry<ReaderEntry>(new ReaderEntry(key, reader, byteSize))
            {
                AccessCount = 1,
                InProtected = false
            };
            slruEntry.ListNode = _state.ReaderProbation.AddFirst(slruEntry);
            _state.Readers.Add(key, slruEntry);
            _state.ReaderBytes += byteSize;
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: byteSize);

            EvictReadersToBudgetLocked(keepNode: slruEntry);
        }
    }

    private void EvictReadersToBudgetLocked(SlruEntry<ReaderEntry>? keepNode)
    {
        while (_state.Readers.Count > _state.MaxReaderEntries || _state.ReaderBytes > _state.MaxReaderBytes)
        {
            SlruEntry<ReaderEntry>? victim = FindEvictableTail(_state.ReaderProbation, keepNode)
                ?? FindEvictableTail(_state.ReaderProtected, keepNode);
            if (victim == null)
            {
                break;
            }

            RemoveReaderEntryLocked(victim, isEviction: true);
        }
    }

    private void PromoteReaderLocked(SlruEntry<ReaderEntry> entry)
    {
        entry.AccessCount++;
        if (entry.ListNode == null)
        {
            return;
        }

        if (!entry.InProtected)
        {
            if (entry.AccessCount >= 2 && _state.ReaderProtectedMaxEntries > 0 && _state.ReaderProtectedMaxBytes > 0)
            {
                _state.ReaderProbation.Remove(entry.ListNode);
                entry.InProtected = true;
                _state.ReaderProtected.AddFirst(entry.ListNode);
                _state.ReaderProtectedBytes += entry.Value.ByteSize;
                while ((_state.ReaderProtected.Count > _state.ReaderProtectedMaxEntries
                        || _state.ReaderProtectedBytes > _state.ReaderProtectedMaxBytes)
                       && _state.ReaderProtected.Last is { } demoteNode)
                {
                    var demoted = demoteNode.Value;
                    _state.ReaderProtected.RemoveLast();
                    _state.ReaderProtectedBytes = Math.Max(0L, _state.ReaderProtectedBytes - demoted.Value.ByteSize);
                    demoted.InProtected = false;
                    _state.ReaderProbation.AddFirst(demoteNode);
                }
            }
            else if (!ReferenceEquals(_state.ReaderProbation.First, entry.ListNode))
            {
                _state.ReaderProbation.Remove(entry.ListNode);
                _state.ReaderProbation.AddFirst(entry.ListNode);
            }
        }
        else if (!ReferenceEquals(_state.ReaderProtected.First, entry.ListNode))
        {
            _state.ReaderProtected.Remove(entry.ListNode);
            _state.ReaderProtected.AddFirst(entry.ListNode);
        }
    }

    private void RemoveReaderEntryLocked(SlruEntry<ReaderEntry> entry, bool isEviction)
    {
        if (entry.ListNode != null)
        {
            if (entry.InProtected)
            {
                _state.ReaderProtected.Remove(entry.ListNode);
                _state.ReaderProtectedBytes = Math.Max(0L, _state.ReaderProtectedBytes - entry.Value.ByteSize);
            }
            else
            {
                _state.ReaderProbation.Remove(entry.ListNode);
            }
            entry.ListNode = null;
        }

        _state.Readers.Remove(entry.Value.Key);
        long bytes = Math.Max(0L, entry.Value.ByteSize);
        _state.ReaderBytes = Math.Max(0L, _state.ReaderBytes - bytes);
        if (bytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Shader, deltaBytes: -bytes);
        }
        if (isEviction)
        {
            Interlocked.Increment(ref _state.ReaderEvictions);
            CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Shader, reclaimedBytes: bytes);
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

        if (_gpuResidentStubLookup != null)
        {
            return;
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
                RemoveTextureEntryLocked(existing, isEviction: false);
            }

            var slruEntry = new SlruEntry<TextureEntry>(entry)
            {
                AccessCount = 1,
                InProtected = false
            };
            slruEntry.ListNode = _state.TextureProbation.AddFirst(slruEntry);
            _state.Textures.Add(key, slruEntry);
            AddTextureEntryStatsLocked(entry);
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: entry.StoredByteSize);

            while (_state.Textures.Count > _state.MaxTextureEntries || _state.TextureBytes > _state.MaxTextureBytes)
            {
                SlruEntry<TextureEntry>? victim = FindEvictableTail(_state.TextureProbation, keepNode: slruEntry)
                    ?? FindEvictableTail(_state.TextureProtected, keepNode: slruEntry);
                if (victim == null)
                {
                    break;
                }

                RemoveTextureEntryLocked(victim, isEviction: true);
            }
        }
    }

    private void PromoteTextureLocked(SlruEntry<TextureEntry> entry)
    {
        entry.AccessCount++;
        if (entry.ListNode == null)
        {
            return;
        }

        if (!entry.InProtected)
        {
            if (entry.AccessCount >= 2 && _state.TextureProtectedMaxEntries > 0 && _state.TextureProtectedMaxBytes > 0)
            {
                _state.TextureProbation.Remove(entry.ListNode);
                entry.InProtected = true;
                _state.TextureProtected.AddFirst(entry.ListNode);
                _state.TextureProtectedBytes += entry.Value.StoredByteSize;
                while ((_state.TextureProtected.Count > _state.TextureProtectedMaxEntries
                        || _state.TextureProtectedBytes > _state.TextureProtectedMaxBytes)
                       && _state.TextureProtected.Last is { } demoteNode)
                {
                    var demoted = demoteNode.Value;
                    _state.TextureProtected.RemoveLast();
                    _state.TextureProtectedBytes = Math.Max(0L, _state.TextureProtectedBytes - demoted.Value.StoredByteSize);
                    demoted.InProtected = false;
                    _state.TextureProbation.AddFirst(demoteNode);
                }
            }
            else if (!ReferenceEquals(_state.TextureProbation.First, entry.ListNode))
            {
                _state.TextureProbation.Remove(entry.ListNode);
                _state.TextureProbation.AddFirst(entry.ListNode);
            }
        }
        else if (!ReferenceEquals(_state.TextureProtected.First, entry.ListNode))
        {
            _state.TextureProtected.Remove(entry.ListNode);
            _state.TextureProtected.AddFirst(entry.ListNode);
        }
    }

    private void RemoveTextureEntryLocked(SlruEntry<TextureEntry> entry, bool isEviction)
    {
        if (entry.ListNode != null)
        {
            if (entry.InProtected)
            {
                _state.TextureProtected.Remove(entry.ListNode);
                _state.TextureProtectedBytes = Math.Max(0L, _state.TextureProtectedBytes - entry.Value.StoredByteSize);
            }
            else
            {
                _state.TextureProbation.Remove(entry.ListNode);
            }
            entry.ListNode = null;
        }

        _state.Textures.Remove(entry.Value.Key);
        long bytes = Math.Max(0L, entry.Value.StoredByteSize);
        RemoveTextureEntryStatsLocked(entry.Value);
        if (bytes > 0L)
        {
            CacheCoordinatorRegistry.Default.RecordResidentBytesDelta(CacheCategory.Scene3D, deltaBytes: -bytes);
        }
        if (isEviction)
        {
            Interlocked.Increment(ref _state.TextureEvictions);
            CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Scene3D, reclaimedBytes: bytes);
        }
    }

    private static SlruEntry<T>? FindEvictableTail<T>(LinkedList<SlruEntry<T>> list, SlruEntry<T>? keepNode)
    {
        for (var node = list.Last; node != null; node = node.Previous)
        {
            if (!ReferenceEquals(node.Value, keepNode))
            {
                return node.Value;
            }
        }
        return null;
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
}
