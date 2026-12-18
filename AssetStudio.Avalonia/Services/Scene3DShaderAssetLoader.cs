#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record PreparedScene3DShaderMaterial(
    ShaderPreviewScene Scene,
    bool IsAnimated,
    bool RequiresFullMeshAttributes = false,
    ShaderPreviewFallbackKind FallbackKind = ShaderPreviewFallbackKind.NativeCompiled,
    IReadOnlyList<string>? FallbackNotes = null);

internal sealed record PreparedScene3DShaderMesh(ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices)
{
    public bool HasFullVertexData { get; init; } = true;
    public Scene3DOccluderMesh? Occluder { get; init; }
    public ShaderPreviewRenderer.PrepackedSplitSceneMesh? PrepackedSplit { get; init; }
}

internal sealed class PreparedSharedScene3DShaderMeshGroup : IDisposable
{
    private ShaderPreviewRenderer.PositionUv0Vertex[]? _stream0;
    private ShaderPreviewRenderer.ShadingVertex[]? _stream1;
    private ShaderPreviewRenderer.ExtendedVertex[]? _stream2;
    private uint[]? _combinedIndices;
    private int _disposed;

    public PreparedSharedScene3DShaderMeshGroup(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        ShaderPreviewRenderer.ExtendedVertex[]? stream2,
        uint[] combinedIndices,
        int vertexCount,
        int indexCount,
        D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] slices)
    {
        _stream0 = stream0;
        _stream1 = stream1;
        _stream2 = stream2;
        _combinedIndices = combinedIndices;
        VertexCount = vertexCount;
        IndexCount = indexCount;
        Slices = slices;
    }

    public int VertexCount { get; }
    public int IndexCount { get; }
    public bool HasExtendedStream => _stream2 != null;
    public D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] Slices { get; }
    public ReadOnlySpan<ShaderPreviewRenderer.PositionUv0Vertex> Stream0Span => (_stream0 ?? Array.Empty<ShaderPreviewRenderer.PositionUv0Vertex>()).AsSpan(0, VertexCount);
    public ReadOnlySpan<ShaderPreviewRenderer.ShadingVertex> Stream1Span => (_stream1 ?? Array.Empty<ShaderPreviewRenderer.ShadingVertex>()).AsSpan(0, VertexCount);
    public ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex> Stream2Span => _stream2 != null ? _stream2.AsSpan(0, VertexCount) : ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex>.Empty;
    public ReadOnlySpan<uint> CombinedIndicesSpan => (_combinedIndices ?? Array.Empty<uint>()).AsSpan(0, IndexCount);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref _stream0, null);
        Interlocked.Exchange(ref _stream1, null);
        Interlocked.Exchange(ref _stream2, null);
        Interlocked.Exchange(ref _combinedIndices, null);
    }
}

