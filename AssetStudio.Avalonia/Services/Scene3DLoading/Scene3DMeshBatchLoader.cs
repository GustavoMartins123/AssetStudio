#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DMeshBatchLoader
{
    private readonly record struct MeshFallbackItemMetadata(
        Mesh? SourceMesh,
        string? MeshSourceFileName,
        string? SourceFileName,
        long MeshPathId);

    private sealed record CachedSnapshotMeshMetadata(
        Scene3DPreviewSnapshot Snapshot,
        Dictionary<int, MeshFallbackItemMetadata> ByMeshIndex);

    private enum MeshWorkGroupKind
    {
        DirectSourceMesh,
        DiskOrMainMesh,
        TerrainPatches,
        FallbackOnly
    }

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

    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;
    private readonly Scene3DTerrainMaterialLoader _terrainLoader;

    private CachedSnapshotMeshMetadata? _cachedSnapshotMeshMetadata;
    private int _lastBatchUniqueMeshDecodeCount;
    private int _lastBatchPreparedSliceCount;
    private int _lastBatchSharedGroupCount;
    private int _lastBatchSharedSliceCount;
    private int _lastBatchUniqueTerrainDecodeCount;

    public Scene3DMeshBatchLoader(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        EphemeralObjectMaterializer materializer,
        Scene3DTerrainMaterialLoader terrainLoader)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _materializer = materializer;
        _terrainLoader = terrainLoader;
    }

    public int LastBatchUniqueMeshDecodeCount => Volatile.Read(ref _lastBatchUniqueMeshDecodeCount);
    public int LastBatchPreparedSliceCount => Volatile.Read(ref _lastBatchPreparedSliceCount);
    public int LastBatchSharedGroupCount => Volatile.Read(ref _lastBatchSharedGroupCount);
    public int LastBatchSharedSliceCount => Volatile.Read(ref _lastBatchSharedSliceCount);
    public int LastBatchUniqueTerrainDecodeCount => Volatile.Read(ref _lastBatchUniqueTerrainDecodeCount);

    public void ClearSnapshotMetadata() => Volatile.Write(ref _cachedSnapshotMeshMetadata, null);

    public PreparedScene3DShaderMesh? TryPrepareMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || (uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock<PreparedScene3DShaderMesh?>(() =>
        {
            var unique = snapshot.UniqueMeshes[meshIndex];
            if (unique.TerrainPatch is { } patch)
            {
                var payload = capturedFallbackPayload ?? Scene3DTerrainGeometry.Build(unique.SourceTerrain ??
                    _terrainLoader.ReadTerrainData(unique.MeshSourceFileName, unique.MeshOriginalPath, unique.MeshPathId, cancellationToken), patch);
                return payload.IsValid ? ConvertPayloadToVertices(payload) with { HasFullVertexData = true } : null;
            }

            // Prefer the retained Unity Mesh directly when available so tangents, vertex colors,
            // and UV1 are preserved without disk I/O.
            if (unique.SourceMesh != null
                && TryBuildSceneMeshVertices(unique.SourceMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromUniqueSource))
            {
                return fromUniqueSource;
            }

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
                    _diskPathResolver.TryResolveIndexedOriginForAsset(rawMeshFile, meshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                    if (!string.IsNullOrWhiteSpace(originSf))
                    {
                        effectiveMeshFile = originSf;
                    }
                }

                // Try read-only from main AssetsManager first (if stream data is unavailable in main,
                // fall through to the ephemeral disk loader which opens the bundle and its .resS).
                var mainMesh = EphemeralObjectMaterializer.TryGetObjectReadOnly<Mesh>(
                    _mainAssetsManager,
                    effectiveMeshFile,
                    meshPathId,
                    ClassIDType.Mesh,
                    indexedOriginalPath);
                if (mainMesh == null && indexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(rawMeshFile)
                    && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
                {
                    mainMesh = EphemeralObjectMaterializer.TryGetObjectReadOnly<Mesh>(_mainAssetsManager, rawMeshFile, meshPathId, ClassIDType.Mesh);
                }

                if (mainMesh != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryBuildSceneMeshVertices(mainMesh, unique.FirstSubMesh, unique.SubMeshCount, out var fromMain))
                    {
                        return fromMain;
                    }
                }

                // Load ephemerally from disk (with indexed original path and .resS readers) so real
                // Unity Mesh attributes (m_Tangents, m_Colors, m_UV1) are preserved.
                var ephemeralMesh = _materializer.TryLoadObjectEphemerally<Mesh>(
                    effectiveMeshFile,
                    meshPathId,
                    ClassIDType.Mesh,
                    cancellationToken,
                    preferredDiskPath: indexedOriginalPath);
                if (ephemeralMesh == null && indexedOriginalPath == null
                    && !string.IsNullOrWhiteSpace(rawMeshFile)
                    && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
                {
                    ephemeralMesh = _materializer.TryLoadObjectEphemerally<Mesh>(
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
                    ephemeralMesh = _materializer.TryLoadObjectEphemerally<Mesh>(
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
        }, disposedValue: null);
    }

    public PreparedScene3DShaderMesh? TryPrepareSplitMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        Scene3DMeshGeometryPayload? capturedFallbackPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();
        if (_bundleStore.IsDisposed || (uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return null;
        }

        var results = PrepareSplitMeshesBatch(
            snapshot,
            new[] { (meshIndex, capturedFallbackPayload) },
            cancellationToken,
            maxDegreeOfParallelism: 1,
            onMeshPrepared: null,
            onSharedGroupPrepared: null,
            retainResultMap: true);
        return results.TryGetValue(meshIndex, out var prepared) ? prepared : null;
    }

    public Dictionary<int, PreparedScene3DShaderMesh> PrepareSplitMeshesBatch(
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
        if (_bundleStore.IsDisposed || requests.Count == 0 || snapshot.UniqueMeshes.Count == 0)
        {
            return resultMap;
        }

        return _bundleStore.ExecuteUnderReadLock(() =>
        {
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

            int requestedParallelism = maxDegreeOfParallelism > 0
                ? maxDegreeOfParallelism
                : Math.Clamp(Environment.ProcessorCount, 1, 8);
            requestedParallelism = Math.Min(requestedParallelism, Math.Max(1, workGroups.Count));
            int effectiveParallelism = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.CpuBound,
                WorkloadPriority.Normal,
                requestedParallelism);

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
        }, disposedValue: resultMap);
    }

    public Mesh? TryReadMeshEphemeral(Scene3DUniqueMesh unique, CancellationToken token)
    {
        if (_bundleStore.IsDisposed || unique == null || token.IsCancellationRequested)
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

        return _bundleStore.ExecuteUnderReadLock<Mesh?>(() =>
        {
            if (token.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                string rawFile = unique.MeshSourceFileName;
                string effectiveFile = rawFile;
                string? indexedOriginalPath = unique.MeshOriginalPath;
                if (string.IsNullOrWhiteSpace(indexedOriginalPath))
                {
                    _diskPathResolver.TryResolveIndexedOriginForAsset(rawFile, unique.MeshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                    if (!string.IsNullOrWhiteSpace(originSf))
                    {
                        effectiveFile = originSf;
                    }
                }

                var mainMesh = EphemeralObjectMaterializer.TryGetObjectReadOnly<Mesh>(
                    _mainAssetsManager,
                    effectiveFile,
                    unique.MeshPathId,
                    ClassIDType.Mesh,
                    indexedOriginalPath);
                if (mainMesh != null)
                {
                    return mainMesh;
                }

                if (indexedOriginalPath == null
                    && !string.Equals(rawFile, effectiveFile, StringComparison.OrdinalIgnoreCase))
                {
                    mainMesh = EphemeralObjectMaterializer.TryGetObjectReadOnly<Mesh>(_mainAssetsManager, rawFile, unique.MeshPathId, ClassIDType.Mesh);
                    if (mainMesh != null)
                    {
                        return mainMesh;
                    }
                }

                var ephemeralMesh = _materializer.TryLoadObjectEphemerally<Mesh>(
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
                    return _materializer.TryLoadObjectEphemerally<Mesh>(
                        rawFile,
                        unique.MeshPathId,
                        ClassIDType.Mesh,
                        token,
                        preferredDiskPath: null);
                }

                return null;
            }
            catch
            {
                return null;
            }
        }, disposedValue: null);
    }

    public static PreparedScene3DShaderMesh? PrepareMeshVertices(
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

    public static PreparedScene3DShaderMesh ConvertPayloadToVertices(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.SourceMesh != null
            && TryBuildSceneMeshVertices(payload.SourceMesh, payload.FirstSubMesh, payload.SubMeshCount, out var fromSource)
            && fromSource != null)
        {
            return fromSource;
        }

        return Scene3DSharedMeshPacker.ConvertInterleavedToVertices(payload.InterleavedPosNormUv, payload.Indices, payload.Uv1) with
        {
            Occluder = payload.OccluderMesh
        };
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

        return Scene3DSharedMeshPacker.ConvertInterleavedToVertices(frame.Vertices!, frame.Indices);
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

            bool hasRereadableIdentity = candidate.MeshPathId != 0
                && !string.IsNullOrWhiteSpace(candidate.MeshSourceFileName)
                && (candidate.SourceMesh == null || candidate.SourceMesh.CanReleaseProcessedData);
            Mesh? retainedFallbackMesh = hasRereadableIdentity ? null : candidate.SourceMesh;

            if (!map.TryGetValue(candidate.MeshIndex, out var existing))
            {
                map[candidate.MeshIndex] = new MeshFallbackItemMetadata(
                    retainedFallbackMesh,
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
                    existing.SourceMesh ?? retainedFallbackMesh,
                    existing.MeshSourceFileName ?? (string.IsNullOrWhiteSpace(candidate.MeshSourceFileName) ? null : candidate.MeshSourceFileName),
                    existing.SourceFileName ?? (string.IsNullOrWhiteSpace(candidate.SourceFileName) ? null : candidate.SourceFileName),
                    existing.MeshPathId != 0 ? existing.MeshPathId : candidate.MeshPathId);
            }
        }

        Volatile.Write(ref _cachedSnapshotMeshMetadata, new CachedSnapshotMeshMetadata(snapshot, map));
        return map;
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
                        : _diskPathResolver.ResolveDiskPathForSerializedFileName(fileName);
                    string fullDiskPath = !string.IsNullOrWhiteSpace(rawDiskPath) && File.Exists(rawDiskPath)
                        ? Path.GetFullPath(rawDiskPath)
                        : string.Empty;
                    string leaf = AssetDiskPathResolver.ExtractLeafFileName(fileName).ToUpperInvariant();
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
                _diskPathResolver.TryResolveIndexedOriginForAsset(rawMeshFile, meshPathId, ClassIDType.Mesh, out var originSf, out indexedOriginalPath);
                if (!string.IsNullOrWhiteSpace(originSf))
                {
                    effectiveMeshFile = originSf;
                }
            }

            string? resolvedDiskPath = !string.IsNullOrWhiteSpace(indexedOriginalPath) && File.Exists(indexedOriginalPath)
                ? indexedOriginalPath
                : _diskPathResolver.ResolveDiskPathForSerializedFileName(effectiveMeshFile);
            if ((string.IsNullOrWhiteSpace(resolvedDiskPath) || !File.Exists(resolvedDiskPath))
                && indexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(rawMeshFile)
                && !string.Equals(rawMeshFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase))
            {
                resolvedDiskPath = _diskPathResolver.ResolveDiskPathForSerializedFileName(rawMeshFile);
            }
            if ((string.IsNullOrWhiteSpace(resolvedDiskPath) || !File.Exists(resolvedDiskPath))
                && indexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(fallbackItemSceneFile)
                && !string.Equals(fallbackItemSceneFile, effectiveMeshFile, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fallbackItemSceneFile, rawMeshFile, StringComparison.OrdinalIgnoreCase))
            {
                resolvedDiskPath = _diskPathResolver.ResolveDiskPathForSerializedFileName(fallbackItemSceneFile);
            }

            string fullDisk = !string.IsNullOrWhiteSpace(resolvedDiskPath) && File.Exists(resolvedDiskPath)
                ? Path.GetFullPath(resolvedDiskPath)
                : string.Empty;
            string leafName = AssetDiskPathResolver.ExtractLeafFileName(effectiveMeshFile).ToUpperInvariant();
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
                    bool wasProcessed = group.DirectSourceMesh.IsDataProcessed;
                    try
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
                    finally
                    {
                        if (!wasProcessed && group.DirectSourceMesh.CanReleaseProcessedData)
                        {
                            group.DirectSourceMesh.ReleaseProcessedData();
                        }
                    }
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
            if (_terrainLoader.TryGetCachedTerrainData(group.EffectiveFileName, group.FullDiskPath, group.PathId, out var cachedTerrain) && cachedTerrain != null)
            {
                terrainData = cachedTerrain;
            }
            else
            {
                if (!string.IsNullOrEmpty(group.FullDiskPath))
                {
                    var entry = _bundleStore.EnsureDiskFileLoaded(group.FullDiskPath, cancellationToken);
                    var sessionSf = entry != null
                        ? EphemeralBundleStore.FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName)
                        : null;
                    if (sessionSf != null)
                    {
                        terrainData = workerCtx.TryMaterializeFromSharedFile<TerrainData>(sessionSf, group.PathId, allowCachedObject: false, out _);
                    }
                }
                if (terrainData == null)
                {
                    var sf = EphemeralObjectMaterializer.FindSerializedFileReadOnly(
                        _mainAssetsManager,
                        group.EffectiveFileName,
                        group.PathId,
                        ClassIDType.TerrainData,
                        group.IndexedOriginalPath);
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
                _terrainLoader.RecordTerrainDataDecoded(group.EffectiveFileName, group.FullDiskPath, group.PathId, terrainData);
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

        // Prefer an already-materialized Mesh in main AssetsManager (0 disk I/O), or materialize from an
        // already-open main SerializedFile header via a lightweight thread-local cloned FileReader (~64 KB).
        SerializedFile? mainSf = null;
        if (!string.IsNullOrEmpty(group.EffectiveFileName))
        {
            mainSf = EphemeralObjectMaterializer.FindSerializedFileReadOnly(
                _mainAssetsManager,
                group.EffectiveFileName,
                group.PathId,
                ClassIDType.Mesh,
                group.IndexedOriginalPath);
            if (mainSf == null
                && group.IndexedOriginalPath == null
                && !string.IsNullOrWhiteSpace(group.RawFileName)
                && !string.Equals(group.RawFileName, group.EffectiveFileName, StringComparison.OrdinalIgnoreCase))
            {
                mainSf = EphemeralObjectMaterializer.FindSerializedFileReadOnly(_mainAssetsManager, group.RawFileName, group.PathId, ClassIDType.Mesh);
            }
            if (mainSf != null && mainSf.TryGetObject(group.PathId, out var existingObj) && existingObj is Mesh existingMainMesh)
            {
                resolvedMesh = existingMainMesh;
            }
        }

        // Share one session-cached SerializedFile metadata header across all worker threads
        // and give each worker only a lightweight cloned FileReader (~64 KB) to read object bytes directly.
        if (resolvedMesh == null && !string.IsNullOrEmpty(group.FullDiskPath))
        {
            var entry = _bundleStore.EnsureDiskFileLoaded(group.FullDiskPath, cancellationToken);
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
                var sessionSf = EphemeralBundleStore.FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName, secondary, tertiary);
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

        // Pure in-memory main AssetsManager fallback (using thread-local cloned reader, 1 decode for all slices).
        if (resolvedMesh == null && mainSf != null)
        {
            resolvedMesh = workerCtx.TryMaterializeFromSharedFile<Mesh>(mainSf, group.PathId, allowCachedObject: true, out bool decodedFromStream);
            if (resolvedMesh != null && decodedFromStream)
            {
                Interlocked.Increment(ref uniqueMeshDecodes);
            }
        }

        // Ensure Mesh.ProcessData() runs once for the entire multi-submesh group.
        bool processed = false;
        bool wasAlreadyProcessed = resolvedMesh?.IsDataProcessed ?? false;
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

        // If an in-memory main Mesh lacked .resS stream data, retry once via the shared session file entry.
        if (!processed && !loadedFromSessionEntry && !string.IsNullOrEmpty(group.FullDiskPath))
        {
            var entry = _bundleStore.EnsureDiskFileLoaded(group.FullDiskPath, cancellationToken);
            var sessionSf = entry != null
                ? EphemeralBundleStore.FindSerializedFileInEntry(entry, group.PathId, group.EffectiveFileName, group.RawFileName, group.FallbackSceneFileName)
                : null;
            if (sessionSf != null)
            {
                var diskMesh = workerCtx.TryMaterializeFromSharedFile<Mesh>(sessionSf, group.PathId, allowCachedObject: false, out bool decodedRetry);
                if (diskMesh != null)
                {
                    loadedFromSessionEntry = true;
                    wasAlreadyProcessed = false;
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
            try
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
            }
            finally
            {
                if ((loadedFromSessionEntry || !wasAlreadyProcessed) && resolvedMesh.CanReleaseProcessedData)
                {
                    resolvedMesh.ReleaseProcessedData();
                }
            }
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
            var sharedGroups = Scene3DSharedMeshPacker.TryBuildSharedSplitGroupsFromMesh(mesh, slices, handled, cancellationToken);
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
}
