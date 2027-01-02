#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Scene3DLoading;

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
        ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] slices)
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
    public ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc[] Slices { get; }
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

internal sealed record Scene3DSessionDiagnostic(
    string Key,
    string Category,
    string Message,
    int OccurrenceCount = 1);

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
    internal const int DefaultMaxOpenBundles = EphemeralBundleStore.DefaultMaxOpenBundles;
    internal const long DefaultMaxOpenBundleBytes = EphemeralBundleStore.DefaultMaxOpenBundleBytes;
    internal const int StandaloneFileStreamAssetsLruFloor = EphemeralBundleStore.StandaloneFileStreamAssetsLruFloor;

    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly Scene3DShaderOutcomeTracker _outcomes;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;
    private readonly Scene3DDependencyPreloader _preloader;
    private readonly Scene3DTerrainMaterialLoader _terrainLoader;
    private readonly Scene3DEnvironmentAssetLoader _environmentLoader;
    private readonly Scene3DMaterialPreparer _materialPreparer;
    private readonly Scene3DMaterialBatchExecutor _materialBatchExecutor;
    private readonly Scene3DMeshBatchLoader _meshBatchLoader;
    private AssetsManager? _activeManager;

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

        _diskPathResolver = new AssetDiskPathResolver(mainAssetsManager, resolveDiskPathByFileName, isProjectScanComplete);
        _outcomes = new Scene3DShaderOutcomeTracker { RendererFeatureLogger = mainAssetsManager.InstanceLogger };
        _bundleStore = new EphemeralBundleStore(
            mainAssetsManager,
            _diskPathResolver,
            _outcomes,
            maxOpenBundles,
            maxOpenBundleBytes,
            manager => Volatile.Write(ref _activeManager, manager));
        _materializer = new EphemeralObjectMaterializer(mainAssetsManager, _diskPathResolver, _bundleStore, _outcomes);
        _preloader = new Scene3DDependencyPreloader(_bundleStore, _materializer);
        _terrainLoader = new Scene3DTerrainMaterialLoader(mainAssetsManager, _diskPathResolver, _bundleStore, _materializer);
        _environmentLoader = new Scene3DEnvironmentAssetLoader(mainAssetsManager, _diskPathResolver, _bundleStore, _materializer, _outcomes);
        _materialPreparer = new Scene3DMaterialPreparer(
            mainAssetsManager,
            _diskPathResolver,
            _bundleStore,
            _materializer,
            _preloader,
            _terrainLoader,
            _outcomes);
        _materialBatchExecutor = new Scene3DMaterialBatchExecutor(_diskPathResolver, _bundleStore, _materialPreparer);
        _meshBatchLoader = new Scene3DMeshBatchLoader(
            mainAssetsManager,
            _diskPathResolver,
            _bundleStore,
            _materializer,
            _terrainLoader);
    }

    internal string? ReferrerOriginalPath
    {
        get => _diskPathResolver.ReferrerOriginalPath;
        set => _diskPathResolver.ReferrerOriginalPath = value;
    }

    internal bool IsDisposed => _bundleStore.IsDisposed;
    internal int OpenBundleCount => _bundleStore.OpenBundleCount;
    internal long OpenBundleEstimatedBytes => _bundleStore.OpenBundleEstimatedBytes;
    internal long OpenByteCapUsedBytes => _bundleStore.OpenByteCapUsedBytes;
    internal long MaxOpenBundleBytes => _bundleStore.MaxOpenBundleBytes;
    internal int TotalBundleOpenCount => _bundleStore.TotalBundleOpenCount;
    internal int TotalEvictedBundleCount => _bundleStore.TotalEvictedBundleCount;
    internal int UniqueWarningCount => _outcomes.UniqueWarningCount;
    internal int MissingMaterialCount => _outcomes.MissingMaterialCount;
    internal int MissingShaderCount => _outcomes.MissingShaderCount;
    internal int UnsupportedShaderCount => _outcomes.UnsupportedShaderCount;
    internal int NativeCompiledShaderCount => _outcomes.NativeCompiledShaderCount;
    internal int RelaxedCompiledShaderCount => _outcomes.RelaxedCompiledShaderCount;
    internal int ApproximatedFallbackShaderCount => _outcomes.ApproximatedFallbackShaderCount;
    internal int BasicFallbackShaderCount => _outcomes.BasicFallbackShaderCount;
    internal int TotalShaderDiskDecodeCount => _outcomes.TotalShaderDiskDecodeCount;
    internal int LastBatchUniqueMeshDecodeCount => _meshBatchLoader.LastBatchUniqueMeshDecodeCount;
    internal int LastBatchPreparedSliceCount => _meshBatchLoader.LastBatchPreparedSliceCount;
    internal int LastBatchSharedGroupCount => _meshBatchLoader.LastBatchSharedGroupCount;
    internal int LastBatchSharedSliceCount => _meshBatchLoader.LastBatchSharedSliceCount;
    internal int LastBatchUniqueTerrainDecodeCount => _meshBatchLoader.LastBatchUniqueTerrainDecodeCount;
    internal int TotalTerrainDataDecodeCount => _terrainLoader.TotalTerrainDataDecodeCount;
    internal int OpenStandaloneFileCount => _bundleStore.OpenStandaloneFileCount;

    internal void RecordShaderOutcome(
        string? materialName,
        string? shaderName,
        ShaderPreviewFallbackKind kind,
        string? reason = null) =>
        _outcomes.RecordShaderOutcome(materialName, shaderName, kind, reason);

    internal ShaderPreviewFallbackSummary GetShaderFallbackSummary() =>
        _outcomes.GetShaderFallbackSummary();

    internal IReadOnlyList<Scene3DSessionDiagnostic> GetSessionDiagnostics() =>
        _outcomes.GetSessionDiagnostics();

    internal static bool ShouldCacheObjectInEphemeralFile(ClassIDType type) =>
        EphemeralObjectMaterializer.ShouldCacheObjectInEphemeralFile(type);

    internal IDisposable BeginTerrainDataCacheScope() =>
        _terrainLoader.BeginTerrainDataCacheScope();

    public string? ResolveDiskPathCached(string? serializedFileName)
    {
        if (_bundleStore.IsDisposed || string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        return _diskPathResolver.ResolveDiskPathForSerializedFileName(serializedFileName);
    }

    public void TrimToCapacity() => _bundleStore.TrimToCapacity();

    public void TryTrimToCapacityNonBlocking() => _bundleStore.TryTrimToCapacityNonBlocking();

    internal void SetProtectedBundlePaths(IReadOnlyCollection<string>? bundlePaths)
    {
        if (_bundleStore is null || _bundleStore.IsDisposed)
        {
            return;
        }

        _bundleStore.SetProtectedBundlePaths(bundlePaths);
    }

    /// <summary>
    /// Releases all standalone FileStream-backed <c>.assets</c> file headers (such as large <c>resources.assets</c>
    /// object tables exempted by <see cref="StandaloneFileStreamAssetsLruFloor"/> during active prep waves)
    /// once scene preparation goes idle. Subsequent queries transparently re-open any needed file on demand.
    /// </summary>
    internal int ReleaseIdleStandaloneFileHeaders() =>
        _bundleStore.ReleaseIdleStandaloneFileHeaders();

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
        Scene3DShaderPrepareOptions? options = null) =>
        _materialPreparer.TryPrepareMaterial(snapshot, item, cache, cancellationToken, options);

    /// <summary>
    /// On-demand linear HDR skybox preparation for <see cref="Scene3DEnvironmentInfo.SkyboxMaterial"/>.
    /// Supports <c>Skybox/Procedural</c>, <c>Skybox/Cubemap</c>, <c>Skybox/6 Sided</c>, <c>Skybox/Panoramic</c>,
    /// custom skybox shaders, and Material Variant chains.
    /// </summary>
    public ShaderPreviewScene? TryPrepareSkyboxMaterial(
        Scene3DEnvironmentInfo environment,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null) =>
        _materialPreparer.TryPrepareSkyboxMaterial(environment, cancellationToken, cache);

    /// <summary>
    /// On-demand URP <c>DecalProjector</c> material preparation (<c>DBufferProjector</c> + optional
    /// <c>DecalProjectorForwardEmissive</c>, or <c>DecalScreenSpaceProjector</c>), supporting Material Variant chains and cross-bundle textures.
    /// </summary>
    public ShaderPreviewScene? TryPrepareUrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null) =>
        _materialPreparer.TryPrepareUrpDecalProjectorMaterial(environment, projector, cancellationToken, cache);

    /// <summary>
    /// On-demand HDRP <c>DecalProjector</c> material preparation (<c>DBufferProjector</c> + optional
    /// <c>DecalProjectorForwardEmissive</c>), supporting Material Variant chains and cross-bundle textures.
    /// </summary>
    public ShaderPreviewScene? TryPrepareHdrpDecalProjectorMaterial(
        Scene3DEnvironmentInfo environment,
        Scene3DHdrpDecalProjectorInfo projector,
        CancellationToken cancellationToken,
        ShaderPreviewSceneCache? cache = null) =>
        _materialPreparer.TryPrepareHdrpDecalProjectorMaterial(environment, projector, cancellationToken, cache);

    /// <summary>
    /// On-demand texture loader supporting BOTH <see cref="Texture2D"/> (lightmaps, directionality, shadowmasks)
    /// and <see cref="Cubemap"/> (reflection probes, custom/generated skybox reflections) via <see cref="ClassIDType.UnknownType"/>.
    /// </summary>
    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat) =>
        _environmentLoader.TryPrepareTexture(textureRef, linearColorSpace, cache: null, cancellationToken, out sourceFormat);

    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        ShaderPreviewSceneCache? cache,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat) =>
        _environmentLoader.TryPrepareTexture(textureRef, linearColorSpace, cache, cancellationToken, out sourceFormat, out _);

    public ShaderPreviewTexture? TryPrepareTexture(
        Scene3DAssetRef textureRef,
        bool linearColorSpace,
        ShaderPreviewSceneCache? cache,
        CancellationToken cancellationToken,
        out TextureFormat sourceFormat,
        out int lightmapFormat) =>
        _environmentLoader.TryPrepareTexture(textureRef, linearColorSpace, cache, cancellationToken, out sourceFormat, out lightmapFormat);

    /// <summary>
    /// On-demand loader for Unity <see cref="LightProbes"/> assets referenced by <see cref="Scene3DEnvironmentInfo.LightProbesAsset"/>.
    /// </summary>
    public LightProbes? TryLoadLightProbes(
        Scene3DAssetRef probesRef,
        CancellationToken cancellationToken) =>
        _environmentLoader.TryLoadLightProbes(probesRef, cancellationToken);

    public Pipelines.AdaptiveProbeVolumeData? TryLoadAdaptiveProbeVolume(
        Scene3DAssetRef apvRef,
        CancellationToken cancellationToken) =>
        _environmentLoader.TryLoadAdaptiveProbeVolume(apvRef, cancellationToken);

    public PreparedScene3DShaderMesh? TryPrepareMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken) =>
        _meshBatchLoader.TryPrepareMesh(snapshot, meshIndex, capturedFallbackPayload, cancellationToken);

    public PreparedScene3DShaderMesh? TryPrepareSplitMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken) =>
        _meshBatchLoader.TryPrepareSplitMesh(snapshot, meshIndex, capturedFallbackPayload, cancellationToken);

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
        _meshBatchLoader.PrepareSplitMeshesBatch(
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
        bool retainResultMap = true) =>
        _meshBatchLoader.PrepareSplitMeshesBatch(
            snapshot,
            requests,
            cancellationToken,
            maxDegreeOfParallelism,
            onMeshPrepared,
            onSharedGroupPrepared,
            retainResultMap);

    internal static bool TryReadFastMeshHeaderBounds(ObjectReader reader, out FastMeshHeaderBounds? bounds) =>
        FastMeshHeaderBoundsReader.TryReadFastMeshHeaderBounds(reader, out bounds);

    internal static bool TryReadFastMeshHeaderBounds(
        SerializedFile sf,
        long pathId,
        out FastMeshHeaderBounds? bounds,
        FileReader? reusableReader = null,
        bool allowFullMeshFallback = false) =>
        FastMeshHeaderBoundsReader.TryReadFastMeshHeaderBounds(sf, pathId, out bounds, reusableReader, allowFullMeshFallback);

    internal TerrainData ReadTerrainData(string fileName, string? originalPath, long pathId, CancellationToken token) =>
        _terrainLoader.ReadTerrainData(fileName, originalPath, pathId, token);

    internal TerrainData? TryReadTerrainDataEphemeral(string fileName, string? originalPath, long pathId, CancellationToken token) =>
        _terrainLoader.TryReadTerrainDataEphemeral(fileName, originalPath, pathId, token);

    internal Mesh? TryReadMeshEphemeral(Scene3DUniqueMesh unique, CancellationToken token) =>
        _meshBatchLoader.TryReadMeshEphemeral(unique, token);

    internal static PreparedScene3DShaderMesh? PrepareMeshVertices(
        Mesh? sourceMesh,
        int firstSubMesh,
        int subMeshCount,
        Scene3DMeshGeometryPayload? fallbackPayload) =>
        Scene3DMeshBatchLoader.PrepareMeshVertices(sourceMesh, firstSubMesh, subMeshCount, fallbackPayload);

    public static PreparedScene3DShaderMesh ConvertPayloadToVertices(Scene3DMeshGeometryPayload payload) =>
        Scene3DMeshBatchLoader.ConvertPayloadToVertices(payload);

    public static PreparedScene3DShaderMesh BuildAnimatedMeshVertices(Scene3DAnimatedMeshFrame frame) =>
        Scene3DMeshBatchLoader.BuildAnimatedMeshVertices(frame);

    public static PreparedScene3DShaderMesh ConvertInterleavedToVertices(
        float[] interleavedRightHanded,
        int[] indicesRightHanded,
        float[]? uv1 = null) =>
        Scene3DSharedMeshPacker.ConvertInterleavedToVertices(interleavedRightHanded, indicesRightHanded, uv1);

    internal static Dictionary<UnityTexEnv, SerializedFile> MergeMaterialVariantChain(
        IReadOnlyList<Material> chain,
        ref SerializedFile shaderOwnerFile) =>
        MaterialVariantChainMerger.MergeMaterialVariantChain(chain, ref shaderOwnerFile);

    internal static bool TrySelectRendererMaterialSlot(
        Renderer? renderer,
        int materialSlot,
        out SerializedFile rendererFile,
        out PPtr<Material> materialRef) =>
        EphemeralObjectMaterializer.TrySelectRendererMaterialSlot(renderer, materialSlot, out rendererFile, out materialRef);

    internal string BuildMissingMaterialDiagnostic(Scene3DRenderItem item, int slot) =>
        Scene3DShaderOutcomeTracker.BuildMissingMaterialDiagnostic(item, slot, _diskPathResolver, _bundleStore);

    internal static bool IsBuiltInUnityVirtualResourceName(string? serializedFileName) =>
        AssetDiskPathResolver.IsBuiltInUnityVirtualResourceName(serializedFileName);

    internal static string ExtractLeafFileName(string? raw) =>
        AssetDiskPathResolver.ExtractLeafFileName(raw);

    public void Dispose()
    {
        _bundleStore.Dispose(onDisposingUnderWriteLock: () =>
        {
            _diskPathResolver.Clear();
            _meshBatchLoader.ClearSnapshotMetadata();
            _terrainLoader.ClearCache();
        });
    }
}