internal sealed record FastMeshHeaderBounds(
    string Name,
    int SubMeshCount,
    (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[] SubMeshBounds,
    System.Numerics.Vector3 FullMin,
    System.Numerics.Vector3 FullMax);

/// <summary>
/// Thread-safe, session-scoped read-only asset loader for Scene 3D real shaders with a bounded
/// LRU cache of open bundles. Resolves materials (including Unity Material Variant chains),
/// shaders, targeted cross-bundle textures, and meshes either read-only from already-loaded files
/// in the main <see cref="AssetsManager"/> or from a persistent session-local ephemeral
/// <see cref="AssetsManager"/> using lazy <see cref="UnityFsBlockStream"/> decompression.
/// Never mutates the main <see cref="AssetsManager"/> collections, never triggers UI asset-list
/// callbacks, and never sweeps unrelated <c>m_Externals</c> bundles.
/// </summary>
internal sealed partial class Scene3DShaderAssetSession : IDisposable
{
    internal const int DefaultMaxOpenBundles = 10;
    internal const long DefaultMaxOpenBundleBytes = 128L * 1024 * 1024;
    internal const int StandaloneFileStreamAssetsLruFloor = 3;
    private const int MaxVariantParentDepth = 8;
    private const int MaxShaderDependencyDepth = 4;
    private const int MaxLoggedWarningsPerSession = 12;

    private readonly record struct ResourceRegistration(BinaryReader Reader, string?[] Keys);

    private readonly record struct TerrainDataCacheKey(string FileName, string DiskPath, long PathId);

    private sealed class TerrainDataCacheKeyComparer : IEqualityComparer<TerrainDataCacheKey>
    {
        public static readonly TerrainDataCacheKeyComparer Instance = new();
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        public bool Equals(TerrainDataCacheKey x, TerrainDataCacheKey y) =>
            x.PathId == y.PathId
            && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DiskPath, y.DiskPath, PathComparison);

        public int GetHashCode(TerrainDataCacheKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty),
                PathComparer.GetHashCode(obj.DiskPath ?? string.Empty),
                obj.PathId);
    }

    private sealed class TerrainDataCacheScopeHandle(Scene3DShaderAssetSession owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndTerrainDataCacheScope();
            }
        }
    }

    private readonly record struct DiskPathCacheEntry(
        string? DiskPath,
        int IndexCountAtNegative,
        int LoadedFileCountAtNegative);

    private readonly record struct MeshFallbackItemMetadata(
        Mesh? SourceMesh,
        string? MeshSourceFileName,
        string? SourceFileName,
        long MeshPathId);

    private sealed record CachedSnapshotMeshMetadata(
        Scene3DPreviewSnapshot Snapshot,
        Dictionary<int, MeshFallbackItemMetadata> ByMeshIndex);

    private sealed class CachedBundleEntry : IDisposable
    {
        public required string FullDiskPath { get; init; }
        public List<SerializedFile> SerializedFiles { get; } = new(2);
        public List<Stream> Streams { get; } = new(1);
        public List<BinaryReader> ResourceReaders { get; } = new(2);
        public List<ResourceRegistration> ResourceRegistrations { get; } = new(2);
        public bool UsesWrapperManagerResources { get; set; }
        public bool IsStandaloneFileStreamAssets { get; set; }
        public long EstimatedMemoryBytes { get; set; }
        public long LastAccessTick;
        public LinkedListNode<CachedBundleEntry>? LruNode { get; set; }

        public void Dispose()
        {
            for (int i = 0; i < SerializedFiles.Count; i++)
            {
                var sf = SerializedFiles[i];
                try
                {
                    sf.ClearMaterializedObjects();
                    sf.reader?.Close();
                }
                catch
                {
                    // Best-effort cleanup of ephemeral serialized file reader.
                }
            }

            var closedReaders = new HashSet<BinaryReader>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < ResourceReaders.Count; i++)
            {
                var reader = ResourceReaders[i];
                if (reader != null && closedReaders.Add(reader))
                {
                    try { reader.Close(); } catch { }
                }
            }

            for (int i = 0; i < Streams.Count; i++)
            {
                try { Streams[i].Dispose(); } catch { }
            }

            SerializedFiles.Clear();
            ResourceReaders.Clear();
            ResourceRegistrations.Clear();
            Streams.Clear();
            LruNode = null;
        }
    }

    private readonly AssetsManager _mainAssetsManager;
    private readonly Func<string, string?> _resolveDiskPathByFileName;
    private readonly Func<bool>? _isProjectScanComplete;
    private readonly int _maxOpenBundles;
    private readonly long _maxOpenBundleBytes;
    private readonly ReaderWriterLockSlim _evictionLock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _bundleTableLock = new();
    private readonly Dictionary<string, CachedBundleEntry> _bundlesByDiskPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<CachedBundleEntry>> _bundlesByFileName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedBundleEntry> _bundlesByDiskPathFast = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedBundleEntry[]> _bundlesByFileNameFast = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fullPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CachedBundleEntry> _lruList = new();
    private long _lruClock;
    private readonly Dictionary<string, ManualResetEventSlim> _inFlightOpens = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedDiskPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DiskPathCacheEntry> _diskPathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Key, string Reason), byte> _loggedWarnings = new();
    private readonly ConcurrentDictionary<(string MaterialName, string ShaderName, ShaderPreviewFallbackKind Kind, string Reason), FallbackEntryCounter> _shaderFallbackEntries = new();
    private readonly object _terrainDataCacheLock = new();
    private int _terrainDataCacheScopeDepth;
    private ConcurrentDictionary<TerrainDataCacheKey, TerrainData>? _terrainDataPassCache;
    private CachedSnapshotMeshMetadata? _cachedSnapshotMeshMetadata;
    private AssetsManager? _activeManager;
    private int _openBundleCount;
    private long _openBundleEstimatedBytes;
    private long _openByteCapUsedBytes;
    private int _totalBundleOpenCount;
    private int _totalEvictedBundleCount;
    private int _emittedWarningCount;
    private int _missingMaterialCount;
    private int _recordedMissingMaterialCount;
    private int _missingShaderCount;
    private int _unsupportedShaderCount;
    private int _nativeCompiledShaderCount;
    private int _relaxedCompiledShaderCount;
    private int _approximatedFallbackShaderCount;
    private int _basicFallbackShaderCount;

    private sealed class FallbackEntryCounter
    {
        public int Count;
    }
    private int _totalShaderDiskDecodeCount;
    private int _lastBatchUniqueMeshDecodeCount;
    private int _lastBatchPreparedSliceCount;
    private int _lastBatchSharedGroupCount;
    private int _lastBatchSharedSliceCount;
    private int _lastBatchUniqueTerrainDecodeCount;
    private int _totalTerrainDataDecodeCount;
    private volatile bool _disposed;

    public Scene3DShaderAssetSession(
        AssetsManager mainAssetsManager,
        Func<string, string?> resolveDiskPathByFileName)
        : this(mainAssetsManager, resolveDiskPathByFileName, DefaultMaxOpenBundles, isProjectScanComplete: null, DefaultMaxOpenBundleBytes)
    {
    }

    public Scene3DShaderAssetSession(
        AssetsManager mainAssetsManager,
        Func<string, string?> resolveDiskPathByFileName,
        int maxOpenBundles,
        Func<bool>? isProjectScanComplete = null,
        long maxOpenBundleBytes = DefaultMaxOpenBundleBytes)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        if (maxOpenBundles < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOpenBundles), maxOpenBundles, "Max open bundles must be at least 1.");
        }
        if (maxOpenBundleBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOpenBundleBytes), maxOpenBundleBytes, "Max open bundle bytes must be non-negative.");
        }

        _mainAssetsManager = mainAssetsManager;
        _resolveDiskPathByFileName = resolveDiskPathByFileName;
        _maxOpenBundles = maxOpenBundles;
        _maxOpenBundleBytes = maxOpenBundleBytes;
        _isProjectScanComplete = isProjectScanComplete;
    }

    internal bool IsDisposed => _disposed;
    internal int OpenBundleCount => Volatile.Read(ref _openBundleCount);
    internal long OpenBundleEstimatedBytes => Volatile.Read(ref _openBundleEstimatedBytes);
    internal long OpenByteCapUsedBytes => Volatile.Read(ref _openByteCapUsedBytes);
    internal long MaxOpenBundleBytes => _maxOpenBundleBytes;
    internal int TotalBundleOpenCount => Volatile.Read(ref _totalBundleOpenCount);
    internal int TotalEvictedBundleCount => Volatile.Read(ref _totalEvictedBundleCount);
    internal int UniqueWarningCount => _loggedWarnings.Count;
    internal int MissingMaterialCount => Volatile.Read(ref _missingMaterialCount);
    internal int MissingShaderCount => Volatile.Read(ref _missingShaderCount);
    internal int UnsupportedShaderCount => Volatile.Read(ref _unsupportedShaderCount);
    internal int NativeCompiledShaderCount => Volatile.Read(ref _nativeCompiledShaderCount);
    internal int RelaxedCompiledShaderCount => Volatile.Read(ref _relaxedCompiledShaderCount);
    internal int ApproximatedFallbackShaderCount => Volatile.Read(ref _approximatedFallbackShaderCount);
    internal int BasicFallbackShaderCount => Volatile.Read(ref _basicFallbackShaderCount) + Math.Max(0, MissingMaterialCount - Volatile.Read(ref _recordedMissingMaterialCount));

    internal void RecordShaderOutcome(
        string? materialName,
        string? shaderName,
        ShaderPreviewFallbackKind kind,
        string? reason = null)
    {
        switch (kind)
        {
            case ShaderPreviewFallbackKind.NativeCompiled:
                Interlocked.Increment(ref _nativeCompiledShaderCount);
                return;
            case ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback:
                Interlocked.Increment(ref _relaxedCompiledShaderCount);
                break;
            case ShaderPreviewFallbackKind.ApproximatedPbr:
                Interlocked.Increment(ref _approximatedFallbackShaderCount);
                break;
            case ShaderPreviewFallbackKind.BasicFallback:
                Interlocked.Increment(ref _basicFallbackShaderCount);
                break;
        }

        string safeMat = string.IsNullOrWhiteSpace(materialName) ? "<unnamed>" : materialName.Trim();
        string safeShader = string.IsNullOrWhiteSpace(shaderName) ? "<unresolved>" : shaderName.Trim();
        string safeReason = string.IsNullOrWhiteSpace(reason) ? kind.ToString() : reason.Trim();
        var key = (safeMat, safeShader, kind, safeReason);

        if (_shaderFallbackEntries.TryGetValue(key, out var existing))
        {
            Interlocked.Increment(ref existing.Count);
            return;
        }

        if (_shaderFallbackEntries.Count < 512)
        {
            var added = _shaderFallbackEntries.GetOrAdd(key, static _ => new FallbackEntryCounter());
            Interlocked.Increment(ref added.Count);
        }
    }

    internal ShaderPreviewFallbackSummary GetShaderFallbackSummary()
    {
        var entries = new List<ShaderPreviewFallbackEntry>(_shaderFallbackEntries.Count);
        foreach (var kv in _shaderFallbackEntries)
        {
            int count = Volatile.Read(ref kv.Value.Count);
            if (count <= 0)
            {
                continue;
            }
            entries.Add(new ShaderPreviewFallbackEntry(
                kv.Key.MaterialName,
                kv.Key.ShaderName,
                kv.Key.Kind,
                kv.Key.Reason,
                count));
        }

        int unrecordedMissingMaterials = Math.Max(0, MissingMaterialCount - Volatile.Read(ref _recordedMissingMaterialCount));
        if (unrecordedMissingMaterials > 0)
        {
            entries.Add(new ShaderPreviewFallbackEntry(
                "<missing-material>",
                "<unresolved>",
                ShaderPreviewFallbackKind.BasicFallback,
                "Material asset could not be loaded for real shader preview.",
                unrecordedMissingMaterials));
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = b.Kind.CompareTo(a.Kind);
            if (cmp != 0) return cmp;
            cmp = b.OccurrenceCount.CompareTo(a.OccurrenceCount);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.ShaderName, b.ShaderName);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.MaterialName, b.MaterialName);
        });

        return new ShaderPreviewFallbackSummary(
            NativeCompiledCount: NativeCompiledShaderCount,
            RelaxedCompiledCount: RelaxedCompiledShaderCount,
            ApproximatedPbrCount: ApproximatedFallbackShaderCount,
            BasicFallbackCount: BasicFallbackShaderCount,
            FallbackEntries: entries);
    }
    internal int TotalShaderDiskDecodeCount => Volatile.Read(ref _totalShaderDiskDecodeCount);
    internal int LastBatchUniqueMeshDecodeCount => Volatile.Read(ref _lastBatchUniqueMeshDecodeCount);
    internal int LastBatchPreparedSliceCount => Volatile.Read(ref _lastBatchPreparedSliceCount);
    internal int LastBatchSharedGroupCount => Volatile.Read(ref _lastBatchSharedGroupCount);
    internal int LastBatchSharedSliceCount => Volatile.Read(ref _lastBatchSharedSliceCount);
    internal int LastBatchUniqueTerrainDecodeCount => Volatile.Read(ref _lastBatchUniqueTerrainDecodeCount);
    internal int TotalTerrainDataDecodeCount => Volatile.Read(ref _totalTerrainDataDecodeCount);

    internal int OpenStandaloneFileCount
    {
        get
        {
            lock (_bundleTableLock)
            {
                int count = 0;
                for (var node = _lruList.First; node != null; node = node.Next)
                {
                    if (node.Value.IsStandaloneFileStreamAssets)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    private bool NeedsLruTrim()
    {
        int openCount = Volatile.Read(ref _openBundleCount);
        if (openCount > _maxOpenBundles)
        {
            return true;
        }
        return _maxOpenBundleBytes > 0
            && openCount > 1
            && Volatile.Read(ref _openByteCapUsedBytes) > _maxOpenBundleBytes;
    }

    internal static bool ShouldCacheObjectInEphemeralFile(ClassIDType type) => type is not (
        ClassIDType.Texture2D
        or ClassIDType.Cubemap
        or ClassIDType.Texture2DArray
        or ClassIDType.Texture3D
        or ClassIDType.Shader
        or ClassIDType.Mesh
        or ClassIDType.Material);

    internal IDisposable BeginTerrainDataCacheScope()
    {
        lock (_terrainDataCacheLock)
        {
            _terrainDataCacheScopeDepth++;
            _terrainDataPassCache ??= new ConcurrentDictionary<TerrainDataCacheKey, TerrainData>(TerrainDataCacheKeyComparer.Instance);
        }
        return new TerrainDataCacheScopeHandle(this);
    }

    private void EndTerrainDataCacheScope()
    {
        lock (_terrainDataCacheLock)
        {
            if (_terrainDataCacheScopeDepth > 0)
            {
                _terrainDataCacheScopeDepth--;
            }
            if (_terrainDataCacheScopeDepth == 0)
            {
                _terrainDataPassCache?.Clear();
                _terrainDataPassCache = null;
            }
        }
    }

    public string? ResolveDiskPathCached(string? serializedFileName)
    {
        if (_disposed || string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        return ResolveDiskPathForSerializedFileName(serializedFileName);
    }

    public void TrimToCapacity()
    {
        if (_disposed)
        {
            return;
        }

        TryTrimLruToCapacity(blocking: true);
    }

    internal static List<List<T>> GroupWorkByBundle<T>(IReadOnlyList<T> items, Func<T, string?> bundleKeySelector)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(bundleKeySelector);

        var groups = new List<List<T>>();
        if (items.Count == 0)
        {
            return groups;
        }

        var groupByKey = new Dictionary<string, List<T>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string key = bundleKeySelector(item) ?? string.Empty;
            if (!groupByKey.TryGetValue(key, out var group))
            {
                group = new List<T>(4);
                groupByKey[key] = group;
                groups.Add(group);
            }
            group.Add(item);
        }

        return groups;
    }

    public PreparedScene3DShaderMaterial? TryPrepareMaterial(
        Scene3DPreviewSnapshot snapshot,
        Scene3DRenderItem item,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(cache);
        cancellationToken.ThrowIfCancellationRequested();

        bool inferHdrpLightmap = options == null || ReferenceEquals(options, Scene3DShaderPrepareOptions.Default);
        options = Scene3DShaderPrepareOptions.ForEnvironment(options, snapshot.Environment);
        if (options?.ScenePipeline == Pipelines.RenderPipelineKind.Hdrp && snapshot.Lightmaps.Count > 0)
        {
            bool sceneHasShadowmask = false;
            Scene3DLightmapEntry? itemLightmap = null;
            for (int i = 0; i < snapshot.Lightmaps.Count; i++)
            {
                var lm = snapshot.Lightmaps[i];
                if (lm.ShadowMask.IsValid)
                {
                    sceneHasShadowmask = true;
                }
                if (inferHdrpLightmap && item.LightmapIndex >= 0 && lm.Index == item.LightmapIndex)
                {
                    itemLightmap = lm;
                }
            }
            if (itemLightmap is { } matchedLm)
            {
                options = options with
                {
                    EnableLightmap = matchedLm.ColorLightmap.IsValid,
                    EnableDirLightmap = matchedLm.DirLightmap.IsValid,
                    EnableShadowmask = matchedLm.ShadowMask.IsValid,
                    HasSceneShadowmask = sceneHasShadowmask
                };
            }
            else if (sceneHasShadowmask)
            {
                options = options with { HasSceneShadowmask = true };
            }
        }
        if (item.TerrainDataId.Length != 0)
            options = (options ?? Scene3DShaderPrepareOptions.Default) with { TerrainMesh = snapshot.UniqueMeshes[item.MeshIndex] };

        if (_disposed)
        {
            return null;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            bool materialLocated = false;
            int slot = (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
                ? Math.Max(0, snapshot.UniqueMeshes[item.MeshIndex].FirstSubMesh)
                : 0;

            if (item.MaterialPathId != 0)
            {
                var prepared = TryPrepareMaterialByRef(
                    string.IsNullOrEmpty(item.MaterialSourceFileName) ? item.SourceFileName : item.MaterialSourceFileName,
                    item.MaterialPathId,
                    cache,
                    cancellationToken,
                    options,
                    out materialLocated,
                    item.MaterialAssetId);
                if (materialLocated)
                {
                    return prepared;
                }
            }
            else if (item.GameObjectPathId != 0)
            {
                var prepared = TryPrepareMaterialFromGameObject(
                    item.SourceFileName,
                    item.GameObjectPathId,
                    slot,
                    cache,
                    cancellationToken,
                    options,
                    out materialLocated);
                if (materialLocated)
                {
                    return prepared;
                }
            }

            Interlocked.Increment(ref _missingMaterialCount);
            Interlocked.Increment(ref _recordedMissingMaterialCount);
            if (item.MaterialPathId == 0 && item.TerrainDataId.Length == 0)
            {
                RecordShaderOutcome(item.Name, item.ShaderName, ShaderPreviewFallbackKind.BasicFallback, "Renderer has no assigned material asset.");
                return null;
            }
            string warnKey = BuildMaterialFailureKey(item);
            string diagnostic = item.TerrainDataId.Length != 0 && item.MaterialPathId == 0
                ? "the Terrain component has no material template"
                : BuildMissingMaterialDiagnostic(item, slot);
            RecordShaderOutcome(item.Name, item.ShaderName, ShaderPreviewFallbackKind.BasicFallback, diagnostic);
            LogWarningOnce(
                warnKey,
                "missing-material",
                $"Real shader view: material of '{item.Name}' could not be loaded ({diagnostic}).");
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    /// <summary>
    /// On-demand linear HDR skybox preparation for <see cref="Scene3DEnvironmentInfo.SkyboxMaterial"/>.
    /// Supports <c>Skybox/Procedural</c>, <c>Skybox/Cubemap</c>, <c>Skybox/6 Sided</c>, <c>Skybox/Panoramic</c>,
    /// custom skybox shaders, and Material Variant chains.
    /// </summary>
    public ShaderPreviewScene? TryPrepareSkyboxMaterial(
        Scene3DEnvironmentInfo environment,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var skyboxRef = environment.SkyboxMaterial;
        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, environment);
        if (_disposed || !skyboxRef.IsValid)
        {
            return null;
        }

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (!TryGetAssetSource(skyboxRef, ClassIDType.Material, out var effectiveFileName, out var indexedOriginalPath))
                return null;

            var mainMaterial = TryGetObjectReadOnly<Material>(_mainAssetsManager, effectiveFileName, skyboxRef.PathId, ClassIDType.Material, indexedOriginalPath);

            if (mainMaterial != null
                && (mainMaterial.m_Parent == null || mainMaterial.m_Parent.IsNull)
                && mainMaterial.m_Shader != null
                && !mainMaterial.m_Shader.IsNull
                && mainMaterial.assetsFile != null
                && TryResolveShaderInMainReadOnly(mainMaterial, out var mainShader)
                && mainShader != null
                && AreAllExternalAssetsResolvableInMain(_mainAssetsManager, mainMaterial, mainShader))
            {
                return PrepareSkyboxMaterialCore(
                    mainShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: ResolveHandleReadOnlyFromMain,
                    effectiveCache,
                    cancellationToken, options);
            }

            var ephemeralMaterial = TryLoadObjectEphemerally<Material>(
                effectiveFileName,
                skyboxRef.PathId,
                ClassIDType.Material,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);

            if (ephemeralMaterial == null)
            {
                LogWarningOnce(skyboxRef.EffectiveUniqueId, "skybox-unavailable",
                    $"Real shader view: could not load skybox material #{skyboxRef.PathId} from '{effectiveFileName}'.");
                return null;
            }
            return PrepareSkyboxMaterialInEphemeralManager(ephemeralMaterial, effectiveCache, cancellationToken, options);
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    /// <summary>
    /// On-demand URP <c>DecalProjector</c> material preparation (<c>DBufferProjector</c> + optional
    /// <c>DecalProjectorForwardEmissive</c>, or <c>DecalScreenSpaceProjector</c>), supporting Material Variant chains and cross-bundle textures.
    /// </summary>
    public ShaderPreviewScene? TryPrepareUrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(projector);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed || projector.MaterialPathId == 0)
        {
            return null;
        }

        string rawFileName = string.IsNullOrEmpty(projector.MaterialSourceFileName)
            ? projector.SourceFileName
            : projector.MaterialSourceFileName;
        var materialRef = new Scene3DAssetRef(rawFileName, projector.MaterialPathId);
        if (!materialRef.IsValid)
        {
            return null;
        }

        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, environment);
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            string effectiveFileName = rawFileName;
            string? indexedOriginalPath = projector.MaterialOriginalPath;
            if (TryGetAssetSource(materialRef, ClassIDType.Material, out var resolvedFile, out var resolvedPath))
            {
                effectiveFileName = resolvedFile;
                indexedOriginalPath ??= resolvedPath;
            }
            if (string.IsNullOrWhiteSpace(effectiveFileName))
            {
                return null;
            }

            var mainMaterial = TryGetObjectReadOnly<Material>(
                _mainAssetsManager, effectiveFileName, projector.MaterialPathId, ClassIDType.Material, indexedOriginalPath);
            if (mainMaterial != null
                && (mainMaterial.m_Parent == null || mainMaterial.m_Parent.IsNull)
                && mainMaterial.m_Shader != null
                && !mainMaterial.m_Shader.IsNull
                && mainMaterial.assetsFile != null
                && TryResolveShaderInMainReadOnly(mainMaterial, out var mainShader)
                && mainShader != null
                && AreAllExternalAssetsResolvableInMain(_mainAssetsManager, mainMaterial, mainShader))
            {
                return PrepareUrpDecalProjectorCore(
                    mainShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: ResolveHandleReadOnlyFromMain,
                    effectiveCache,
                    cancellationToken,
                    options);
            }

            var ephemeralMaterial = TryLoadObjectEphemerally<Material>(
                effectiveFileName,
                projector.MaterialPathId,
                ClassIDType.Material,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);
            if (ephemeralMaterial != null)
            {
                return PrepareUrpDecalProjectorInEphemeralManager(ephemeralMaterial, effectiveCache, cancellationToken, options);
            }

            if (mainMaterial != null && TryResolveShaderInMainReadOnly(mainMaterial, out var fallbackShader) && fallbackShader != null)
            {
                return PrepareUrpDecalProjectorCore(
                    fallbackShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: ResolveHandleReadOnlyFromMain,
                    effectiveCache,
                    cancellationToken,
                    options);
            }

            LogWarningOnce(
                $"{effectiveFileName}#{projector.MaterialPathId}",
                "urp-decal-projector-unavailable",
                $"Real shader view: could not load URP DecalProjector material '{projector.MaterialName}' (#{projector.MaterialPathId}) from '{effectiveFileName}'.");
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    /// <summary>
    /// On-demand HDRP <c>DecalProjector</c> material preparation (<c>DBufferProjector</c> + optional
    /// <c>DecalProjectorForwardEmissive</c>), supporting Material Variant chains and cross-bundle textures.
    /// </summary>
    public ShaderPreviewScene? TryPrepareHdrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(projector);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed || projector.MaterialPathId == 0)
        {
            return null;
        }

        string rawFileName = string.IsNullOrEmpty(projector.MaterialSourceFileName)
            ? projector.SourceFileName
            : projector.MaterialSourceFileName;
        var materialRef = new Scene3DAssetRef(rawFileName, projector.MaterialPathId);
        if (!materialRef.IsValid)
        {
            return null;
        }

        var options = Scene3DShaderPrepareOptions.ForEnvironment(null, environment);
        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            string effectiveFileName = rawFileName;
            string? indexedOriginalPath = projector.MaterialOriginalPath;
            if (TryGetAssetSource(materialRef, ClassIDType.Material, out var resolvedFile, out var resolvedPath))
            {
                effectiveFileName = resolvedFile;
                indexedOriginalPath ??= resolvedPath;
            }
            if (string.IsNullOrWhiteSpace(effectiveFileName))
            {
                return null;
            }

            var mainMaterial = TryGetObjectReadOnly<Material>(
                _mainAssetsManager, effectiveFileName, projector.MaterialPathId, ClassIDType.Material, indexedOriginalPath);
            if (mainMaterial != null
                && (mainMaterial.m_Parent == null || mainMaterial.m_Parent.IsNull)
                && mainMaterial.m_Shader != null
                && !mainMaterial.m_Shader.IsNull
                && mainMaterial.assetsFile != null
                && TryResolveShaderInMainReadOnly(mainMaterial, out var mainShader)
                && mainShader != null
                && AreAllExternalAssetsResolvableInMain(_mainAssetsManager, mainMaterial, mainShader))
            {
                return PrepareHdrpDecalProjectorCore(
                    mainShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: ResolveHandleReadOnlyFromMain,
                    effectiveCache,
                    cancellationToken,
                    options);
            }

            var ephemeralMaterial = TryLoadObjectEphemerally<Material>(
                effectiveFileName,
                projector.MaterialPathId,
                ClassIDType.Material,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);
            if (ephemeralMaterial != null)
            {
                return PrepareHdrpDecalProjectorInEphemeralManager(ephemeralMaterial, effectiveCache, cancellationToken, options);
            }

            if (mainMaterial != null && TryResolveShaderInMainReadOnly(mainMaterial, out var fallbackShader) && fallbackShader != null)
            {
                return PrepareHdrpDecalProjectorCore(
                    fallbackShader,
                    mainMaterial,
                    loadExternalSources: static (_, _) => { },
                    resolveAsset: ResolveHandleReadOnlyFromMain,
                    effectiveCache,
                    cancellationToken,
                    options);
            }

            LogWarningOnce(
                $"{effectiveFileName}#{projector.MaterialPathId}",
                "decal-projector-unavailable",
                $"Real shader view: could not load HDRP DecalProjector material '{projector.MaterialName}' (#{projector.MaterialPathId}) from '{effectiveFileName}'.");
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    /// <summary>
    /// On-demand texture loader supporting BOTH <see cref="Texture2D"/> (lightmaps, directionality, shadowmasks)
    /// and <see cref="Cubemap"/> (reflection probes, custom/generated skybox reflections) via <see cref="ClassIDType.UnknownType"/>.
    /// </summary>
    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat) =>
        TryPrepareTexture(textureRef, linearColorSpace, cache: null, cancellationToken, out sourceFormat);

    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        ShaderPreviewSceneCache? cache,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat)
    {
        sourceFormat = default;
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || !textureRef.IsValid)
        {
            return null;
        }

        var effectiveCache = cache ?? ShaderPreviewSceneCache.Shared;
        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (!TryGetAssetSource(textureRef, ClassIDType.UnknownType, out var effectiveFileName, out var indexedOriginalPath))
                return null;

            // 1. Try read-only from main AssetsManager first (fall through to ephemeral if .resS data is unavailable).
            var mainTex = TryGetObjectReadOnly<Texture>(_mainAssetsManager, effectiveFileName, textureRef.PathId, ClassIDType.UnknownType, indexedOriginalPath);
            if (mainTex != null && TryDecodeSceneTexture(mainTex, linearColorSpace, effectiveCache, out var fromMain, out sourceFormat))
            {
                return fromMain;
            }

            // 2. Load ephemerally from disk (opens the bundle and its .resS streams).
            var ephemeralTex = TryLoadObjectEphemerally<Texture>(
                effectiveFileName,
                textureRef.PathId,
                ClassIDType.UnknownType,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);

            if (ephemeralTex != null && TryDecodeSceneTexture(ephemeralTex, linearColorSpace, effectiveCache, out var fromEphemeral, out sourceFormat))
            {
                return fromEphemeral;
            }

            sourceFormat = default;
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    /// <summary>
    /// On-demand loader for Unity <see cref="LightProbes"/> assets referenced by <see cref="Scene3DEnvironmentInfo.LightProbesAsset"/>.
    /// </summary>
    public LightProbes? TryLoadLightProbes(
        Scene3DAssetRef probesRef,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || !probesRef.IsValid)
        {
            return null;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (!TryGetAssetSource(probesRef, ClassIDType.LightProbes, out var effectiveFileName, out var indexedOriginalPath))
                return null;

            var mainProbes = TryGetObjectReadOnly<LightProbes>(_mainAssetsManager, effectiveFileName, probesRef.PathId, ClassIDType.LightProbes, indexedOriginalPath);
            if (mainProbes != null)
            {
                return mainProbes;
            }

            return TryLoadObjectEphemerally<LightProbes>(
                effectiveFileName,
                probesRef.PathId,
                ClassIDType.LightProbes,
                cancellationToken,
                preferredDiskPath: indexedOriginalPath);
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    private bool TryDecodeSceneTexture(
        Texture texture,
        bool linearColorSpace,
        ShaderPreviewSceneCache cache,
        out ShaderPreviewTexture? decoded,
        out TextureFormat sourceFormat)
    {
        decoded = null;
        sourceFormat = default;

        ShaderPreviewTextureDimension dimension;
        if (texture is Cubemap cubemap)
        {
            if (cubemap.IsTruncated || cubemap.Image == null)
            {
                return false;
            }
            dimension = ShaderPreviewTextureDimension.Cube;
            sourceFormat = cubemap.Image.m_TextureFormat;
        }
        else if (texture is Texture2D tex2d)
        {
            dimension = ShaderPreviewTextureDimension.Texture2D;
            sourceFormat = tex2d.m_TextureFormat;
        }
        else
        {
            return false;
        }

        try
        {
            decoded = ShaderPreviewService.ReadTexture(texture, dimension, linearColorSpace, cache);
            return decoded != null;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException or ObjectDisposedException)
        {
            LogWarningOnce(
                $"{texture.assetsFile?.fileName ?? string.Empty}#{texture.m_PathID}",
                "scene-texture-decode-failed",
                $"Real shader view: texture '{texture.m_Name}' ({sourceFormat}) could not be decoded: {ex.Message}");
            decoded = null;
            return false;
        }
    }

    public PreparedScene3DShaderMesh? TryPrepareMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || (uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return null;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return null;
            }

            var unique = snapshot.UniqueMeshes[meshIndex];
            if (unique.TerrainPatch is { } patch)
            {
                var payload = capturedFallbackPayload ?? Scene3DTerrainGeometry.Build(unique.SourceTerrain ??
                    ReadTerrainData(unique.MeshSourceFileName, unique.MeshOriginalPath, unique.MeshPathId, cancellationToken), patch);
                return payload.IsValid ? ConvertPayloadToVertices(payload) with { HasFullVertexData = true } : null;
            }

            // 1. Prefer the retained Unity Mesh directly when available so tangents, vertex colors,
            //    and UV1 are preserved without disk I/O.
            if (unique.SourceMesh != null
                && TryBuildSceneMeshVertices(unique.SourceMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromUniqueSource))
            {
                return fromUniqueSource;
            }

            // Locate fallback metadata (SourceMesh / MeshSourceFileName / SourceFileName / MeshPathId)
            // in O(1) from the pre-indexed snapshot lookup instead of linearly scanning snapshot.Items per mesh.
            Mesh? itemSourceMesh = null;
            string? fallbackItemMeshFile = null;
            string? fallbackItemSceneFile = null;
            long fallbackItemMeshPathId = 0;
            var metaByMesh = GetOrBuildSnapshotMeshMetadata(snapshot);
            if (metaByMesh.TryGetValue(meshIndex, out var meta))
            {
                itemSourceMesh = meta.SourceMesh;
                fallbackItemMeshFile = meta.MeshSourceFileName;
                fallbackItemSceneFile = meta.SourceFileName;
                fallbackItemMeshPathId = meta.MeshPathId;
            }

            if (itemSourceMesh != null
                && !ReferenceEquals(itemSourceMesh, unique.SourceMesh)
                && TryBuildSceneMeshVertices(itemSourceMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromItemSource))
            {
                return fromItemSource;
            }

            long meshPathId = unique.MeshPathId != 0 ? unique.MeshPathId : fallbackItemMeshPathId;
            if (meshPathId != 0)
            {
                string? rawMeshFile = !string.IsNullOrWhiteSpace(unique.MeshSourceFileName)
                    ? unique.MeshSourceFileName
                    : (!string.IsNullOrWhiteSpace(fallbackItemMeshFile) ? fallbackItemMeshFile : fallbackItemSceneFile);

                string? effectiveMeshFile = rawMeshFile;
                string? indexedOriginalPath = unique.MeshOriginalPath;
                if (indexedOriginalPath == null && !string.IsNullOrWhiteSpace(rawMeshFile))
                {
                    TryResolveIndexedOriginForAsset(rawMeshFile, meshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                    if (!string.IsNullOrWhiteSpace(originSf))
                    {
                        effectiveMeshFile = originSf;
                    }
                }

                // 2. Try read-only from main AssetsManager first (if stream data is unavailable in main,
                //    fall through to the ephemeral disk loader which opens the bundle and its .resS).
                var mainMesh = TryGetObjectReadOnly<Mesh>(_mainAssetsManager, effectiveMeshFile, meshPathId, ClassIDType.Mesh, indexedOriginalPath);
                if (mainMesh == null && indexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(rawMeshFile)
                    && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
                {
                    mainMesh = TryGetObjectReadOnly<Mesh>(_mainAssetsManager, rawMeshFile, meshPathId, ClassIDType.Mesh);
                }

                if (mainMesh != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryBuildSceneMeshVertices(mainMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromMain))
                    {
                        return fromMain;
                    }
                }

                // 3. Load ephemerally from disk (with indexed original path and .resS readers) so real
                //    Unity Mesh attributes (m_Tangents, m_Colors, m_UV1) are preserved instead of dropping
                //    to the 8-float interleaved OpenGL payload.
                var ephemeralMesh = TryLoadObjectEphemerally<Mesh>(
                    effectiveMeshFile,
                    meshPathId,
                    ClassIDType.Mesh,
                    cancellationToken,
                    preferredDiskPath: indexedOriginalPath);
                if (ephemeralMesh == null && indexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(rawMeshFile)
                    && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
                {
                    ephemeralMesh = TryLoadObjectEphemerally<Mesh>(
                        rawMeshFile,
                        meshPathId,
                        ClassIDType.Mesh,
                        cancellationToken,
                        preferredDiskPath: indexedOriginalPath);
                }
                if (ephemeralMesh == null && indexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(fallbackItemSceneFile)
                    && !string.Equals(fallbackItemSceneFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(fallbackItemSceneFile, rawMeshFile, StringComparison.OrdinalIgnoreCase))
                {
                    ephemeralMesh = TryLoadObjectEphemerally<Mesh>(
                        fallbackItemSceneFile,
                        meshPathId,
                        ClassIDType.Mesh,
                        cancellationToken);
                }

                if (ephemeralMesh != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryBuildSceneMeshVertices(ephemeralMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromEphemeral))
                    {
                        return fromEphemeral;
                    }
                }
            }

            return PrepareMeshVertices(
                sourceMesh: null,
                unique.FirstSubMesh,
                unique.SubMeshCount,
                capturedFallbackPayload ?? unique.PreparedGeometry);
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    public PreparedScene3DShaderMesh? TryPrepareSplitMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || (uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return null;
        }

        var results = PrepareSplitMeshesBatch(
            snapshot,
            new[] { (meshIndex, capturedFallbackPayload) },
            cancellationToken,
            maxDegreeOfParallelism: 1);
        return results.TryGetValue(meshIndex, out var prepared) ? prepared : null;
    }

    public Dictionary<int, PreparedScene3DShaderMesh> PrepareSplitMeshesBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<int> meshIndices,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism = 0,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(meshIndices);
        var requests = new (int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)[meshIndices.Count];
        for (int i = 0; i < meshIndices.Count; i++)
        {
            requests[i] = (meshIndices[i], null);
        }
        return PrepareSplitMeshesBatch(snapshot, requests, cancellationToken, maxDegreeOfParallelism, onMeshPrepared);
    }

    public Dictionary<int, PreparedScene3DShaderMesh> PrepareSplitMeshesBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> requests,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism = 0,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared = null) =>
        PrepareSplitMeshesBatch(
            snapshot,
            requests,
            cancellationToken,
            maxDegreeOfParallelism,
            onMeshPrepared,
            onSharedGroupPrepared: null,
            retainResultMap: true);

    internal Dictionary<int, PreparedScene3DShaderMesh> PrepareSplitMeshesBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)> requests,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared,
        Action<PreparedSharedScene3DShaderMeshGroup>? onSharedGroupPrepared,
        bool retainResultMap = true)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(requests);
        cancellationToken.ThrowIfCancellationRequested();

        Volatile.Write(ref _lastBatchUniqueMeshDecodeCount, 0);
        Volatile.Write(ref _lastBatchPreparedSliceCount, 0);
        Volatile.Write(ref _lastBatchSharedGroupCount, 0);
        Volatile.Write(ref _lastBatchSharedSliceCount, 0);
        Volatile.Write(ref _lastBatchUniqueTerrainDecodeCount, 0);

        var resultMap = new Dictionary<int, PreparedScene3DShaderMesh>();
        if (_disposed || requests.Count == 0 || snapshot.UniqueMeshes.Count == 0)
        {
            return resultMap;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed)
            {
                return resultMap;
            }

            // Deduplicate requested mesh indices while preserving first-seen slot order.
            var uniqueRequests = new List<(int MeshIndex, Scene3DUniqueMesh Unique, Scene3DMeshGeometryPayload? Fallback)>(requests.Count);
            var seenMeshIndex = new Dictionary<int, int>(requests.Count);
            for (int i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                if ((uint)req.MeshIndex >= (uint)snapshot.UniqueMeshes.Count)
                {
                    continue;
                }
                var unique = snapshot.UniqueMeshes[req.MeshIndex];
                if (unique == null)
                {
                    continue;
                }
                if (seenMeshIndex.TryGetValue(req.MeshIndex, out int existingSlot))
                {
                    if (uniqueRequests[existingSlot].Fallback == null && req.FallbackPayload != null)
                    {
                        uniqueRequests[existingSlot] = (req.MeshIndex, unique, req.FallbackPayload);
                    }
                    continue;
                }
                seenMeshIndex[req.MeshIndex] = uniqueRequests.Count;
                uniqueRequests.Add((req.MeshIndex, unique, req.FallbackPayload));
            }

            if (uniqueRequests.Count == 0)
            {
                return resultMap;
            }

            var metaByMesh = GetOrBuildSnapshotMeshMetadata(snapshot);
            var workGroups = BuildMeshBatchWorkGroups(uniqueRequests, metaByMesh);
            var preparedSlots = retainResultMap ? new PreparedScene3DShaderMesh?[uniqueRequests.Count] : null;
            int uniqueMeshDecodes = 0;
            int uniqueTerrainDecodes = 0;
            int preparedSlices = 0;
            int sharedGroupCount = 0;
            int sharedSliceCount = 0;

            int effectiveParallelism = maxDegreeOfParallelism > 0
                ? maxDegreeOfParallelism
                : Math.Clamp(Environment.ProcessorCount, 1, 8);
            effectiveParallelism = Math.Min(effectiveParallelism, Math.Max(1, workGroups.Count));

            if (effectiveParallelism <= 1)
            {
                using var workerCtx = new ThreadLocalMeshWorkerContext();
                for (int i = 0; i < workGroups.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ExecuteMeshBatchWorkGroup(
                        workGroups[i],
                        workerCtx,
                        preparedSlots,
                        onMeshPrepared,
                        onSharedGroupPrepared,
                        ref uniqueMeshDecodes,
                        ref uniqueTerrainDecodes,
                        ref preparedSlices,
                        ref sharedGroupCount,
                        ref sharedSliceCount,
                        cancellationToken);
                }
            }
            else
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = effectiveParallelism,
                    CancellationToken = cancellationToken
                };
                Parallel.For(
                    0,
                    workGroups.Count,
                    parallelOptions,
                    () => new ThreadLocalMeshWorkerContext(),
                    (groupIndex, _, workerCtx) =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ExecuteMeshBatchWorkGroup(
                            workGroups[groupIndex],
                            workerCtx,
                            preparedSlots,
                            onMeshPrepared,
                            onSharedGroupPrepared,
                            ref uniqueMeshDecodes,
                            ref uniqueTerrainDecodes,
                            ref preparedSlices,
                            ref sharedGroupCount,
                            ref sharedSliceCount,
                            cancellationToken);
                        return workerCtx;
                    },
                    workerCtx => workerCtx.Dispose());
            }

            Volatile.Write(ref _lastBatchUniqueMeshDecodeCount, uniqueMeshDecodes);
            Volatile.Write(ref _lastBatchUniqueTerrainDecodeCount, uniqueTerrainDecodes);
            Volatile.Write(ref _lastBatchPreparedSliceCount, preparedSlices);
            Volatile.Write(ref _lastBatchSharedGroupCount, sharedGroupCount);
            Volatile.Write(ref _lastBatchSharedSliceCount, sharedSliceCount);

            if (preparedSlots != null)
            {
                resultMap.EnsureCapacity(preparedSlices);
                for (int i = 0; i < uniqueRequests.Count; i++)
                {
                    var prepared = preparedSlots[i];
                    if (prepared != null)
                    {
                        resultMap[uniqueRequests[i].MeshIndex] = prepared;
                    }
                }
            }

            return resultMap;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    private enum MeshWorkGroupKind
    {
        DirectSourceMesh,
        DiskOrMainMesh,
        TerrainPatches,
        FallbackOnly
    }

    private readonly record struct MeshBatchSlice(
        int SlotIndex,
        int MeshIndex,
        Scene3DUniqueMesh Unique,
        Scene3DMeshGeometryPayload? FallbackPayload);

    private sealed class MeshBatchWorkGroup
    {
        public required MeshWorkGroupKind Kind { get; init; }
        public string FullDiskPath { get; init; } = string.Empty;
        public string EffectiveFileName { get; init; } = string.Empty;
        public string? RawFileName { get; init; }
        public string? FallbackSceneFileName { get; init; }
        public string? IndexedOriginalPath { get; init; }
        public long PathId { get; init; }
        public Mesh? DirectSourceMesh { get; init; }
        public TerrainData? DirectSourceTerrain { get; init; }
        public List<MeshBatchSlice> Slices { get; } = new(2);
    }

    /// <summary>
    /// Holds only lightweight thread-local cloned <see cref="FileReader"/> handles (~64 KB per open file)
    /// against shared read-only <see cref="SerializedFile"/> metadata headers owned by the session or main
    /// <see cref="AssetsManager"/>. Never re-parses <see cref="SerializedFile"/> object tables per thread,
    /// eliminating multi-thread LOH spikes on large standalone <c>.assets</c> files.
    /// </summary>
    private sealed class ThreadLocalMeshWorkerContext : IDisposable
    {
        private readonly Dictionary<SerializedFile, FileReader> _clonedReaders = new(ReferenceEqualityComparer.Instance);

        public T? TryMaterializeFromSharedFile<T>(
            SerializedFile sf,
            long pathId,
            bool allowCachedObject,
            out bool decodedFromStream)
            where T : AssetStudio.Object
        {
            decodedFromStream = false;
            if (allowCachedObject && sf.TryGetObject(pathId, out var existing))
            {
                return existing as T;
            }

            var reader = sf.reader;
            if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
            {
                return null;
            }

            try
            {
                if (!_clonedReaders.TryGetValue(sf, out var localReader))
                {
                    localReader = reader.Clone();
                    _clonedReaders[sf] = localReader;
                }
                var objectReader = new ObjectReader(localReader, sf, info);
                var created = AssetsManager.CreateObjectFromReader(objectReader) as T;
                if (created != null)
                {
                    decodedFromStream = true;
                }
                return created;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            foreach (var reader in _clonedReaders.Values)
            {
                try { reader.Dispose(); } catch { }
            }
            _clonedReaders.Clear();
        }
    }

    private static SerializedFile? FindSerializedFileInEntry(
        CachedBundleEntry entry,
        long pathId,
        string? primaryFileName,
        string? secondaryFileName = null,
        string? tertiaryFileName = null)
    {
        var files = entry.SerializedFiles;
        if (files.Count == 0)
        {
            return null;
        }

        SerializedFile? MatchByName(string? targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName))
            {
                return null;
            }
            string targetLeaf = ExtractLeafFileName(targetName);
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (sf?.ObjectInfoDic == null || !sf.ObjectInfoDic.ContainsKey(pathId))
                {
                    continue;
                }
                if (string.Equals(sf.fileName, targetName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ExtractLeafFileName(sf.fileName), targetLeaf, StringComparison.OrdinalIgnoreCase))
                {
                    return sf;
                }
            }
            return null;
        }

        var matched = MatchByName(primaryFileName)
            ?? MatchByName(secondaryFileName)
            ?? MatchByName(tertiaryFileName);
        if (matched != null)
        {
            return matched;
        }

        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (sf?.ObjectInfoDic != null && sf.ObjectInfoDic.ContainsKey(pathId))
            {
                return sf;
            }
        }
        return null;
    }

    private List<MeshBatchWorkGroup> BuildMeshBatchWorkGroups(
        List<(int MeshIndex, Scene3DUniqueMesh Unique, Scene3DMeshGeometryPayload? Fallback)> uniqueRequests,
        Dictionary<int, MeshFallbackItemMetadata> metaByMesh)
    {
        var groups = new List<MeshBatchWorkGroup>(uniqueRequests.Count);
        var directMeshGroups = new Dictionary<Mesh, MeshBatchWorkGroup>(ReferenceEqualityComparer.Instance);
        var directTerrainGroups = new Dictionary<TerrainData, MeshBatchWorkGroup>(ReferenceEqualityComparer.Instance);
        var keyedMeshGroups = new Dictionary<(string DiskPath, string LeafFile, long PathId), MeshBatchWorkGroup>();
        var keyedTerrainGroups = new Dictionary<(string DiskPath, string LeafFile, long PathId), MeshBatchWorkGroup>();

        for (int slot = 0; slot < uniqueRequests.Count; slot++)
        {
            var (meshIndex, unique, fallbackPayload) = uniqueRequests[slot];
            var slice = new MeshBatchSlice(slot, meshIndex, unique, fallbackPayload);

            if (unique.TerrainPatch.HasValue)
            {
                if (unique.SourceTerrain != null)
                {
                    if (!directTerrainGroups.TryGetValue(unique.SourceTerrain, out var terrainGroup))
                    {
                        terrainGroup = new MeshBatchWorkGroup
                        {
                            Kind = MeshWorkGroupKind.TerrainPatches,
                            DirectSourceTerrain = unique.SourceTerrain
                        };
                        directTerrainGroups[unique.SourceTerrain] = terrainGroup;
                        groups.Add(terrainGroup);
                    }
                    terrainGroup.Slices.Add(slice);
                }
                else
                {
                    string fileName = unique.MeshSourceFileName ?? string.Empty;
                    string? rawDiskPath = !string.IsNullOrWhiteSpace(unique.MeshOriginalPath)
                        ? unique.MeshOriginalPath
                        : ResolveDiskPathForSerializedFileName(fileName);
                    string fullDiskPath = !string.IsNullOrWhiteSpace(rawDiskPath) && File.Exists(rawDiskPath)
                        ? Path.GetFullPath(rawDiskPath)
                        : string.Empty;
                    string leaf = ExtractLeafFileName(fileName).ToUpperInvariant();
                    string diskKey = OperatingSystem.IsWindows() ? fullDiskPath.ToUpperInvariant() : fullDiskPath;
                    var key = (diskKey, leaf, unique.MeshPathId);
                    if (!keyedTerrainGroups.TryGetValue(key, out var terrainGroup))
                    {
                        terrainGroup = new MeshBatchWorkGroup
                        {
                            Kind = MeshWorkGroupKind.TerrainPatches,
                            FullDiskPath = fullDiskPath,
                            EffectiveFileName = fileName,
                            IndexedOriginalPath = unique.MeshOriginalPath,
                            PathId = unique.MeshPathId
                        };
                        keyedTerrainGroups[key] = terrainGroup;
                        groups.Add(terrainGroup);
                    }
                    terrainGroup.Slices.Add(slice);
                }
                continue;
            }

            Mesh? directMesh = unique.SourceMesh;
            string? fallbackItemMeshFile = null;
            string? fallbackItemSceneFile = null;
            long fallbackItemMeshPathId = 0;
            if (metaByMesh.TryGetValue(meshIndex, out var meta))
            {
                directMesh ??= meta.SourceMesh;
                fallbackItemMeshFile = meta.MeshSourceFileName;
                fallbackItemSceneFile = meta.SourceFileName;
                fallbackItemMeshPathId = meta.MeshPathId;
            }

            if (directMesh != null)
            {
                if (!directMeshGroups.TryGetValue(directMesh, out var directGroup))
                {
                    directGroup = new MeshBatchWorkGroup
                    {
                        Kind = MeshWorkGroupKind.DirectSourceMesh,
                        DirectSourceMesh = directMesh
                    };
                    directMeshGroups[directMesh] = directGroup;
                    groups.Add(directGroup);
                }
                directGroup.Slices.Add(slice);
                continue;
            }

            long meshPathId = unique.MeshPathId != 0 ? unique.MeshPathId : fallbackItemMeshPathId;
            if (meshPathId == 0)
            {
                var fallbackGroup = new MeshBatchWorkGroup { Kind = MeshWorkGroupKind.FallbackOnly };
                fallbackGroup.Slices.Add(slice);
                groups.Add(fallbackGroup);
                continue;
            }

            string? rawMeshFile = !string.IsNullOrWhiteSpace(unique.MeshSourceFileName)
                ? unique.MeshSourceFileName
                : (!string.IsNullOrWhiteSpace(fallbackItemMeshFile) ? fallbackItemMeshFile : fallbackItemSceneFile);

            string? effectiveMeshFile = rawMeshFile;
            string? indexedOriginalPath = unique.MeshOriginalPath;
            if (indexedOriginalPath == null && !string.IsNullOrWhiteSpace(rawMeshFile))
            {
                TryResolveIndexedOriginForAsset(rawMeshFile, meshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                if (!string.IsNullOrWhiteSpace(originSf))
                {
                    effectiveMeshFile = originSf;
                }
            }

            string? resolvedDiskPath = !string.IsNullOrWhiteSpace(indexedOriginalPath) && File.Exists(indexedOriginalPath)
                ? indexedOriginalPath
                : ResolveDiskPathForSerializedFileName(effectiveMeshFile);
            if ((string.IsNullOrWhiteSpace(resolvedDiskPath) || !File.Exists(resolvedDiskPath))
                && indexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(rawMeshFile)
                && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
            {
                resolvedDiskPath = ResolveDiskPathForSerializedFileName(rawMeshFile);
            }
            if ((string.IsNullOrWhiteSpace(resolvedDiskPath) || !File.Exists(resolvedDiskPath))
                && indexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(fallbackItemSceneFile)
                && !string.Equals(fallbackItemSceneFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fallbackItemSceneFile, rawMeshFile, StringComparison.OrdinalIgnoreCase))
            {
                resolvedDiskPath = ResolveDiskPathForSerializedFileName(fallbackItemSceneFile);
            }

            string fullDisk = !string.IsNullOrWhiteSpace(resolvedDiskPath) && File.Exists(resolvedDiskPath)
                ? Path.GetFullPath(resolvedDiskPath)
                : string.Empty;
            string leafName = ExtractLeafFileName(effectiveMeshFile).ToUpperInvariant();
            string normalizedDiskKey = OperatingSystem.IsWindows() ? fullDisk.ToUpperInvariant() : fullDisk;
            var meshKey = (normalizedDiskKey, leafName, meshPathId);

            if (!keyedMeshGroups.TryGetValue(meshKey, out var meshGroup))
            {
                meshGroup = new MeshBatchWorkGroup
                {
                    Kind = MeshWorkGroupKind.DiskOrMainMesh,
                    FullDiskPath = fullDisk,
                    EffectiveFileName = effectiveMeshFile ?? string.Empty,
                    RawFileName = rawMeshFile,
                    FallbackSceneFileName = fallbackItemSceneFile,
                    IndexedOriginalPath = indexedOriginalPath,
                    PathId = meshPathId
                };
                keyedMeshGroups[meshKey] = meshGroup;
                groups.Add(meshGroup);
            }
            meshGroup.Slices.Add(slice);
        }

        // Group by disk path + PathID so parallel workers scan contiguous blocks inside each bundle.
        groups.Sort(static (a, b) =>
        {
            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.FullDiskPath, b.FullDiskPath);
            if (cmp != 0) return cmp;
            cmp = StringComparer.OrdinalIgnoreCase.Compare(a.EffectiveFileName, b.EffectiveFileName);
            if (cmp != 0) return cmp;
            return a.PathId.CompareTo(b.PathId);
        });

        return groups;
    }

    private void ExecuteMeshBatchWorkGroup(
        MeshBatchWorkGroup group,
        ThreadLocalMeshWorkerContext workerCtx,
        PreparedScene3DShaderMesh?[]? preparedSlots,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared,
        Action<PreparedSharedScene3DShaderMeshGroup>? onSharedGroupPrepared,
        ref int uniqueMeshDecodes,
        ref int uniqueTerrainDecodes,
        ref int preparedSlices,
        ref int sharedGroupCount,
        ref int sharedSliceCount,
        CancellationToken cancellationToken)
    {
        switch (group.Kind)
        {
            case MeshWorkGroupKind.TerrainPatches:
                ExecuteTerrainPatchGroup(group, workerCtx, preparedSlots, onMeshPrepared, ref uniqueTerrainDecodes, ref preparedSlices, cancellationToken);
                return;

            case MeshWorkGroupKind.FallbackOnly:
                for (int i = 0; i < group.Slices.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var slice = group.Slices[i];
                    var fallback = TryBuildSplitMeshFromFallbackPayload(slice.FallbackPayload ?? slice.Unique.PreparedGeometry);
                    if (fallback != null)
                    {
                        if (preparedSlots != null) preparedSlots[slice.SlotIndex] = fallback;
                        Interlocked.Increment(ref preparedSlices);
                        onMeshPrepared?.Invoke(slice.MeshIndex, fallback);
                    }
                }
                return;

            case MeshWorkGroupKind.DirectSourceMesh:
                if (group.DirectSourceMesh != null)
                {
                    group.DirectSourceMesh.EnsureProcessed();
                    EmitSlicesFromProcessedMesh(
                        group.DirectSourceMesh,
                        group.Slices,
                        preparedSlots,
                        onMeshPrepared,
                        onSharedGroupPrepared,
                        ref preparedSlices,
                        ref sharedGroupCount,
                        ref sharedSliceCount,
                        cancellationToken);
                }
                return;

            case MeshWorkGroupKind.DiskOrMainMesh:
                ExecuteDiskOrMainMeshGroup(
                    group,
                    workerCtx,
                    preparedSlots,
                    onMeshPrepared,
                    onSharedGroupPrepared,
                    ref uniqueMeshDecodes,
                    ref preparedSlices,
                    ref sharedGroupCount,
                    ref sharedSliceCount,
                    cancellationToken);
                return;
        }
    }

    private void ExecuteTerrainPatchGroup(
        MeshBatchWorkGroup group,
        ThreadLocalMeshWorkerContext workerCtx,
        PreparedScene3DShaderMesh?[]? preparedSlots,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared,
        ref int uniqueTerrainDecodes,
        ref int preparedSlices,
        CancellationToken cancellationToken)
    {
        TerrainData? terrainData = group.DirectSourceTerrain;
        bool needDecode = false;
        for (int i = 0; i < group.Slices.Count; i++)
        {
            if (group.Slices[i].FallbackPayload == null)
            {
                needDecode = true;
                break;
            }
        }

        if (needDecode && terrainData == null)
        {
            var cacheKey = new TerrainDataCacheKey(group.EffectiveFileName, group.FullDiskPath, group.PathId);
            var passCache = Volatile.Read(ref _terrainDataCacheScopeDepth) > 0 ? _terrainDataPassCache : null;
            if (passCache != null && passCache.TryGetValue(cacheKey, out var cachedTerrain))
            {
                terrainData = cachedTerrain;
            }
            else
            {
                if (!string.IsNullOrEmpty(group.FullDiskPath))
                {
                    var entry = EnsureDiskFileLoadedInSession(group.FullDiskPath, cancellationToken);
                    var sessionSf = entry != null ? FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName) : null;
                    if (sessionSf != null)
                    {
                        terrainData = workerCtx.TryMaterializeFromSharedFile<TerrainData>(sessionSf, group.PathId, allowCachedObject: false, out _);
                    }
                }
                if (terrainData == null)
                {
                    var sf = FindSerializedFileReadOnly(_mainAssetsManager, group.EffectiveFileName, group.PathId, ClassIDType.TerrainData, group.IndexedOriginalPath);
                    if (sf != null)
                    {
                        terrainData = workerCtx.TryMaterializeFromSharedFile<TerrainData>(sf, group.PathId, allowCachedObject: true, out _);
                    }
                }
                if (terrainData == null)
                {
                    throw new InvalidDataException($"Cannot read TerrainData '{group.EffectiveFileName}#{group.PathId}'.");
                }

                Interlocked.Increment(ref uniqueTerrainDecodes);
                Interlocked.Increment(ref _totalTerrainDataDecodeCount);
                passCache?.TryAdd(cacheKey, terrainData);
            }
        }

        for (int i = 0; i < group.Slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = group.Slices[i];
            var patch = slice.Unique.TerrainPatch!.Value;
            var payload = slice.FallbackPayload ?? Scene3DTerrainGeometry.Build(terrainData!, patch);
            if (!payload.IsValid)
            {
                continue;
            }
            var built = TryBuildSplitMeshFromFallbackPayload(payload, hasFullVertexData: true);
            if (built != null)
            {
                if (preparedSlots != null) preparedSlots[slice.SlotIndex] = built;
                Interlocked.Increment(ref preparedSlices);
                onMeshPrepared?.Invoke(slice.MeshIndex, built);
            }
        }
    }

    private void ExecuteDiskOrMainMeshGroup(
        MeshBatchWorkGroup group,
        ThreadLocalMeshWorkerContext workerCtx,
        PreparedScene3DShaderMesh?[]? preparedSlots,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared,
        Action<PreparedSharedScene3DShaderMeshGroup>? onSharedGroupPrepared,
        ref int uniqueMeshDecodes,
        ref int preparedSlices,
        ref int sharedGroupCount,
        ref int sharedSliceCount,
        CancellationToken cancellationToken)
    {
        Mesh? resolvedMesh = null;
        bool loadedFromSessionEntry = false;

        // 1. Prefer an already-materialized Mesh in main AssetsManager (0 disk I/O), or materialize from an
        //    already-open main SerializedFile header via a lightweight thread-local cloned FileReader (~64 KB).
        SerializedFile? mainSf = null;
        if (!string.IsNullOrEmpty(group.EffectiveFileName))
        {
            mainSf = FindSerializedFileReadOnly(_mainAssetsManager, group.EffectiveFileName, group.PathId, ClassIDType.Mesh, group.IndexedOriginalPath);
            if (mainSf == null
                && group.IndexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(group.RawFileName)
                && !string.Equals(group.RawFileName, group.EffectiveFileName, StringComparison.OrdinalIgnoreCase))
            {
                mainSf = FindSerializedFileReadOnly(_mainAssetsManager, group.RawFileName, group.PathId, ClassIDType.Mesh);
            }
            if (mainSf != null && mainSf.TryGetObject(group.PathId, out var existingObj) && existingObj is Mesh existingMainMesh)
            {
                resolvedMesh = existingMainMesh;
            }
        }

        // 2. Share ONE session-cached SerializedFile metadata header across all worker threads
        //    and give each worker ONLY a lightweight cloned FileReader (~64 KB) to read object bytes directly.
        if (resolvedMesh == null && !string.IsNullOrEmpty(group.FullDiskPath))
        {
            var entry = EnsureDiskFileLoadedInSession(group.FullDiskPath, cancellationToken);
            if (entry != null)
            {
                string? secondary = group.IndexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(group.RawFileName)
                    && !string.Equals(group.RawFileName, group.EffectiveFileName, StringComparison.OrdinalIgnoreCase)
                    ? group.RawFileName
                    : null;
                string? tertiary = group.IndexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(group.FallbackSceneFileName)
                    && !string.Equals(group.FallbackSceneFileName, group.EffectiveFileName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(group.FallbackSceneFileName, group.RawFileName, StringComparison.OrdinalIgnoreCase)
                    ? group.FallbackSceneFileName
                    : null;
                var sessionSf = FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName, secondary, tertiary);
                if (sessionSf != null)
                {
                    resolvedMesh = workerCtx.TryMaterializeFromSharedFile<Mesh>(sessionSf, group.PathId, allowCachedObject: false, out bool decodedFromSession);
                    if (resolvedMesh != null)
                    {
                        loadedFromSessionEntry = true;
                        if (decodedFromSession)
                        {
                            Interlocked.Increment(ref uniqueMeshDecodes);
                        }
                    }
                }
            }
        }

        // 3. Pure in-memory main AssetsManager fallback (using thread-local cloned reader, 1 decode for all slices).
        if (resolvedMesh == null && mainSf != null)
        {
            resolvedMesh = workerCtx.TryMaterializeFromSharedFile<Mesh>(mainSf, group.PathId, allowCachedObject: true, out bool decodedFromStream);
            if (resolvedMesh != null && decodedFromStream)
            {
                Interlocked.Increment(ref uniqueMeshDecodes);
            }
        }

        // Ensure Mesh.ProcessData() runs ONCE for the entire multi-submesh group.
        bool processed = false;
        if (resolvedMesh != null)
        {
            try
            {
                resolvedMesh.EnsureProcessed();
                processed = true;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
            {
                processed = false;
            }
        }

        // If an in-memory main Mesh lacked .resS stream data, retry ONCE via the shared session file entry.
        if (!processed && !loadedFromSessionEntry && !string.IsNullOrEmpty(group.FullDiskPath))
        {
            var entry = EnsureDiskFileLoadedInSession(group.FullDiskPath, cancellationToken);
            var sessionSf = entry != null ? FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName, group.RawFileName, group.FallbackSceneFileName) : null;
            if (sessionSf != null)
            {
                var diskMesh = workerCtx.TryMaterializeFromSharedFile<Mesh>(sessionSf, group.PathId, allowCachedObject: false, out bool decodedRetry);
                if (diskMesh != null)
                {
                    loadedFromSessionEntry = true;
                    if (decodedRetry)
                    {
                        Interlocked.Increment(ref uniqueMeshDecodes);
                    }
                    try
                    {
                        diskMesh.EnsureProcessed();
                        resolvedMesh = diskMesh;
                        processed = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
                    {
                        processed = false;
                    }
                }
            }
        }

        if (processed && resolvedMesh != null)
        {
            EmitSlicesFromProcessedMesh(
                resolvedMesh,
                group.Slices,
                preparedSlots,
                onMeshPrepared,
                onSharedGroupPrepared,
                ref preparedSlices,
                ref sharedGroupCount,
                ref sharedSliceCount,
                cancellationToken);
            return;
        }

        for (int i = 0; i < group.Slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = group.Slices[i];
            var fallback = TryBuildSplitMeshFromFallbackPayload(slice.FallbackPayload ?? slice.Unique.PreparedGeometry);
            if (fallback != null)
            {
                if (preparedSlots != null) preparedSlots[slice.SlotIndex] = fallback;
                Interlocked.Increment(ref preparedSlices);
                onMeshPrepared?.Invoke(slice.MeshIndex, fallback);
            }
        }
    }

    private static void EmitSlicesFromProcessedMesh(
        Mesh mesh,
        List<MeshBatchSlice> slices,
        PreparedScene3DShaderMesh?[]? preparedSlots,
        Action<int, PreparedScene3DShaderMesh>? onMeshPrepared,
        Action<PreparedSharedScene3DShaderMeshGroup>? onSharedGroupPrepared,
        ref int preparedSlices,
        ref int sharedGroupCount,
        ref int sharedSliceCount,
        CancellationToken cancellationToken)
    {
        if (onSharedGroupPrepared != null && slices.Count > 1 && preparedSlots == null)
        {
            var handled = new bool[slices.Count];
            var sharedGroups = TryBuildSharedSplitGroupsFromMesh(mesh, slices, handled, cancellationToken);
            if (sharedGroups is { Count: > 0 })
            {
                for (int g = 0; g < sharedGroups.Count; g++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var grp = sharedGroups[g];
                    Interlocked.Increment(ref sharedGroupCount);
                    Interlocked.Add(ref sharedSliceCount, grp.Slices.Length);
                    Interlocked.Add(ref preparedSlices, grp.Slices.Length);
                    onSharedGroupPrepared(grp);
                }

                for (int i = 0; i < slices.Count; i++)
                {
                    if (handled[i])
                    {
                        continue;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    var slice = slices[i];
                    var single = TryBuildDirectSplitFromMesh(mesh, slice.Unique.FirstSubMesh, slice.Unique.SubMeshCount)
                        ?? TryBuildSplitMeshFromFallbackPayload(slice.FallbackPayload ?? slice.Unique.PreparedGeometry);
                    if (single != null)
                    {
                        Interlocked.Increment(ref preparedSlices);
                        onMeshPrepared?.Invoke(slice.MeshIndex, single);
                    }
                }
                return;
            }
        }

        for (int i = 0; i < slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = slices[i];
            var prepared = TryBuildDirectSplitFromMesh(mesh, slice.Unique.FirstSubMesh, slice.Unique.SubMeshCount)
                ?? TryBuildSplitMeshFromFallbackPayload(slice.FallbackPayload ?? slice.Unique.PreparedGeometry);
            if (prepared != null)
            {
                if (preparedSlots != null) preparedSlots[slice.SlotIndex] = prepared;
                Interlocked.Increment(ref preparedSlices);
                onMeshPrepared?.Invoke(slice.MeshIndex, prepared);
            }
        }
    }

    private static List<PreparedSharedScene3DShaderMeshGroup>? TryBuildSharedSplitGroupsFromMesh(
        Mesh mesh,
        List<MeshBatchSlice> slices,
        bool[] handledSlices,
        CancellationToken cancellationToken)
    {
        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Indices == null || mesh.m_Indices.Count < 3)
        {
            return null;
        }

        var sourceVertices = mesh.m_Vertices;
        int posStride = sourceVertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        int vCount = Math.Min(mesh.m_VertexCount, sourceVertices.Length / posStride);
        if (vCount <= 0)
        {
            return null;
        }

        var sourceNormals = mesh.m_Normals;
        int normStride = sourceNormals != null && sourceNormals.Length == mesh.m_VertexCount * 4 ? 4 : 3;
        bool hasNormals = sourceNormals != null && sourceNormals.Length >= vCount * normStride;

        int meshVertexCount = mesh.m_VertexCount;
        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var skin = mesh.m_Skin;
        bool hasSkin = skin is { Length: > 0 };

        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int ch = 0; ch < channels.Length; ch++)
            {
                var values = mesh.GetUV(ch);
                if (values == null || values.Length == 0 || values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[ch] = (values, stride);
            }
        }

        bool anyExtendedCandidate = hasColors || hasSkin
            || (channels[0].Values != null && channels[0].Stride > 2)
            || (channels[1].Values != null && channels[1].Stride > 2);
        if (!anyExtendedCandidate)
        {
            for (int ch = 2; ch < 8; ch++)
            {
                if (channels[ch].Values != null)
                {
                    anyExtendedCandidate = true;
                    break;
                }
            }
        }

        int uvStride = mesh.Uv0Stride;
        bool hasAnyInvalidUv0 = false;
        if (uvStride != 0)
        {
            for (int v = 0; v < vCount; v++)
            {
                if (!mesh.HasFiniteUv0(v, uvStride))
                {
                    hasAnyInvalidUv0 = true;
                    break;
                }
            }
        }

        var compactIndices = new List<(int SliceOrdinal, uint[] RawIndices)>(slices.Count);
        var extendedIndices = new List<(int SliceOrdinal, uint[] RawIndices)>();

        for (int i = 0; i < slices.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = slices[i];
            int firstSub = slice.Unique.FirstSubMesh;
            int subCount = slice.Unique.SubMeshCount;
            bool filterUv = subCount > 0 && mesh.m_SubMeshes is { Length: > 1 }
                ? uvStride != 0
                : hasAnyInvalidUv0;

            var rawIndices = ExtractMeshSubMeshIndicesForSharedGroup(mesh, firstSub, subCount, vCount, filterUv, uvStride);
            if (rawIndices.Length < 3)
            {
                continue;
            }

            bool sliceExtended = anyExtendedCandidate && CheckSliceRequiresExtendedStream(
                rawIndices,
                meshVertexCount,
                channels,
                colors,
                hasColors,
                skin,
                hasSkin);
            if (sliceExtended)
            {
                extendedIndices.Add((i, rawIndices));
            }
            else
            {
                compactIndices.Add((i, rawIndices));
            }
        }

        List<PreparedSharedScene3DShaderMeshGroup>? results = null;

        void TryPackPartition(List<(int SliceOrdinal, uint[] RawIndices)> partition, bool isExtended)
        {
            if (partition.Count < 2)
            {
                return;
            }

            var built = BuildSharedPartitionFromMesh(
                mesh,
                slices,
                partition,
                isExtended,
                sourceVertices,
                posStride,
                sourceNormals,
                normStride,
                hasNormals,
                meshVertexCount,
                tangents,
                hasTangents,
                colors,
                hasColors,
                skin,
                hasSkin,
                channels,
                uvStride,
                cancellationToken);
            if (built == null)
            {
                return;
            }

            results ??= new List<PreparedSharedScene3DShaderMeshGroup>(2);
            results.Add(built);
            for (int p = 0; p < partition.Count; p++)
            {
                handledSlices[partition[p].SliceOrdinal] = true;
            }
        }

        TryPackPartition(compactIndices, isExtended: false);
        TryPackPartition(extendedIndices, isExtended: true);
        return results;
    }

    private static PreparedSharedScene3DShaderMeshGroup? BuildSharedPartitionFromMesh(
        Mesh mesh,
        List<MeshBatchSlice> allSlices,
        List<(int SliceOrdinal, uint[] RawIndices)> partition,
        bool isExtended,
        float[] sourceVertices,
        int posStride,
        float[]? sourceNormals,
        int normStride,
        bool hasNormals,
        int meshVertexCount,
        float[]? tangents,
        bool hasTangents,
        float[]? colors,
        bool hasColors,
        BoneWeights4[]? skin,
        bool hasSkin,
        (float[]? Values, int Stride)[] channels,
        int uvStride,
        CancellationToken cancellationToken)
    {
        int minSrc = int.MaxValue;
        int maxSrc = int.MinValue;
        int totalIndices = 0;
        for (int p = 0; p < partition.Count; p++)
        {
            var raw = partition[p].RawIndices;
            totalIndices += raw.Length;
            for (int k = 0; k < raw.Length; k++)
            {
                int v = (int)raw[k];
                if (v < minSrc) minSrc = v;
                if (v > maxSrc) maxSrc = v;
            }
        }
        if (totalIndices < 3 || minSrc > maxSrc)
        {
            return null;
        }

        int rangeLen = maxSrc - minSrc + 1;
        var remap = new int[rangeLen];
        var ownerSlicePlusOne = new int[rangeLen];
        int packedVertexCount = 0;
        bool hasSharedVertices = false;

        for (int p = 0; p < partition.Count; p++)
        {
            int sliceTag = p + 1;
            var raw = partition[p].RawIndices;
            for (int k = 0; k < raw.Length; k++)
            {
                int slot = (int)raw[k] - minSrc;
                if (remap[slot] == 0)
                {
                    remap[slot] = ++packedVertexCount;
                    ownerSlicePlusOne[slot] = sliceTag;
                }
                else if (ownerSlicePlusOne[slot] != sliceTag)
                {
                    hasSharedVertices = true;
                }
            }
        }
        if (packedVertexCount <= 0)
        {
            return null;
        }

        var sourceVertexIndices = new int[packedVertexCount];
        var combinedIndices = new uint[totalIndices];
        var sliceStarts = new int[partition.Count];
        var sliceCounts = new int[partition.Count];
        int cursor = 0;
        for (int p = 0; p < partition.Count; p++)
        {
            var raw = partition[p].RawIndices;
            sliceStarts[p] = cursor;
            sliceCounts[p] = raw.Length;
            for (int k = 0; k < raw.Length; k++)
            {
                int srcV = (int)raw[k];
                int packed = remap[srcV - minSrc] - 1;
                sourceVertexIndices[packed] = srcV;
                combinedIndices[cursor + k] = (uint)packed;
            }
            cursor += raw.Length;
        }

        var stream0 = new ShaderPreviewRenderer.PositionUv0Vertex[packedVertexCount];
        var stream1 = new ShaderPreviewRenderer.ShadingVertex[packedVertexCount];
        var stream2 = isExtended ? new ShaderPreviewRenderer.ExtendedVertex[packedVertexCount] : null;
        var validAuthoredTangents = hasTangents ? new bool[packedVertexCount] : null;
        var sliceValidNormals = new int[partition.Count];
        var sliceMissingTangent = new bool[partition.Count];
        bool anyMissingTangentGlobal = !hasTangents;

        var (uv0Values, uv0ChStride) = channels[0];
        var (uv1Values, uv1ChStride) = channels[1];

        for (int v = 0; v < packedVertexCount; v++)
        {
            if ((v & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            int srcV = sourceVertexIndices[v];
            bool validSource = (uint)srcV < (uint)meshVertexCount;
            int ownerP = ownerSlicePlusOne[srcV - minSrc] - 1;

            int po = srcV * posStride;
            float vx = sourceVertices[po + 0];
            float vy = sourceVertices[po + 1];
            float vz = sourceVertices[po + 2];
            float rhX = float.IsFinite(vx) ? -vx : 0f;
            float rhY = float.IsFinite(vy) ? vy : 0f;
            float rhZ = float.IsFinite(vz) ? vz : 0f;
            var pos = new NumericsVector3(-rhX, rhY, rhZ);

            float rhNx = 0f, rhNy = 1f, rhNz = 0f;
            if (hasNormals)
            {
                int no = srcV * normStride;
                float nx = sourceNormals![no + 0];
                float ny = sourceNormals[no + 1];
                float nz = sourceNormals[no + 2];
                if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                {
                    float lenSq = nx * nx + ny * ny + nz * nz;
                    if (lenSq > 1e-8f)
                    {
                        float invLen = 1f / MathF.Sqrt(lenSq);
                        rhNx = -nx * invLen;
                        rhNy = ny * invLen;
                        rhNz = nz * invLen;
                        if ((uint)ownerP < (uint)sliceValidNormals.Length)
                        {
                            sliceValidNormals[ownerP]++;
                        }
                    }
                }
            }
            var normal = new NumericsVector3(-rhNx, rhNy, rhNz);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                    validAuthoredTangents![v] = true;
                }
                else
                {
                    anyMissingTangentGlobal = true;
                    if ((uint)ownerP < (uint)sliceMissingTangent.Length)
                    {
                        sliceMissingTangent[ownerP] = true;
                    }
                }
            }
            else if ((uint)ownerP < (uint)sliceMissingTangent.Length)
            {
                sliceMissingTangent[ownerP] = true;
            }

            var color = NumericsVector4.One;
            if (hasColors && validSource)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    color = new NumericsVector4(cr, cg, cb, ca);
                }
            }

            NumericsVector4 uv0 = default;
            if (uv0Values != null && validSource)
            {
                uv0 = ReadSharedUvChannelVector4(uv0Values, uv0ChStride, srcV);
            }
            else if (uvStride != 0 && mesh.HasFiniteUv0(srcV, uvStride))
            {
                int uo = srcV * uvStride;
                uv0 = new NumericsVector4(mesh.m_UV0![uo + 0], mesh.m_UV0[uo + 1], 0f, 0f);
            }

            NumericsVector4 uv1 = uv1Values != null && validSource
                ? ReadSharedUvChannelVector4(uv1Values, uv1ChStride, srcV)
                : default;

            stream0[v] = new ShaderPreviewRenderer.PositionUv0Vertex(pos, new NumericsVector2(uv0.X, uv0.Y));
            stream1[v] = new ShaderPreviewRenderer.ShadingVertex(normal, tangent, ShaderPreviewRenderer.PackColorRgba8(color), new NumericsVector2(uv1.X, uv1.Y));

            if (stream2 != null)
            {
                NumericsVector4 uv2 = channels[2].Values != null && validSource ? ReadSharedUvChannelVector4(channels[2].Values!, channels[2].Stride, srcV) : default;
                NumericsVector4 uv3 = channels[3].Values != null && validSource ? ReadSharedUvChannelVector4(channels[3].Values!, channels[3].Stride, srcV) : default;
                NumericsVector4 uv4 = channels[4].Values != null && validSource ? ReadSharedUvChannelVector4(channels[4].Values!, channels[4].Stride, srcV) : default;
                NumericsVector4 uv5 = channels[5].Values != null && validSource ? ReadSharedUvChannelVector4(channels[5].Values!, channels[5].Stride, srcV) : default;
                NumericsVector4 uv6 = channels[6].Values != null && validSource ? ReadSharedUvChannelVector4(channels[6].Values!, channels[6].Stride, srcV) : default;
                NumericsVector4 uv7 = channels[7].Values != null && validSource ? ReadSharedUvChannelVector4(channels[7].Values!, channels[7].Stride, srcV) : default;

                ReadSharedSkinAttributes(skin, hasSkin, validSource, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                ShaderPreviewRenderer.UInt4 boneIndices = indicesAsUint != default
                    ? new ShaderPreviewRenderer.UInt4(
                        BitConverter.SingleToUInt32Bits(indicesAsUint.X),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.Y),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.Z),
                        BitConverter.SingleToUInt32Bits(indicesAsUint.W))
                    : indicesAsFloat != default
                        ? new ShaderPreviewRenderer.UInt4(
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.X)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Y)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.Z)),
                            (uint)Math.Max(0, (int)MathF.Round(indicesAsFloat.W)))
                        : default;

                stream2[v] = new ShaderPreviewRenderer.ExtendedVertex(
                    color, uv0, uv1, uv2, uv3, uv4, uv5, uv6, uv7, weights, boneIndices);
            }
        }

        // If vertices are shared across submeshes AND normals or tangents require triangle-based synthesis,
        // fall back to per-slice packing so seam vertices remain bit-for-bit identical to standalone BuildDirectSplitSceneMesh.
        if (hasSharedVertices)
        {
            bool anySliceNeedsNormalSynth = false;
            if (!hasNormals)
            {
                anySliceNeedsNormalSynth = true;
            }
            else
            {
                for (int p = 0; p < partition.Count; p++)
                {
                    if (sliceValidNormals[p] == 0)
                    {
                        anySliceNeedsNormalSynth = true;
                        break;
                    }
                }
            }
            if (anySliceNeedsNormalSynth || anyMissingTangentGlobal)
            {
                return null;
            }
        }

        var sliceDescs = new D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[partition.Count];
        var visitedMark = new int[packedVertexCount];
        var uniqueSliceVerts = new List<int>(256);

        for (int p = 0; p < partition.Count; p++)
        {
            int mark = p + 1;
            int start = sliceStarts[p];
            int count = sliceCounts[p];
            var sliceSpan = combinedIndices.AsSpan(start, count);

            uniqueSliceVerts.Clear();
            var localMin = new NumericsVector3(float.PositiveInfinity);
            var localMax = new NumericsVector3(float.NegativeInfinity);
            for (int k = 0; k < count; k++)
            {
                int vi = (int)sliceSpan[k];
                if (visitedMark[vi] != mark)
                {
                    visitedMark[vi] = mark;
                    uniqueSliceVerts.Add(vi);
                    var pos = stream0[vi].Position;
                    localMin = NumericsVector3.Min(localMin, pos);
                    localMax = NumericsVector3.Max(localMax, pos);
                }
            }
            if (!float.IsFinite(localMin.X) || !float.IsFinite(localMax.X))
            {
                localMin = new NumericsVector3(-0.5f);
                localMax = new NumericsVector3(0.5f);
            }

            if (sliceValidNormals[p] == 0)
            {
                ComputeSmoothNormalsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts);
            }
            else
            {
                EnsureTriangleWindingMatchesVertexNormalsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts, packedVertexCount);
            }

            if (sliceMissingTangent[p])
            {
                SynthesizeUvSpaceTangentsForSlice(stream0, stream1, sliceSpan, uniqueSliceVerts, validAuthoredTangents);
            }

            var batchSlice = allSlices[partition[p].SliceOrdinal];
            sliceDescs[p] = new D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
                MeshKey: batchSlice.MeshIndex,
                StartIndex: start,
                IndexCount: count,
                LocalMin: localMin,
                LocalMax: localMax);
        }

        return new PreparedSharedScene3DShaderMeshGroup(
            stream0,
            stream1,
            stream2,
            combinedIndices,
            packedVertexCount,
            totalIndices,
            sliceDescs);
    }

    private static uint[] ExtractMeshSubMeshIndicesForSharedGroup(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        int vertexCount,
        bool filterNonFiniteUv0,
        int uvStride)
    {
        var src = mesh.m_Indices;
        if (src == null || src.Count < 3)
        {
            return Array.Empty<uint>();
        }

        bool IsValidVertex(ulong idx) =>
            idx < (ulong)vertexCount && (!filterNonFiniteUv0 || mesh.HasFiniteUv0((int)idx, uvStride));

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            int startSub = subMeshCount > 0 ? Math.Max(0, firstSubMesh) : 0;
            if (subMeshCount > 0 && startSub >= mesh.m_SubMeshes.Length)
            {
                return Array.Empty<uint>();
            }
            int endSub = subMeshCount > 0
                ? Math.Min(mesh.m_SubMeshes.Length, startSub + subMeshCount)
                : mesh.m_SubMeshes.Length;

            int indexCursor = 0;
            var sliced = new List<uint>(subMeshCount > 0 ? Math.Min(src.Count, 1024) : src.Count);
            for (int s = 0; s < endSub; s++)
            {
                int count = (int)mesh.m_SubMeshes[s].indexCount;
                uint baseV = mesh.m_SubMeshes[s].baseVertex;
                if (s >= startSub && count >= 3)
                {
                    int limit = Math.Min(src.Count, indexCursor + count);
                    for (int i = indexCursor; i + 2 < limit; i += 3)
                    {
                        ulong i0 = (ulong)src[i + 0] + baseV;
                        ulong i1 = (ulong)src[i + 1] + baseV;
                        ulong i2 = (ulong)src[i + 2] + baseV;
                        if (i0 != i1 && i1 != i2 && i2 != i0
                            && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
                        {
                            sliced.Add((uint)i0);
                            sliced.Add((uint)i2);
                            sliced.Add((uint)i1);
                        }
                    }
                }
                indexCursor += count;
            }
            if (subMeshCount > 0 || indexCursor > 0)
            {
                return sliced.ToArray();
            }
        }

        var all = new List<uint>(src.Count);
        for (int i = 0; i + 2 < src.Count; i += 3)
        {
            ulong i0 = src[i + 0];
            ulong i1 = src[i + 1];
            ulong i2 = src[i + 2];
            if (i0 != i1 && i1 != i2 && i2 != i0
                && IsValidVertex(i0) && IsValidVertex(i1) && IsValidVertex(i2))
            {
                all.Add((uint)i0);
                all.Add((uint)i2);
                all.Add((uint)i1);
            }
        }
        return all.ToArray();
    }

    private static bool CheckSliceRequiresExtendedStream(
        uint[] rawIndices,
        int meshVertexCount,
        (float[]? Values, int Stride)[] channels,
        float[]? colors,
        bool hasColors,
        BoneWeights4[]? skin,
        bool hasSkin)
    {
        bool hasUv2To7 = false;
        for (int ch = 2; ch < 8; ch++)
        {
            if (channels[ch].Values != null)
            {
                hasUv2To7 = true;
                break;
            }
        }
        bool hasUv0Ext = channels[0].Values != null && channels[0].Stride > 2;
        bool hasUv1Ext = channels[1].Values != null && channels[1].Stride > 2;
        if (!hasUv2To7 && !hasUv0Ext && !hasUv1Ext && !hasColors && !hasSkin)
        {
            return false;
        }

        for (int i = 0; i < rawIndices.Length; i++)
        {
            int srcV = (int)rawIndices[i];
            if ((uint)srcV >= (uint)meshVertexCount)
            {
                continue;
            }

            if (hasUv2To7)
            {
                for (int ch = 2; ch < 8; ch++)
                {
                    var (values, stride) = channels[ch];
                    if (values == null) continue;
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        if (float.IsFinite(val) && val != 0f) return true;
                    }
                }
            }
            if (hasUv0Ext)
            {
                var (values, stride) = channels[0];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f) return true;
                }
            }
            if (hasUv1Ext)
            {
                var (values, stride) = channels[1];
                int baseIdx = srcV * stride;
                for (int c = 2; c < stride; c++)
                {
                    float val = values![baseIdx + c];
                    if (float.IsFinite(val) && val != 0f) return true;
                }
            }
            if (hasColors)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    if (!ShaderPreviewRenderer.IsExactRgba8Unorm(new NumericsVector4(cr, cg, cb, ca))) return true;
                }
            }
            if (hasSkin)
            {
                ReadSharedSkinAttributes(skin, hasSkin, validSource: true, srcV, out var weights, out var indicesAsUint, out var indicesAsFloat);
                if (indicesAsUint != default
                    || indicesAsFloat != default
                    || (weights != default && weights != NumericsVector4.UnitX))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static NumericsVector4 ReadSharedUvChannelVector4(float[] values, int stride, int vertexIndex)
    {
        NumericsVector4 coordinate = default;
        int baseIdx = vertexIndex * stride;
        for (int c = 0; c < stride; c++)
        {
            float val = values[baseIdx + c];
            coordinate[c] = float.IsFinite(val) ? val : 0f;
        }
        return coordinate;
    }

    private static void ReadSharedSkinAttributes(
        BoneWeights4[]? skin,
        bool hasSkin,
        bool validSource,
        int srcV,
        out NumericsVector4 weights,
        out NumericsVector4 indicesAsUint,
        out NumericsVector4 indicesAsFloat)
    {
        weights = NumericsVector4.UnitX;
        indicesAsUint = default;
        indicesAsFloat = default;
        if (hasSkin && validSource && srcV < skin!.Length && skin[srcV] is { } bones
            && bones.weight != null && bones.boneIndex != null)
        {
            int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
            if (count > 0)
            {
                weights = default;
                for (int c = 0; c < count; c++)
                {
                    float bw = bones.weight[c];
                    weights[c] = float.IsFinite(bw) ? bw : 0f;
                    int bi = bones.boneIndex[c];
                    indicesAsFloat[c] = bi;
                    indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                }
            }
        }
    }

    private static void ComputeSmoothNormalsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        ReadOnlySpan<uint> indices,
        List<int> sliceVerts)
    {
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            stream1[v] = stream1[v] with { Normal = NumericsVector3.Zero };
        }

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int ia = (int)indices[i];
            int ib = (int)indices[i + 1];
            int ic = (int)indices[i + 2];

            var pa = stream0[ia].Position;
            var pb = stream0[ib].Position;
            var pc = stream0[ic].Position;

            float ax = -pa.X, ay = pa.Y, az = pa.Z;
            float bx = -pb.X, by = pb.Y, bz = pb.Z;
            float cx = -pc.X, cy = pc.Y, cz = pc.Z;

            float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            float e2x = cx - ax, e2y = cy - ay, e2z = cz - az;

            var faceNormal = new NumericsVector3(
                e1y * e2z - e1z * e2y,
                e1z * e2x - e1x * e2z,
                e1x * e2y - e1y * e2x);

            stream1[ia] = stream1[ia] with { Normal = stream1[ia].Normal + faceNormal };
            stream1[ib] = stream1[ib] with { Normal = stream1[ib].Normal + faceNormal };
            stream1[ic] = stream1[ic] with { Normal = stream1[ic].Normal + faceNormal };
        }

        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            var n = stream1[v].Normal;
            float len = MathF.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
            var unityNormal = len > 1e-6f
                ? new NumericsVector3(-(n.X / len), n.Y / len, n.Z / len)
                : new NumericsVector3(-0f, 1f, 0f);
            stream1[v] = stream1[v] with { Normal = unityNormal };
        }
    }

    private static void EnsureTriangleWindingMatchesVertexNormalsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        Span<uint> indices,
        List<int> sliceVerts,
        int vertCount)
    {
        float cxSum = 0f, cySum = 0f, czSum = 0f;
        int sampledPos = 0;
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            var p = stream0[sliceVerts[k]].Position;
            float px = -p.X, py = p.Y, pz = p.Z;
            if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz))
            {
                cxSum += px;
                cySum += py;
                czSum += pz;
                sampledPos++;
            }
        }
        if (sampledPos < 4)
        {
            return;
        }

        float invSampled = 1f / sampledPos;
        float centX = cxSum * invSampled;
        float centY = cySum * invSampled;
        float centZ = czSum * invSampled;

        int validTriCount = 0;
        int posCount = 0;
        int strictAntiParallelCount = 0;
        bool hasPosX = false, hasNegX = false;
        bool hasPosY = false, hasNegY = false;
        bool hasPosZ = false, hasNegZ = false;
        double signedVolume6 = 0.0;

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)vertCount || i1 >= (uint)vertCount || i2 >= (uint)vertCount)
            {
                continue;
            }

            var pa = stream0[i0].Position;
            var pb = stream0[i1].Position;
            var pc = stream0[i2].Position;

            float ax = -pa.X - centX, ay = pa.Y - centY, az = pa.Z - centZ;
            float bx = -pb.X - centX, by = pb.Y - centY, bz = pb.Z - centZ;
            float cxp = -pc.X - centX, cyp = pc.Y - centY, czp = pc.Z - centZ;

            float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            float e2x = cxp - ax, e2y = cyp - ay, e2z = czp - az;

            float crx = e1y * e2z - e1z * e2y;
            float cry = e1z * e2x - e1x * e2z;
            float crz = e1x * e2y - e1y * e2x;
            float crossLenSq = crx * crx + cry * cry + crz * crz;
            if (crossLenSq <= 1e-12f)
            {
                continue;
            }

            signedVolume6 += (double)ax * ((double)by * czp - (double)bz * cyp)
                + (double)ay * ((double)bz * cxp - (double)bx * czp)
                + (double)az * ((double)bx * cyp - (double)by * cxp);

            var na = stream1[i0].Normal;
            var nb = stream1[i1].Normal;
            var nc = stream1[i2].Normal;
            float nx = (-na.X) + (-nb.X) + (-nc.X);
            float ny = na.Y + nb.Y + nc.Y;
            float nz = na.Z + nb.Z + nc.Z;
            float normLenSq = nx * nx + ny * ny + nz * nz;
            if (normLenSq <= 1e-12f)
            {
                continue;
            }

            validTriCount++;
            float invNormLen = 1f / MathF.Sqrt(normLenSq);
            float unx = nx * invNormLen, uny = ny * invNormLen, unz = nz * invNormLen;
            if (unx > 0.25f) hasPosX = true;
            if (unx < -0.25f) hasNegX = true;
            if (uny > 0.25f) hasPosY = true;
            if (uny < -0.25f) hasNegY = true;
            if (unz > 0.25f) hasPosZ = true;
            if (unz < -0.25f) hasNegZ = true;

            float dot = crx * nx + cry * ny + crz * nz;
            if (dot > 1e-9f)
            {
                posCount++;
                return;
            }

            float cosAngle = dot / MathF.Sqrt(crossLenSq * normLenSq);
            if (cosAngle < -0.95f)
            {
                strictAntiParallelCount++;
            }
        }

        if (validTriCount >= 12
            && posCount == 0
            && strictAntiParallelCount == validTriCount
            && hasPosX && hasNegX && hasPosY && hasNegY && hasPosZ && hasNegZ
            && signedVolume6 < -1e-4)
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
            }
        }
    }

    private static void SynthesizeUvSpaceTangentsForSlice(
        ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        ShaderPreviewRenderer.ShadingVertex[] stream1,
        ReadOnlySpan<uint> indices,
        List<int> sliceVerts,
        bool[]? preserveAuthored)
    {
        if (sliceVerts.Count == 0)
        {
            return;
        }

        int minV = int.MaxValue;
        int maxV = int.MinValue;
        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }
        int spanLen = maxV - minV + 1;
        var tan1 = new NumericsVector3[spanLen];
        var tan2 = new NumericsVector3[spanLen];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = (int)indices[i];
            int i1 = (int)indices[i + 1];
            int i2 = (int)indices[i + 2];

            var p0 = stream0[i0].Position;
            var p1 = stream0[i1].Position;
            var p2 = stream0[i2].Position;
            var w0 = stream0[i0].Uv0;
            var w1 = stream0[i1].Uv0;
            var w2 = stream0[i2].Uv0;

            float x1 = p1.X - p0.X, y1 = p1.Y - p0.Y, z1 = p1.Z - p0.Z;
            float x2 = p2.X - p0.X, y2 = p2.Y - p0.Y, z2 = p2.Z - p0.Z;
            float s1 = w1.X - w0.X, t1 = w1.Y - w0.Y;
            float s2 = w2.X - w0.X, t2 = w2.Y - w0.Y;

            float det = s1 * t2 - s2 * t1;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
            {
                continue;
            }

            float r = 1f / det;
            var sdir = new NumericsVector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
            var tdir = new NumericsVector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
            if (!float.IsFinite(sdir.X) || !float.IsFinite(sdir.Y) || !float.IsFinite(sdir.Z)
                || !float.IsFinite(tdir.X) || !float.IsFinite(tdir.Y) || !float.IsFinite(tdir.Z))
            {
                continue;
            }

            tan1[i0 - minV] += sdir;
            tan1[i1 - minV] += sdir;
            tan1[i2 - minV] += sdir;
            tan2[i0 - minV] += tdir;
            tan2[i1 - minV] += tdir;
            tan2[i2 - minV] += tdir;
        }

        for (int k = 0; k < sliceVerts.Count; k++)
        {
            int v = sliceVerts[k];
            if (preserveAuthored != null && preserveAuthored[v])
            {
                continue;
            }

            var n = stream1[v].Normal;
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;

            var t1 = tan1[v - minV];
            var t = t1 - n * NumericsVector3.Dot(n, t1);
            float tLenSq = t.LengthSquared();
            NumericsVector4 synthesized;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                t /= MathF.Sqrt(tLenSq);
                float handedness = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v - minV]) < 0f ? -1f : 1f;
                synthesized = new NumericsVector4(t, handedness);
            }
            else
            {
                var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
                synthesized = new NumericsVector4(t, 1f);
            }

            stream1[v] = stream1[v] with { Tangent = synthesized };
        }
    }

    private static PreparedScene3DShaderMesh? TryBuildDirectSplitFromMesh(Mesh mesh, int firstSubMesh, int subMeshCount)
    {
        try
        {
            var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(mesh, firstSubMesh, subMeshCount);
            return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
            {
                HasFullVertexData = true,
                PrepackedSplit = prepacked
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static PreparedScene3DShaderMesh? TryBuildSplitMeshFromFallbackPayload(
        Scene3DMeshGeometryPayload? payload,
        bool hasFullVertexData = false)
    {
        if (payload == null || !payload.IsValid)
        {
            return null;
        }

        if (payload.SourceMesh != null)
        {
            var fromSource = TryBuildDirectSplitFromMesh(payload.SourceMesh, payload.FirstSubMesh, payload.SubMeshCount);
            if (fromSource != null)
            {
                return fromSource;
            }
        }

        try
        {
            var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(
                payload.InterleavedPosNormUv,
                payload.Indices,
                payload.Uv1);
            return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
            {
                HasFullVertexData = hasFullVertexData,
                Occluder = payload.OccluderMesh,
                PrepackedSplit = prepacked
            };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads only <c>m_Name</c> and <c>m_SubMeshes</c> local AABBs from a Unity <see cref="Mesh"/>
    /// binary record without allocating index buffers, vertex streams, blendshapes, or compressed meshes.
    /// Returns <see langword="false"/> when AABBs are missing/empty or the mesh predates Unity 3.0 so
    /// callers can fall back cleanly to full <see cref="Mesh"/> decoding.
    /// </summary>
    internal static bool TryReadFastMeshHeaderBounds(ObjectReader reader, out FastMeshHeaderBounds? bounds)
    {
        bounds = null;
        if (reader == null || reader.type != ClassIDType.Mesh || reader.version is not { Length: >= 2 })
        {
            return false;
        }

        try
        {
            reader.Reset();
            long objectEnd = reader.byteStart + reader.byteSize;
            if (objectEnd > reader.BaseStream.Length)
            {
                objectEnd = reader.BaseStream.Length;
            }

            if (reader.platform == BuildTarget.NoTarget)
            {
                _ = reader.ReadUInt32(); // m_ObjectHideFlags
                _ = new PPtr<EditorExtension>(reader);
                _ = new PPtr<AssetStudio.Object>(reader);
            }

            string name = reader.ReadAlignedString() ?? string.Empty;
            var version = reader.version;
            if (version[0] < 3)
            {
                return false;
            }

            if (version[0] == 3 && version[1] < 5)
            {
                _ = reader.ReadInt32(); // m_Use16BitIndices
            }

            if (reader.Position + sizeof(int) > objectEnd)
            {
                return false;
            }

            int subMeshCount = reader.ReadInt32();
            if (subMeshCount <= 0)
            {
                return false;
            }

            int prefixBytes = 12 // firstByte (4) + indexCount (4) + topology (4)
                + (version[0] < 4 ? 4 : 0) // triangleCount (4)
                + ((version[0] > 2017 || (version[0] == 2017 && version[1] >= 3)) ? 4 : 0) // baseVertex (4)
                + 8; // firstVertex (4) + vertexCount (4)
            int subMeshByteSize = prefixBytes + 24; // + AABB (6 floats)
            long remaining = objectEnd - reader.Position;
            if (remaining < 0 || (long)subMeshCount * subMeshByteSize > remaining)
            {
                return false;
            }

            var subBounds = new (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[subMeshCount];
            var fullMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var fullMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool anyValidAabb = false;

            for (int s = 0; s < subMeshCount; s++)
            {
                reader.Position += prefixBytes;
                float cx = reader.ReadSingle();
                float cy = reader.ReadSingle();
                float cz = reader.ReadSingle();
                float ex = reader.ReadSingle();
                float ey = reader.ReadSingle();
                float ez = reader.ReadSingle();

                var c = new System.Numerics.Vector3(-cx, cy, cz);
                var e = new System.Numerics.Vector3(MathF.Abs(ex), MathF.Abs(ey), MathF.Abs(ez));
                if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z)
                    && float.IsFinite(e.X) && float.IsFinite(e.Y) && float.IsFinite(e.Z)
                    && e.LengthSquared() > 1e-8f)
                {
                    var min = c - e;
                    var max = c + e;
                    subBounds[s] = (min, max);
                    Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref fullMin, ref fullMax, ref anyValidAabb);
                }
            }

            if (!anyValidAabb)
            {
                return false;
            }

            for (int s = 0; s < subBounds.Length; s++)
            {
                if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
                {
                    subBounds[s] = (fullMin, fullMax);
                }
            }

            bounds = new FastMeshHeaderBounds(name, subMeshCount, subBounds, fullMin, fullMax);
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentOutOfRangeException)
        {
            bounds = null;
            return false;
        }
    }

    internal static bool TryReadFastMeshHeaderBounds(
        SerializedFile sf,
        long pathId,
        out FastMeshHeaderBounds? bounds,
        FileReader? reusableReader = null,
        bool allowFullMeshFallback = false)
    {
        bounds = null;
        if (sf == null || pathId == 0)
        {
            return false;
        }

        if (sf.TryGetObject(pathId, out var existing) && existing is Mesh existingMesh)
        {
            bounds = ExtractBoundsFromMeshObject(existingMesh, allowFullMeshFallback);
            return bounds != null;
        }

        if (sf.ObjectInfoDic == null
            || !sf.ObjectInfoDic.TryGetValue(pathId, out var info)
            || info == null
            || info.classID != (int)ClassIDType.Mesh)
        {
            return false;
        }

        FileReader? ownedClone = null;
        try
        {
            FileReader? effectiveReader = reusableReader;
            if (effectiveReader == null)
            {
                if (sf.reader == null)
                {
                    return false;
                }
                ownedClone = sf.reader.Clone();
                effectiveReader = ownedClone;
            }

            if (TryReadFastMeshHeaderBounds(new ObjectReader(effectiveReader, sf, info), out bounds) && bounds != null)
            {
                return true;
            }

            if (!allowFullMeshFallback)
            {
                return false;
            }

            var fullMesh = AssetsManager.CreateObjectFromReader(new ObjectReader(effectiveReader, sf, info)) as Mesh;
            if (fullMesh == null)
            {
                return false;
            }

            bounds = ExtractBoundsFromMeshObject(fullMesh, allowVertexFallback: true);
            return bounds != null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ObjectDisposedException)
        {
            bounds = null;
            return false;
        }
        finally
        {
            ownedClone?.Dispose();
        }
    }

    private static FastMeshHeaderBounds? ExtractBoundsFromMeshObject(Mesh mesh, bool allowVertexFallback)
    {
        int subCount = mesh.m_SubMeshes is { Length: > 0 } ? mesh.m_SubMeshes.Length : 1;
        var subBounds = new (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[subCount];
        var fullMin = new System.Numerics.Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var fullMax = new System.Numerics.Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool anyValidAabb = false;

        if (mesh.m_SubMeshes is { Length: > 0 })
        {
            for (int s = 0; s < mesh.m_SubMeshes.Length; s++)
            {
                var sm = mesh.m_SubMeshes[s];
                if (sm?.localAABB != null)
                {
                    var c = new System.Numerics.Vector3(-sm.localAABB.m_Center.X, sm.localAABB.m_Center.Y, sm.localAABB.m_Center.Z);
                    var e = new System.Numerics.Vector3(
                        MathF.Abs(sm.localAABB.m_Extent.X),
                        MathF.Abs(sm.localAABB.m_Extent.Y),
                        MathF.Abs(sm.localAABB.m_Extent.Z));
                    if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z)
                        && float.IsFinite(e.X) && float.IsFinite(e.Y) && float.IsFinite(e.Z)
                        && e.LengthSquared() > 1e-8f)
                    {
                        var min = c - e;
                        var max = c + e;
                        subBounds[s] = (min, max);
                        Scene3DSceneBuilder.ExpandSceneBounds(min, max, ref fullMin, ref fullMax, ref anyValidAabb);
                    }
                }
            }
        }

        if (!anyValidAabb)
        {
            if (!allowVertexFallback)
            {
                return null;
            }

            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices is not { Length: >= 3 })
            {
                return null;
            }

            int posStride = mesh.m_Vertices.Length == mesh.m_VertexCount * 4 ? 4 : 3;
            int count = Math.Min(mesh.m_VertexCount, mesh.m_Vertices.Length / posStride);
            for (int i = 0; i < count; i++)
            {
                int po = i * posStride;
                float x = -mesh.m_Vertices[po + 0];
                float y = mesh.m_Vertices[po + 1];
                float z = mesh.m_Vertices[po + 2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                {
                    continue;
                }
                var p = new System.Numerics.Vector3(x, y, z);
                Scene3DSceneBuilder.ExpandSceneBounds(p, p, ref fullMin, ref fullMax, ref anyValidAabb);
            }

            if (!anyValidAabb)
            {
                return null;
            }
        }

        for (int s = 0; s < subBounds.Length; s++)
        {
            if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
            {
                subBounds[s] = (fullMin, fullMax);
            }
        }

        return new FastMeshHeaderBounds(mesh.m_Name ?? string.Empty, subCount, subBounds, fullMin, fullMax);
    }

    internal TerrainData ReadTerrainData(string fileName, string? originalPath, long pathId, CancellationToken token)
    {
        string? diskPath = originalPath ?? ResolveDiskPathForSerializedFileName(fileName);
        string normalizedDiskPath = !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath)
            ? Path.GetFullPath(diskPath)
            : string.Empty;
        var passCache = Volatile.Read(ref _terrainDataCacheScopeDepth) > 0 ? _terrainDataPassCache : null;
        var cacheKey = new TerrainDataCacheKey(fileName ?? string.Empty, normalizedDiskPath, pathId);
        if (passCache != null && passCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var data = !string.IsNullOrEmpty(normalizedDiskPath)
            ? TryLoadObjectEphemerally<TerrainData>(fileName, pathId, ClassIDType.TerrainData, token, normalizedDiskPath)
            : TryGetObjectReadOnly<TerrainData>(_mainAssetsManager, fileName, pathId, ClassIDType.TerrainData, originalPath);
        if (data == null)
        {
            throw new InvalidDataException($"Cannot read TerrainData '{fileName}#{pathId}'.");
        }

        Interlocked.Increment(ref _totalTerrainDataDecodeCount);
        passCache?.TryAdd(cacheKey, data);
        return data;
    }

    internal TerrainData? TryReadTerrainDataEphemeral(string fileName, string? originalPath, long pathId, CancellationToken token)
    {
        if (_disposed || token.IsCancellationRequested || string.IsNullOrWhiteSpace(fileName) || pathId == 0)
        {
            return null;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed || token.IsCancellationRequested)
            {
                return null;
            }

            string effectiveFile = fileName;
            string? effectiveOriginalPath = originalPath;
            if (string.IsNullOrWhiteSpace(effectiveOriginalPath))
            {
                TryResolveIndexedOriginForAsset(fileName, pathId, ClassIDType.TerrainData, out var originSf, out effectiveOriginalPath);
                if (!string.IsNullOrWhiteSpace(originSf))
                {
                    effectiveFile = originSf;
                }
            }

            return ReadTerrainData(effectiveFile, effectiveOriginalPath, pathId, token);
        }
        catch
        {
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }
    }

    internal Mesh? TryReadMeshEphemeral(Scene3DUniqueMesh unique, CancellationToken token)
    {
        if (_disposed || unique == null || token.IsCancellationRequested)
        {
            return null;
        }

        if (unique.SourceMesh != null)
        {
            return unique.SourceMesh;
        }

        if (unique.TerrainPatch != null || unique.MeshPathId == 0 || string.IsNullOrWhiteSpace(unique.MeshSourceFileName))
        {
            return null;
        }

        _evictionLock.EnterReadLock();
        try
        {
            if (_disposed || token.IsCancellationRequested)
            {
                return null;
            }

            string rawFile = unique.MeshSourceFileName;
            string effectiveFile = rawFile;
            string? indexedOriginalPath = unique.MeshOriginalPath;
            if (string.IsNullOrWhiteSpace(indexedOriginalPath))
            {
                TryResolveIndexedOriginForAsset(rawFile, unique.MeshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                if (!string.IsNullOrWhiteSpace(originSf))
                {
                    effectiveFile = originSf;
                }
            }

            var mainMesh = TryGetObjectReadOnly<Mesh>(_mainAssetsManager, effectiveFile, unique.MeshPathId, ClassIDType.Mesh, indexedOriginalPath);
            if (mainMesh != null)
            {
                return mainMesh;
            }

            if (indexedOriginalPath == null
                && !string.Equals(rawFile, effectiveFile, StringComparison.OrdinalIgnoreCase))
            {
                mainMesh = TryGetObjectReadOnly<Mesh>(_mainAssetsManager, rawFile, unique.MeshPathId, ClassIDType.Mesh);
                if (mainMesh != null)
                {
                    return mainMesh;
                }
            }

            var ephemeralMesh = TryLoadObjectEphemerally<Mesh>(
                effectiveFile,
                unique.MeshPathId,
                ClassIDType.Mesh,
                token,
                preferredDiskPath: indexedOriginalPath);
            if (ephemeralMesh != null)
            {
                return ephemeralMesh;
            }

            if (indexedOriginalPath == null
                && !string.Equals(rawFile, effectiveFile, StringComparison.OrdinalIgnoreCase))
            {
                return TryLoadObjectEphemerally<Mesh>(
                    rawFile,
                    unique.MeshPathId,
                    ClassIDType.Mesh,
                    token,
                    preferredDiskPath: null);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            _evictionLock.ExitReadLock();
            if (!_disposed && NeedsLruTrim())
            {
                TryTrimLruToCapacity(blocking: false);
            }
        }

        return null;
    }

    internal static PreparedScene3DShaderMesh? PrepareMeshVertices(
        Mesh? sourceMesh,
        int firstSubMesh,
        int subMeshCount,
        Scene3DMeshGeometryPayload? fallbackPayload)
    {
        if (sourceMesh != null
            && TryBuildSceneMeshVertices(sourceMesh, firstSubMesh, subMeshCount, out var builtFromMesh))
        {
            return builtFromMesh;
        }

        if (fallbackPayload != null && fallbackPayload.IsValid)
        {
            return ConvertPayloadToVertices(fallbackPayload);
        }

        return null;
    }

    private static bool TryBuildSceneMeshVertices(
        Mesh mesh,
        int firstSubMesh,
        int subMeshCount,
        out PreparedScene3DShaderMesh? prepared)
    {
        try
        {
            prepared = D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                mesh,
                firstSubMesh,
                subMeshCount);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ObjectDisposedException)
        {
            prepared = null;
            return false;
        }
    }

    public static PreparedScene3DShaderMesh ConvertPayloadToVertices(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.SourceMesh != null
            && TryBuildSceneMeshVertices(payload.SourceMesh, payload.FirstSubMesh, payload.SubMeshCount, out var fromSource)
            && fromSource != null)
        {
            return fromSource;
        }

        return ConvertInterleavedToVertices(payload.InterleavedPosNormUv, payload.Indices, payload.Uv1) with { Occluder = payload.OccluderMesh };
    }

    public static PreparedScene3DShaderMesh BuildAnimatedMeshVertices(Scene3DAnimatedMeshFrame frame)
    {
        if (frame.SourceMesh != null && frame.UnityPositions != null)
        {
            return D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                frame.SourceMesh,
                frame.FirstSubMesh,
                frame.SubMeshCount,
                frame.UnityPositions,
                frame.UnityNormals);
        }

        if (frame.SourceMesh != null && (frame.Vertices == null || frame.Vertices.Length == 0))
        {
            return D3D11ShaderPreviewRenderer.BuildSceneMeshVertices(
                frame.SourceMesh,
                frame.FirstSubMesh,
                frame.SubMeshCount);
        }

        return ConvertInterleavedToVertices(frame.Vertices!, frame.Indices);
    }

    public static PreparedScene3DShaderMesh ConvertInterleavedToVertices(
        float[] interleavedRightHanded,
        int[] indicesRightHanded,
        float[]? uv1 = null)
    {
        ArgumentNullException.ThrowIfNull(interleavedRightHanded);
        ArgumentNullException.ThrowIfNull(indicesRightHanded);

        int vertexCount = interleavedRightHanded.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        var indices = D3D11ShaderPreviewRenderer.ConvertSceneIndices(indicesRightHanded);
        if (vertexCount == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        bool hasUv1 = uv1 != null && uv1.Length >= vertexCount * 2;

        var positions = new System.Numerics.Vector3[vertexCount];
        var normals = new System.Numerics.Vector3[vertexCount];
        var uvs = new System.Numerics.Vector2[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            positions[v] = new System.Numerics.Vector3(
                -interleavedRightHanded[o],
                interleavedRightHanded[o + 1],
                interleavedRightHanded[o + 2]);
            var n = new System.Numerics.Vector3(
                -interleavedRightHanded[o + 3],
                interleavedRightHanded[o + 4],
                interleavedRightHanded[o + 5]);
            float nLenSq = n.LengthSquared();
            normals[v] = float.IsFinite(nLenSq) && nLenSq > 1e-8f ? n / MathF.Sqrt(nLenSq) : System.Numerics.Vector3.UnitY;
            uvs[v] = new System.Numerics.Vector2(
                interleavedRightHanded[o + 6],
                interleavedRightHanded[o + 7]);
        }

        // Synthesize orthogonal UV-space tangents so normal-mapped fallback meshes never collapse to
        // a degenerate tangent frame parallel to (+/-1, 0, 0) normals.
        var tan1 = new System.Numerics.Vector3[vertexCount];
        var tan2 = new System.Numerics.Vector3[vertexCount];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];
            if (i0 >= (uint)vertexCount || i1 >= (uint)vertexCount || i2 >= (uint)vertexCount)
            {
                continue;
            }

            var e1 = positions[i1] - positions[i0];
            var e2 = positions[i2] - positions[i0];
            var dUv1 = uvs[i1] - uvs[i0];
            var dUv2 = uvs[i2] - uvs[i0];
            float det = dUv1.X * dUv2.Y - dUv2.X * dUv1.Y;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-8f)
            {
                continue;
            }

            float invDet = 1f / det;
            var sDir = (e1 * dUv2.Y - e2 * dUv1.Y) * invDet;
            var tDir = (e2 * dUv1.X - e1 * dUv2.X) * invDet;
            if (!float.IsFinite(sDir.X) || !float.IsFinite(sDir.Y) || !float.IsFinite(sDir.Z)
                || !float.IsFinite(tDir.X) || !float.IsFinite(tDir.Y) || !float.IsFinite(tDir.Z))
            {
                continue;
            }

            tan1[i0] += sDir;
            tan1[i1] += sDir;
            tan1[i2] += sDir;
            tan2[i0] += tDir;
            tan2[i1] += tDir;
            tan2[i2] += tDir;
        }

        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
        for (int v = 0; v < vertexCount; v++)
        {
            var n = normals[v];
            var t = tan1[v];
            t -= n * System.Numerics.Vector3.Dot(n, t);
            float tLenSq = t.LengthSquared();
            float handedness = 1f;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-8f)
            {
                t /= MathF.Sqrt(tLenSq);
                float hDot = System.Numerics.Vector3.Dot(System.Numerics.Vector3.Cross(n, t), tan2[v]);
                handedness = float.IsFinite(hDot) && hDot < 0f ? -1f : 1f;
            }
            else
            {
                var axis = MathF.Abs(n.X) < 0.9f ? System.Numerics.Vector3.UnitX : System.Numerics.Vector3.UnitY;
                t = System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(n, axis));
            }

            var uv1Vec = hasUv1
                ? new NumericsVector4(uv1![v * 2], uv1[v * 2 + 1], 0f, 0f)
                : default;

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                new NumericsVector4(positions[v].X, positions[v].Y, positions[v].Z, 1f),
                new NumericsVector4(n.X, n.Y, n.Z, 0f),
                new NumericsVector4(t.X, t.Y, t.Z, handedness),
                NumericsVector4.One,
                new NumericsVector4(uvs[v].X, uvs[v].Y, 0f, 0f),
                Uv1: uv1Vec,
                BlendWeights: NumericsVector4.UnitX);
        }

        return new PreparedScene3DShaderMesh(vertices, indices) { HasFullVertexData = false };
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialByRef(
        string? materialFileName,
        long materialPathId,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        out bool materialLocated,
        string? materialAssetId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        materialLocated = false;
        var materialRef = new Scene3DAssetRef(materialFileName ?? string.Empty, materialPathId, materialAssetId ?? string.Empty);
        if (!materialRef.IsValid || !TryGetAssetSource(materialRef, ClassIDType.Material, out var effectiveFileName, out var indexedOriginalPath))
        {
            return null;
        }

        // Fast path: check read-only if material AND all referenced shaders/textures are already resolvable in main.
        var mainMaterial = TryGetObjectReadOnly<Material>(_mainAssetsManager, effectiveFileName, materialPathId, ClassIDType.Material, indexedOriginalPath);
        if (mainMaterial != null)
        {
            if (TryResolveMaterialInMainManagerReadOnly(mainMaterial, cache, cancellationToken, options, out var preparedFromMain))
            {
                materialLocated = true;
                return preparedFromMain;
            }
        }

        // Persistent session-scoped ephemeral disk path: open ONLY the material file and its directly referenced bundles.
        var ephemeralMaterial = TryLoadObjectEphemerally<Material>(
            effectiveFileName,
            materialPathId,
            ClassIDType.Material,
            cancellationToken,
            preferredDiskPath: indexedOriginalPath);
        if (ephemeralMaterial != null)
        {
            materialLocated = true;
            return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options);
        }

        // Final fallback for pure in-memory SerializedFiles (no disk path) where partial externals may exist in main.
        if (mainMaterial != null)
        {
            materialLocated = true;
            return PrepareMaterialFromMainFallback(mainMaterial, cache, cancellationToken, options);
        }

        return null;
    }

    private PreparedScene3DShaderMaterial? TryPrepareMaterialFromGameObject(
        string? sourceFileName,
        long gameObjectPathId,
        int materialSlot,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        out bool materialLocated)
    {
        cancellationToken.ThrowIfCancellationRequested();
        materialLocated = false;
        if (gameObjectPathId == 0)
        {
            return null;
        }

        // Try read-only from main AssetsManager first (materializing only the single GameObject + its Renderer).
        var mainGo = TryGetObjectReadOnly<GameObject>(_mainAssetsManager, sourceFileName, gameObjectPathId, ClassIDType.GameObject);
        if (mainGo != null
            && TryExtractRendererMaterialRefReadOnly(mainGo, materialSlot, out var mainRendererFile, out var mainMatRef))
        {
            var reference = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(mainRendererFile, mainMatRef.m_FileID, mainMatRef.m_PathID);
            return TryPrepareMaterialByRef(reference.SourceFileName, reference.PathId, cache, cancellationToken, options,
                out materialLocated, reference.AssetUniqueId);
        }

        // Otherwise load just the GameObject + its single Renderer component ephemerally from disk.
        var ephemeralGo = TryLoadObjectEphemerally<GameObject>(sourceFileName, gameObjectPathId, ClassIDType.GameObject, cancellationToken);
        if (ephemeralGo == null
            || !TryExtractRendererMaterialRefEphemeral(ephemeralGo, materialSlot, cancellationToken, out var ephemeralRendererFile, out var ephemeralMatRef))
        {
            return null;
        }

        var ephemeralMaterial = ResolvePPtrEphemerally<Material>(
            ephemeralRendererFile,
            ephemeralMatRef,
            ClassIDType.Material,
            cacheInFile: false,
            cancellationToken);
        if (ephemeralMaterial == null)
        {
            return null;
        }

        materialLocated = true;
        return PrepareMaterialInEphemeralManager(ephemeralMaterial, cache, cancellationToken, options);
    }

    private bool TryResolveMaterialInMainManagerReadOnly(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options,
        out PreparedScene3DShaderMaterial? result)
    {
        result = null;
        // Material Variants with m_Parent are resolved in the ephemeral path so parent properties
        // can be merged without mutating objects owned by the main AssetsManager.
        if ((material.m_Parent != null && !material.m_Parent.IsNull)
            || material.m_Shader == null
            || material.m_Shader.IsNull
            || material.assetsFile == null)
        {
            return false;
        }

        if (!TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            return false;
        }

        // Verify all non-null material textures and shader dependencies have their target files loaded AND resolvable.
        if (!AreAllExternalAssetsResolvableInMain(_mainAssetsManager, material, shader))
        {
            return false;
        }

        result = PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken,
            options);
        return true;
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialFromMainFallback(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        if (!TryResolveShaderInMainReadOnly(material, out var shader) || shader == null)
        {
            Interlocked.Increment(ref _missingShaderCount);
            RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, "Shader asset could not be resolved; falling back to PBR approximation.");
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "missing-shader",
                $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleReadOnlyFromMain,
            cache,
            cancellationToken,
            options);
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            Interlocked.Increment(ref _missingShaderCount);
            RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, "Material has no source serialized file; falling back to PBR approximation.");
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "missing-shader",
                $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MergeMaterialVariantInheritanceEphemeral(material, ref shaderOwnerFile, out texEnvOwners, cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            Interlocked.Increment(ref _missingShaderCount);
            RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, "Material has an empty shader reference; falling back to PBR approximation.");
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "missing-shader",
                $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }

        // Fast path: resolve target SerializedFile + PathID and check/populate ShaderPreviewSceneCache
        // with single-flight deduplication BEFORE deserializing a multi-megabyte Shader blob from disk.
        var shaderTargetFile = TryResolveShaderTargetFileEphemerally(shaderOwnerFile, material.m_Shader, cancellationToken);
        if (shaderTargetFile != null && options?.TerrainMesh == null)
        {
            if (!ShaderPreviewService.UsesShaderPreview(shaderTargetFile.version))
            {
                Interlocked.Increment(ref _unsupportedShaderCount);
                string versionText = string.Join(".", shaderTargetFile.version);
                RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, $"Unity {versionText} shaders are not natively compiled; using PBR approximation.");
                LogWarningOnce(
                    versionText,
                    "unsupported-unity-version",
                    $"Real shader view: Unity {versionText} shaders are not supported yet.");
                return null;
            }

            string fileKey = ShaderPreviewSceneCache.BuildSerializedFileKey(shaderTargetFile);
            if (!string.IsNullOrEmpty(fileKey))
            {
                var readerKey = new ShaderPreviewSceneCache.ReaderCacheKey(fileKey, material.m_Shader.m_PathID);
                ShaderPreviewReader? cachedReader = null;
                bool missingShaderAsset = false;
                try
                {
                    cachedReader = cache.GetOrAddReader(readerKey, () =>
                    {
                        var loadedShader = MaterializeFromEphemeralFile<Shader>(
                            shaderTargetFile,
                            material.m_Shader.m_PathID,
                            cacheInFile: false);
                        if (loadedShader == null)
                        {
                            throw new ShaderAssetNotFoundException();
                        }
                        Interlocked.Increment(ref _totalShaderDiskDecodeCount);
                        return ShaderPreviewSceneCache.ReadForPreview(loadedShader);
                    });
                }
                catch (ShaderAssetNotFoundException)
                {
                    missingShaderAsset = true;
                }

                if (missingShaderAsset)
                {
                    Interlocked.Increment(ref _missingShaderCount);
                    RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, "Shader asset could not be resolved; falling back to PBR approximation.");
                    LogWarningOnce(
                        BuildMaterialWarningKey(material),
                        "missing-shader",
                        $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
                    return null;
                }

                if (cachedReader != null
                    && ShaderPreviewService.CanPrepareForScene3DWithCachedReader(cachedReader, shaderTargetFile.version, options))
                {
                    PreloadMaterialTextureExternalsInEphemeral(material, texEnvOwners, cancellationToken);
                    material.m_Shader.ResetCache();
                    return PrepareMaterialCoreWithReader(
                        cachedReader,
                        shaderTargetFile.version,
                        material,
                        loadExternalSources: static (_, _) => { },
                        resolveAsset: ResolveHandleEphemerally,
                        cache,
                        cancellationToken,
                        options);
                }
            }
        }

        var shader = shaderTargetFile != null
            ? MaterializeFromEphemeralFile<Shader>(shaderTargetFile, material.m_Shader.m_PathID, cacheInFile: false)
            : ResolvePPtrEphemerally<Shader>(
                shaderOwnerFile,
                material.m_Shader,
                ClassIDType.Shader,
                cacheInFile: false,
                cancellationToken);
        if (shader == null)
        {
            Interlocked.Increment(ref _missingShaderCount);
            RecordShaderOutcome(material.m_Name, null, ShaderPreviewFallbackKind.ApproximatedPbr, "Shader asset could not be resolved; falling back to PBR approximation.");
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "missing-shader",
                $"Real shader view: shader of material '{material.m_Name}' could not be loaded.");
            return null;
        }
        Interlocked.Increment(ref _totalShaderDiskDecodeCount);

        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            string versionText = string.Join(".", shader.version);
            string shaderLabel = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name) ? shader.m_ParsedForm.m_Name : shader.m_Name;
            RecordShaderOutcome(material.m_Name, shaderLabel, ShaderPreviewFallbackKind.ApproximatedPbr, $"Unity {versionText} shaders are not natively compiled; using PBR approximation.");
            LogWarningOnce(
                versionText,
                "unsupported-unity-version",
                $"Real shader view: Unity {versionText} shaders are not supported yet.");
            return null;
        }

        // Pre-open ONLY the specific external files referenced by this material's texture slots and transitive shader dependencies.
        PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        return PrepareMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleEphemerally,
            cache,
            cancellationToken,
            options);
    }

    private ShaderPreviewScene? PrepareSkyboxMaterialInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken, Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MergeMaterialVariantInheritanceEphemeral(material, ref shaderOwnerFile, out texEnvOwners, cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            return null;
        }

        var shader = ResolvePPtrEphemerally<Shader>(
            shaderOwnerFile,
            material.m_Shader,
            ClassIDType.Shader,
            cacheInFile: false,
            cancellationToken);
        if (shader == null)
        {
            return null;
        }

        PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        return PrepareSkyboxMaterialCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleEphemerally,
            cache,
            cancellationToken, options);
    }

    private ShaderPreviewScene? PrepareSkyboxMaterialCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken, Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            return null;
        }

        try
        {
            return ShaderPreviewService.PrepareSkyboxForScene3D(
                shader,
                material,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache, sceneOptions: options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "skybox-unsupported",
                $"Real shader view: skybox material '{material.m_Name}' could not be prepared: {ex.Message}");
            return null;
        }
    }

    private ShaderPreviewScene? PrepareHdrpDecalProjectorInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MergeMaterialVariantInheritanceEphemeral(material, ref shaderOwnerFile, out texEnvOwners, cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            return null;
        }

        var shader = ResolvePPtrEphemerally<Shader>(
            shaderOwnerFile,
            material.m_Shader,
            ClassIDType.Shader,
            cacheInFile: false,
            cancellationToken);
        if (shader == null)
        {
            return null;
        }

        PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        return PrepareHdrpDecalProjectorCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleEphemerally,
            cache,
            cancellationToken,
            options);
    }

    private ShaderPreviewScene? PrepareUrpDecalProjectorInEphemeralManager(
        Material material,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (material.assetsFile == null)
        {
            return null;
        }

        SerializedFile shaderOwnerFile = material.assetsFile;
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners = null;
        if (material.m_Parent != null && !material.m_Parent.IsNull)
        {
            MergeMaterialVariantInheritanceEphemeral(material, ref shaderOwnerFile, out texEnvOwners, cancellationToken);
        }

        if (material.m_Shader == null || material.m_Shader.IsNull)
        {
            return null;
        }

        var shader = ResolvePPtrEphemerally<Shader>(
            shaderOwnerFile,
            material.m_Shader,
            ClassIDType.Shader,
            cacheInFile: false,
            cancellationToken);
        if (shader == null)
        {
            return null;
        }

        PreloadReferencedExternalsInEphemeral(material, shader, texEnvOwners, cancellationToken);
        material.m_Shader.ResetCache();

        return PrepareUrpDecalProjectorCore(
            shader,
            material,
            loadExternalSources: static (_, _) => { },
            resolveAsset: ResolveHandleEphemerally,
            cache,
            cancellationToken,
            options);
    }

    private ShaderPreviewScene? PrepareUrpDecalProjectorCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            return null;
        }

        try
        {
            return ShaderPreviewService.PrepareUrpDecalProjectorForScene3D(
                shader,
                material,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache,
                sceneOptions: options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "urp-decal-projector-unsupported",
                $"Real shader view: URP DecalProjector material '{material.m_Name}' could not be prepared: {ex.Message}");
            return null;
        }
    }

    private ShaderPreviewScene? PrepareHdrpDecalProjectorCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            return null;
        }

        try
        {
            return ShaderPreviewService.PrepareHdrpDecalProjectorForScene3D(
                shader,
                material,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache,
                sceneOptions: options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            LogWarningOnce(
                BuildMaterialWarningKey(material),
                "decal-projector-unsupported",
                $"Real shader view: HDRP DecalProjector material '{material.m_Name}' could not be prepared: {ex.Message}");
            return null;
        }
    }

    private void MergeMaterialVariantInheritanceEphemeral(
        Material child,
        ref SerializedFile shaderOwnerFile,
        out Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken)
    {
        texEnvOwners = null;
        if (child.assetsFile == null || child.m_Parent == null || child.m_Parent.IsNull)
        {
            return;
        }

        var chain = new List<Material>(4) { child };
        var visited = new HashSet<(string FileName, long PathId)>
        {
            (child.assetsFile.fileName ?? string.Empty, child.m_PathID)
        };

        Material cursor = child;
        for (int depth = 0; depth < MaxVariantParentDepth; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cursor.assetsFile == null || cursor.m_Parent == null || cursor.m_Parent.IsNull)
            {
                break;
            }

            var parent = ResolvePPtrEphemerally<Material>(
                cursor.assetsFile,
                cursor.m_Parent,
                ClassIDType.Material,
                cacheInFile: false,
                cancellationToken);
            if (parent == null || parent.assetsFile == null)
            {
                break;
            }

            if (!visited.Add((parent.assetsFile.fileName ?? string.Empty, parent.m_PathID)))
            {
                break;
            }

            chain.Add(parent);
            cursor = parent;
        }

        if (chain.Count <= 1)
        {
            return;
        }

        texEnvOwners = MergeMaterialVariantChain(chain, ref shaderOwnerFile);
    }

    internal static Dictionary<UnityTexEnv, SerializedFile> MergeMaterialVariantChain(
        IReadOnlyList<Material> chain,
        ref SerializedFile shaderOwnerFile)
    {
        var owners = new Dictionary<UnityTexEnv, SerializedFile>(ReferenceEqualityComparer.Instance);
        if (chain == null || chain.Count <= 1)
        {
            return owners;
        }

        var child = chain[0];
        var floats = new Dictionary<string, float>(StringComparer.Ordinal);
        var ints = new Dictionary<string, int>(StringComparer.Ordinal);
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.Ordinal);
        var stringTags = new Dictionary<string, string>(StringComparer.Ordinal);
        var mergedKeywords = new List<string>();
        var seenKeywords = new HashSet<string>(StringComparer.Ordinal);
        var disabledKeywords = new HashSet<string>(StringComparer.Ordinal);
        bool sawAnyKeywords = false;

        bool childHasShader = child.m_Shader != null && !child.m_Shader.IsNull;
        bool childHasQueue = child.m_CustomRenderQueue >= 0;

        // Walk child -> root parent using TryAdd so child overrides parent.
        // Respect m_InvalidKeywords so child Material Variants can disable inherited parent keywords
        // (_NORMALMAP, _EMISSION, _ALPHATEST_ON, _SURFACE_TYPE_TRANSPARENT, etc.), while allowing closer
        // descendants to re-enable a keyword disabled by an ancestor.
        for (int i = 0; i < chain.Count; i++)
        {
            var node = chain[i];
            if (!childHasShader && node.m_Shader != null && !node.m_Shader.IsNull)
            {
                child.m_Shader = node.m_Shader;
                if (node.assetsFile != null)
                {
                    shaderOwnerFile = node.assetsFile;
                }
                childHasShader = true;
            }

            if (node.m_ValidKeywords is { Length: > 0 } nodeKeywords)
            {
                sawAnyKeywords = true;
                for (int k = 0; k < nodeKeywords.Length; k++)
                {
                    var kw = nodeKeywords[k];
                    if (!string.IsNullOrWhiteSpace(kw) && !disabledKeywords.Contains(kw) && seenKeywords.Add(kw))
                    {
                        mergedKeywords.Add(kw);
                    }
                }
            }

            if (node.m_InvalidKeywords is { Length: > 0 } nodeInvalidKeywords)
            {
                sawAnyKeywords = true;
                for (int k = 0; k < nodeInvalidKeywords.Length; k++)
                {
                    var kw = nodeInvalidKeywords[k];
                    if (!string.IsNullOrWhiteSpace(kw) && !seenKeywords.Contains(kw))
                    {
                        disabledKeywords.Add(kw);
                    }
                }
            }

            if (!childHasQueue && node.m_CustomRenderQueue >= 0)
            {
                child.m_CustomRenderQueue = node.m_CustomRenderQueue;
                childHasQueue = true;
            }

            if (node.stringTagMap is { Length: > 0 } nodeTags)
            {
                for (int s = 0; s < nodeTags.Length; s++)
                {
                    var kv = nodeTags[s];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        stringTags.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            var props = node.m_SavedProperties;
            if (props == null)
            {
                continue;
            }

            if (props.m_Floats != null)
            {
                for (int f = 0; f < props.m_Floats.Length; f++)
                {
                    var kv = props.m_Floats[f];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        floats.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_Ints != null)
            {
                for (int n = 0; n < props.m_Ints.Length; n++)
                {
                    var kv = props.m_Ints[n];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        ints.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_Colors != null)
            {
                for (int c = 0; c < props.m_Colors.Length; c++)
                {
                    var kv = props.m_Colors[c];
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        colors.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            if (props.m_TexEnvs != null)
            {
                for (int t = 0; t < props.m_TexEnvs.Length; t++)
                {
                    var kv = props.m_TexEnvs[t];
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null)
                    {
                        continue;
                    }

                    if (!texEnvs.TryGetValue(kv.Key, out var existingEnv))
                    {
                        texEnvs[kv.Key] = kv.Value;
                        if (node.assetsFile != null)
                        {
                            owners[kv.Value] = node.assetsFile;
                        }
                    }
                    else if (existingEnv.m_Texture == null || existingEnv.m_Texture.IsNull)
                    {
                        bool parentHasTexture = kv.Value.m_Texture != null && !kv.Value.m_Texture.IsNull;
                        var mergedScale = HasExplicitNonDefaultTexScale(existingEnv.m_Scale)
                            ? existingEnv.m_Scale
                            : (IsNonZeroTexScale(kv.Value.m_Scale) ? kv.Value.m_Scale : existingEnv.m_Scale);
                        var mergedOffset = HasExplicitNonDefaultTexOffset(existingEnv.m_Offset)
                            ? existingEnv.m_Offset
                            : kv.Value.m_Offset;

                        bool transformChanged = !AreVector2Close(mergedScale, existingEnv.m_Scale)
                            || !AreVector2Close(mergedOffset, existingEnv.m_Offset);

                        if (parentHasTexture || transformChanged)
                        {
                            var mergedTexture = parentHasTexture ? kv.Value.m_Texture : existingEnv.m_Texture;
                            var mergedEnv = new UnityTexEnv(mergedTexture!, mergedScale, mergedOffset);
                            texEnvs[kv.Key] = mergedEnv;
                            if (parentHasTexture && node.assetsFile != null)
                            {
                                owners[mergedEnv] = node.assetsFile;
                            }
                            else if (owners.TryGetValue(existingEnv, out var prevOwner))
                            {
                                owners[mergedEnv] = prevOwner;
                            }
                            else if (node.assetsFile != null)
                            {
                                owners[mergedEnv] = node.assetsFile;
                            }
                        }
                    }
                }
            }
        }

        if (sawAnyKeywords)
        {
            child.m_ValidKeywords = mergedKeywords.Count > 0 ? mergedKeywords.ToArray() : Array.Empty<string>();
            if (disabledKeywords.Count > 0)
            {
                var disabledArray = new string[disabledKeywords.Count];
                disabledKeywords.CopyTo(disabledArray);
                child.m_InvalidKeywords = disabledArray;
            }
        }

        if (stringTags.Count > 0)
        {
            child.stringTagMap = ToArray(stringTags);
        }

        child.m_SavedProperties ??= new UnityPropertySheet();
        child.m_SavedProperties.m_Floats = ToArray(floats);
        child.m_SavedProperties.m_Ints = ToArray(ints);
        child.m_SavedProperties.m_Colors = ToArray(colors);
        child.m_SavedProperties.m_TexEnvs = ToArray(texEnvs);
        return owners;
    }

    private static bool HasExplicitNonDefaultTexScale(Vector2 scale)
    {
        if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y))
        {
            return false;
        }

        bool isZero = MathF.Abs(scale.X) <= 1e-6f && MathF.Abs(scale.Y) <= 1e-6f;
        bool isIdentity = MathF.Abs(scale.X - 1f) <= 1e-6f && MathF.Abs(scale.Y - 1f) <= 1e-6f;
        return !isZero && !isIdentity;
    }

    private static bool IsNonZeroTexScale(Vector2 scale) =>
        float.IsFinite(scale.X)
        && float.IsFinite(scale.Y)
        && (MathF.Abs(scale.X) > 1e-6f || MathF.Abs(scale.Y) > 1e-6f);

    private static bool HasExplicitNonDefaultTexOffset(Vector2 offset) =>
        float.IsFinite(offset.X)
        && float.IsFinite(offset.Y)
        && (MathF.Abs(offset.X) > 1e-6f || MathF.Abs(offset.Y) > 1e-6f);

    private static bool AreVector2Close(Vector2 a, Vector2 b) =>
        MathF.Abs(a.X - b.X) <= 1e-6f && MathF.Abs(a.Y - b.Y) <= 1e-6f;

    private static KeyValuePair<string, T>[] ToArray<T>(Dictionary<string, T> dict)
    {
        if (dict.Count == 0)
        {
            return Array.Empty<KeyValuePair<string, T>>();
        }

        var result = new KeyValuePair<string, T>[dict.Count];
        int i = 0;
        foreach (var kvp in dict)
        {
            result[i++] = kvp;
        }
        return result;
    }

    private PreparedScene3DShaderMaterial? PrepareMaterialCore(
        Shader shader,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string shaderLabel = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name) ? shader.m_ParsedForm.m_Name : shader.m_Name;
        if (!ShaderPreviewService.UsesShaderPreview(shader.version))
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            string versionText = string.Join(".", shader.version);
            RecordShaderOutcome(material.m_Name, shaderLabel, ShaderPreviewFallbackKind.ApproximatedPbr, $"Unity {versionText} shaders are not natively compiled; using PBR approximation.");
            LogWarningOnce(
                versionText,
                "unsupported-unity-version",
                $"Real shader view: Unity {versionText} shaders are not supported yet.");
            return null;
        }

        ShaderPreviewScene Prepare(Shader program, Material? template, Scene3DShaderPrepareOptions? settings) =>
            ShaderPreviewService.PrepareForScene3D(program, template, loadExternalSources, resolveAsset, cancellationToken,
                cache: cache, sceneOptions: settings, isPassCompatible: D3D11ShaderPreviewRenderer.SupportsScenePassVariant);
        ShaderPreviewScene prepared;
        try
        {
            prepared = options?.TerrainMesh != null
                ? PrepareTerrainMaterial(shader, material, options, cache, Prepare, cancellationToken)
                : Prepare(shader, material, options);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            RecordShaderOutcome(material.m_Name, shaderLabel, ShaderPreviewFallbackKind.ApproximatedPbr, ex.Message);
            throw;
        }
        if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            RecordShaderOutcome(material.m_Name, prepared.ShaderName, ShaderPreviewFallbackKind.ApproximatedPbr, reason);
            LogWarningOnce(
                prepared.ShaderName,
                reason,
                $"Cannot render shader '{prepared.ShaderName}' on '{material.m_Name}': {reason}.");
            return null;
        }

        string? fallbackReason = prepared.FallbackNotes.Count > 0 ? string.Join("; ", prepared.FallbackNotes) : null;
        RecordShaderOutcome(material.m_Name, prepared.ShaderName, prepared.FallbackKind, fallbackReason);
        bool requiresFullMeshAttributes = D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(prepared);
        return new PreparedScene3DShaderMaterial(prepared, prepared.IsAnimated, requiresFullMeshAttributes, prepared.FallbackKind, prepared.FallbackNotes);
    }

    private sealed class ShaderAssetNotFoundException : Exception;

    private PreparedScene3DShaderMaterial? PrepareMaterialCoreWithReader(
        ShaderPreviewReader reader,
        int[] unityVersion,
        Material material,
        Action<SerializedFile, CancellationToken> loadExternalSources,
        Func<AssetHandle, AssetStudio.Object?> resolveAsset,
        ShaderPreviewSceneCache cache,
        CancellationToken cancellationToken,
        Scene3DShaderPrepareOptions? options = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ShaderPreviewService.UsesShaderPreview(unityVersion))
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            string versionText = string.Join(".", unityVersion);
            RecordShaderOutcome(material.m_Name, reader.Name, ShaderPreviewFallbackKind.ApproximatedPbr, $"Unity {versionText} shaders are not natively compiled; using PBR approximation.");
            LogWarningOnce(
                versionText,
                "unsupported-unity-version",
                $"Real shader view: Unity {versionText} shaders are not supported yet.");
            return null;
        }

        ShaderPreviewScene prepared;
        try
        {
            prepared = ShaderPreviewService.PrepareForScene3DWithReader(
                reader,
                material,
                loadExternalSources,
                resolveAsset,
                cancellationToken,
                cache: cache,
                sceneOptions: options,
                isPassCompatible: D3D11ShaderPreviewRenderer.SupportsScenePassVariant);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            RecordShaderOutcome(material.m_Name, reader.Name, ShaderPreviewFallbackKind.ApproximatedPbr, ex.Message);
            throw;
        }
        if (!D3D11ShaderPreviewRenderer.SupportsSceneRendering(prepared, out string reason))
        {
            Interlocked.Increment(ref _unsupportedShaderCount);
            RecordShaderOutcome(material.m_Name, prepared.ShaderName, ShaderPreviewFallbackKind.ApproximatedPbr, reason);
            LogWarningOnce(
                prepared.ShaderName,
                reason,
                $"Cannot render shader '{prepared.ShaderName}' on '{material.m_Name}': {reason}.");
            return null;
        }

        string? fallbackReason = prepared.FallbackNotes.Count > 0 ? string.Join("; ", prepared.FallbackNotes) : null;
        RecordShaderOutcome(material.m_Name, prepared.ShaderName, prepared.FallbackKind, fallbackReason);
        bool requiresFullMeshAttributes = D3D11ShaderPreviewRenderer.SceneRequiresFullMeshAttributes(prepared);
        return new PreparedScene3DShaderMaterial(prepared, prepared.IsAnimated, requiresFullMeshAttributes, prepared.FallbackKind, prepared.FallbackNotes);
    }

    private SerializedFile? TryResolveShaderTargetFileEphemerally(
        SerializedFile sourceFile,
        PPtr<Shader> reference,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            return null;
        }

        CachedBundleEntry? loadedExternalEntry = null;
        if (reference.m_FileID > 0)
        {
            loadedExternalEntry = EnsureSpecificExternalLoadedInEphemeral(sourceFile, reference.m_FileID, cancellationToken);
        }

        reference.ResetCache();
        if (reference.TryGetAssetsFile(out var target) && target != null)
        {
            if (target.ObjectInfoDic.ContainsKey(reference.m_PathID)
                || reference.m_FileID == 0
                || (reference.m_FileID > 0 && sourceFile.m_Externals != null && reference.m_FileID <= sourceFile.m_Externals.Count
                    && sourceFile.GetStandaloneExternalPath(sourceFile.m_Externals[reference.m_FileID - 1]) != null))
            {
                return target;
            }
        }

        if (loadedExternalEntry != null)
        {
            return TryFindSerializedFileInEntry(loadedExternalEntry, null, reference.m_PathID, ClassIDType.Shader);
        }

        return null;
    }

    private bool TryResolveShaderInMainReadOnly(Material material, out Shader? shader)
    {
        shader = null;
        if (material.m_Shader == null || material.m_Shader.IsNull || material.assetsFile == null)
        {
            return false;
        }

        if (!material.m_Shader.TryGetAssetsFile(out var shaderFile) || shaderFile == null)
        {
            return false;
        }

        shader = TryMaterializeFromSerializedFileReadOnly<Shader>(shaderFile, material.m_Shader.m_PathID);
        return shader != null;
    }

    private static bool AreAllExternalAssetsResolvableInMain(AssetsManager mainManager, Material material, Shader shader)
    {
        if (material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var texPtr = texEnvs[i].Value?.m_Texture;
                if (texPtr == null || texPtr.IsNull)
                {
                    continue;
                }

                if (!texPtr.TryGetAssetsFile(out var targetFile) || targetFile == null)
                {
                    return false;
                }

                if (!targetFile.TryGetObject(texPtr.m_PathID, out _)
                    && mainManager.ProjectIndex.GetHandle(targetFile, texPtr.m_PathID) == null)
                {
                    bool isRuntimeRenderTexture = targetFile.ObjectInfoDic != null
                        && targetFile.ObjectInfoDic.TryGetValue(texPtr.m_PathID, out var texInfo)
                        && texInfo != null
                        && (ClassIDType)texInfo.classID is ClassIDType.RenderTexture or ClassIDType.CustomRenderTexture;
                    if (!isRuntimeRenderTexture)
                    {
                        return false;
                    }
                }
            }
        }

        if (shader.m_Dependencies is { Length: > 0 } deps)
        {
            for (int i = 0; i < deps.Length; i++)
            {
                var dep = deps[i];
                if (dep == null || dep.IsNull)
                {
                    continue;
                }

                if (!dep.TryGetAssetsFile(out var depFile) || depFile == null)
                {
                    return false;
                }

                if (!depFile.TryGetObject(dep.m_PathID, out _)
                    && mainManager.ProjectIndex.GetHandle(depFile, dep.m_PathID) == null)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void PreloadMaterialTextureExternalsInEphemeral(
        Material material,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken)
    {
        if (material.assetsFile != null && material.m_SavedProperties?.m_TexEnvs is { } texEnvs)
        {
            var openedKeys = new HashSet<(SerializedFile Owner, int FileId)>();
            for (int i = 0; i < texEnvs.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var env = texEnvs[i].Value;
                var texPtr = env?.m_Texture;
                if (texPtr == null || texPtr.IsNull)
                {
                    continue;
                }

                SerializedFile ownerFile = (texEnvOwners != null && env != null && texEnvOwners.TryGetValue(env, out var inheritedOwner))
                    ? inheritedOwner
                    : material.assetsFile;
                if (texPtr.m_FileID > 0 && openedKeys.Add((ownerFile, texPtr.m_FileID)))
                {
                    EnsureSpecificExternalLoadedInEphemeral(ownerFile, texPtr.m_FileID, cancellationToken);
                }
                texPtr.ResetCache();
            }
        }
    }

    private void PreloadReferencedExternalsInEphemeral(
        Material material,
        Shader shader,
        Dictionary<UnityTexEnv, SerializedFile>? texEnvOwners,
        CancellationToken cancellationToken)
    {
        PreloadMaterialTextureExternalsInEphemeral(material, texEnvOwners, cancellationToken);

        // Transitively preload shader.m_Dependencies (bounded depth) using targeted single-m_FileID lookups.
        PreloadShaderDependenciesTransitively(shader, cancellationToken);
    }

    private void PreloadShaderDependenciesTransitively(Shader rootShader, CancellationToken cancellationToken)
    {
        if (rootShader.assetsFile == null || rootShader.m_Dependencies is not { Length: > 0 })
        {
            return;
        }

        var visitedShaders = new HashSet<(SerializedFile File, long PathId)>
        {
            (rootShader.assetsFile, rootShader.m_PathID)
        };
        var openedFileIds = new HashSet<(SerializedFile File, int FileId)>();
        var queue = new Queue<(Shader Shader, int Depth)>();
        queue.Enqueue((rootShader, 0));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentShader, depth) = queue.Dequeue();
            var ownerFile = currentShader.assetsFile;
            var deps = currentShader.m_Dependencies;
            if (ownerFile == null || deps == null || deps.Length == 0)
            {
                continue;
            }

            for (int i = 0; i < deps.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dep = deps[i];
                if (dep == null || dep.IsNull)
                {
                    continue;
                }

                if (dep.m_FileID > 0 && openedFileIds.Add((ownerFile, dep.m_FileID)))
                {
                    EnsureSpecificExternalLoadedInEphemeral(ownerFile, dep.m_FileID, cancellationToken);
                }

                dep.ResetCache();

                if (depth + 1 < MaxShaderDependencyDepth && dep.TryGetAssetsFile(out var depFile) && depFile != null)
                {
                    if (visitedShaders.Add((depFile, dep.m_PathID)))
                    {
                        var depShader = MaterializeFromEphemeralFile<Shader>(depFile, dep.m_PathID, cacheInFile: false);
                        if (depShader?.m_Dependencies is { Length: > 0 })
                        {
                            queue.Enqueue((depShader, depth + 1));
                        }
                    }
                }
            }
        }
    }

    private bool TryExtractRendererMaterialRefReadOnly(
        GameObject go,
        int materialSlot,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        var sf = go.assetsFile;
        if (sf == null || go.m_Components == null || go.m_Components.Length == 0)
        {
            return false;
        }

        Renderer? renderer = (Renderer?)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
        if (renderer == null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                SerializedFile? compFile = compPtr.m_FileID == 0
                    ? sf
                    : (compPtr.TryGetAssetsFile(out var extFile) ? extFile : null);
                if (compFile == null || compFile.ObjectInfoDic == null)
                {
                    continue;
                }

                if (!compFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info) || info == null)
                {
                    continue;
                }

                if (info.classID == (int)ClassIDType.Terrain)
                {
                    var terrain = TryMaterializeFromSerializedFileReadOnly<Terrain>(
                        compFile,
                        compPtr.m_PathID);
                    if (TrySelectTerrainMaterial(terrain, out rendererFile, out materialRef))
                    {
                        return true;
                    }
                    continue;
                }

                if (info.classID != (int)ClassIDType.MeshRenderer
                    && info.classID != (int)ClassIDType.SkinnedMeshRenderer)
                {
                    continue;
                }

                renderer = TryMaterializeFromSerializedFileReadOnly<Renderer>(compFile, compPtr.m_PathID);
                if (renderer != null)
                {
                    break;
                }
            }
        }

        return TrySelectRendererMaterialSlot(renderer, materialSlot, out rendererFile, out materialRef);
    }

    private bool TryExtractRendererMaterialRefEphemeral(
        GameObject go,
        int materialSlot,
        CancellationToken cancellationToken,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        var sf = go.assetsFile;
        if (sf == null || go.m_Components == null || go.m_Components.Length == 0)
        {
            return false;
        }

        Renderer? renderer = (Renderer?)go.m_MeshRenderer ?? go.m_SkinnedMeshRenderer;
        if (renderer == null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull)
                {
                    continue;
                }

                SerializedFile? compFile;
                if (compPtr.m_FileID == 0)
                {
                    compFile = sf;
                }
                else
                {
                    var extEntry = EnsureSpecificExternalLoadedInEphemeral(sf, compPtr.m_FileID, cancellationToken);
                    compPtr.ResetCache();
                    if (!compPtr.TryGetAssetsFile(out compFile) || compFile == null)
                    {
                        compFile = extEntry != null
                            ? TryFindSerializedFileInEntry(extEntry, null, compPtr.m_PathID, ClassIDType.UnknownType)
                            : null;
                    }
                }

                if (compFile == null || compFile.ObjectInfoDic == null)
                {
                    continue;
                }

                if (!compFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var info) || info == null)
                {
                    continue;
                }

                if (info.classID == (int)ClassIDType.Terrain)
                {
                    var terrain = MaterializeFromEphemeralFile<Terrain>(
                        compFile,
                        compPtr.m_PathID,
                        cacheInFile: false);
                    if (TrySelectTerrainMaterial(terrain, out rendererFile, out materialRef))
                    {
                        return true;
                    }
                    continue;
                }

                if (info.classID != (int)ClassIDType.MeshRenderer
                    && info.classID != (int)ClassIDType.SkinnedMeshRenderer)
                {
                    continue;
                }

                renderer = MaterializeFromEphemeralFile<Renderer>(compFile, compPtr.m_PathID, cacheInFile: false);
                if (renderer != null)
                {
                    break;
                }
            }
        }

        return TrySelectRendererMaterialSlot(renderer, materialSlot, out rendererFile, out materialRef);
    }

    internal static bool TrySelectRendererMaterialSlot(
        Renderer? renderer,
        int materialSlot,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        var materials = renderer?.m_Materials;
        if (renderer?.assetsFile == null || materials == null || materials.Length == 0)
        {
            return false;
        }

        int effectiveSlot = renderer.GetMaterialSlotForSubMesh(materialSlot);
        if (effectiveSlot < 0 || effectiveSlot >= materials.Length)
        {
            effectiveSlot = 0;
        }

        var selected = materials[effectiveSlot];
        if (selected == null || selected.IsNull)
        {
            selected = null;
            for (int i = 0; i < materials.Length; i++)
            {
                var candidate = materials[i];
                if (candidate != null && !candidate.IsNull)
                {
                    selected = candidate;
                    break;
                }
            }

            if (selected == null)
            {
                return false;
            }
        }

        rendererFile = renderer.assetsFile;
        materialRef = selected;
        return true;
    }

    private static bool TrySelectTerrainMaterial(
        Terrain? terrain,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef)
    {
        rendererFile = null!;
        materialRef = null!;
        if (terrain?.assetsFile == null
            || terrain.m_MaterialTemplate == null
            || terrain.m_MaterialTemplate.IsNull)
        {
            return false;
        }

        rendererFile = terrain.assetsFile;
        materialRef = terrain.m_MaterialTemplate;
        return true;
    }

    private AssetStudio.Object? ResolveHandleReadOnlyFromMain(AssetHandle handle)
    {
        if (handle == null)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null && !string.IsNullOrWhiteSpace(handle.SerializedFileName))
        {
            sf = FindSerializedFileReadOnly(_mainAssetsManager, handle.SerializedFileName, handle.PathID, handle.Type, handle.OriginalPath);
        }

        if (sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<AssetStudio.Object>(sf, handle.PathID);
    }

    private AssetStudio.Object? ResolveHandleEphemerally(AssetHandle handle)
    {
        if (handle == null || _disposed)
        {
            return null;
        }

        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        var sf = handle.SourceFile;
        if (sf == null)
        {
            return null;
        }

        bool cacheInFile = ShouldCacheObjectInEphemeralFile(handle.Type);
        return MaterializeFromEphemeralFile<AssetStudio.Object>(sf, handle.PathID, cacheInFile);
    }

    private T? ResolvePPtrEphemerally<T>(
        SerializedFile sourceFile,
        PPtr<T> reference,
        ClassIDType expectedClassId,
        bool cacheInFile,
        CancellationToken cancellationToken)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.IsNull)
        {
            return null;
        }

        CachedBundleEntry? loadedExternalEntry = null;
        if (reference.m_FileID > 0)
        {
            loadedExternalEntry = EnsureSpecificExternalLoadedInEphemeral(sourceFile, reference.m_FileID, cancellationToken);
        }

        reference.ResetCache();
        if (reference.TryGetAssetsFile(out var target) && target != null)
        {
            var resolved = MaterializeFromEphemeralFile<T>(target, reference.m_PathID, cacheInFile);
            if (resolved != null
                || reference.m_FileID == 0
                || (reference.m_FileID > 0 && sourceFile.m_Externals != null && reference.m_FileID <= sourceFile.m_Externals.Count
                    && sourceFile.GetStandaloneExternalPath(sourceFile.m_Externals[reference.m_FileID - 1]) != null))
            {
                return resolved;
            }
        }

        // If the target bundle had multiple SerializedFiles (e.g., CAB-* + sibling), locate the exact
        // SerializedFile containing reference.m_PathID inside that opened bundle entry.
        if (loadedExternalEntry != null)
        {
            var fallbackSf = TryFindSerializedFileInEntry(loadedExternalEntry, null, reference.m_PathID, expectedClassId);
            if (fallbackSf != null)
            {
                return MaterializeFromEphemeralFile<T>(fallbackSf, reference.m_PathID, cacheInFile);
            }
        }

        return null;
    }

    private T? TryLoadObjectEphemerally<T>(
        string? serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        CancellationToken cancellationToken,
        string? preferredDiskPath = null)
        where T : AssetStudio.Object
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || pathId == 0)
        {
            return null;
        }

        string leafName = ExtractLeafFileName(serializedFileName);
        var sf = string.IsNullOrEmpty(preferredDiskPath) ? TryFindSerializedFileInSession(leafName, pathId, expectedClassId) : null;
        if (sf == null)
        {
            string? diskPath = preferredDiskPath ?? ResolveDiskPathForSerializedFileName(serializedFileName);
            if (string.IsNullOrWhiteSpace(diskPath) || !File.Exists(diskPath))
            {
                return null;
            }

            var entry = EnsureDiskFileLoadedInSession(diskPath, cancellationToken);
            if (entry != null)
            {
                sf = TryFindSerializedFileInEntry(entry, leafName, pathId, expectedClassId, requireFileName: preferredDiskPath != null);
            }
        }

        if (sf == null)
        {
            return null;
        }

        bool cacheInFile = ShouldCacheObjectInEphemeralFile(expectedClassId)
            && !typeof(Texture).IsAssignableFrom(typeof(T))
            && typeof(T) != typeof(Shader)
            && typeof(T) != typeof(Mesh)
            && typeof(T) != typeof(Material);
        return MaterializeFromEphemeralFile<T>(sf, pathId, cacheInFile);
    }

    private CachedBundleEntry? EnsureSpecificExternalLoadedInEphemeral(
        SerializedFile sourceFile,
        int fileId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || sourceFile.m_Externals == null || fileId <= 0 || fileId > sourceFile.m_Externals.Count)
        {
            return null;
        }

        var external = sourceFile.m_Externals[fileId - 1];
        if (sourceFile.GetStandaloneExternalPath(external) is { } sibling)
            return File.Exists(sibling) ? EnsureDiskFileLoadedInSession(sibling, cancellationToken) : null;
        return EnsureExternalIdentifierLoadedInEphemeral(external, sourceFile.originalPath, cancellationToken);
    }

    private CachedBundleEntry? EnsureExternalIdentifierLoadedInEphemeral(
        FileIdentifier? external,
        string? referrerOriginalPath,
        CancellationToken cancellationToken)
    {
        if (external == null || (string.IsNullOrWhiteSpace(external.fileName) && string.IsNullOrWhiteSpace(external.pathName)))
        {
            return null;
        }

        var existingEntry = TryFindExternalEntryInSession(external);
        if (existingEntry != null)
        {
            return existingEntry;
        }

        string? diskPath = ResolveExternalDiskPath(external, referrerOriginalPath);
        if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            return EnsureDiskFileLoadedInSession(diskPath, cancellationToken);
        }

        return null;
    }

    private Dictionary<int, MeshFallbackItemMetadata> GetOrBuildSnapshotMeshMetadata(Scene3DPreviewSnapshot snapshot)
    {
        var cached = Volatile.Read(ref _cachedSnapshotMeshMetadata);
        if (cached != null && ReferenceEquals(cached.Snapshot, snapshot))
        {
            return cached.ByMeshIndex;
        }

        var map = new Dictionary<int, MeshFallbackItemMetadata>(Math.Max(16, snapshot.UniqueMeshes.Count));
        var items = snapshot.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var candidate = items[i];
            if (candidate == null || candidate.MeshIndex < 0)
            {
                continue;
            }

            if (!map.TryGetValue(candidate.MeshIndex, out var existing))
            {
                map[candidate.MeshIndex] = new MeshFallbackItemMetadata(
                    candidate.SourceMesh,
                    string.IsNullOrWhiteSpace(candidate.MeshSourceFileName) ? null : candidate.MeshSourceFileName,
                    string.IsNullOrWhiteSpace(candidate.SourceFileName) ? null : candidate.SourceFileName,
                    candidate.MeshPathId);
            }
            else if (existing.SourceMesh == null
                || existing.MeshSourceFileName == null
                || existing.SourceFileName == null
                || existing.MeshPathId == 0)
            {
                map[candidate.MeshIndex] = new MeshFallbackItemMetadata(
                    existing.SourceMesh ?? candidate.SourceMesh,
                    existing.MeshSourceFileName ?? (string.IsNullOrWhiteSpace(candidate.MeshSourceFileName) ? null : candidate.MeshSourceFileName),
                    existing.SourceFileName ?? (string.IsNullOrWhiteSpace(candidate.SourceFileName) ? null : candidate.SourceFileName),
                    existing.MeshPathId != 0 ? existing.MeshPathId : candidate.MeshPathId);
            }
        }

        Volatile.Write(ref _cachedSnapshotMeshMetadata, new CachedSnapshotMeshMetadata(snapshot, map));
        return map;
    }

    private int GetMainLoadedFileCount()
    {
        lock (_mainAssetsManager.loadLock)
        {
            return _mainAssetsManager.assetsFileList.Count;
        }
    }

    private bool TryGetCachedDiskPath(string key, int currentIndexCount, int currentLoadedFileCount, out string? diskPath)
    {
        if (_diskPathCache.TryGetValue(key, out var entry))
        {
            if (!string.IsNullOrEmpty(entry.DiskPath))
            {
                diskPath = entry.DiskPath;
                return true;
            }

            // Only trust negative cache hits while scan is complete and neither ProjectIndex nor loaded files grew.
            bool scanComplete = _isProjectScanComplete == null || _isProjectScanComplete();
            if (scanComplete
                && entry.IndexCountAtNegative == currentIndexCount
                && entry.LoadedFileCountAtNegative == currentLoadedFileCount)
            {
                diskPath = null;
                return true;
            }
        }

        diskPath = null;
        return false;
    }

    private void StoreDiskPathCacheEntry(string key, string? resolved, int currentIndexCount, int currentLoadedFileCount)
    {
        if (!string.IsNullOrEmpty(resolved))
        {
            _diskPathCache[key] = new DiskPathCacheEntry(resolved, 0, 0);
            return;
        }

        // Never cache negative hits while project scanning/indexing is still running.
        if (_isProjectScanComplete != null && !_isProjectScanComplete())
        {
            return;
        }

        _diskPathCache[key] = new DiskPathCacheEntry(null, currentIndexCount, currentLoadedFileCount);
    }

    internal static bool IsBuiltInUnityVirtualResourceName(string? serializedFileName)
    {
        string leaf = ExtractLeafFileName(serializedFileName);
        return !string.IsNullOrEmpty(leaf)
            && (string.Equals(leaf, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
                || string.Equals(leaf, "unity default resources", StringComparison.OrdinalIgnoreCase));
    }

    private string? TryResolveBuiltInVirtualResourceDiskPath(string leaf)
    {
        string? root = _mainAssetsManager.ProjectRoot;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return null;
        }

        string direct = Path.Combine(root, "Resources", leaf);
        if (File.Exists(direct))
        {
            return direct;
        }

        try
        {
            foreach (string subDir in Directory.EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly))
            {
                string candidate = Path.Combine(subDir, "Resources", leaf);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private string? ResolveDiskPathForSerializedFileName(string? serializedFileName)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        string trimmed = serializedFileName.Trim();

        // Lock-free fast path for positive cache hits: skips _mainAssetsManager.loadLock entirely.
        if (_diskPathCache.TryGetValue(trimmed, out var fastEntry) && !string.IsNullOrEmpty(fastEntry.DiskPath))
        {
            return fastEntry.DiskPath;
        }

        int currentIndexCount = _mainAssetsManager.ProjectIndex.Count;
        int currentLoadedFileCount = GetMainLoadedFileCount();

        if (TryGetCachedDiskPath(trimmed, currentIndexCount, currentLoadedFileCount, out string? cached))
        {
            return cached;
        }

        var candidates = BuildCandidateNames(trimmed, out string leaf);
        if (!string.IsNullOrEmpty(leaf)
            && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase)
            && TryGetCachedDiskPath(leaf, currentIndexCount, currentLoadedFileCount, out cached))
        {
            StoreDiskPathCacheEntry(trimmed, cached, currentIndexCount, currentLoadedFileCount);
            return cached;
        }

        string? resolved = ResolveDiskPathUncached(candidates, leaf);
        StoreDiskPathCacheEntry(trimmed, resolved, currentIndexCount, currentLoadedFileCount);
        if (!string.IsNullOrEmpty(leaf) && !string.Equals(leaf, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            StoreDiskPathCacheEntry(leaf, resolved, currentIndexCount, currentLoadedFileCount);
        }

        return resolved;
    }

    private string? ResolveDiskPathUncached(List<string> candidates, string leaf)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (TryFindMainLoadedFileDiskPath(candidate, out string? mainDiskPath))
            {
                return mainDiskPath;
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            string? resolved = _resolveDiskPathByFileName(candidate);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string candidate = candidates[i];
            if (TryFindProjectIndexDiskPath(candidate, out string? indexDiskPath))
            {
                return indexDiskPath;
            }
        }

        if (IsBuiltInUnityVirtualResourceName(leaf))
        {
            string? builtInPath = TryResolveBuiltInVirtualResourceDiskPath(leaf);
            if (!string.IsNullOrWhiteSpace(builtInPath))
            {
                return builtInPath;
            }
        }

        return null;
    }

    private string? ResolveExternalDiskPath(FileIdentifier external, string? referrerOriginalPath)
    {
        string? referrerDir = !string.IsNullOrWhiteSpace(referrerOriginalPath)
            ? Path.GetDirectoryName(referrerOriginalPath)
            : null;

        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(candidates, seen, external.fileName);
        AddCandidateNamesOrdered(candidates, seen, external.pathName);

        if (!string.IsNullOrWhiteSpace(referrerDir))
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (candidate.IndexOf(':') >= 0)
                {
                    continue;
                }

                string sibling = Path.Combine(referrerDir, candidate);
                if (File.Exists(sibling))
                {
                    return sibling;
                }
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string? resolved = ResolveDiskPathForSerializedFileName(candidates[i]);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    private bool TryFindMainLoadedFileDiskPath(string serializedFileName, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return false;
        }

        if (_mainAssetsManager.TryFindSerializedFile(serializedFileName, null, out var mainSf)
            && mainSf != null
            && !string.IsNullOrWhiteSpace(mainSf.originalPath)
            && File.Exists(mainSf.originalPath))
        {
            diskPath = mainSf.originalPath;
            return true;
        }

        return false;
    }

    private bool TryFindProjectIndexDiskPath(string serializedFileName, out string? diskPath)
    {
        diskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return false;
        }

        string? projectRoot = _mainAssetsManager.ProjectRoot;
        foreach (var handle in _mainAssetsManager.ProjectIndex.GetHandlesForFile(serializedFileName))
        {
            string? candidatePath = handle.SourceFile?.originalPath;
            if (!string.IsNullOrWhiteSpace(candidatePath) && File.Exists(candidatePath))
            {
                diskPath = candidatePath;
                return true;
            }

            string? origPath = handle.OriginalPath;
            if (string.IsNullOrWhiteSpace(origPath))
            {
                continue;
            }

            if (File.Exists(origPath))
            {
                diskPath = origPath;
                return true;
            }

            if (!Path.IsPathRooted(origPath) && !string.IsNullOrWhiteSpace(projectRoot))
            {
                string combined = Path.Combine(projectRoot, origPath);
                if (File.Exists(combined))
                {
                    diskPath = combined;
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryGetAssetSource(Scene3DAssetRef asset, ClassIDType expectedType, out string fileName, out string? originalPath)
    {
        bool found = TryResolveIndexedOriginForAsset(asset.SourceFileName, asset.PathId, expectedType,
            out var indexedName, out originalPath, asset.AssetUniqueId);
        fileName = indexedName ?? asset.SourceFileName;
        return found || !AssetHandleKey.TryParseUniqueId(asset.AssetUniqueId, out _, out _, out _);
    }

    private bool TryResolveIndexedOriginForAsset(
        string serializedFileName,
        long pathId,
        ClassIDType expectedType,
        out string? originSerializedFileName,
        out string? originDiskPath,
        string? assetId = null)
    {
        originSerializedFileName = null;
        originDiskPath = null;
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return false;
        }

        if (AssetHandleKey.TryParseUniqueId(assetId, out _, out _, out var assetPathId))
        {
            if (assetPathId != pathId)
                return false;
            var handle = _mainAssetsManager.ProjectIndex.GetHandle(assetId);
            if (handle != null)
            {
                if (expectedType != ClassIDType.UnknownType && handle.Type != expectedType)
                    return false;
                var path = handle.SourceFile?.originalPath;
                if (string.IsNullOrEmpty(path)) path = handle.OriginalPath;
                if (!string.IsNullOrEmpty(path))
                {
                    originSerializedFileName = handle.SerializedFileName;
                    originDiskPath = !Path.IsPathRooted(path) && !string.IsNullOrWhiteSpace(_mainAssetsManager.ProjectRoot)
                        ? Path.GetFullPath(path, _mainAssetsManager.ProjectRoot) : path;
                    return true;
                }
            }

            // Before indexing completes, accept only a file with the requested identity.
            SerializedFile[] mainFiles;
            lock (_mainAssetsManager.loadLock)
            {
                mainFiles = _mainAssetsManager.assetsFileList.ToArray();
            }
            for (int f = 0; f < mainFiles.Length; f++)
            {
                var file = mainFiles[f];
                if (file != null
                    && string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                    && AssetHandle.BuildUniqueID(file, pathId) == assetId)
                {
                    originSerializedFileName = file.fileName;
                    originDiskPath = string.IsNullOrEmpty(file.originalPath) ? file.fullName : file.originalPath;
                    return true;
                }
            }
            var diskPath = ResolveDiskPathForSerializedFileName(serializedFileName);
            if (diskPath == null || AssetHandle.BuildUniqueID(serializedFileName, diskPath, pathId) != assetId)
                return false;
            originSerializedFileName = serializedFileName;
            originDiskPath = diskPath;
            return true;
        }

        var candidates = BuildCandidateNames(serializedFileName.Trim(), out _);
        for (int i = 0; i < candidates.Count; i++)
        {
            if (_mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(
                candidates[i],
                pathId,
                out _,
                out var foundType,
                out _,
                out var origin)
                && (expectedType == ClassIDType.UnknownType || foundType == expectedType))
            {
                originSerializedFileName = origin.SerializedFileName;
                if (!string.IsNullOrWhiteSpace(origin.OriginalPath))
                {
                    if (File.Exists(origin.OriginalPath))
                    {
                        originDiskPath = origin.OriginalPath;
                    }
                    else if (!Path.IsPathRooted(origin.OriginalPath) && !string.IsNullOrWhiteSpace(_mainAssetsManager.ProjectRoot))
                    {
                        string combined = Path.Combine(_mainAssetsManager.ProjectRoot, origin.OriginalPath);
                        if (File.Exists(combined))
                        {
                            originDiskPath = combined;
                        }
                    }
                }
                return true;
            }
        }

        return false;
    }

    private CachedBundleEntry? TryFindExternalEntryInSession(FileIdentifier external)
    {
        if (_disposed)
        {
            return null;
        }

        var candidates = new List<string>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(candidates, seen, external.fileName);
        AddCandidateNamesOrdered(candidates, seen, external.pathName);

        // Lock-free read fast path: avoids acquiring _bundleTableLock on hot cache hits.
        for (int i = 0; i < candidates.Count; i++)
        {
            string leaf = ExtractLeafFileName(candidates[i]);
            if (string.IsNullOrEmpty(leaf))
            {
                continue;
            }

            if (_bundlesByFileNameFast.TryGetValue(leaf, out var entries) && entries.Length > 0)
            {
                var match = entries[0];
                TouchLruLockFree(match);
                return match;
            }
        }

        return null;
    }

    private SerializedFile? TryFindSerializedFileInSession(string? leafFileName, long pathId, ClassIDType expectedClassId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(leafFileName))
        {
            return null;
        }

        // Lock-free read fast path over immutable entry snapshots per file name.
        if (!_bundlesByFileNameFast.TryGetValue(leafFileName, out var entries) || entries.Length == 0)
        {
            return null;
        }

        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var sf = TryFindSerializedFileInEntry(entry, leafFileName, pathId, expectedClassId);
            if (sf != null)
            {
                TouchLruLockFree(entry);
                return sf;
            }
        }

        return null;
    }

    private static SerializedFile? TryFindSerializedFileInEntry(
        CachedBundleEntry entry,
        string? requestedLeafFileName,
        long pathId,
        ClassIDType expectedClassId,
        bool requireFileName = false)
    {
        var files = entry.SerializedFiles;
        if (files.Count == 0)
        {
            return null;
        }

        string leaf = ExtractLeafFileName(requestedLeafFileName);

        // Pass 1: exact SerializedFile.fileName match that also owns the requested PathID/ClassID.
        if (!string.IsNullOrEmpty(leaf))
        {
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (string.Equals(sf.fileName, leaf, StringComparison.OrdinalIgnoreCase)
                    && (pathId == 0 || MatchesObjectInfo(sf, pathId, expectedClassId)))
                {
                    return sf;
                }
            }
        }

        if (requireFileName)
            return null;

        // Pass 2: sibling SerializedFile inside the same physical bundle that contains the PathID/ClassID.
        if (pathId != 0)
        {
            for (int i = 0; i < files.Count; i++)
            {
                var sf = files[i];
                if (MatchesObjectInfo(sf, pathId, expectedClassId))
                {
                    return sf;
                }
            }
        }

        // Pass 3: when PathID == 0, return exact name match or sole file.
        if (pathId == 0)
        {
            if (!string.IsNullOrEmpty(leaf))
            {
                for (int i = 0; i < files.Count; i++)
                {
                    if (string.Equals(files[i].fileName, leaf, StringComparison.OrdinalIgnoreCase))
                    {
                        return files[i];
                    }
                }
            }

            if (files.Count == 1)
            {
                return files[0];
            }
        }

        return null;
    }

    private static bool MatchesObjectInfo(SerializedFile sf, long pathId, ClassIDType expectedClassId)
    {
        if (sf.TryGetObject(pathId, out var existing) && existing != null)
        {
            return expectedClassId == ClassIDType.UnknownType || existing.type == expectedClassId;
        }

        if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
        {
            return expectedClassId == ClassIDType.UnknownType || info.classID == (int)expectedClassId;
        }

        return false;
    }

    private AssetsManager GetOrCreateActiveManagerLocked()
    {
        if (_activeManager == null)
        {
            _activeManager = CreateEphemeralAssetsManager();
        }
        return _activeManager;
    }

    private AssetsManager CreateEphemeralAssetsManager() => new()
    {
        LazyLoading = true,
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ProjectRoot = _mainAssetsManager.ProjectRoot,
        SpecifyUnityVersion = _mainAssetsManager.SpecifyUnityVersion
    };

    private CachedBundleEntry? EnsureDiskFileLoadedInSession(string diskPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = _fullPathCache.GetOrAdd(diskPath, static p => Path.GetFullPath(p));

        // Lock-free hot hit fast path: skips _bundleTableLock entirely when bundle is already open.
        if (!_disposed && _bundlesByDiskPathFast.TryGetValue(fullPath, out var fastExisting))
        {
            TouchLruLockFree(fastExisting);
            return fastExisting;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManualResetEventSlim? waitGate = null;
            ManualResetEventSlim? ownedGate = null;
            AssetsManager activeManager;

            lock (_bundleTableLock)
            {
                if (_disposed || _failedDiskPaths.Contains(fullPath))
                {
                    return null;
                }

                if (_bundlesByDiskPath.TryGetValue(fullPath, out var existing))
                {
                    TouchLruLocked(existing);
                    return existing;
                }

                if (!_inFlightOpens.TryGetValue(fullPath, out waitGate))
                {
                    ownedGate = new ManualResetEventSlim(false);
                    _inFlightOpens[fullPath] = ownedGate;
                }

                activeManager = GetOrCreateActiveManagerLocked();
            }

            if (waitGate != null)
            {
                waitGate.Wait(cancellationToken);
                continue;
            }

            CachedBundleEntry? openedEntry = null;
            bool failed = false;
            try
            {
                openedEntry = OpenDiskFileIntoEntry(fullPath, activeManager);
            }
            catch (Exception ex)
            {
                failed = true;
                LogWarningOnce(
                    fullPath,
                    "ephemeral-open-failed",
                    $"Real shader ephemeral open failed for '{Path.GetFileName(fullPath)}': {ex.Message}");
            }
            finally
            {
                lock (_bundleTableLock)
                {
                    if (_disposed)
                    {
                        openedEntry?.Dispose();
                        openedEntry = null;
                    }
                    else if (openedEntry != null && openedEntry.SerializedFiles.Count > 0)
                    {
                        AttachOpenedEntryLocked(activeManager, openedEntry);
                    }
                    else
                    {
                        openedEntry?.Dispose();
                        openedEntry = null;
                        if (failed)
                        {
                            _failedDiskPaths.Add(fullPath);
                        }
                    }

                    _inFlightOpens.Remove(fullPath);
                    ownedGate!.Set();
                }
            }

            return openedEntry;
        }
    }

    private CachedBundleEntry? OpenDiskFileIntoEntry(string fullPath, AssetsManager activeManager)
    {
        var entry = new CachedBundleEntry { FullDiskPath = fullPath };
        try
        {
            if (fullPath.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
            {
                LoadWrapperFileIntoEntry(fullPath, activeManager, entry);
                return entry;
            }

            var reader = new FileReader(fullPath);
            switch (reader.FileType)
            {
                case FileType.BundleFile:
                    try
                    {
                        LoadBundleIntoEntry(reader, fullPath, activeManager, entry);
                    }
                    finally
                    {
                        reader.Dispose();
                    }
                    break;

                case FileType.AssetsFile:
                    try
                    {
                        bool isFileStreamBacked = reader.BaseStream is FileStream;
                        var sf = new SerializedFile(reader, activeManager);
                        sf.originalPath = fullPath;
                        ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
                        entry.SerializedFiles.Add(sf);
                        entry.IsStandaloneFileStreamAssets = isFileStreamBacked && entry.Streams.Count == 0;
                    }
                    catch
                    {
                        reader.Dispose();
                        throw;
                    }
                    break;

                case FileType.WebFile:
                case FileType.GZipFile:
                case FileType.BrotliFile:
                case FileType.ZipFile:
                    reader.Dispose();
                    LoadWrapperFileIntoEntry(fullPath, activeManager, entry);
                    break;

                default:
                    reader.Dispose();
                    entry.Dispose();
                    return null;
            }

            return entry;
        }
        catch
        {
            entry.Dispose();
            throw;
        }
    }

    private void LoadWrapperFileIntoEntry(string fullPath, AssetsManager activeManager, CachedBundleEntry entry)
    {
        entry.UsesWrapperManagerResources = true;
        lock (_bundleTableLock)
        {
            HashSet<SerializedFile> beforeFiles;
            lock (activeManager.loadLock)
            {
                beforeFiles = new HashSet<SerializedFile>(activeManager.assetsFileList, ReferenceEqualityComparer.Instance);
            }

            activeManager.LoadFilesForPreview(fullPath);

            SerializedFile[] afterFiles;
            lock (activeManager.loadLock)
            {
                afterFiles = activeManager.assetsFileList.ToArray();
            }

            for (int i = 0; i < afterFiles.Length; i++)
            {
                var sf = afterFiles[i];
                if (sf == null || beforeFiles.Contains(sf))
                {
                    continue;
                }

                ApplyVersionAndTypeTrees(sf, bundleUnityRevision: null);
                entry.SerializedFiles.Add(sf);
            }
        }
    }

    private void LoadBundleIntoEntry(
        FileReader reader,
        string originalPath,
        AssetsManager activeManager,
        CachedBundleEntry entry)
    {
        var bundleFile = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: Scene3DEphemeralBundleReader.DefaultNonLazyLowMemoryThresholdBytes,
            serializedFilesOnly: false,
            lazyBlockDecompression: true);

        if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
        {
            bundleFile.Dispose();
            return;
        }

        if (bundleFile.BlocksStream != null)
        {
            entry.Streams.Add(bundleFile.BlocksStream);
        }

        string baseDir = Path.GetDirectoryName(originalPath) ?? string.Empty;
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(entry.SerializedFiles[i].fileName))
            {
                seenFileNames.Add(entry.SerializedFiles[i].fileName);
            }
        }

        for (int i = 0; i < bundleFile.fileList.Length; i++)
        {
            var fileEntry = bundleFile.fileList[i];
            if (fileEntry == null)
            {
                continue;
            }

            string dummyPath = BuildSafeEntryPath(baseDir, fileEntry.path);
            FileReader subReader;
            try
            {
                subReader = new FileReader(dummyPath, fileEntry.stream);
            }
            catch
            {
                fileEntry.stream.Dispose();
                continue;
            }

            if (subReader.FileType == FileType.AssetsFile)
            {
                if (!seenFileNames.Add(subReader.FileName))
                {
                    subReader.Dispose();
                    continue;
                }

                try
                {
                    var sf = new SerializedFile(subReader, activeManager);
                    sf.originalPath = originalPath;
                    ApplyVersionAndTypeTrees(sf, bundleFile.m_Header.unityRevision);
                    entry.SerializedFiles.Add(sf);
                }
                catch (Exception ex)
                {
                    LogWarningOnce(
                        $"{originalPath}|{fileEntry.fileName}",
                        "bundle-entry-skipped",
                        $"Real shader ephemeral bundle skipped entry '{fileEntry.fileName}' in '{Path.GetFileName(originalPath)}': {ex.Message}");
                    subReader.Dispose();
                }
            }
            else
            {
                entry.ResourceReaders.Add(subReader);
                entry.ResourceRegistrations.Add(new ResourceRegistration(
                    subReader,
                    new[] { fileEntry.fileName, fileEntry.path, subReader.FullPath }));
            }
        }

        foreach (var segment in BundleFile.FindFollowingSegments(reader.BaseStream, bundleFile))
        {
            using var segReader = BundleFile.OpenSegmentReader(reader, segment);
            if (segReader.FileType == FileType.BundleFile)
            {
                LoadBundleIntoEntry(segReader, originalPath, activeManager, entry);
            }
        }
    }

    private void AttachOpenedEntryLocked(AssetsManager activeManager, CachedBundleEntry entry)
    {
        if (!entry.UsesWrapperManagerResources)
        {
            lock (activeManager.loadLock)
            {
                for (int i = 0; i < entry.SerializedFiles.Count; i++)
                {
                    activeManager.assetsFileList.Add(entry.SerializedFiles[i]);
                }
            }

            for (int i = 0; i < entry.ResourceRegistrations.Count; i++)
            {
                var reg = entry.ResourceRegistrations[i];
                activeManager.RegisterResourceFileReader(reg.Reader, reg.Keys);
            }
        }

        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            var sf = entry.SerializedFiles[i];
            IndexRelevantObjectsForShaderResolution(activeManager, sf);
            RegisterFileNameMappingLocked(sf.fileName, entry);
        }

        entry.EstimatedMemoryBytes = EstimateBundleEntryMemoryBytes(entry);
        Volatile.Write(ref entry.LastAccessTick, Interlocked.Increment(ref _lruClock));
        entry.LruNode = _lruList.AddFirst(entry);
        _bundlesByDiskPath[entry.FullDiskPath] = entry;
        _bundlesByDiskPathFast[entry.FullDiskPath] = entry;
        Volatile.Write(ref _openBundleCount, _bundlesByDiskPath.Count);
        Interlocked.Add(ref _openBundleEstimatedBytes, entry.EstimatedMemoryBytes);
        Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        Interlocked.Increment(ref _totalBundleOpenCount);
    }

    private long ComputeByteCapUsedLocked()
    {
        // Exempt up to StandaloneFileStreamAssetsLruFloor (3) MRU FileStream-backed standalone .assets
        // headers (zero MemoryStream payload) from byte-cap eviction so huge standalone resources.assets
        // files do not thrash-evict every 2 file opens.
        int exemptedStandalone = 0;
        long total = 0;
        for (var node = _lruList.First; node != null; node = node.Next)
        {
            var entry = node.Value;
            if (entry.IsStandaloneFileStreamAssets && exemptedStandalone < StandaloneFileStreamAssetsLruFloor)
            {
                exemptedStandalone++;
                continue;
            }
            total += entry.EstimatedMemoryBytes;
        }
        return total;
    }

    private LinkedListNode<CachedBundleEntry>? FindOldestByteEvictableNodeLocked()
    {
        HashSet<CachedBundleEntry>? exempt = null;
        int exemptedStandalone = 0;
        for (var node = _lruList.First; node != null && exemptedStandalone < StandaloneFileStreamAssetsLruFloor; node = node.Next)
        {
            if (node.Value.IsStandaloneFileStreamAssets)
            {
                exempt ??= new HashSet<CachedBundleEntry>(ReferenceEqualityComparer.Instance);
                exempt.Add(node.Value);
                exemptedStandalone++;
            }
        }

        for (var node = _lruList.Last; node != null; node = node.Previous)
        {
            if (exempt == null || !exempt.Contains(node.Value))
            {
                return node;
            }
        }

        return null;
    }

    private static long EstimateBundleEntryMemoryBytes(CachedBundleEntry entry)
    {
        const long BaseEntryOverheadBytes = 64L * 1024L;
        const long LazyBlockStreamBudgetBytes = 2L * 1024L * 1024L;
        long total = BaseEntryOverheadBytes;

        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            var sf = entry.SerializedFiles[i];
            if (sf == null)
            {
                continue;
            }
            total += (sf.m_Objects?.Count ?? 0) * 96L;
            total += (sf.m_Types?.Count ?? 0) * 128L;
            if (sf.reader?.BaseStream is MemoryStream memStream)
            {
                total += memStream.Length;
            }
        }

        for (int i = 0; i < entry.Streams.Count; i++)
        {
            var stream = entry.Streams[i];
            if (stream is MemoryStream ms)
            {
                total += ms.Length;
            }
            else if (stream is UnityFsBlockStream lazyStream)
            {
                total += Math.Min(Math.Max(0L, lazyStream.Length), LazyBlockStreamBudgetBytes);
            }
            else if (stream != null)
            {
                total += 256L * 1024L;
            }
        }

        return total;
    }

    private void RegisterFileNameMappingLocked(string? fileName, CachedBundleEntry entry)
    {
        string leaf = ExtractLeafFileName(fileName);
        if (string.IsNullOrEmpty(leaf))
        {
            return;
        }

        if (!_bundlesByFileName.TryGetValue(leaf, out var list))
        {
            list = new List<CachedBundleEntry>(1);
            _bundlesByFileName[leaf] = list;
        }

        if (!list.Contains(entry))
        {
            list.Add(entry);
            _bundlesByFileNameFast[leaf] = list.ToArray();
        }
    }

    private void UnregisterFileNameMappingsLocked(CachedBundleEntry entry)
    {
        for (int i = 0; i < entry.SerializedFiles.Count; i++)
        {
            string leaf = ExtractLeafFileName(entry.SerializedFiles[i].fileName);
            if (string.IsNullOrEmpty(leaf))
            {
                continue;
            }

            if (_bundlesByFileName.TryGetValue(leaf, out var list))
            {
                list.Remove(entry);
                if (list.Count == 0)
                {
                    _bundlesByFileName.Remove(leaf);
                    _bundlesByFileNameFast.TryRemove(leaf, out _);
                }
                else
                {
                    _bundlesByFileNameFast[leaf] = list.ToArray();
                }
            }
        }
    }

    private void TouchLruLockFree(CachedBundleEntry entry)
    {
        Volatile.Write(ref entry.LastAccessTick, Interlocked.Increment(ref _lruClock));
    }

    private void TouchLruLocked(CachedBundleEntry entry)
    {
        TouchLruLockFree(entry);
        if (entry.LruNode != null && !ReferenceEquals(_lruList.First, entry.LruNode))
        {
            _lruList.Remove(entry.LruNode);
            _lruList.AddFirst(entry.LruNode);
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        }
    }

    private void SyncLruOrderFromAccessTicksLocked()
    {
        if (_lruList.Count <= 1)
        {
            return;
        }

        var ordered = new List<CachedBundleEntry>(_lruList.Count);
        for (var node = _lruList.First; node != null; node = node.Next)
        {
            ordered.Add(node.Value);
        }

        ordered.Sort(static (a, b) => Volatile.Read(ref b.LastAccessTick).CompareTo(Volatile.Read(ref a.LastAccessTick)));
        _lruList.Clear();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].LruNode = _lruList.AddLast(ordered[i]);
        }
    }

    private void TryTrimLruToCapacity(bool blocking)
    {
        if (_disposed)
        {
            return;
        }

        bool acquired = blocking
            ? AcquireWriteLock()
            : _evictionLock.TryEnterWriteLock(0);
        if (!acquired)
        {
            return;
        }

        try
        {
            lock (_bundleTableLock)
            {
                SyncLruOrderFromAccessTicksLocked();
                long byteCapUsed = ComputeByteCapUsedLocked();
                Volatile.Write(ref _openByteCapUsedBytes, byteCapUsed);
                bool exceedsCount = _bundlesByDiskPath.Count > _maxOpenBundles;
                bool exceedsBytes = _maxOpenBundleBytes > 0
                    && _bundlesByDiskPath.Count > 1
                    && byteCapUsed > _maxOpenBundleBytes;
                if (_disposed || (!exceedsCount && !exceedsBytes))
                {
                    return;
                }

                bool evictedAny = false;
                while (_lruList.Last != null && _bundlesByDiskPath.Count > _maxOpenBundles)
                {
                    var victim = _lruList.Last.Value;
                    _lruList.RemoveLast();
                    _bundlesByDiskPath.Remove(victim.FullDiskPath);
                    _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                    UnregisterFileNameMappingsLocked(victim);
                    Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                    victim.Dispose();
                    Interlocked.Increment(ref _totalEvictedBundleCount);
                    evictedAny = true;
                }

                while (_maxOpenBundleBytes > 0
                    && _bundlesByDiskPath.Count > 1
                    && ComputeByteCapUsedLocked() > _maxOpenBundleBytes)
                {
                    var victimNode = FindOldestByteEvictableNodeLocked();
                    if (victimNode == null)
                    {
                        break;
                    }
                    var victim = victimNode.Value;
                    _lruList.Remove(victimNode);
                    _bundlesByDiskPath.Remove(victim.FullDiskPath);
                    _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                    UnregisterFileNameMappingsLocked(victim);
                    Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                    victim.Dispose();
                    Interlocked.Increment(ref _totalEvictedBundleCount);
                    evictedAny = true;
                }

                if (!evictedAny)
                {
                    Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
                    return;
                }

                RebuildActiveManagerAfterEvictionLocked();
            }
        }
        finally
        {
            _evictionLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Releases all standalone FileStream-backed <c>.assets</c> file headers (such as large <c>resources.assets</c>
    /// object tables exempted by <see cref="StandaloneFileStreamAssetsLruFloor"/> during active prep waves)
    /// once scene preparation goes idle. Subsequent queries transparently re-open any needed file on demand.
    /// </summary>
    internal int ReleaseIdleStandaloneFileHeaders()
    {
        if (_disposed)
        {
            return 0;
        }

        _evictionLock.EnterWriteLock();
        try
        {
            if (_disposed)
            {
                return 0;
            }

            lock (_bundleTableLock)
            {
                if (_disposed || _lruList.Count == 0)
                {
                    return 0;
                }

                List<CachedBundleEntry>? victims = null;
                for (var node = _lruList.First; node != null; node = node.Next)
                {
                    if (node.Value.IsStandaloneFileStreamAssets)
                    {
                        victims ??= new List<CachedBundleEntry>(4);
                        victims.Add(node.Value);
                    }
                }

                if (victims == null || victims.Count == 0)
                {
                    return 0;
                }

                for (int i = 0; i < victims.Count; i++)
                {
                    var victim = victims[i];
                    if (victim.LruNode != null)
                    {
                        _lruList.Remove(victim.LruNode);
                    }
                    _bundlesByDiskPath.Remove(victim.FullDiskPath);
                    _bundlesByDiskPathFast.TryRemove(victim.FullDiskPath, out _);
                    UnregisterFileNameMappingsLocked(victim);
                    Interlocked.Add(ref _openBundleEstimatedBytes, -victim.EstimatedMemoryBytes);
                    victim.Dispose();
                    Interlocked.Increment(ref _totalEvictedBundleCount);
                }

                RebuildActiveManagerAfterEvictionLocked();
                return victims.Count;
            }
        }
        finally
        {
            _evictionLock.ExitWriteLock();
        }
    }

    private void RebuildActiveManagerAfterEvictionLocked()
    {
        // Also evict any wrapper-manager entries whose internal resource streams live on the old manager
        // so the compacted manager has 100% consistent resource bindings and zero stale PPtr indices.
        var wrapperEntries = new List<CachedBundleEntry>();
        for (var node = _lruList.First; node != null; node = node.Next)
        {
            if (node.Value.UsesWrapperManagerResources)
            {
                wrapperEntries.Add(node.Value);
            }
        }

        for (int i = 0; i < wrapperEntries.Count; i++)
        {
            var wrapper = wrapperEntries[i];
            if (wrapper.LruNode != null)
            {
                _lruList.Remove(wrapper.LruNode);
            }
            _bundlesByDiskPath.Remove(wrapper.FullDiskPath);
            _bundlesByDiskPathFast.TryRemove(wrapper.FullDiskPath, out _);
            UnregisterFileNameMappingsLocked(wrapper);
            Interlocked.Add(ref _openBundleEstimatedBytes, -wrapper.EstimatedMemoryBytes);
            wrapper.Dispose();
            Interlocked.Increment(ref _totalEvictedBundleCount);
        }

        var oldManager = _activeManager;
        if (_lruList.Count == 0)
        {
            _activeManager = null;
            Volatile.Write(ref _openBundleCount, 0);
            Volatile.Write(ref _openBundleEstimatedBytes, 0L);
            Volatile.Write(ref _openByteCapUsedBytes, 0L);
        }
        else
        {
            var freshManager = CreateEphemeralAssetsManager();
            long recalculatedBytes = 0;
            lock (freshManager.loadLock)
            {
                for (var node = _lruList.First; node != null; node = node.Next)
                {
                    var kept = node.Value;
                    recalculatedBytes += kept.EstimatedMemoryBytes;
                    for (int i = 0; i < kept.SerializedFiles.Count; i++)
                    {
                        var sf = kept.SerializedFiles[i];
                        sf.ClearMaterializedObjects();
                        sf.assetsManager = freshManager;
                        freshManager.assetsFileList.Add(sf);
                        IndexRelevantObjectsForShaderResolution(freshManager, sf);
                    }

                    for (int i = 0; i < kept.ResourceRegistrations.Count; i++)
                    {
                        var reg = kept.ResourceRegistrations[i];
                        freshManager.RegisterResourceFileReader(reg.Reader, reg.Keys);
                    }
                }
            }

            _activeManager = freshManager;
            Volatile.Write(ref _openBundleCount, _bundlesByDiskPath.Count);
            Volatile.Write(ref _openBundleEstimatedBytes, recalculatedBytes);
            Volatile.Write(ref _openByteCapUsedBytes, ComputeByteCapUsedLocked());
        }

        if (oldManager != null)
        {
            // Detach metadata without calling oldManager.Dispose() so process-global
            // decryption/source-hash caches stay intact and live kept readers stay open.
            lock (oldManager.loadLock)
            {
                oldManager.assetsFileList.Clear();
            }
            oldManager.ProjectIndex.Clear();
            oldManager.LruCache.Clear();
            while (oldManager.bundleStreams.TryTake(out var wrapperStream))
            {
                try { wrapperStream.Dispose(); } catch { }
            }
        }
    }

    private bool AcquireWriteLock()
    {
        _evictionLock.EnterWriteLock();
        return true;
    }

    private void ApplyVersionAndTypeTrees(SerializedFile sf, string? bundleUnityRevision)
    {
        if (sf.header.m_Version < SerializedFileFormatVersion.Unknown_7 || sf.IsVersionStripped)
        {
            if (!string.IsNullOrWhiteSpace(bundleUnityRevision))
            {
                sf.SetVersion(bundleUnityRevision);
            }
            else if (!string.IsNullOrWhiteSpace(_mainAssetsManager.SpecifyUnityVersion))
            {
                sf.SetVersion(_mainAssetsManager.SpecifyUnityVersion);
            }
        }

        var store = _mainAssetsManager.TypeTreeStore;
        if (store != null && store.Count > 0 && sf.ExternalTypeTreeCount > 0)
        {
            sf.ResolveExternalTypeTrees(store);
        }
    }

    private static void IndexRelevantObjectsForShaderResolution(AssetsManager ephemeral, SerializedFile sf)
    {
        var objects = sf.m_Objects;
        if (objects == null || objects.Count == 0)
        {
            return;
        }

        // Match AssetHandleOrigin.Intern(SerializedFile) sourcePath selection so ProjectIndex.GetHandle(sf, pathId)
        // always computes the exact same SourceHash even when originalPath is empty.
        string effectiveOriginalPath = !string.IsNullOrWhiteSpace(sf.originalPath)
            ? sf.originalPath
            : (sf.fullName ?? string.Empty);

        var snapshot = objects.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            var info = snapshot[i];
            if (info == null || !IsShaderResolutionAssetClass(info.classID))
            {
                continue;
            }

            ephemeral.ProjectIndex.AddRecord(
                serializedFileName: sf.fileName,
                originalPath: effectiveOriginalPath,
                pathId: info.m_PathID,
                name: string.Empty,
                type: (ClassIDType)info.classID,
                byteStart: info.byteStart,
                byteSize: info.byteSize,
                unityVersion: sf.unityVersion,
                sourceFile: sf);
        }
    }

    private static bool IsShaderResolutionAssetClass(int classId) => (ClassIDType)classId is
        ClassIDType.Shader
        or ClassIDType.Material
        or ClassIDType.Texture2D
        or ClassIDType.Cubemap
        or ClassIDType.Texture2DArray
        or ClassIDType.Texture3D
        or ClassIDType.RenderTexture
        or ClassIDType.LightProbes
        or ClassIDType.Font
        or ClassIDType.MonoScript
        or ClassIDType.MonoBehaviour;

    private static T? TryGetObjectReadOnly<T>(
        AssetsManager manager,
        string? serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        string? originalPath = null)
        where T : AssetStudio.Object
    {
        if (string.IsNullOrWhiteSpace(serializedFileName) || pathId == 0)
        {
            return null;
        }

        var sf = FindSerializedFileReadOnly(manager, serializedFileName, pathId, expectedClassId, originalPath);
        if (sf == null)
        {
            return null;
        }

        return TryMaterializeFromSerializedFileReadOnly<T>(sf, pathId);
    }

    private static SerializedFile? FindSerializedFileReadOnly(
        AssetsManager manager,
        string serializedFileName,
        long pathId,
        ClassIDType expectedClassId,
        string? originalPath = null)
    {
        string leaf = ExtractLeafFileName(serializedFileName);
        if (string.IsNullOrEmpty(leaf))
        {
            return null;
        }

        SerializedFile? matchedByName = null;
        string? matchedOriginalPath = null;

        SerializedFile[] list;
        lock (manager.loadLock)
        {
            list = manager.assetsFileList.ToArray();
        }

        for (int i = 0; i < list.Length; i++)
        {
            var candidate = list[i];
            if (candidate == null || (!string.IsNullOrEmpty(originalPath)
                && !string.Equals(string.IsNullOrEmpty(candidate.originalPath) ? candidate.fullName : candidate.originalPath,
                    originalPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            {
                continue;
            }

            if (string.Equals(candidate.fileName, leaf, StringComparison.OrdinalIgnoreCase))
            {
                if (pathId == 0 || MatchesObjectInfo(candidate, pathId, expectedClassId))
                {
                    return candidate;
                }

                matchedByName ??= candidate;
                if (matchedOriginalPath == null && !string.IsNullOrWhiteSpace(candidate.originalPath))
                {
                    matchedOriginalPath = candidate.originalPath;
                }
            }
        }

        // Sibling serialized file fallback inside the same loaded bundle.
        if (string.IsNullOrEmpty(originalPath) && pathId != 0 && !string.IsNullOrWhiteSpace(matchedOriginalPath))
        {
            for (int i = 0; i < list.Length; i++)
            {
                var sibling = list[i];
                if (sibling == null || ReferenceEquals(sibling, matchedByName))
                {
                    continue;
                }

                if (string.Equals(sibling.originalPath, matchedOriginalPath, StringComparison.OrdinalIgnoreCase)
                    && MatchesObjectInfo(sibling, pathId, expectedClassId))
                {
                    return sibling;
                }
            }
        }

        return null;
    }

    private static T? TryMaterializeFromSerializedFileReadOnly<T>(SerializedFile sf, long pathId)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            return AssetsManager.CreateObjectFromReader(objectReader) as T;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    private T? MaterializeFromEphemeralFile<T>(SerializedFile sf, long pathId, bool cacheInFile)
        where T : AssetStudio.Object
    {
        if (sf.TryGetObject(pathId, out var existing))
        {
            return existing as T;
        }

        var reader = sf.reader;
        if (reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
        {
            return null;
        }

        try
        {
            using var localReader = reader.Clone();
            var objectReader = new ObjectReader(localReader, sf, info);
            var obj = AssetsManager.CreateObjectFromReader(objectReader);
            if (cacheInFile && ShouldCacheObjectInEphemeralFile((ClassIDType)info.classID))
            {
                obj.DetachTemporaryReader();
                sf.AddObject(obj);
            }
            return obj as T;
        }
        catch (Exception ex)
        {
            LogWarningOnce(
                $"{sf.fileName}#{pathId}",
                "ephemeral-read-skipped",
                $"Real shader ephemeral read skipped PathID={pathId} in '{sf.fileName}': {ex.Message}");
            return null;
        }
    }

    private void LogWarningOnce(string key, string reason, string message)
    {
        if (!_loggedWarnings.TryAdd((key ?? string.Empty, reason ?? string.Empty), 0))
        {
            return;
        }

        if (Interlocked.Increment(ref _emittedWarningCount) <= MaxLoggedWarningsPerSession)
        {
            Logger.Warning(message);
        }
    }

    internal string BuildMissingMaterialDiagnostic(Scene3DRenderItem item, int slot)
    {
        string targetFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        string displayFile = string.IsNullOrWhiteSpace(targetFile) ? "<none>" : targetFile;
        string hint;

        if (IsBuiltInUnityVirtualResourceName(targetFile))
        {
            hint = "built-in Unity resource not present in project";
        }
        else if (string.IsNullOrWhiteSpace(targetFile) && item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            hint = "no material or renderer reference";
        }
        else if (item.MaterialPathId == 0)
        {
            hint = "renderer has no material assigned (PathID=0)";
        }
        else
        {
            string? diskPath = !string.IsNullOrWhiteSpace(targetFile)
                ? ResolveDiskPathForSerializedFileName(targetFile)
                : null;
            if (string.IsNullOrWhiteSpace(diskPath))
            {
                hint = "bundle/file not found or encrypted";
            }
            else
            {
                bool openFailed;
                string fullPath = Path.GetFullPath(diskPath);
                lock (_bundleTableLock)
                {
                    openFailed = _failedDiskPaths.Contains(fullPath);
                }
                hint = openFailed
                    ? "bundle failed to open (encrypted or unsupported)"
                    : "material PathID not found in resolved file";
            }
        }

        return $"file='{displayFile}', PathID={item.MaterialPathId}, slot={slot}: {hint}";
    }

    private static string BuildMaterialFailureKey(Scene3DRenderItem item) =>
        item.MaterialPathId != 0
            ? $"{item.MaterialSourceFileName}#{item.MaterialPathId}"
            : $"{item.SourceFileName}#{item.GameObjectPathId}:{item.MeshIndex}";

    private static string BuildMaterialWarningKey(Material material) =>
        $"{material.assetsFile?.fileName ?? string.Empty}#{material.m_PathID}:{material.m_Name}";

    internal static string ExtractLeafFileName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string normalized = raw.Trim().Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
        }

        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
    }

    private static List<string> BuildCandidateNames(string trimmed, out string leaf)
    {
        var list = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AddCandidateNamesOrdered(list, seen, trimmed);
        leaf = ExtractLeafFileName(trimmed);
        return list;
    }

    private static void AddCandidateNamesOrdered(List<string> list, HashSet<string> seen, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                list.Add(value);
            }
        }

        string trimmed = raw.Trim();
        Add(trimmed);

        string normalized = trimmed.Replace('\\', '/');
        if (normalized.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["archive:/".Length..];
            Add(normalized);
        }

        int lastSlash = normalized.LastIndexOf('/');
        string leaf = lastSlash >= 0 && lastSlash + 1 < normalized.Length
            ? normalized[(lastSlash + 1)..]
            : normalized;
        Add(leaf);

        if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
            && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
        {
            Add("CAB-" + leaf[4..]);
        }
    }

    private static string BuildSafeEntryPath(string baseDir, string? entryPath)
    {
        var parts = (entryPath ?? string.Empty).Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p != "." && p != ".." && !p.Contains(':'))
            {
                safe.Add(p);
            }
        }

        if (safe.Count == 0)
        {
            return Path.Combine(baseDir, "unnamed");
        }

        return Path.Combine(baseDir, Path.Combine(safe.ToArray()));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _evictionLock.EnterWriteLock();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (_bundleTableLock)
            {
                foreach (var entry in _bundlesByDiskPath.Values)
                {
                    entry.Dispose();
                }

                _bundlesByDiskPath.Clear();
                _bundlesByFileName.Clear();
                _bundlesByDiskPathFast.Clear();
                _bundlesByFileNameFast.Clear();
                _fullPathCache.Clear();
                _lruList.Clear();
                _failedDiskPaths.Clear();
                _diskPathCache.Clear();
                Volatile.Write(ref _cachedSnapshotMeshMetadata, null);
                foreach (var gate in _inFlightOpens.Values)
                {
                    gate.Set();
                }
                _inFlightOpens.Clear();
                Volatile.Write(ref _openBundleCount, 0);
                Volatile.Write(ref _openBundleEstimatedBytes, 0);
                Volatile.Write(ref _openByteCapUsedBytes, 0);
            }

            lock (_terrainDataCacheLock)
            {
                _terrainDataCacheScopeDepth = 0;
                _terrainDataPassCache?.Clear();
                _terrainDataPassCache = null;
            }

            var manager = _activeManager;
            _activeManager = null;
            if (manager != null)
            {
                try
                {
                    // Clean up local manager resources without calling manager.Dispose(), which resets
                    // process-global decryption and source-hash caches. ClearLoadedFilesKeepIndex closes
                    // any wrapper resource readers/streams safely without touching global session caches.
                    lock (manager.loadLock)
                    {
                        manager.assetsFileList.Clear();
                    }
                    manager.ClearLoadedFilesKeepIndex();
                    manager.ProjectIndex.Clear();
                }
                catch
                {
                    // Best-effort cleanup of session-local ephemeral streams.
                }
            }
        }
        finally
        {
            _evictionLock.ExitWriteLock();
        }
    }
}
