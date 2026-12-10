#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;

public sealed record Scene3DMeshStreamStats(
    int StreamedMeshCount,
    int OpenedBundleCount,
    int LazyBlockBundleCount,
    long LazyDecompressedBlockReads,
    long TotalLazyDecompressedBytes);

/// <summary>
/// Memory-less, demand-driven Scene 3D builder and GPU mesh streamer.
/// Never loads or retains bundles in the shared <see cref="AssetsManager"/>:
/// 1) Pass 1 opens only the scene's own serialized file(s) with <c>serializedFilesOnly: true</c> (zero .resS I/O),
///    extracts flat lightweight renderer/collider descriptors, and immediately disposes the scene file.
/// 2) Pass 2 opens only referenced Material and Shader bundles one at a time with <c>serializedFilesOnly: true</c>
///    (resolving cross-bundle Material Variant chains up to depth 8) and disposes each bundle immediately.
/// 3) Pass 3 opens only referenced Mesh bundles one at a time (reading header SubMesh AABBs with zero .resS I/O
///    when available, or lazy 128 KB blocks via <see cref="UnityFsBlockStream"/> for MeshColliders/missing AABBs)
///    and disposes each bundle immediately.
/// 4) Pass 4 streams compact right-handed GPU mesh payloads one bundle at a time using <see cref="UnityFsBlockStream"/>
///    and bounded backpressure so peak RAM stays flat regardless of total scene/game bundle count.
/// </summary>
public static class Scene3DStreamingSceneAssembler
{
    public const int InitialMeshStreamBatchSize = 4;
    public const int RampMeshStreamBatchSize = 8;
    public const int DefaultMeshStreamBatchSize = 24;
    public const long DefaultMeshStreamBatchBytes = 6L * 1024 * 1024; // 6 MiB per GL upload batch
    public const long DefaultMaxPendingMeshUploadBytes = 24L * 1024 * 1024; // 24 MiB staging cap
    public const double MaxMeshStreamBatchDelayMs = 45.0;

    internal static int ResolveAdaptiveMeshStreamBatchSize(int streamedSoFar) =>
        streamedSoFar < 16
            ? InitialMeshStreamBatchSize
            : (streamedSoFar < 48 ? RampMeshStreamBatchSize : DefaultMeshStreamBatchSize);

    internal readonly record struct AssetRefKey(string FileName, long PathId, string? OriginalPath = null)
    {
        public bool IsValid => !string.IsNullOrWhiteSpace(FileName) && PathId != 0;
    }

    private sealed class AssetRefKeyComparer : IEqualityComparer<AssetRefKey>
    {
        public static readonly AssetRefKeyComparer Instance = new();
        public bool Equals(AssetRefKey x, AssetRefKey y)
            => x.PathId == y.PathId && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.OriginalPath, y.OriginalPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        public int GetHashCode(AssetRefKey obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId,
                (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).GetHashCode(obj.OriginalPath ?? string.Empty));
    }

    private readonly struct PPtrCacheKey : IEquatable<PPtrCacheKey>
    {
        public readonly SerializedFile OwnerFile;
        public readonly int FileId;
        public readonly long PathId;
        public readonly ClassIDType ExpectedType;

        public PPtrCacheKey(SerializedFile ownerFile, int fileId, long pathId, ClassIDType expectedType)
        {
            OwnerFile = ownerFile;
            FileId = fileId;
            PathId = pathId;
            ExpectedType = expectedType;
        }

        public bool Equals(PPtrCacheKey other) =>
            ReferenceEquals(OwnerFile, other.OwnerFile)
            && FileId == other.FileId
            && PathId == other.PathId
            && ExpectedType == other.ExpectedType;

        public override bool Equals(object? obj) => obj is PPtrCacheKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(OwnerFile), FileId, PathId, (int)ExpectedType);
    }

    private sealed class PendingRendererRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public bool RendererEnabled;
        public Matrix4x4 WorldMatrix;
        public bool IsStaticBatched;
        public int StaticBatchFirstSubMesh;
        public int StaticBatchSubMeshCount;
        public uint[]? SubsetIndices;
        public bool IsSprite;
        public Scene3DMeshGeometryPayload? SpriteGeometry;
        public string SpriteTextureAssetId = string.Empty;
        public System.Numerics.Vector4 SpriteTint = System.Numerics.Vector4.One;
        public AssetRefKey MeshRef;
        public AssetRefKey[] MaterialRefs = Array.Empty<AssetRefKey>();
        public byte CastShadows = Renderer.ShadowCastingModeOn;
        public byte ReceiveShadows = 1;
        public int LightmapIndex = -1;
        public System.Numerics.Vector4 LightmapScaleOffset = new(1f, 1f, 0f, 0f);
        public int DynamicLightmapIndex = -1;
        public System.Numerics.Vector4 DynamicLightmapScaleOffset = new(1f, 1f, 0f, 0f);
        public byte ReflectionProbeUsage = 1;
        public byte LightProbeUsage = 1;
        public uint RenderingLayerMask = 1;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    private sealed class PendingPrimitiveColliderRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public Matrix4x4 WorldMatrix;
        public ColliderMeshGeometry Geometry = null!;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    private sealed class PendingMeshColliderRecord
    {
        public string Name = string.Empty;
        public string HierarchyPath = string.Empty;
        public int Layer;
        public bool EffectiveActive;
        public bool IsTrigger;
        public Matrix4x4 WorldMatrix;
        public AssetRefKey MeshRef;
        public long GameObjectPathId;
        public string SourceFileName = string.Empty;
    }

    private sealed class RawMaterialData
    {
        public string Name = string.Empty;
        public string UniqueId = string.Empty;
        public int CustomRenderQueue;
        public string[] ValidKeywords = Array.Empty<string>();
        public KeyValuePair<string, Color>[] Colors = Array.Empty<KeyValuePair<string, Color>>();
        public KeyValuePair<string, float>[] Floats = Array.Empty<KeyValuePair<string, float>>();
        public KeyValuePair<string, int>[] Ints = Array.Empty<KeyValuePair<string, int>>();
        public KeyValuePair<string, string>[] StringTags = Array.Empty<KeyValuePair<string, string>>();
        public List<(string SlotName, string TextureAssetId, System.Numerics.Vector4 UvScaleOffset, UnityTexEnv TexEnv)> TexEnvs = new();
        public AssetRefKey ShaderRef;
        public AssetRefKey ParentRef;
        public bool HasCutoutKeyword;
        public bool HasCutoutFloat;
        public bool PreserveAlphaHint;
    }

    private sealed class RawShaderData
    {
        public string Name = string.Empty;
        public string? MainTextureProperty;
        public bool HasCutoutTag;
        public bool HasTransparentTag;
        public bool ForwardPassIsBlend;
        public bool HasCullOff;
    }

    private sealed class MeshMetaRecord
    {
        public string Name = string.Empty;
        public int SubMeshCount;
        public (System.Numerics.Vector3 Min, System.Numerics.Vector3 Max)[] SubMeshBounds = Array.Empty<(System.Numerics.Vector3, System.Numerics.Vector3)>();
        public System.Numerics.Vector3 FullMin;
        public System.Numerics.Vector3 FullMax;
        public bool HasValidFullBounds;
    }

    /// <summary>
    /// Builds a complete metadata <see cref="Scene3DPreviewSnapshot"/> (zero retained Unity
    /// <see cref="Mesh"/>/<see cref="Texture2D"/>/<see cref="GameObject"/> objects and zero bundles added
    /// to <paramref name="mainAssetsManager"/>) by streaming scene, material, shader, and mesh headers
    /// one physical bundle at a time.
    /// </summary>
    public static Scene3DPreviewSnapshot? BuildLazySceneMetadataSnapshot(
        AssetsManager mainAssetsManager,
        LazySceneDescriptor? descriptor,
        IReadOnlyList<GameObject>? alreadyLoadedRoots,
        string sceneTitle,
        bool entireScene,
        long targetSubtreeGameObjectPathId,
        Func<string, string?> resolveDiskPathByFileName,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache = null,
        string? cacheFolder = null,
        string? cacheSignature = null,
        CancellationToken cancellationToken = default,
        Action<int, int, string>? progressCallback = null)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        ArgumentNullException.ThrowIfNull(shouldPreserveMaterialTextureAlpha);

        var pendingRenderers = new List<PendingRendererRecord>(512);
        var terrains = new List<Scene3DTerrainPlacement>();
        var pendingPrimitiveColliders = new List<PendingPrimitiveColliderRecord>(64);
        var pendingMeshColliders = new List<PendingMeshColliderRecord>(64);
        var collectedLights = new List<Scene3DLightInfo>(32);
        var collectedProbes = new List<Scene3DReflectionProbeInfo>(8);
        Scene3DEnvironmentInfo? environment = null;
        var lightmaps = new List<Scene3DLightmapEntry>();
        var stringPool = new Scene3DStringPool(512);
        int skippedLodCount = 0;
        int skippedAuxCount = 0;
        int unassignedMeshRenderers = 0;

        Scene3DAssetRef ResolveSceneAssetRef(SerializedFile? ownerSf, int fileId, long pathId)
        {
            if (ownerSf == null || pathId == 0)
            {
                return Scene3DAssetRef.Empty;
            }

            var key = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.UnknownType);
            if (!key.IsValid)
            {
                return Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerSf, fileId, pathId);
            }

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
            var effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName);
            if (key.OriginalPath != null)
                return new Scene3DAssetRef(effectiveFileName, key.PathId, stringPool.Intern(AssetHandle.BuildUniqueID(effectiveFileName, key.OriginalPath, key.PathId)));
            string uniqueId;
            if (mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(effectiveFileName, key.PathId, out _, out _, out var indexedUid, out var indexedOrigin)
                && !string.IsNullOrWhiteSpace(indexedUid))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                uniqueId = stringPool.Intern(indexedUid);
            }
            else
            {
                uniqueId = stringPool.Intern($"{effectiveFileName}#{key.PathId}");
            }

            return new Scene3DAssetRef(effectiveFileName, key.PathId, uniqueId);
        }

        ResolvedHdrpMaterialMetadata ResolveSceneMaterialMeta(SerializedFile? ownerSf, int fileId, long pathId)
        {
            if (ownerSf == null || pathId == 0)
            {
                return default;
            }

            var key = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.Material);
            if (!key.IsValid)
            {
                var fallbackRef = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerSf, fileId, pathId);
                string? fallbackPath = !string.IsNullOrWhiteSpace(fallbackRef.SourceFileName)
                    ? stringPool.InternNullable(resolveDiskPathByFileName(fallbackRef.SourceFileName))
                    : null;
                return new ResolvedHdrpMaterialMetadata(string.Empty, stringPool.Intern(fallbackRef.SourceFileName), fallbackPath, fallbackRef.PathId);
            }

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
            var effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName);
            string materialName = string.Empty;
            string? originalPath = stringPool.InternNullable(key.OriginalPath);

            if (originalPath != null)
            {
                string id = AssetHandle.BuildUniqueID(effectiveFileName, originalPath, key.PathId);
                if (mainAssetsManager.ProjectIndex?.GetHandle(id) is { Type: ClassIDType.Material } handle
                    && !string.IsNullOrWhiteSpace(handle.Name))
                {
                    materialName = stringPool.Intern(handle.Name.Trim());
                }
            }
            else if (mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(
                effectiveFileName,
                key.PathId,
                out int arenaIndex,
                out var indexedType,
                out _,
                out var indexedOrigin))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                if (!string.IsNullOrWhiteSpace(indexedOrigin.OriginalPath))
                {
                    originalPath = stringPool.InternNullable(indexedOrigin.OriginalPath);
                }
                if (indexedType is ClassIDType.Material or ClassIDType.UnknownType)
                {
                    string indexedName = mainAssetsManager.ProjectIndex?.Arena?.GetName(arenaIndex) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(indexedName))
                    {
                        materialName = stringPool.Intern(indexedName.Trim());
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(originalPath) && !string.IsNullOrWhiteSpace(effectiveFileName))
            {
                originalPath = stringPool.InternNullable(resolveDiskPathByFileName(effectiveFileName));
            }

            return new ResolvedHdrpMaterialMetadata(materialName, effectiveFileName, originalPath, key.PathId);
        }

        // =====================================================================
        // PASS 1: Scene Graph Only (1 scene file, serializedFilesOnly: true -> ZERO .resS read!)
        // =====================================================================
        progressCallback?.Invoke(8, 100, $"Reading scene graph '{sceneTitle}'...");

        if (alreadyLoadedRoots != null && alreadyLoadedRoots.Count > 0)
        {
            var loadedSceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < alreadyLoadedRoots.Count; i++)
            {
                if (alreadyLoadedRoots[i]?.assetsFile != null)
                {
                    loadedSceneFiles.Add(alreadyLoadedRoots[i].assetsFile);
                }
            }

            ExtractSceneGraphFromRoots(
                alreadyLoadedRoots,
                mainAssetsManager,
                pendingRenderers,
                terrains,
                pendingPrimitiveColliders,
                pendingMeshColliders,
                collectedLights,
                collectedProbes,
                ResolveSceneAssetRef,
                loadedSceneFiles,
                resolveDiskPathByFileName,
                stringPool,
                ref skippedLodCount,
                ref skippedAuxCount,
                ref unassignedMeshRenderers,
                cancellationToken);

            Scene3DSceneBuilder.ExtractSceneEnvironmentAndLightmaps(
                loadedSceneFiles,
                ResolveSceneAssetRef,
                collectedLights,
                out environment,
                out lightmaps,
                resolveDiskPathByFileName,
                mainAssetsManager.TypeTreeStore,
                cancellationToken,
                collectedProbes,
                ResolveSceneMaterialMeta);
        }
        else if (descriptor != null)
        {
            var sceneDiskPath = ResolveExistingDiskPath(descriptor.OriginalPath)
                ?? resolveDiskPathByFileName(descriptor.SerializedFileName);
            if (string.IsNullOrWhiteSpace(sceneDiskPath) || !File.Exists(sceneDiskPath))
            {
                return null;
            }

            using var sceneScope = Scene3DEphemeralBundleReader.Open(
                sceneDiskPath,
                projectRoot: mainAssetsManager.ProjectRoot,
                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                serializedFilesOnly: true,
                lazyBlockDecompression: false);
            if (sceneScope == null || sceneScope.SerializedFiles.Count == 0)
            {
                return null;
            }

            var sceneGraphTypes = CreateWaveASceneGraphTypes();

            var preferredSf = sceneScope.FindSerializedFile(descriptor.SerializedFileName);
            var targetFiles = SelectTargetSceneFiles(sceneScope.SerializedFiles, preferredSf);

            var roots = new List<GameObject>(128);
            var materializedFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
            for (int f = 0; f < targetFiles.Count; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sf = targetFiles[f];
                sceneScope.MaterializeTypes(sf, sceneGraphTypes, cancellationToken);
                materializedFiles.Add(sf);

                if (!entireScene && targetSubtreeGameObjectPathId != 0)
                {
                    if (sf.TryGetObject(targetSubtreeGameObjectPathId, out var targetObj) && targetObj is GameObject targetGo)
                    {
                        SceneGlbExportService.EnsureGameObjectComponentsLinked(targetGo);
                        roots.Add(targetGo);
                        break;
                    }
                }
                else
                {
                    var sfRoots = SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true);
                    roots.AddRange(sfRoots);
                }
            }

            if (roots.Count > 0)
            {
                ExtractSceneGraphFromRoots(
                    roots,
                    mainAssetsManager,
                    pendingRenderers,
                    terrains,
                    pendingPrimitiveColliders,
                    pendingMeshColliders,
                    collectedLights,
                    collectedProbes,
                    ResolveSceneAssetRef,
                    materializedFiles,
                    resolveDiskPathByFileName,
                    stringPool,
                    ref skippedLodCount,
                    ref skippedAuxCount,
                    ref unassignedMeshRenderers,
                    cancellationToken);
            }

            // Extract singleton RenderSettings + LightmapSettings BEFORE sceneScope.Dispose()!
            Scene3DSceneBuilder.ExtractSceneEnvironmentAndLightmaps(
                materializedFiles,
                ResolveSceneAssetRef,
                collectedLights,
                out environment,
                out lightmaps,
                resolveDiskPathByFileName,
                mainAssetsManager.TypeTreeStore,
                cancellationToken,
                collectedProbes,
                ResolveSceneMaterialMeta);
            // sceneScope.Dispose() runs right here — freeing all 36,850+ Unity GameObjects, Transforms & Lights BEFORE Pass 2!
        }

        if (terrains.Count == 0 && pendingRenderers.Count == 0 && pendingPrimitiveColliders.Count == 0 && pendingMeshColliders.Count == 0)
        {
            return new Scene3DPreviewSnapshot
            {
                SceneTitle = sceneTitle,
                SkippedLodRendererCount = skippedLodCount,
                SkippedAuxiliaryRendererCount = skippedAuxCount,
                UnassignedMeshRendererCount = unassignedMeshRenderers,
                SceneLights = Scene3DSceneBuilder.FinalizeSceneLights(collectedLights, environment),
                Environment = environment,
                Lightmaps = lightmaps,
                ReflectionProbes = collectedProbes
            };
        }

        // =====================================================================
        // PASS 2: Referenced Materials & Shaders Only (1 bundle at a time, serializedFilesOnly: true)
        // =====================================================================
        var referencedMatKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        foreach (var tile in terrains)
            if (tile.Material.IsValid) referencedMatKeys.Add(tile.Material);
        for (int i = 0; i < pendingRenderers.Count; i++)
        {
            var mats = pendingRenderers[i].MaterialRefs;
            for (int m = 0; m < mats.Length; m++)
            {
                if (mats[m].IsValid)
                {
                    referencedMatKeys.Add(mats[m]);
                }
            }
        }

        progressCallback?.Invoke(25, 100, $"Reading {referencedMatKeys.Count:N0} referenced material(s) (streaming 1 bundle at a time)...");
        var resolvedSurfaces = ResolveMaterialsEphemerally(
            mainAssetsManager,
            referencedMatKeys,
            resolveDiskPathByFileName,
            shouldPreserveMaterialTextureAlpha,
            sqliteCache,
            cacheFolder,
            cacheSignature,
            cancellationToken,
            progressCallback);

        // =====================================================================
        // PASS 3: Referenced Mesh Metadata & Bounds (1 bundle at a time; headers-only unless collider/missing AABB)
        // =====================================================================
        var referencedMeshKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        var meshColliderKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        for (int i = 0; i < pendingRenderers.Count; i++)
        {
            if (pendingRenderers[i].MeshRef.IsValid)
            {
                referencedMeshKeys.Add(pendingRenderers[i].MeshRef);
            }
        }
        for (int i = 0; i < pendingMeshColliders.Count; i++)
        {
            if (pendingMeshColliders[i].MeshRef.IsValid)
            {
                referencedMeshKeys.Add(pendingMeshColliders[i].MeshRef);
                meshColliderKeys.Add(pendingMeshColliders[i].MeshRef);
            }
        }

        progressCallback?.Invoke(55, 100, $"Reading metadata for {referencedMeshKeys.Count:N0} unique mesh(es) (1 bundle at a time)...");
        ResolveMeshMetadataAndCollidersEphemerally(
            mainAssetsManager,
            referencedMeshKeys,
            meshColliderKeys,
            resolveDiskPathByFileName,
            out var meshMetaByKey,
            out var meshColliderGeomByKey,
            cancellationToken,
            progressCallback);

        // =====================================================================
        // PASS 4: Assemble zero-retention Scene3DPreviewSnapshot
        // =====================================================================
        progressCallback?.Invoke(88, 100, $"Assembling {pendingRenderers.Count:N0} scene instance(s)...");
        return AssembleSnapshotFromResolvedRecords(
            mainAssetsManager,
            sceneTitle,
            pendingRenderers,
            terrains,
            resolveDiskPathByFileName,
            pendingPrimitiveColliders,
            pendingMeshColliders,
            collectedLights,
            collectedProbes,
            environment,
            lightmaps,
            resolvedSurfaces,
            meshMetaByKey,
            meshColliderGeomByKey,
            stringPool,
            skippedLodCount,
            skippedAuxCount,
            unassignedMeshRenderers,
            cancellationToken);
    }

    internal static HashSet<ClassIDType> CreateWaveASceneGraphTypes()
    {
        var sceneGraphTypes = SceneHierarchyBuilderService.GetFastSceneHierarchyObjectTypes();
        sceneGraphTypes.Add(ClassIDType.LODGroup);
        sceneGraphTypes.Add(ClassIDType.Light);
        sceneGraphTypes.Add(ClassIDType.RenderSettings);
        sceneGraphTypes.Add(ClassIDType.LightmapSettings);
        sceneGraphTypes.Add(ClassIDType.ReflectionProbe);
        sceneGraphTypes.Add(ClassIDType.Sprite);
        sceneGraphTypes.Add(ClassIDType.BoxCollider);
        sceneGraphTypes.Add(ClassIDType.SphereCollider);
        sceneGraphTypes.Add(ClassIDType.CapsuleCollider);
        sceneGraphTypes.Add(ClassIDType.MeshCollider);
        return sceneGraphTypes;
    }

    /// <summary>
    /// Streams compact right-handed GPU-ready mesh geometry for a <see cref="Scene3DPreviewSnapshot"/>
    /// one physical bundle at a time using <see cref="UnityFsBlockStream"/> lazy block decompression,
    /// discarding each <see cref="Mesh"/> and bundle immediately after packing and bounding queued CPU bytes.
    /// </summary>
    public static Scene3DMeshStreamStats StreamUniqueMeshesToGpu(
        AssetsManager mainAssetsManager,
        Scene3DPreviewSnapshot snapshot,
        Func<string, string?> resolveDiskPathByFileName,
        Action<IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>> onMeshBatch,
        Func<long>? getPendingUploadBytes = null,
        Action<int, int>? onProgress = null,
        long maxPendingUploadBytes = DefaultMaxPendingMeshUploadBytes,
        CancellationToken cancellationToken = default,
        Func<int, bool>? meshIndexFilter = null)
    {
        ArgumentNullException.ThrowIfNull(mainAssetsManager);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(resolveDiskPathByFileName);
        ArgumentNullException.ThrowIfNull(onMeshBatch);

        var uniqueMeshes = snapshot.UniqueMeshes;
        var byDiskPath = new Dictionary<string, List<Scene3DUniqueMesh>>(StringComparer.OrdinalIgnoreCase);
        var inMemoryFallback = new List<Scene3DUniqueMesh>();
        int totalToStream = 0;

        for (int i = 0; i < uniqueMeshes.Count; i++)
        {
            var um = uniqueMeshes[i];
            if (um == null || um.ColliderGeometry != null || um.PreparedGeometry != null || um.MeshPathId == 0)
            {
                continue;
            }

            if (meshIndexFilter != null && !meshIndexFilter(um.MeshIndex))
            {
                continue;
            }

            totalToStream++;
            var diskPath = um.MeshOriginalPath ?? (!string.IsNullOrWhiteSpace(um.MeshSourceFileName)
                ? resolveDiskPathByFileName(um.MeshSourceFileName)
                : null);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!byDiskPath.TryGetValue(diskPath, out var list))
                {
                    list = new List<Scene3DUniqueMesh>(8);
                    byDiskPath[diskPath] = list;
                }
                list.Add(um);
            }
            else
            {
                inMemoryFallback.Add(um);
            }
        }

        if (totalToStream == 0)
        {
            return new Scene3DMeshStreamStats(0, 0, 0, 0, 0);
        }

        var pendingBatch = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(DefaultMeshStreamBatchSize);
        long pendingBatchBytes = 0;
        long lastFlushTimestamp = Stopwatch.GetTimestamp();
        int streamedCount = 0;
        int openedBundleCount = 0;
        int lazyBlockBundleCount = 0;
        long lazyBlockReads = 0;
        long lazyDecompressedBytes = 0;

        void WaitForBackpressure()
        {
            if (getPendingUploadBytes == null || maxPendingUploadBytes <= 0)
            {
                return;
            }

            int waits = 0;
            while (!cancellationToken.IsCancellationRequested
                && getPendingUploadBytes() >= maxPendingUploadBytes
                && waits++ < 250)
            {
                Thread.Sleep(10);
            }
        }

        void FlushBatch(bool force)
        {
            if (pendingBatch.Count == 0)
            {
                return;
            }

            int targetBatchSize = ResolveAdaptiveMeshStreamBatchSize(streamedCount - pendingBatch.Count);
            double elapsedSinceLastFlushMs = (Stopwatch.GetTimestamp() - lastFlushTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (!force
                && pendingBatch.Count < targetBatchSize
                && pendingBatchBytes < DefaultMeshStreamBatchBytes
                && elapsedSinceLastFlushMs < MaxMeshStreamBatchDelayMs)
            {
                return;
            }

            WaitForBackpressure();
            cancellationToken.ThrowIfCancellationRequested();

            var batchCopy = pendingBatch.ToArray();
            pendingBatch.Clear();
            pendingBatchBytes = 0;
            lastFlushTimestamp = Stopwatch.GetTimestamp();
            onMeshBatch(batchCopy);
            onProgress?.Invoke(streamedCount, totalToStream);
        }

        foreach (var bundleGroup in byDiskPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var diskPath = bundleGroup.Key;
            var entries = bundleGroup.Value;

            using var scope = Scene3DEphemeralBundleReader.Open(
                diskPath,
                projectRoot: mainAssetsManager.ProjectRoot,
                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                serializedFilesOnly: false,
                lazyBlockDecompression: true);
            if (scope == null)
            {
                continue;
            }

            openedBundleCount++;
            if (scope.UsedLazyBlockDecompression)
            {
                lazyBlockBundleCount++;
            }

            // Group slices by (SourceFileName, PathId) so static-batched multi-submesh Meshes are processed ONCE!
            var byMeshKey = new Dictionary<AssetRefKey, List<Scene3DUniqueMesh>>(AssetRefKeyComparer.Instance);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var key = new AssetRefKey(entry.MeshSourceFileName, entry.MeshPathId);
                if (!byMeshKey.TryGetValue(key, out var sliceList))
                {
                    sliceList = new List<Scene3DUniqueMesh>(2);
                    byMeshKey[key] = sliceList;
                }
                sliceList.Add(entry);
            }

            foreach (var meshKvp in byMeshKey)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slices = meshKvp.Value;
                if (slices[0].TerrainPatch.HasValue)
                {
                    var data = scope.MaterializeObject<TerrainData>(meshKvp.Key.FileName, meshKvp.Key.PathId)
                        ?? throw new InvalidDataException($"Cannot read TerrainData '{meshKvp.Key.FileName}#{meshKvp.Key.PathId}'.");
                    foreach (var entry in slices)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Queue(entry, Scene3DTerrainGeometry.Build(data, entry.TerrainPatch!.Value));
                    }
                    continue;
                }
                // cacheInSerializedFile: false -> Mesh becomes GC-eligible immediately after packing its slices!
                var mesh = scope.MaterializeObject<Mesh>(meshKvp.Key.FileName, meshKvp.Key.PathId, cacheInSerializedFile: false);
                if (mesh == null)
                {
                    continue;
                }

                for (int s = 0; s < slices.Count; s++)
                {
                    var um = slices[s];
                    var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, um.FirstSubMesh, um.SubMeshCount);
                    Queue(um, payload);
                }
            }

            lazyBlockReads += scope.LazyDecompressedBlockReadCount;
            lazyDecompressedBytes += scope.TotalLazyDecompressedBytes;
            FlushBatch(force: false);
            // scope.Dispose() releases UnityFsBlockStream + pooled buffers + file handles right here!
        }

        // In-memory fallback (for already-loaded non-disk serialized files, e.g., unit tests or memory streams)
        for (int i = 0; i < inMemoryFallback.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var um = inMemoryFallback[i];
            if (um.TerrainPatch is { } patch)
            {
                var data = um.SourceTerrain;
                if (data == null && mainAssetsManager.TryFindSerializedFile(um.MeshSourceFileName, um.MeshOriginalPath, out var file)
                    && file.TryGetObject(um.MeshPathId, out var asset)) data = asset as TerrainData;
                if (data == null) throw new InvalidDataException($"Cannot read TerrainData '{um.MeshSourceFileName}#{um.MeshPathId}'.");
                Queue(um, Scene3DTerrainGeometry.Build(data, patch));
                continue;
            }
            Mesh? mesh = um.SourceMesh;
            if (mesh == null
                && !string.IsNullOrWhiteSpace(um.MeshSourceFileName)
                && mainAssetsManager.TryFindSerializedFile(um.MeshSourceFileName, um.MeshOriginalPath, out var sf)
                && sf != null)
            {
                if (sf.TryGetObject(um.MeshPathId, out var existingObj) && existingObj is Mesh existingMesh)
                {
                    mesh = existingMesh;
                }
                else if (sf.reader != null && sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(um.MeshPathId, out var info))
                {
                    using var localReader = sf.reader.Clone();
                    var objReader = new ObjectReader(localReader, sf, info);
                    mesh = AssetsManager.CreateObjectFromReader(objReader) as Mesh;
                }
            }

            if (mesh == null)
            {
                continue;
            }

            var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh, um.FirstSubMesh, um.SubMeshCount);
            Queue(um, payload);
        }

        FlushBatch(force: true);
        return new Scene3DMeshStreamStats(
            streamedCount,
            openedBundleCount,
            lazyBlockBundleCount,
            lazyBlockReads,
            lazyDecompressedBytes);

        void Queue(Scene3DUniqueMesh mesh, Scene3DMeshGeometryPayload payload)
        {
            if (!payload.IsValid) return;
            pendingBatch.Add((mesh.MeshIndex, payload));
            pendingBatchBytes += payload.EstimatedCpuBytes;
            streamedCount++;
            FlushBatch(force: false);
        }
    }

    private static void ExtractSceneGraphFromRoots(
        IReadOnlyList<GameObject> roots,
        AssetsManager mainAssetsManager,
        List<PendingRendererRecord> pendingRenderers,
        List<Scene3DTerrainPlacement> terrains,
        List<PendingPrimitiveColliderRecord> pendingPrimitiveColliders,
        List<PendingMeshColliderRecord> pendingMeshColliders,
        List<Scene3DLightInfo> collectedLights,
        List<Scene3DReflectionProbeInfo> collectedProbes,
        Func<SerializedFile?, int, long, Scene3DAssetRef> resolveAssetRef,
        HashSet<SerializedFile> discoveredSceneFiles,
        Func<string, string?> resolveDiskPathByFileName,
        Scene3DStringPool stringPool,
        ref int skippedLodCount,
        ref int skippedAuxCount,
        ref int unassignedMeshRenderers,
        CancellationToken cancellationToken)
    {
        var collected = new List<GameObject>(Math.Max(roots.Count * 8, 64));
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObject>(Math.Max(roots.Count, 64));
        bool hasAnyLodGroup = false;
        var seenFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);

        for (int i = roots.Count - 1; i >= 0; i--)
        {
            var r = roots[i];
            if (r != null && visited.Add(r))
            {
                stack.Push(r);
            }
        }

        while (stack.Count > 0)
        {
            if ((collected.Count & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var go = stack.Pop();
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);
            collected.Add(go);

            if (go.assetsFile != null)
            {
                discoveredSceneFiles.Add(go.assetsFile);
                if (!hasAnyLodGroup && seenFiles.Add(go.assetsFile))
                {
                    var sf = go.assetsFile;
                    if (sf.Objects != null)
                    {
                        for (int oi = 0; oi < sf.Objects.Count; oi++)
                        {
                            if (sf.Objects[oi] is LODGroup)
                            {
                                hasAnyLodGroup = true;
                                break;
                            }
                        }
                    }
                }
            }

            var transform = Scene3DSceneBuilder.ResolveTransform(go);
            if (transform?.m_Children == null) continue;
            for (int c = transform.m_Children.Length - 1; c >= 0; c--)
            {
                if (transform.m_Children[c].TryGet(out var childTr)
                    && childTr?.m_GameObject != null
                    && childTr.m_GameObject.TryGet(out var childGo)
                    && childGo != null
                    && visited.Add(childGo))
                {
                    stack.Push(childGo);
                }
            }
        }

        var spriteRefs = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        for (int i = 0; i < collected.Count; i++)
        {
            var spriteRenderer = collected[i]?.m_SpriteRenderer;
            if (spriteRenderer?.m_Sprite == null || spriteRenderer.m_Sprite.IsNull)
            {
                continue;
            }

            if (!spriteRenderer.m_Sprite.TryGet(out var loadedSprite)
                || loadedSprite == null)
            {
                var spriteRef = ResolvePPtrRef(
                    spriteRenderer.assetsFile,
                    spriteRenderer.m_Sprite.m_FileID,
                    spriteRenderer.m_Sprite.m_PathID,
                    mainAssetsManager,
                    ClassIDType.Sprite);
                if (spriteRef.IsValid)
                {
                    spriteRefs.Add(spriteRef);
                }
            }
        }

        var spritesByRef = ResolveSpritesEphemerally(
            mainAssetsManager,
            spriteRefs,
            resolveDiskPathByFileName,
            cancellationToken);

        var lodExclusions = hasAnyLodGroup
            ? ModelConverter.ComputeLodGroupExclusions(roots, targetLodLevel: 0, includeInactive: true)
            : null;

        var worldMatrixCache = new Dictionary<Transform, Matrix4x4>(Math.Max(64, collected.Count / 2), ReferenceEqualityComparer.Instance);
        var hierarchyPathCache = new Dictionary<Transform, string>(Math.Max(64, collected.Count / 3), ReferenceEqualityComparer.Instance);
        var activeHierarchyCache = new Dictionary<Transform, bool>(Math.Max(64, collected.Count / 2), ReferenceEqualityComparer.Instance);
        var visitingScratch = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
        var pptrCache = new Dictionary<PPtrCacheKey, AssetRefKey>(256);
        var singleMaterialArrayCache = new Dictionary<AssetRefKey, AssetRefKey[]>(64, AssetRefKeyComparer.Instance);

        AssetRefKey ResolvePPtrCached(SerializedFile? ownerSf, int fileId, long pathId, ClassIDType expectedType)
        {
            if (ownerSf == null || pathId == 0)
            {
                return default;
            }

            var cacheKey = new PPtrCacheKey(ownerSf, fileId, pathId, expectedType);
            if (pptrCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var resolved = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, expectedType);
            if (resolved.IsValid)
            {
                resolved = new AssetRefKey(
                    stringPool.Intern(resolved.FileName),
                    resolved.PathId,
                    stringPool.InternNullable(resolved.OriginalPath));
            }

            pptrCache[cacheKey] = resolved;
            return resolved;
        }

        for (int idx = 0; idx < collected.Count; idx++)
        {
            if ((idx & 511) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var go = collected[idx];
            if (go == null) continue;

            Renderer? renderer = go.m_MeshRenderer as Renderer
                ?? (Renderer?)go.m_SkinnedMeshRenderer
                ?? go.m_SpriteRenderer;
            var components = go.m_Components;
            bool hasMultiComponents = components is { Length: > 1 };
            bool hasNonTransformSingleComponent = components is { Length: 1 }
                && (go.m_Transform == null || components[0].m_PathID != go.m_Transform.m_PathID);
            if (renderer == null && !hasMultiComponents && !hasNonTransformSingleComponent)
            {
                continue;
            }

            if (renderer == null && components != null)
            {
                var goFile = go.assetsFile;
                for (int c = 0; c < components.Length; c++)
                {
                    var compPtr = components[c];
                    if (compPtr.TryGet(out var comp) && comp is Renderer r)
                    {
                        renderer = r;
                        break;
                    }

                    if (compPtr.m_FileID == 0
                        && goFile?.ObjectInfoDic != null
                        && goFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                        && compInfo != null
                        && compInfo.classID == (int)ClassIDType.ParticleSystemRenderer)
                    {
                        skippedAuxCount++;
                    }
                }
            }

            List<Component>? colliders = null;
            List<Light>? lights = null;
            List<ReflectionProbe>? probes = null;
            Terrain? terrain = null;
            if (components != null && (hasMultiComponents || hasNonTransformSingleComponent))
            {
                for (int c = 0; c < components.Length; c++)
                {
                    if (!components[c].TryGet(out var comp)) continue;
                    if (comp is Terrain { m_DrawHeightmap: true, IsTruncated: false } tile) terrain = tile;
                    if (comp.type is ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider)
                    {
                        colliders ??= new List<Component>(2);
                        colliders.Add(comp);
                    }
                    else if (comp is Light lightComp)
                    {
                        lights ??= new List<Light>(1);
                        lights.Add(lightComp);
                    }
                    else if (comp is ReflectionProbe probeComp)
                    {
                        probes ??= new List<ReflectionProbe>(1);
                        probes.Add(probeComp);
                    }
                }
            }

            if (renderer == null && colliders == null && lights == null && probes == null && terrain == null)
            {
                continue;
            }

            var transform = Scene3DSceneBuilder.ResolveTransform(go);
            Matrix4x4 world = transform != null
                ? Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(Scene3DSceneBuilder.ResolveWorldMatrix(transform, worldMatrixCache, visitingScratch))
                : Matrix4x4.Identity;
            string path = stringPool.Intern(transform != null ? Scene3DSceneBuilder.ResolveHierarchyPath(transform, hierarchyPathCache, visitingScratch) : (go.m_Name ?? "GameObject"));
            bool effectiveActive = transform != null ? Scene3DSceneBuilder.ResolveEffectiveActive(go, transform, activeHierarchyCache) : go.m_IsActive;
            int layer = Math.Clamp(go.m_Layer, 0, 31);
            string sourceFile = stringPool.Intern(go.assetsFile?.fileName);
            string internedGoName = stringPool.Intern(go.m_Name);
            if (terrain != null && !terrain.m_TerrainData.IsNull)
                terrains.Add(Scene3DTerrainPlacement.Read(terrain, go, path, effectiveActive, world, mainAssetsManager));

            if (lights != null)
            {
                for (int li = 0; li < lights.Count; li++)
                {
                    collectedLights.Add(Scene3DSceneBuilder.ExtractLightInfo(lights[li], go.m_Name, world, effectiveActive));
                }
            }

            if (probes != null)
            {
                for (int pi = 0; pi < probes.Count; pi++)
                {
                    collectedProbes.Add(Scene3DSceneBuilder.ExtractReflectionProbeInfo(probes[pi], go.m_Name, world, effectiveActive, resolveAssetRef, transform));
                }
            }

            if (renderer is SpriteRenderer spriteRenderer)
            {
                if (Scene3DSceneBuilder.HasUnassignedMesh(go, renderer))
                {
                    unassignedMeshRenderers++;
                }
                else if (lodExclusions != null && lodExclusions.IsExcluded(renderer))
                {
                    skippedLodCount++;
                }
                else
                {
                    Sprite? sprite = null;
                    if (!spriteRenderer.m_Sprite.TryGet(out sprite) || sprite == null)
                    {
                        var spriteRef = ResolvePPtrRef(
                            spriteRenderer.assetsFile,
                            spriteRenderer.m_Sprite.m_FileID,
                            spriteRenderer.m_Sprite.m_PathID,
                            mainAssetsManager,
                            ClassIDType.Sprite);
                        spritesByRef.TryGetValue(spriteRef, out sprite);
                    }

                    if (sprite == null)
                    {
                        continue;
                    }

                    Texture2D? spriteTexture = null;
                    string spriteTextureId = string.Empty;
                    var texturePtr = sprite.m_RD.texture;
                    if (texturePtr != null && !texturePtr.IsNull)
                    {
                        if (texturePtr.TryGet(out var resolvedTexture) && resolvedTexture != null)
                        {
                            spriteTexture = resolvedTexture;
                            spriteTextureId = AssetHandle.BuildUniqueID(resolvedTexture.assetsFile, resolvedTexture.m_PathID);
                        }
                        else
                        {
                            spriteTextureId = Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(
                                sprite.assetsFile,
                                texturePtr.m_FileID,
                                texturePtr.m_PathID).AssetUniqueId;
                        }
                    }

                    var spriteGeometry = Scene3DMeshGeometryBuilder.BuildFromSprite(
                        sprite,
                        spriteTexture,
                        spriteRenderer.m_FlipX,
                        spriteRenderer.m_FlipY);
                    if (spriteGeometry.IsValid)
                    {
                        pendingRenderers.Add(new PendingRendererRecord
                        {
                            Name = go.m_Name ?? string.Empty,
                            HierarchyPath = path,
                            Layer = layer,
                            EffectiveActive = effectiveActive,
                            RendererEnabled = spriteRenderer.m_Enabled,
                            WorldMatrix = world,
                            IsSprite = true,
                            SpriteGeometry = spriteGeometry,
                            SpriteTextureAssetId = spriteTextureId,
                            SpriteTint = new System.Numerics.Vector4(
                                float.IsFinite(spriteRenderer.m_Color.R) ? Math.Clamp(spriteRenderer.m_Color.R, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.G) ? Math.Clamp(spriteRenderer.m_Color.G, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.B) ? Math.Clamp(spriteRenderer.m_Color.B, 0f, 1f) : 1f,
                                float.IsFinite(spriteRenderer.m_Color.A) ? Math.Clamp(spriteRenderer.m_Color.A, 0f, 1f) : 1f),
                            CastShadows = spriteRenderer.m_CastShadows,
                            ReceiveShadows = spriteRenderer.m_ReceiveShadows,
                            LightmapIndex = spriteRenderer.m_LightmapIndex == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndex,
                            LightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffset),
                            DynamicLightmapIndex = spriteRenderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : spriteRenderer.m_LightmapIndexDynamic,
                            DynamicLightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(spriteRenderer.m_LightmapTilingOffsetDynamic),
                            ReflectionProbeUsage = spriteRenderer.m_ReflectionProbeUsage,
                            LightProbeUsage = spriteRenderer.m_LightProbeUsage,
                            RenderingLayerMask = spriteRenderer.m_RenderingLayerMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                    }
                }
            }
            else if (renderer != null)
            {
                if (Scene3DSceneBuilder.HasUnassignedMesh(go, renderer))
                {
                    unassignedMeshRenderers++;
                }
                else if (lodExclusions != null && lodExclusions.IsExcluded(renderer))
                {
                    skippedLodCount++;
                }
                else
                {
                    var meshRef = ResolveRendererMeshRefCached(go, renderer, ResolvePPtrCached);
                    if (meshRef.IsValid)
                    {
                        var matRefs = ResolveRendererMaterialRefsCached(renderer, ResolvePPtrCached, singleMaterialArrayCache);
                        bool isStaticBatched = false;
                        int firstSub = 0;
                        int subCount = 0;
                        uint[]? subsetIndices = null;
                        if (renderer.m_StaticBatchInfo is { subMeshCount: > 0 } sbi)
                        {
                            firstSub = sbi.firstSubMesh;
                            subCount = sbi.subMeshCount;
                            isStaticBatched = true;
                        }
                        else if (renderer.m_SubsetIndices is { Length: > 0 } subsets)
                        {
                            subsetIndices = subsets;
                            isStaticBatched = true;
                        }

                        pendingRenderers.Add(new PendingRendererRecord
                        {
                            Name = internedGoName,
                            HierarchyPath = path,
                            Layer = layer,
                            EffectiveActive = effectiveActive,
                            RendererEnabled = renderer.m_Enabled,
                            WorldMatrix = isStaticBatched ? Matrix4x4.Identity : world,
                            IsStaticBatched = isStaticBatched,
                            StaticBatchFirstSubMesh = firstSub,
                            StaticBatchSubMeshCount = subCount,
                            SubsetIndices = subsetIndices,
                            MeshRef = meshRef,
                            MaterialRefs = matRefs,
                            CastShadows = renderer.m_CastShadows,
                            ReceiveShadows = renderer.m_ReceiveShadows,
                            LightmapIndex = renderer.m_LightmapIndex == 0xFFFF ? -1 : renderer.m_LightmapIndex,
                            LightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffset),
                            DynamicLightmapIndex = renderer.m_LightmapIndexDynamic == 0xFFFF ? -1 : renderer.m_LightmapIndexDynamic,
                            DynamicLightmapScaleOffset = Scene3DSceneBuilder.SanitizeLightmapScaleOffset(renderer.m_LightmapTilingOffsetDynamic),
                            ReflectionProbeUsage = renderer.m_ReflectionProbeUsage,
                            LightProbeUsage = renderer.m_LightProbeUsage,
                            RenderingLayerMask = renderer.m_RenderingLayerMask,
                            GameObjectPathId = go.m_PathID,
                            SourceFileName = sourceFile
                        });
                    }
                }
            }

            if (colliders != null)
            {
                for (int ci = 0; ci < colliders.Count; ci++)
                {
                    var comp = colliders[ci];
                    if (comp.type == ClassIDType.MeshCollider)
                    {
                        if (ColliderMeshConverter.TryExtractColliderProperties(comp, null, out var props)
                            && props.Kind == ColliderKind.Mesh
                            && props.MeshPathId != 0)
                        {
                            var colMeshRef = ResolvePPtrCached(comp.assetsFile, props.MeshFileId, props.MeshPathId, ClassIDType.Mesh);
                            if (colMeshRef.IsValid)
                            {
                                pendingMeshColliders.Add(new PendingMeshColliderRecord
                                {
                                    Name = internedGoName,
                                    HierarchyPath = path,
                                    Layer = layer,
                                    EffectiveActive = effectiveActive,
                                    IsTrigger = props.IsTrigger,
                                    WorldMatrix = world,
                                    MeshRef = colMeshRef,
                                    GameObjectPathId = go.m_PathID,
                                    SourceFileName = sourceFile
                                });
                            }
                        }
                    }
                    else
                    {
                        var colGeom = ColliderMeshConverter.TryBuildColliderMesh(comp, go.m_Name ?? string.Empty);
                        if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                        {
                            pendingPrimitiveColliders.Add(new PendingPrimitiveColliderRecord
                            {
                                Name = go.m_Name ?? string.Empty,
                                HierarchyPath = path,
                                Layer = layer,
                                EffectiveActive = effectiveActive,
                                WorldMatrix = world,
                                Geometry = colGeom,
                                GameObjectPathId = go.m_PathID,
                                SourceFileName = sourceFile
                            });
                        }
                    }
                }
            }
        }
    }

    private static Dictionary<AssetRefKey, Scene3DResolvedSurface> ResolveMaterialsEphemerally(
        AssetsManager mainAssetsManager,
        HashSet<AssetRefKey> rootMaterialKeys,
        Func<string, string?> resolveDiskPathByFileName,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature,
        CancellationToken cancellationToken,
        Action<int, int, string>? progressCallback)
    {
        var resolvedSurfaces = new Dictionary<AssetRefKey, Scene3DResolvedSurface>(rootMaterialKeys.Count, AssetRefKeyComparer.Instance);
        if (rootMaterialKeys.Count == 0)
        {
            return resolvedSurfaces;
        }

        var rawMaterials = new Dictionary<AssetRefKey, RawMaterialData>(rootMaterialKeys.Count, AssetRefKeyComparer.Instance);
        var frontier = new HashSet<AssetRefKey>(rootMaterialKeys, AssetRefKeyComparer.Instance);
        var attempted = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);

        // Wave A: read referenced Materials + m_Parent Material Variant chains (up to depth 8), 1 bundle at a time (serializedFilesOnly: true)
        for (int depth = 0; depth < 8 && frontier.Count > 0; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nextFrontier = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
            var byDiskPath = new Dictionary<string, List<AssetRefKey>>(StringComparer.OrdinalIgnoreCase);
            var noDiskKeys = new List<AssetRefKey>();

            foreach (var key in frontier)
            {
                if (!attempted.Add(key)) continue;
                var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    if (!byDiskPath.TryGetValue(diskPath, out var list))
                    {
                        list = new List<AssetRefKey>(4);
                        byDiskPath[diskPath] = list;
                    }
                    list.Add(key);
                }
                else
                {
                    noDiskKeys.Add(key);
                }
            }

            int bundleIdx = 0;
            foreach (var group in byDiskPath)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bundleIdx++;
                if (depth == 0 && (bundleIdx & 7) == 0 && byDiskPath.Count > 0)
                {
                    progressCallback?.Invoke(26 + (int)(18.0 * bundleIdx / byDiskPath.Count), 100,
                        $"Reading material bundles ({bundleIdx}/{byDiskPath.Count})...");
                }

                using var scope = Scene3DEphemeralBundleReader.Open(
                    group.Key,
                    projectRoot: mainAssetsManager.ProjectRoot,
                    specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                    externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: false);
                if (scope == null)
                {
                    continue;
                }

                var keys = group.Value;
                for (int i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    var mat = scope.MaterializeObject<Material>(key.FileName, key.PathId, cacheInSerializedFile: false);
                    if (mat == null) continue;

                    var raw = ExtractRawMaterialData(mat, mainAssetsManager, shouldPreserveMaterialTextureAlpha);
                    rawMaterials[key] = raw;
                    if (raw.ParentRef.IsValid && !attempted.Contains(raw.ParentRef))
                    {
                        nextFrontier.Add(raw.ParentRef);
                    }
                }
            }

            // Fallback for already-in-memory files with no disk path
            for (int i = 0; i < noDiskKeys.Count; i++)
            {
                var key = noDiskKeys[i];
                if (mainAssetsManager.TryFindSerializedFile(key.FileName, key.OriginalPath, out var sf) && sf != null)
                {
                    Material? mat = null;
                    if (sf.TryGetObject(key.PathId, out var existing) && existing is Material existingMat)
                    {
                        mat = existingMat;
                    }
                    else if (sf.reader != null
                        && sf.ObjectInfoDic != null
                        && sf.ObjectInfoDic.TryGetValue(key.PathId, out var info)
                        && (ClassIDType)info.classID == ClassIDType.Material)
                    {
                        using var localReader = sf.reader.Clone();
                        mat = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Material;
                    }

                    if (mat != null)
                    {
                        var raw = ExtractRawMaterialData(mat, mainAssetsManager, shouldPreserveMaterialTextureAlpha);
                        rawMaterials[key] = raw;
                        if (raw.ParentRef.IsValid && !attempted.Contains(raw.ParentRef))
                        {
                            nextFrontier.Add(raw.ParentRef);
                        }
                    }
                }
            }

            frontier = nextFrontier;
        }

        // Wave B: read unique referenced Shaders (1 bundle at a time, serializedFilesOnly: true) for RenderType/Queue/blend tags
        var shaderKeys = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        foreach (var raw in rawMaterials.Values)
        {
            if (raw.ShaderRef.IsValid)
            {
                shaderKeys.Add(raw.ShaderRef);
            }
        }

        var rawShaders = new Dictionary<AssetRefKey, RawShaderData>(shaderKeys.Count, AssetRefKeyComparer.Instance);
        if (shaderKeys.Count > 0)
        {
            var shadersByDisk = new Dictionary<string, List<AssetRefKey>>(StringComparer.OrdinalIgnoreCase);
            var noDiskShaderKeys = new List<AssetRefKey>();
            foreach (var sk in shaderKeys)
            {
                var diskPath = sk.OriginalPath ?? resolveDiskPathByFileName(sk.FileName);
                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    if (!shadersByDisk.TryGetValue(diskPath, out var list))
                    {
                        list = new List<AssetRefKey>(4);
                        shadersByDisk[diskPath] = list;
                    }
                    list.Add(sk);
                }
                else
                {
                    noDiskShaderKeys.Add(sk);
                }
            }

            foreach (var group in shadersByDisk)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var scope = Scene3DEphemeralBundleReader.Open(
                    group.Key,
                    projectRoot: mainAssetsManager.ProjectRoot,
                    specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                    externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: false);
                if (scope == null) continue;

                for (int i = 0; i < group.Value.Count; i++)
                {
                    var sk = group.Value[i];
                    var shader = scope.MaterializeObject<Shader>(sk.FileName, sk.PathId, cacheInSerializedFile: false);
                    if (shader != null)
                    {
                        rawShaders[sk] = ExtractRawShaderData(shader);
                    }
                }
            }

            // Fallback for already-in-memory files with no disk path
            for (int i = 0; i < noDiskShaderKeys.Count; i++)
            {
                var sk = noDiskShaderKeys[i];
                if (mainAssetsManager.TryFindSerializedFile(sk.FileName, sk.OriginalPath, out var sf) && sf != null)
                {
                    Shader? shader = null;
                    if (sf.TryGetObject(sk.PathId, out var existing) && existing is Shader existingShader)
                    {
                        shader = existingShader;
                    }
                    else if (sf.reader != null
                        && sf.ObjectInfoDic != null
                        && sf.ObjectInfoDic.TryGetValue(sk.PathId, out var info)
                        && (ClassIDType)info.classID == ClassIDType.Shader)
                    {
                        using var localReader = sf.reader.Clone();
                        shader = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Shader;
                    }

                    if (shader != null)
                    {
                        rawShaders[sk] = ExtractRawShaderData(shader);
                    }
                }
            }
        }

        // Resolve each root Material key in pure CPU memory using merged variant properties + SQLite fallback
        foreach (var rootKey in rootMaterialKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rawMaterials.ContainsKey(rootKey))
            {
                var surface = ResolveSurfaceFromRawMaterialChain(
                    rootKey,
                    rawMaterials,
                    rawShaders,
                    shouldPreserveMaterialTextureAlpha,
                    sqliteCache,
                    cacheFolder,
                    cacheSignature);
                if (surface != null)
                {
                    resolvedSurfaces[rootKey] = surface;
                    continue;
                }
            }

            // Fallback when the Material's bundle is missing or encrypted: SQLite MaterialCache chain
            var fallbackSurface = TryResolveSurfaceFromSqliteMaterialCache(
                rootKey,
                mainAssetsManager,
                shouldPreserveMaterialTextureAlpha,
                sqliteCache,
                cacheFolder,
                cacheSignature);
            if (fallbackSurface != null)
            {
                resolvedSurfaces[rootKey] = fallbackSurface;
            }
        }

        return resolvedSurfaces;
    }

    private static RawMaterialData ExtractRawMaterialData(
        Material mat,
        AssetsManager mainAssetsManager,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha)
    {
        var raw = new RawMaterialData
        {
            Name = mat.m_Name ?? string.Empty,
            UniqueId = mat.assetsFile != null ? AssetHandle.BuildUniqueID(mat.assetsFile, mat.m_PathID) : string.Empty,
            CustomRenderQueue = mat.m_CustomRenderQueue,
            ValidKeywords = mat.m_ValidKeywords ?? Array.Empty<string>(),
            Colors = mat.m_SavedProperties?.m_Colors ?? Array.Empty<KeyValuePair<string, Color>>(),
            Floats = mat.m_SavedProperties?.m_Floats ?? Array.Empty<KeyValuePair<string, float>>(),
            Ints = mat.m_SavedProperties?.m_Ints ?? Array.Empty<KeyValuePair<string, int>>(),
            StringTags = mat.stringTagMap ?? Array.Empty<KeyValuePair<string, string>>(),
            PreserveAlphaHint = shouldPreserveMaterialTextureAlpha(mat, null)
        };

        if (mat.m_Shader != null && !mat.m_Shader.IsNull)
        {
            raw.ShaderRef = ResolvePPtrRef(mat.assetsFile, mat.m_Shader.m_FileID, mat.m_Shader.m_PathID, mainAssetsManager, ClassIDType.Shader);
        }

        if (mat.m_Parent != null && !mat.m_Parent.IsNull)
        {
            raw.ParentRef = ResolvePPtrRef(mat.assetsFile, mat.m_Parent.m_FileID, mat.m_Parent.m_PathID, mainAssetsManager, ClassIDType.Material);
        }

        for (int i = 0; i < raw.ValidKeywords.Length; i++)
        {
            var kw = raw.ValidKeywords[i];
            if (string.IsNullOrWhiteSpace(kw)) continue;
            if (kw.Contains("ALPHATEST", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHACLIP", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHA_TEST", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("ALPHA_CLIP", StringComparison.OrdinalIgnoreCase)
                || kw.Contains("CUTOUT", StringComparison.OrdinalIgnoreCase))
            {
                raw.HasCutoutKeyword = true;
                break;
            }
        }

        for (int i = 0; i < raw.Floats.Length; i++)
        {
            var fk = raw.Floats[i].Key;
            if (string.IsNullOrWhiteSpace(fk)) continue;
            if (((string.Equals(fk, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_UseAlphaClip", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_EnableAlphaCutoff", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClipping", StringComparison.OrdinalIgnoreCase))
                    && raw.Floats[i].Value >= 0.5f)
                || ((string.Equals(fk, "_ClipThreshold", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fk, "_AlphaClipThreshold", StringComparison.OrdinalIgnoreCase))
                    && float.IsFinite(raw.Floats[i].Value) && raw.Floats[i].Value > 0.001f && raw.Floats[i].Value < 0.999f))
            {
                raw.HasCutoutFloat = true;
                break;
            }
        }
        if (!raw.HasCutoutFloat)
        {
            for (int i = 0; i < raw.Ints.Length; i++)
            {
                var ik = raw.Ints[i].Key;
                if (string.IsNullOrWhiteSpace(ik)) continue;
                if ((string.Equals(ik, "_AlphaTest", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ik, "_AlphaClip", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ik, "_AlphaCutoffEnable", StringComparison.OrdinalIgnoreCase))
                    && raw.Ints[i].Value >= 1)
                {
                    raw.HasCutoutFloat = true;
                    break;
                }
            }
        }

        var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null && texEnvs.Length > 0)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var slotName = texEnvs[i].Key;
                var env = texEnvs[i].Value;
                if (string.IsNullOrWhiteSpace(slotName) || env == null) continue;

                string texAssetId = string.Empty;
                if (env.m_Texture != null && !env.m_Texture.IsNull)
                {
                    texAssetId = ResolveTextureUniqueId(mat.assetsFile, env.m_Texture.m_FileID, env.m_Texture.m_PathID, mainAssetsManager);
                }

                // Store a lightweight detached UnityTexEnv (no SerializedFile pointer!) so MaterialPbrApproximationResolver can read scale/offset.
                var detachedEnv = new UnityTexEnv(
                    new PPtr<Texture>(env.m_Texture?.m_FileID ?? 0, env.m_Texture?.m_PathID ?? 0, null!),
                    env.m_Scale,
                    env.m_Offset);
                raw.TexEnvs.Add((slotName, texAssetId, Scene3DSceneBuilder.ExtractUvScaleOffset(env), detachedEnv));
            }
        }

        return raw;
    }

    private static RawShaderData ExtractRawShaderData(Shader shader)
    {
        var data = new RawShaderData
        {
            MainTextureProperty = MaterialPbrApproximationResolver.GetDeclaredMainTexture(shader),
            Name = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                ? shader.m_ParsedForm!.m_Name.Trim()
                : (shader.m_Name ?? string.Empty).Trim()
        };

        var parsedSubShaders = shader.m_ParsedForm?.m_SubShaders;
        if (parsedSubShaders is { Length: > 0 } && parsedSubShaders[0] != null)
        {
            var sub0 = parsedSubShaders[0];
            if (sub0.m_Tags?.tags != null)
            {
                for (int ti = 0; ti < sub0.m_Tags.tags.Length; ti++)
                {
                    var kv = sub0.m_Tags.tags[ti];
                    if (string.Equals(kv.Key, "RenderType", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(kv.Value, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                            data.HasCutoutTag = true;
                        else if (string.Equals(kv.Value, "Transparent", StringComparison.OrdinalIgnoreCase))
                            data.HasTransparentTag = true;
                    }
                    else if (string.Equals(kv.Key, "Queue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        if (kv.Value.Contains("AlphaTest", StringComparison.OrdinalIgnoreCase))
                            data.HasCutoutTag = true;
                        else if (kv.Value.Contains("Transparent", StringComparison.OrdinalIgnoreCase)
                            || kv.Value.Contains("Overlay", StringComparison.OrdinalIgnoreCase))
                            data.HasTransparentTag = true;
                    }
                }
            }

            if (sub0.m_Passes != null)
            {
                for (int pi = 0; pi < sub0.m_Passes.Length; pi++)
                {
                    var pass = sub0.m_Passes[pi];
                    if (pass == null || pass.m_Type != PassType.Normal) continue;
                    var rt0 = pass.m_State?.rtBlend is { Length: > 0 } ? pass.m_State.rtBlend[0] : null;
                    if (rt0?.destBlend != null && string.IsNullOrEmpty(rt0.destBlend.name) && rt0.destBlend.val >= 0.5f)
                    {
                        data.ForwardPassIsBlend = true;
                    }
                    var cullState = pass.m_State?.culling;
                    if (cullState != null && string.IsNullOrEmpty(cullState.name) && cullState.val < 0.5f)
                    {
                        data.HasCullOff = true;
                    }
                }
            }
        }

        return data;
    }

    private static Scene3DResolvedSurface? ResolveSurfaceFromRawMaterialChain(
        AssetRefKey rootKey,
        Dictionary<AssetRefKey, RawMaterialData> rawMaterials,
        Dictionary<AssetRefKey, RawShaderData> rawShaders,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature)
    {
        var chain = new List<RawMaterialData>(4);
        var visited = new HashSet<AssetRefKey>(AssetRefKeyComparer.Instance);
        var cursorKey = rootKey;
        for (int depth = 0; depth < 8 && cursorKey.IsValid && visited.Add(cursorKey); depth++)
        {
            if (!rawMaterials.TryGetValue(cursorKey, out var node)) break;
            chain.Add(node);
            cursorKey = node.ParentRef;
        }

        if (chain.Count == 0) return null;

        var rootRaw = chain[0];
        var colors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        var floats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var texEnvs = new Dictionary<string, UnityTexEnv>(StringComparer.OrdinalIgnoreCase);
        var mergedSlotInfo = new Dictionary<string, (string TextureAssetId, System.Numerics.Vector4 UvScaleOffset)>(StringComparer.OrdinalIgnoreCase);
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int renderQueue = 0;
        bool hasRenderQueue = false;
        bool shaderHasCutoutTag = false;
        bool shaderHasTransparentTag = false;
        bool shaderForwardPassIsBlend = false;
        bool shaderHasCullOff = false;
        bool preserveAlphaHint = false;
        string resolvedShaderName = string.Empty;
        string? mainTextureProperty = null;

        // Child overrides parent (walk chain[0] -> chain[N-1] using TryAdd, merging Material Variant
        // child UV scale/offset with inherited non-null ancestor textures)
        for (int m = 0; m < chain.Count; m++)
        {
            var node = chain[m];
            if (node.HasCutoutKeyword || node.HasCutoutFloat) shaderHasCutoutTag = true;
            if (node.PreserveAlphaHint) preserveAlphaHint = true;

            if (!hasRenderQueue && node.CustomRenderQueue > 0)
            {
                renderQueue = node.CustomRenderQueue;
                hasRenderQueue = true;
            }

            if (string.IsNullOrEmpty(resolvedShaderName) && node.ShaderRef.IsValid)
            {
                if (rawShaders.TryGetValue(node.ShaderRef, out var sh))
                {
                    resolvedShaderName = sh.Name;
                    mainTextureProperty ??= sh.MainTextureProperty;
                    if (sh.HasCutoutTag) shaderHasCutoutTag = true;
                    if (sh.HasTransparentTag) shaderHasTransparentTag = true;
                    if (sh.ForwardPassIsBlend) shaderForwardPassIsBlend = true;
                    if (sh.HasCullOff) shaderHasCullOff = true;
                }
            }

            for (int i = 0; i < node.Colors.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.Colors[i].Key)) colors.TryAdd(node.Colors[i].Key, node.Colors[i].Value);
            }
            for (int i = 0; i < node.Floats.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.Floats[i].Key)) floats.TryAdd(node.Floats[i].Key, node.Floats[i].Value);
            }
            for (int i = 0; i < node.Ints.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.Ints[i].Key)) floats.TryAdd(node.Ints[i].Key, node.Ints[i].Value);
            }
            for (int i = 0; i < node.TexEnvs.Count; i++)
            {
                var te = node.TexEnvs[i];
                if (string.IsNullOrWhiteSpace(te.SlotName)) continue;
                if (!texEnvs.TryGetValue(te.SlotName, out var existingEnv))
                {
                    texEnvs[te.SlotName] = te.TexEnv;
                    mergedSlotInfo[te.SlotName] = (te.TextureAssetId, te.UvScaleOffset);
                }
                else if (existingEnv.m_Texture == null || existingEnv.m_Texture.IsNull)
                {
                    var mergedEnv = MaterialPbrApproximationResolver.MergeTexEnvWithAncestor(existingEnv, te.TexEnv);
                    texEnvs[te.SlotName] = mergedEnv;
                    if (mergedSlotInfo.TryGetValue(te.SlotName, out var existingSlot)
                        && string.IsNullOrWhiteSpace(existingSlot.TextureAssetId)
                        && !string.IsNullOrWhiteSpace(te.TextureAssetId))
                    {
                        mergedSlotInfo[te.SlotName] = (te.TextureAssetId, Scene3DSceneBuilder.ExtractUvScaleOffset(mergedEnv));
                    }
                }
            }
            for (int i = 0; i < node.ValidKeywords.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.ValidKeywords[i])) keywords.Add(node.ValidKeywords[i]);
            }
            for (int i = 0; i < node.StringTags.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(node.StringTags[i].Key)) tags.TryAdd(node.StringTags[i].Key, node.StringTags[i].Value ?? string.Empty);
            }
        }

        var pbr = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            rootRaw.Name,
            resolvedShaderName,
            colors,
            floats,
            texEnvs,
            keywords,
            tags,
            renderQueue,
            mainTextureProperty);

        var alphaMode = Scene3DSceneBuilder.InferSceneAlphaMode(
            pbr,
            rootRaw.Name,
            string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName,
            shaderHasCutoutTag: shaderHasCutoutTag,
            shaderHasTransparentTag: shaderHasTransparentTag,
            shaderForwardPassIsBlend: shaderForwardPassIsBlend,
            floats: floats,
            textureSlotNames: texEnvs.Keys);

        bool preserveAlpha = alphaMode != MaterialPbrAlphaMode.Opaque
            || preserveAlphaHint
            || shouldPreserveMaterialTextureAlpha(null, string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName);
        if (preserveAlpha && alphaMode == MaterialPbrAlphaMode.Opaque)
        {
            alphaMode = MaterialPbrAlphaMode.Mask;
        }

        Scene3DSceneBuilder.ClampSceneInstancedPbrScalars(pbr, out float effectiveMetallic, out float effectiveRoughness);

        string texAssetId = string.Empty;
        var uvScaleOffset = new System.Numerics.Vector4(
            float.IsFinite(pbr.BaseColorScale.X) && MathF.Abs(pbr.BaseColorScale.X) > 1e-5f ? pbr.BaseColorScale.X : 1f,
            float.IsFinite(pbr.BaseColorScale.Y) && MathF.Abs(pbr.BaseColorScale.Y) > 1e-5f ? pbr.BaseColorScale.Y : 1f,
            float.IsFinite(pbr.BaseColorOffset.X) ? pbr.BaseColorOffset.X : 0f,
            float.IsFinite(pbr.BaseColorOffset.Y) ? pbr.BaseColorOffset.Y : 0f);

        bool TryPickSlot(string slotName)
        {
            if (mergedSlotInfo.TryGetValue(slotName, out var mergedSlot)
                && !string.IsNullOrWhiteSpace(mergedSlot.TextureAssetId))
            {
                texAssetId = mergedSlot.TextureAssetId;
                uvScaleOffset = mergedSlot.UvScaleOffset;
                return true;
            }
            return false;
        }

        // 1) Exact BaseColorSlot chosen by MaterialPbrApproximationResolver
        if (!string.IsNullOrWhiteSpace(pbr.BaseColorSlot?.PropertyName))
        {
            TryPickSlot(pbr.BaseColorSlot!.PropertyName);
        }

        // 2) Preferred diffuse slot order across variant chain
        if (string.IsNullOrEmpty(texAssetId))
        {
            foreach (var preferredSlot in MaterialPreviewBuilder.PreferredTextureSlots)
            {
                if (TryPickSlot(preferredSlot)) break;
            }
        }

        // 3) Any non-diffuse-filtered slot across variant chain
        if (string.IsNullOrEmpty(texAssetId))
        {
            for (int m = 0; m < chain.Count && string.IsNullOrEmpty(texAssetId); m++)
            {
                var envs = chain[m].TexEnvs;
                for (int i = 0; i < envs.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(envs[i].SlotName)
                        || MaterialPreviewBuilder.IsNonDiffuseTextureSlot(envs[i].SlotName)
                        || string.IsNullOrWhiteSpace(envs[i].TextureAssetId))
                    {
                        continue;
                    }
                    if (TryPickSlot(envs[i].SlotName))
                    {
                        break;
                    }
                }
            }
        }

        // 4) SQLite MaterialCache texture fallback
        if (string.IsNullOrEmpty(texAssetId)
            && sqliteCache != null
            && !string.IsNullOrWhiteSpace(cacheFolder)
            && !string.IsNullOrWhiteSpace(cacheSignature))
        {
            for (int m = 0; m < chain.Count && string.IsNullOrEmpty(texAssetId); m++)
            {
                var uid = chain[m].UniqueId;
                if (string.IsNullOrWhiteSpace(uid)) continue;
                var cachedMat = sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, uid);
                if (cachedMat != null
                    && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                    && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
                {
                    texAssetId = cachedMat.MainTextureAssetId;
                    break;
                }
                var texIds = sqliteCache.LoadMaterialTextureAssetIds(cacheFolder, cacheSignature, uid, slotName: null);
                if (texIds.Count > 0)
                {
                    texAssetId = texIds[0];
                    break;
                }
            }
        }

        string FindSecondarySlotTextureId(string? slotName)
        {
            if (string.IsNullOrWhiteSpace(slotName)) return string.Empty;
            for (int m = 0; m < chain.Count; m++)
            {
                var envs = chain[m].TexEnvs;
                for (int i = 0; i < envs.Count; i++)
                {
                    if (string.Equals(envs[i].SlotName, slotName, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(envs[i].TextureAssetId))
                    {
                        return envs[i].TextureAssetId;
                    }
                }
            }
            return string.Empty;
        }

        string FindFirstSecondarySlotTextureId(string[] slotNames)
        {
            for (int s = 0; s < slotNames.Length; s++)
            {
                var found = FindSecondarySlotTextureId(slotNames[s]);
                if (!string.IsNullOrEmpty(found))
                {
                    return found;
                }
            }
            return string.Empty;
        }

        // Resolve secondary PBR maps across variant chain: Normal, Mask/Metallic-Roughness/AO, Emission
        string normalTexAssetId = FindSecondarySlotTextureId(pbr.NormalSlot?.PropertyName);
        if (string.IsNullOrEmpty(normalTexAssetId))
        {
            normalTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.NormalTextureSlotOrder);
        }

        string maskTexAssetId = string.Empty;
        int maskPackingKind = 0;
        if (!string.IsNullOrWhiteSpace(pbr.MetallicRoughnessOrMaskSlot?.PropertyName))
        {
            maskTexAssetId = FindSecondarySlotTextureId(pbr.MetallicRoughnessOrMaskSlot!.PropertyName);
            if (!string.IsNullOrEmpty(maskTexAssetId))
            {
                maskPackingKind = Scene3DSceneBuilder.MapMaskPackingKind(pbr.MaskPacking, pbr.MetallicRoughnessOrMaskSlot!.PropertyName);
            }
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            maskTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.HdrpMaskTextureSlotOrder);
            if (!string.IsNullOrEmpty(maskTexAssetId)) maskPackingKind = 2;
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            maskTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder);
            if (!string.IsNullOrEmpty(maskTexAssetId)) maskPackingKind = 3;
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            maskTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.UnityMetallicGlossSlotOrder);
            if (!string.IsNullOrEmpty(maskTexAssetId)) maskPackingKind = 1;
        }
        if (string.IsNullOrEmpty(maskTexAssetId))
        {
            maskTexAssetId = FindSecondarySlotTextureId(pbr.OcclusionSlot?.PropertyName);
            if (string.IsNullOrEmpty(maskTexAssetId))
            {
                maskTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.OcclusionTextureSlotOrder);
            }
            if (!string.IsNullOrEmpty(maskTexAssetId)) maskPackingKind = 4;
        }

        string emissionTexAssetId = FindSecondarySlotTextureId(pbr.EmissionSlot?.PropertyName);
        if (string.IsNullOrEmpty(emissionTexAssetId))
        {
            emissionTexAssetId = FindFirstSecondarySlotTextureId(Scene3DSceneBuilder.EmissionTextureSlotOrder);
        }

        var effectiveShaderName = string.IsNullOrWhiteSpace(resolvedShaderName) ? pbr.ShaderName : resolvedShaderName;
        bool isUnlit = pbr.IsUnlit || pbr.Workflow == MaterialPbrWorkflow.Unlit;
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(pbr, rootRaw.Name, effectiveShaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(pbr, alphaMode, rootRaw.Name, effectiveShaderName, floats, shaderHasCullOff, texEnvs.Keys);
        bool isVertexColorMaterial = Scene3DSceneBuilder.InferIsVertexColorMaterial(effectiveShaderName, floats, keywords);
        bool hasSecondaryMaps = !string.IsNullOrEmpty(normalTexAssetId)
            || !string.IsNullOrEmpty(maskTexAssetId)
            || !string.IsNullOrEmpty(emissionTexAssetId);
        bool hasMaterialOrShaderIdentity = !string.IsNullOrWhiteSpace(effectiveShaderName)
            || (!string.IsNullOrWhiteSpace(rootRaw.Name) && pbr.CanRenderVisualPreview);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit: isUnlit,
            isToon: isToon,
            hasDiffuseTexture: !string.IsNullOrEmpty(texAssetId),
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: hasMaterialOrShaderIdentity);

        var emissionColor = pbr.EmissionColor;
        if (!string.IsNullOrEmpty(emissionTexAssetId) && emissionColor.LengthSquared() <= 1e-6f)
        {
            emissionColor = System.Numerics.Vector3.One;
        }

        return new Scene3DResolvedSurface(
            BaseColor: pbr.BaseColor,
            TextureAssetId: texAssetId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: rootRaw.Name,
            DirectTexture: null,
            Metallic: effectiveMetallic,
            Roughness: effectiveRoughness,
            AlphaCutoff: pbr.AlphaCutoff,
            AlphaMode: (int)alphaMode,
            IsUnlit: isUnlit,
            EmissionColor: emissionColor,
            NormalTextureAssetId: normalTexAssetId,
            NormalScale: float.IsFinite(pbr.NormalScale) ? Math.Clamp(pbr.NormalScale, 0f, 4f) : 1f,
            MaskTextureAssetId: maskTexAssetId,
            MaskPackingKind: maskPackingKind,
            EmissionTextureAssetId: emissionTexAssetId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: effectiveShaderName ?? string.Empty,
            MaterialAssetId: rootRaw.UniqueId,
            MaterialSourceFileName: rootKey.FileName,
            MaterialPathId: rootKey.PathId,
            IsVertexColorMaterial: isVertexColorMaterial);
    }

    internal static Scene3DResolvedSurface? TryResolveSurfaceFromSqliteMaterialCache(
        AssetRefKey key,
        AssetsManager mainAssetsManager,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature)
    {
        if (sqliteCache == null || string.IsNullOrWhiteSpace(cacheFolder) || string.IsNullOrWhiteSpace(cacheSignature))
        {
            return null;
        }

        string normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(key.FileName);
        string effectiveFileName = !string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : key.FileName;
        string? lookupId = null;
        if (key.OriginalPath != null)
        {
            lookupId = AssetHandle.BuildUniqueID(effectiveFileName, key.OriginalPath, key.PathId);
        }
        else if (mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(effectiveFileName, key.PathId, out _, out _, out var indexedUid, out var indexedOrigin))
        {
            lookupId = indexedUid;
            if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
            {
                effectiveFileName = indexedOrigin.SerializedFileName;
            }
        }
        if (string.IsNullOrWhiteSpace(lookupId)
            && !string.Equals(effectiveFileName, key.FileName, StringComparison.OrdinalIgnoreCase)
            && mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(key.FileName, key.PathId, out _, out _, out var rawIndexedUid, out var rawIndexedOrigin))
        {
            lookupId = rawIndexedUid;
            if (!string.IsNullOrWhiteSpace(rawIndexedOrigin.SerializedFileName))
            {
                effectiveFileName = rawIndexedOrigin.SerializedFileName;
            }
        }
        if (string.IsNullOrWhiteSpace(lookupId))
        {
            lookupId = $"{effectiveFileName}#{key.PathId}";
        }

        return ResolveSurfaceFromSqliteMaterialCacheById(
            lookupId,
            effectiveFileName,
            key.PathId,
            shouldPreserveMaterialTextureAlpha,
            sqliteCache,
            cacheFolder,
            cacheSignature);
    }

    internal static Scene3DResolvedSurface? ResolveSurfaceFromSqliteMaterialCacheById(
        string materialAssetId,
        string materialSourceFileName,
        long materialPathId,
        Func<Material?, string?, bool> shouldPreserveMaterialTextureAlpha,
        SQLiteProjectIndexCache? sqliteCache,
        string? cacheFolder,
        string? cacheSignature)
    {
        if (sqliteCache == null
            || string.IsNullOrWhiteSpace(cacheFolder)
            || string.IsNullOrWhiteSpace(cacheSignature)
            || string.IsNullOrWhiteSpace(materialAssetId))
        {
            return null;
        }

        string effectiveSourceFileName = AssetIndexArena.NormalizeSerializedFileName(materialSourceFileName);
        if (string.IsNullOrWhiteSpace(effectiveSourceFileName))
        {
            effectiveSourceFileName = materialSourceFileName ?? string.Empty;
        }

        string? lookupId = materialAssetId;
        var visitedIds = new HashSet<string>(StringComparer.Ordinal);
        bool foundAnyEntry = false;
        string materialName = string.Empty;
        string shaderName = string.Empty;
        bool hasFiniteColor = false;
        float baseR = 1f;
        float baseG = 1f;
        float baseB = 1f;
        float baseA = 1f;
        string diffuseTexAssetId = string.Empty;
        var uvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        string normalTexId = string.Empty;
        string maskTexId = string.Empty;
        int maskKind = 0;
        string emissionTexId = string.Empty;

        for (int hop = 0; hop < 4 && !string.IsNullOrWhiteSpace(lookupId) && visitedIds.Add(lookupId); hop++)
        {
            var cachedMat = sqliteCache.LoadMaterialCacheEntry(cacheFolder, cacheSignature, lookupId);
            if (cachedMat == null)
            {
                break;
            }

            foundAnyEntry = true;
            if (string.IsNullOrWhiteSpace(materialName) && !string.IsNullOrWhiteSpace(cachedMat.MaterialName))
            {
                materialName = cachedMat.MaterialName.Trim();
            }
            if (string.IsNullOrWhiteSpace(shaderName) && !string.IsNullOrWhiteSpace(cachedMat.ShaderName))
            {
                shaderName = cachedMat.ShaderName.Trim();
            }
            if (!hasFiniteColor
                && float.IsFinite(cachedMat.BaseColorR)
                && float.IsFinite(cachedMat.BaseColorG)
                && float.IsFinite(cachedMat.BaseColorB)
                && float.IsFinite(cachedMat.BaseColorA))
            {
                baseR = cachedMat.BaseColorR;
                baseG = cachedMat.BaseColorG;
                baseB = cachedMat.BaseColorB;
                baseA = cachedMat.BaseColorA;
                hasFiniteColor = true;
            }

            var slots = sqliteCache.LoadMaterialTextureSlots(cacheFolder, cacheSignature, lookupId);
            if (string.IsNullOrEmpty(diffuseTexAssetId)
                && !string.IsNullOrWhiteSpace(cachedMat.MainTextureAssetId)
                && !MaterialPreviewBuilder.IsNonDiffuseTextureSlot(cachedMat.MainTextureSlotName))
            {
                diffuseTexAssetId = cachedMat.MainTextureAssetId;
                for (int s = 0; s < slots.Count; s++)
                {
                    var sl = slots[s];
                    if (string.Equals(sl.SlotName, cachedMat.MainTextureSlotName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sl.TextureAssetId, cachedMat.MainTextureAssetId, StringComparison.Ordinal))
                    {
                        float sx = float.IsFinite(sl.ScaleX) && MathF.Abs(sl.ScaleX) > 1e-5f ? sl.ScaleX : 1f;
                        float sy = float.IsFinite(sl.ScaleY) && MathF.Abs(sl.ScaleY) > 1e-5f ? sl.ScaleY : 1f;
                        float ox = float.IsFinite(sl.OffsetX) ? sl.OffsetX : 0f;
                        float oy = float.IsFinite(sl.OffsetY) ? sl.OffsetY : 0f;
                        uvScaleOffset = new System.Numerics.Vector4(sx, sy, ox, oy);
                        break;
                    }
                }
            }

            for (int s = 0; s < slots.Count; s++)
            {
                var sl = slots[s];
                if (string.IsNullOrWhiteSpace(sl.SlotName) || string.IsNullOrWhiteSpace(sl.TextureAssetId)) continue;
                if (string.IsNullOrEmpty(normalTexId) && Scene3DSceneBuilder.NormalTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    normalTexId = sl.TextureAssetId;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.HdrpMaskTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskKind = 2;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.GltfMetallicRoughnessSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskKind = 3;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.UnityMetallicGlossSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskKind = 1;
                }
                else if (string.IsNullOrEmpty(maskTexId) && Scene3DSceneBuilder.OcclusionTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    maskTexId = sl.TextureAssetId;
                    maskKind = 4;
                }
                else if (string.IsNullOrEmpty(emissionTexId) && Scene3DSceneBuilder.EmissionTextureSlotOrder.Contains(sl.SlotName, StringComparer.OrdinalIgnoreCase))
                {
                    emissionTexId = sl.TextureAssetId;
                }
            }

            if (!string.IsNullOrEmpty(diffuseTexAssetId) && !string.IsNullOrEmpty(shaderName))
            {
                break;
            }

            lookupId = cachedMat.ParentMaterialAssetId;
        }

        if (!foundAnyEntry)
        {
            return null;
        }

        bool hasIdentity = !string.IsNullOrWhiteSpace(materialName) || !string.IsNullOrWhiteSpace(shaderName);
        bool hasSecondaryMaps = !string.IsNullOrEmpty(normalTexId)
            || !string.IsNullOrEmpty(maskTexId)
            || !string.IsNullOrEmpty(emissionTexId);
        bool hasDiffuseTexture = !string.IsNullOrEmpty(diffuseTexAssetId);
        if (!hasIdentity && !hasDiffuseTexture && !hasSecondaryMaps && !hasFiniteColor)
        {
            return null;
        }

        var (subFamily, _) = MaterialPbrApproximationResolver.ClassifySubFamily(shaderName, materialName);
        bool isWaterMaterial = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass
            && (MaterialPbrApproximationResolver.IsWaterName(shaderName)
                || MaterialPbrApproximationResolver.IsWaterName(materialName));

        var baseColor = new System.Numerics.Vector4(
            Math.Clamp(float.IsFinite(baseR) ? baseR : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseG) ? baseG : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseB) ? baseB : 1f, 0.05f, 1f),
            Math.Clamp(float.IsFinite(baseA) ? baseA : 1f, 0.20f, 1f));

        if (isWaterMaterial && !hasDiffuseTexture)
        {
            if (baseColor.X >= 0.96f && baseColor.Y >= 0.96f && baseColor.Z >= 0.96f && baseColor.W >= 0.99f)
            {
                baseColor = new System.Numerics.Vector4(0.18f, 0.48f, 0.62f, 0.65f);
            }
            else if (baseColor.W >= 0.99f)
            {
                baseColor = new System.Numerics.Vector4(baseColor.X, baseColor.Y, baseColor.Z, 0.65f);
            }
        }

        var syntheticPbr = new MaterialPbrSurface
        {
            SubFamily = subFamily,
            BaseColor = baseColor,
            AlphaMode = isWaterMaterial ? MaterialPbrAlphaMode.Blend : MaterialPbrAlphaMode.Opaque,
            Roughness = subFamily == ShaderPreviewSubFamily.CustomWaterOrGlass ? 0.10f : 0.65f
        };

        var inferredAlpha = Scene3DSceneBuilder.InferSceneAlphaMode(syntheticPbr, materialName, shaderName);
        bool preserveAlpha = inferredAlpha != MaterialPbrAlphaMode.Opaque || shouldPreserveMaterialTextureAlpha(null, shaderName);
        var effectiveAlpha = preserveAlpha && inferredAlpha == MaterialPbrAlphaMode.Opaque
            ? MaterialPbrAlphaMode.Mask
            : inferredAlpha;

        bool isUnlit = !string.IsNullOrWhiteSpace(shaderName)
            && shaderName.Contains("unlit", StringComparison.OrdinalIgnoreCase);
        bool isToon = !isUnlit && Scene3DSceneBuilder.InferIsToon(syntheticPbr, materialName, shaderName);
        bool isDoubleSided = Scene3DSceneBuilder.InferIsDoubleSided(syntheticPbr, effectiveAlpha, materialName, shaderName);
        var shadingMode = Scene3DSceneBuilder.ClassifyShadingMode(
            isUnlit,
            isToon,
            hasDiffuseTexture: hasDiffuseTexture,
            hasSecondaryPbrMaps: hasSecondaryMaps,
            hasMaterialOrShaderIdentity: hasIdentity || hasFiniteColor);

        return new Scene3DResolvedSurface(
            BaseColor: baseColor,
            TextureAssetId: diffuseTexAssetId,
            UvScaleOffset: uvScaleOffset,
            PreserveAlpha: preserveAlpha,
            MaterialName: materialName,
            Roughness: syntheticPbr.Roughness,
            AlphaMode: (int)effectiveAlpha,
            IsUnlit: isUnlit,
            EmissionColor: !string.IsNullOrEmpty(emissionTexId) ? System.Numerics.Vector3.One : default,
            NormalTextureAssetId: normalTexId,
            MaskTextureAssetId: maskTexId,
            MaskPackingKind: maskKind,
            EmissionTextureAssetId: emissionTexId,
            IsDoubleSided: isDoubleSided,
            IsToon: isToon,
            ShadingMode: shadingMode,
            ShaderName: shaderName,
            MaterialAssetId: materialAssetId,
            MaterialSourceFileName: effectiveSourceFileName,
            MaterialPathId: materialPathId);
    }

    private static void ResolveMeshMetadataAndCollidersEphemerally(
        AssetsManager mainAssetsManager,
        HashSet<AssetRefKey> meshKeys,
        HashSet<AssetRefKey> meshColliderKeys,
        Func<string, string?> resolveDiskPathByFileName,
        out Dictionary<AssetRefKey, MeshMetaRecord> meshMetaByKey,
        out Dictionary<AssetRefKey, ColliderMeshGeometry> meshColliderGeomByKey,
        CancellationToken cancellationToken,
        Action<int, int, string>? progressCallback)
    {
        meshMetaByKey = new Dictionary<AssetRefKey, MeshMetaRecord>(meshKeys.Count, AssetRefKeyComparer.Instance);
        meshColliderGeomByKey = new Dictionary<AssetRefKey, ColliderMeshGeometry>(meshColliderKeys.Count, AssetRefKeyComparer.Instance);
        if (meshKeys.Count == 0) return;

        var byDiskPath = new Dictionary<string, List<AssetRefKey>>(StringComparer.OrdinalIgnoreCase);
        var noDiskKeys = new List<AssetRefKey>();

        foreach (var key in meshKeys)
        {
            var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!byDiskPath.TryGetValue(diskPath, out var list))
                {
                    list = new List<AssetRefKey>(8);
                    byDiskPath[diskPath] = list;
                }
                list.Add(key);
            }
            else
            {
                noDiskKeys.Add(key);
            }
        }

        int bundleIdx = 0;
        foreach (var group in byDiskPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bundleIdx++;
            if ((bundleIdx & 7) == 0 && byDiskPath.Count > 0)
            {
                progressCallback?.Invoke(56 + (int)(28.0 * bundleIdx / byDiskPath.Count), 100,
                    $"Reading mesh headers ({bundleIdx}/{byDiskPath.Count} bundles)...");
            }

            var keys = group.Value;
            bool bundleHasCollider = false;
            for (int i = 0; i < keys.Count; i++)
            {
                if (meshColliderKeys.Contains(keys[i]))
                {
                    bundleHasCollider = true;
                    break;
                }
            }

            // When no MeshCollider is in this bundle, read ONLY serialized headers (ZERO .resS decompression!)
            List<AssetRefKey>? needsVertexBoundsFallback = null;
            using (var scope = Scene3DEphemeralBundleReader.Open(
                group.Key,
                projectRoot: mainAssetsManager.ProjectRoot,
                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                serializedFilesOnly: !bundleHasCollider,
                lazyBlockDecompression: bundleHasCollider))
            {
                if (scope == null) continue;

                for (int i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    var mesh = scope.MaterializeObject<Mesh>(key.FileName, key.PathId, cacheInSerializedFile: false);
                    if (mesh == null) continue;

                    bool isCollider = meshColliderKeys.Contains(key);
                    var meta = ExtractMeshMetaFromHeader(mesh, allowVertexFallback: bundleHasCollider);
                    if (meta != null)
                    {
                        meshMetaByKey[key] = meta;
                    }
                    else if (!bundleHasCollider)
                    {
                        needsVertexBoundsFallback ??= new List<AssetRefKey>(4);
                        needsVertexBoundsFallback.Add(key);
                    }

                    if (isCollider)
                    {
                        var colGeom = ColliderMeshConverter.BuildMeshColliderMesh($"{mesh.m_Name}_Collider_Mesh", mesh, isTrigger: false);
                        if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                        {
                            meshColliderGeomByKey[key] = colGeom;
                        }
                    }
                }
            }

            // Rare fallback: only if a mesh had missing/empty SubMesh localAABBs, read ONLY its vertex blocks lazily.
            if (needsVertexBoundsFallback != null && needsVertexBoundsFallback.Count > 0)
            {
                using var lazyScope = Scene3DEphemeralBundleReader.Open(
                    group.Key,
                    projectRoot: mainAssetsManager.ProjectRoot,
                    specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                    externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                    serializedFilesOnly: false,
                    lazyBlockDecompression: true);
                if (lazyScope != null)
                {
                    for (int i = 0; i < needsVertexBoundsFallback.Count; i++)
                    {
                        var key = needsVertexBoundsFallback[i];
                        var mesh = lazyScope.MaterializeObject<Mesh>(key.FileName, key.PathId, cacheInSerializedFile: false);
                        if (mesh == null) continue;
                        var meta = ExtractMeshMetaFromHeader(mesh, allowVertexFallback: true);
                        if (meta != null)
                        {
                            meshMetaByKey[key] = meta;
                        }
                    }
                }
            }
        }

        // In-memory fallback for non-disk files
        for (int i = 0; i < noDiskKeys.Count; i++)
        {
            var key = noDiskKeys[i];
            if (mainAssetsManager.TryFindSerializedFile(key.FileName, key.OriginalPath, out var sf) && sf != null)
            {
                Mesh? mesh = null;
                if (sf.TryGetObject(key.PathId, out var existing) && existing is Mesh existingMesh)
                {
                    mesh = existingMesh;
                }
                else if (sf.reader != null
                    && sf.ObjectInfoDic != null
                    && sf.ObjectInfoDic.TryGetValue(key.PathId, out var info)
                    && (ClassIDType)info.classID == ClassIDType.Mesh)
                {
                    using var localReader = sf.reader.Clone();
                    mesh = AssetsManager.CreateObjectFromReader(new ObjectReader(localReader, sf, info)) as Mesh;
                }

                if (mesh != null)
                {
                    var meta = ExtractMeshMetaFromHeader(mesh, allowVertexFallback: true);
                    if (meta != null) meshMetaByKey[key] = meta;
                    if (meshColliderKeys.Contains(key))
                    {
                        var colGeom = ColliderMeshConverter.BuildMeshColliderMesh($"{mesh.m_Name}_Collider_Mesh", mesh, isTrigger: false);
                        if (colGeom != null && colGeom.Positions.Length > 0 && colGeom.TriangleIndices.Length >= 3)
                        {
                            meshColliderGeomByKey[key] = colGeom;
                        }
                    }
                }
            }
        }
    }

    private static Dictionary<AssetRefKey, Sprite> ResolveSpritesEphemerally(
        AssetsManager mainAssetsManager,
        HashSet<AssetRefKey> spriteKeys,
        Func<string, string?> resolveDiskPathByFileName,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<AssetRefKey, Sprite>(
            spriteKeys.Count,
            AssetRefKeyComparer.Instance);
        if (spriteKeys.Count == 0)
        {
            return resolved;
        }

        var byDiskPath = new Dictionary<string, List<AssetRefKey>>(StringComparer.OrdinalIgnoreCase);
        var noDiskKeys = new List<AssetRefKey>();
        foreach (var key in spriteKeys)
        {
            var diskPath = key.OriginalPath ?? resolveDiskPathByFileName(key.FileName);
            if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
            {
                if (!byDiskPath.TryGetValue(diskPath, out var keys))
                {
                    keys = new List<AssetRefKey>(4);
                    byDiskPath[diskPath] = keys;
                }
                keys.Add(key);
            }
            else
            {
                noDiskKeys.Add(key);
            }
        }

        foreach (var group in byDiskPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = Scene3DEphemeralBundleReader.Open(
                group.Key,
                projectRoot: mainAssetsManager.ProjectRoot,
                specifyUnityVersion: mainAssetsManager.SpecifyUnityVersion,
                externalTypeTreeStore: mainAssetsManager.TypeTreeStore,
                serializedFilesOnly: true,
                lazyBlockDecompression: false);
            if (scope == null)
            {
                continue;
            }

            foreach (var key in group.Value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sprite = scope.MaterializeObject<Sprite>(
                    key.FileName,
                    key.PathId,
                    cacheInSerializedFile: false);
                if (sprite != null)
                {
                    resolved[key] = sprite;
                }
            }
        }

        foreach (var key in noDiskKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mainAssetsManager.TryFindSerializedFile(
                    key.FileName,
                    key.OriginalPath,
                    out var serializedFile)
                || serializedFile == null)
            {
                continue;
            }

            Sprite? sprite = null;
            if (serializedFile.TryGetObject(key.PathId, out var existing)
                && existing is Sprite existingSprite)
            {
                sprite = existingSprite;
            }
            else if (serializedFile.reader != null
                && serializedFile.ObjectInfoDic != null
                && serializedFile.ObjectInfoDic.TryGetValue(key.PathId, out var info)
                && (ClassIDType)info.classID == ClassIDType.Sprite)
            {
                using var localReader = serializedFile.reader.Clone();
                sprite = AssetsManager.CreateObjectFromReader(
                    new ObjectReader(localReader, serializedFile, info)) as Sprite;
            }

            if (sprite != null)
            {
                resolved[key] = sprite;
            }
        }

        return resolved;
    }

    private static MeshMetaRecord? ExtractMeshMetaFromHeader(Mesh mesh, bool allowVertexFallback)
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
                    if (float.IsFinite(c.X) && float.IsFinite(e.X) && e.LengthSquared() > 1e-8f)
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
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) continue;
                var p = new System.Numerics.Vector3(x, y, z);
                Scene3DSceneBuilder.ExpandSceneBounds(p, p, ref fullMin, ref fullMax, ref anyValidAabb);
            }

            if (!anyValidAabb)
            {
                return null;
            }
        }

        // Fill any individual empty submesh AABBs with the full mesh bounds
        for (int s = 0; s < subBounds.Length; s++)
        {
            if ((subBounds[s].Max - subBounds[s].Min).LengthSquared() <= 1e-8f)
            {
                subBounds[s] = (fullMin, fullMax);
            }
        }

        return new MeshMetaRecord
        {
            Name = mesh.m_Name ?? string.Empty,
            SubMeshCount = subCount,
            SubMeshBounds = subBounds,
            FullMin = fullMin,
            FullMax = fullMax,
            HasValidFullBounds = anyValidAabb
        };
    }

    private static Scene3DPreviewSnapshot AssembleSnapshotFromResolvedRecords(
        AssetsManager mainAssetsManager,
        string sceneTitle,
        List<PendingRendererRecord> pendingRenderers,
        List<Scene3DTerrainPlacement> terrains,
        Func<string, string?> resolveDiskPathByFileName,
        List<PendingPrimitiveColliderRecord> pendingPrimitiveColliders,
        List<PendingMeshColliderRecord> pendingMeshColliders,
        List<Scene3DLightInfo> collectedLights,
        List<Scene3DReflectionProbeInfo> collectedProbes,
        Scene3DEnvironmentInfo? environment,
        List<Scene3DLightmapEntry> lightmaps,
        Dictionary<AssetRefKey, Scene3DResolvedSurface> resolvedSurfaces,
        Dictionary<AssetRefKey, MeshMetaRecord> meshMetaByKey,
        Dictionary<AssetRefKey, ColliderMeshGeometry> meshColliderGeomByKey,
        Scene3DStringPool stringPool,
        int skippedLodCount,
        int skippedAuxCount,
        int unassignedMeshRenderers,
        CancellationToken cancellationToken)
    {
        var uniqueMeshes = new List<Scene3DUniqueMesh>(256);
        var uniqueMeshKeyToIndex = new Dictionary<(AssetRefKey Ref, int FirstSub, int SubCount), int>();
        var uniqueTextures = new List<Scene3DTextureRef>(128);
        var textureKeyToIndex = new Dictionary<(string AssetId, bool PreserveAlpha, bool IsNormalMap), int>();
        var items = new List<Scene3DRenderItem>(pendingRenderers.Count + pendingPrimitiveColliders.Count + pendingMeshColliders.Count);
        var layerCounts = new int[32];

        System.Numerics.Vector3 sceneMin = new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        System.Numerics.Vector3 sceneMax = new(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        bool hasBounds = false;
        int rendererCount = 0;
        int colliderCount = 0;

        int secondaryTextureCount = 0;

        int InternTexture(string? assetUniqueId, bool preserveAlpha, bool isSecondary = false, bool isNormalMap = false)
        {
            if (string.IsNullOrWhiteSpace(assetUniqueId)) return -1;
            var key = (assetUniqueId!, preserveAlpha, isNormalMap);
            if (!textureKeyToIndex.TryGetValue(key, out int texIdx))
            {
                if (isSecondary && secondaryTextureCount >= Scene3DSceneBuilder.MaxSecondarySceneTextures)
                {
                    return -1;
                }
                texIdx = uniqueTextures.Count;
                uniqueTextures.Add(new Scene3DTextureRef(texIdx, assetUniqueId!, preserveAlpha, isNormalMap));
                textureKeyToIndex[key] = texIdx;
                if (isSecondary)
                {
                    secondaryTextureCount++;
                }
            }
            return texIdx;
        }

        var defaultSurface = new Scene3DResolvedSurface(
            BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1.0f),
            TextureAssetId: string.Empty,
            UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: string.Empty,
            ShadingMode: Scene3DShadingMode.BasicFallback);
        var unresolvedFallbackMetaCache = new Dictionary<AssetRefKey, (string MaterialName, string SourceFileName, string MaterialAssetId)>(AssetRefKeyComparer.Instance);

        (string MaterialName, string SourceFileName, string MaterialAssetId) ResolveUnresolvedMaterialMetadata(AssetRefKey matRef)
        {
            if (unresolvedFallbackMetaCache.TryGetValue(matRef, out var cached))
            {
                return cached;
            }

            string normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(matRef.FileName);
            string effectiveFileName = stringPool.Intern(!string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : matRef.FileName);
            string indexedMaterialName = string.Empty;
            string materialAssetId = string.Empty;

            if (matRef.OriginalPath != null)
            {
                string id = AssetHandle.BuildUniqueID(effectiveFileName, matRef.OriginalPath, matRef.PathId);
                materialAssetId = stringPool.Intern(id);
                if (mainAssetsManager.ProjectIndex.GetHandle(id) is { Type: ClassIDType.Material } material)
                    indexedMaterialName = stringPool.Intern(material.Name);
            }
            else if (mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(
                effectiveFileName,
                matRef.PathId,
                out _,
                out var indexedType,
                out var indexedUid,
                out var indexedOrigin))
            {
                if (!string.IsNullOrWhiteSpace(indexedOrigin.SerializedFileName))
                {
                    effectiveFileName = stringPool.Intern(indexedOrigin.SerializedFileName);
                }
                if (indexedType == ClassIDType.Material || indexedType == ClassIDType.UnknownType)
                {
                    var handleName = mainAssetsManager.ProjectIndex?.GetHandle(indexedUid)?.Name;
                    if (!string.IsNullOrWhiteSpace(handleName))
                    {
                        indexedMaterialName = stringPool.Intern(handleName.Trim());
                    }
                }
            }

            var meta = (indexedMaterialName, effectiveFileName, materialAssetId);
            unresolvedFallbackMetaCache[matRef] = meta;
            return meta;
        }

        // Pre-intern repeated strings on resolved surfaces once (O(uniqueMaterials) instead of O(items)).
        var internedSurfaceStrings = new Dictionary<Scene3DResolvedSurface, (string MatName, string ShaderName, string MatSourceFile, string MatAssetId)>(
            resolvedSurfaces.Count + 1, ReferenceEqualityComparer.Instance);
        (string MatName, string ShaderName, string MatSourceFile, string MatAssetId) GetInternedSurfaceStrings(Scene3DResolvedSurface s)
        {
            if (!internedSurfaceStrings.TryGetValue(s, out var entry))
            {
                entry = (
                    stringPool.Intern(s.MaterialName),
                    stringPool.Intern(s.ShaderName),
                    stringPool.Intern(s.MaterialSourceFileName),
                    stringPool.Intern(s.MaterialAssetId));
                internedSurfaceStrings[s] = entry;
            }
            return entry;
        }

        for (int i = 0; i < pendingRenderers.Count; i++)
        {
            if ((i & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
            var rec = pendingRenderers[i];
            if (rec.IsSprite && rec.SpriteGeometry is { IsValid: true } spriteGeometry)
            {
                var vertices = spriteGeometry.InterleavedPosNormUv;
                var localMin = new System.Numerics.Vector3(vertices[0], vertices[1], vertices[2]);
                var localMax = localMin;
                for (int v = Scene3DMeshGeometryPayload.VertexFloatStride; v < vertices.Length; v += Scene3DMeshGeometryPayload.VertexFloatStride)
                {
                    var point = new System.Numerics.Vector3(vertices[v], vertices[v + 1], vertices[v + 2]);
                    localMin = System.Numerics.Vector3.Min(localMin, point);
                    localMax = System.Numerics.Vector3.Max(localMax, point);
                }

                int uniqueIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = uniqueIdx,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? $"Sprite_{uniqueIdx}" : rec.Name,
                    PreparedGeometry = spriteGeometry,
                    LocalMin = localMin,
                    LocalMax = localMax
                });
                Scene3DSceneBuilder.TransformAabb(localMin, localMax, rec.WorldMatrix, out var spriteMin, out var spriteMax);
                bool isAuxiliary = !rec.RendererEnabled;
                if (isAuxiliary) skippedAuxCount++;
                bool itemActive = rec.EffectiveActive && !isAuxiliary;
                int texIdx = InternTexture(rec.SpriteTextureAssetId, preserveAlpha: true);
                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueIdx,
                    TextureIndex = texIdx,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? "Sprite" : rec.Name,
                    HierarchyPath = rec.HierarchyPath,
                    Layer = rec.Layer,
                    LayerName = Scene3DSceneBuilder.GetUnityLayerName(rec.Layer),
                    IsActive = itemActive,
                    IsCollider = false,
                    PreserveAlpha = true,
                    AlphaMode = 2,
                    IsUnlit = true,
                    IsDoubleSided = true,
                    ShadingMode = Scene3DShadingMode.Unlit,
                    MaterialName = "Sprite",
                    WorldMatrix = rec.WorldMatrix,
                    WorldMin = spriteMin,
                    WorldMax = spriteMax,
                    Tint = itemActive ? rec.SpriteTint : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f),
                    UvScaleOffset = new System.Numerics.Vector4(1f, 1f, 0f, 0f),
                    CastShadows = rec.CastShadows,
                    ReceiveShadows = rec.ReceiveShadows,
                    LightmapIndex = rec.LightmapIndex,
                    LightmapScaleOffset = rec.LightmapScaleOffset,
                    DynamicLightmapIndex = rec.DynamicLightmapIndex,
                    DynamicLightmapScaleOffset = rec.DynamicLightmapScaleOffset,
                    ReflectionProbeUsage = rec.ReflectionProbeUsage,
                    LightProbeUsage = rec.LightProbeUsage,
                    RenderingLayerMask = rec.RenderingLayerMask,
                    GameObjectPathId = rec.GameObjectPathId,
                    SourceFileName = rec.SourceFileName
                });
                if (rec.CastShadows != Renderer.ShadowCastingModeShadowsOnly)
                {
                    Scene3DSceneBuilder.ExpandSceneBounds(spriteMin, spriteMax, ref sceneMin, ref sceneMax, ref hasBounds);
                }
                layerCounts[rec.Layer]++;
                rendererCount++;
                continue;
            }
            if (!meshMetaByKey.TryGetValue(rec.MeshRef, out var meta) || !meta.HasValidFullBounds)
            {
                continue;
            }

            int meshSubMeshTotal = Math.Max(1, meta.SubMeshCount);
            int baseSubMesh = 0;
            int sliceCount;
            if (rec.IsStaticBatched && rec.StaticBatchSubMeshCount > 0)
            {
                baseSubMesh = rec.StaticBatchFirstSubMesh;
                sliceCount = Math.Min(rec.StaticBatchSubMeshCount, Math.Max(1, meshSubMeshTotal - rec.StaticBatchFirstSubMesh));
            }
            else if (rec.IsStaticBatched && rec.SubsetIndices is { Length: > 0 })
            {
                sliceCount = rec.SubsetIndices.Length;
            }
            else
            {
                sliceCount = meshSubMeshTotal;
            }

            bool rendererCounted = false;
            string layerName = Scene3DSceneBuilder.GetUnityLayerName(rec.Layer);

            for (int slice = 0; slice < sliceCount; slice++)
            {
                int subIdx = rec.SubsetIndices != null ? (int)rec.SubsetIndices[slice] : (baseSubMesh + slice);
                if (subIdx < 0 || subIdx >= meshSubMeshTotal) continue;

                int uniqueFirstSub = meshSubMeshTotal > 1 ? subIdx : 0;
                int uniqueSubCount = meshSubMeshTotal > 1 ? 1 : 0;
                var uKey = (rec.MeshRef, uniqueFirstSub, uniqueSubCount);
                if (!uniqueMeshKeyToIndex.TryGetValue(uKey, out int uniqueIdx))
                {
                    var (lMin, lMax) = (uniqueSubCount > 0 && subIdx < meta.SubMeshBounds.Length)
                        ? meta.SubMeshBounds[subIdx]
                        : (meta.FullMin, meta.FullMax);
                    uniqueIdx = uniqueMeshes.Count;
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueIdx,
                        Name = stringPool.Intern(string.IsNullOrWhiteSpace(meta.Name) ? $"Mesh_{uniqueIdx}" : meta.Name),
                        SourceMesh = null,
                        MeshSourceFileName = stringPool.Intern(rec.MeshRef.FileName),
                        MeshOriginalPath = stringPool.InternNullable(rec.MeshRef.OriginalPath),
                        MeshPathId = rec.MeshRef.PathId,
                        FirstSubMesh = uniqueFirstSub,
                        SubMeshCount = uniqueSubCount,
                        LocalMin = lMin,
                        LocalMax = lMax
                    });
                    uniqueMeshKeyToIndex[uKey] = uniqueIdx;
                }

                var uMesh = uniqueMeshes[uniqueIdx];
                Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, rec.WorldMatrix, out var wMin, out var wMax);

                Scene3DResolvedSurface surface = defaultSurface;
                AssetRefKey unresolvedMatRef = default;
                if (rec.MaterialRefs.Length > 0)
                {
                    int matSlot = Renderer.GetMaterialSlotForSubMesh(
                        subIdx,
                        rec.StaticBatchFirstSubMesh,
                        rec.StaticBatchSubMeshCount,
                        rec.SubsetIndices);
                    if (matSlot >= 0)
                    {
                        int matIdx = matSlot < rec.MaterialRefs.Length
                            ? matSlot
                            : Math.Clamp(matSlot, 0, rec.MaterialRefs.Length - 1);

                        var matRef = rec.MaterialRefs[matIdx];
                        if (matRef.IsValid)
                        {
                            if (resolvedSurfaces.TryGetValue(matRef, out var foundSurface))
                            {
                                surface = foundSurface;
                            }
                            else
                            {
                                unresolvedMatRef = matRef;
                            }
                        }
                    }
                }

                var surfStrings = GetInternedSurfaceStrings(surface);
                string effectiveMaterialName = surfStrings.MatName;
                string effectiveMaterialSourceFileName = surfStrings.MatSourceFile;
                string effectiveMaterialAssetId = surfStrings.MatAssetId;
                long effectiveMaterialPathId = surface.MaterialPathId;
                if (unresolvedMatRef.IsValid)
                {
                    var fallbackMeta = ResolveUnresolvedMaterialMetadata(unresolvedMatRef);
                    if (string.IsNullOrWhiteSpace(effectiveMaterialName))
                    {
                        effectiveMaterialName = fallbackMeta.MaterialName;
                    }
                    effectiveMaterialSourceFileName = fallbackMeta.SourceFileName;
                    if (unresolvedMatRef.OriginalPath != null)
                    {
                        effectiveMaterialAssetId = fallbackMeta.MaterialAssetId;
                    }
                    effectiveMaterialPathId = unresolvedMatRef.PathId;
                }

                bool isShadowsOnly = rec.CastShadows == Renderer.ShadowCastingModeShadowsOnly;
                bool isAuxiliary = !rec.RendererEnabled || (!isShadowsOnly && Scene3DSceneBuilder.IsLikelyAuxiliaryHelper(rec.Name, rec.HierarchyPath, effectiveMaterialName));
                if ((isAuxiliary || isShadowsOnly) && !rendererCounted) skippedAuxCount++;

                bool itemActive = rec.EffectiveActive && !isAuxiliary;
                int texIdx = InternTexture(surface.TextureAssetId, surface.PreserveAlpha, isSecondary: false);
                int normalTexIdx = InternTexture(surface.NormalTextureAssetId, preserveAlpha: true, isSecondary: true, isNormalMap: true);
                int maskTexIdx = InternTexture(surface.MaskTextureAssetId, preserveAlpha: true, isSecondary: true);
                int emissionTexIdx = InternTexture(surface.EmissionTextureAssetId, preserveAlpha: false, isSecondary: true);
                var tint = itemActive
                    ? surface.BaseColor
                    : new System.Numerics.Vector4(0.55f, 0.62f, 0.78f, 0.40f);
                if (itemActive && texIdx >= 0 && tint.X < 0.08f && tint.Y < 0.08f && tint.Z < 0.08f)
                {
                    tint = new System.Numerics.Vector4(1f, 1f, 1f, tint.W);
                }

                var shadingMode = surface.IsUnlit
                    ? Scene3DShadingMode.Unlit
                    : (surface.IsToon ? Scene3DShadingMode.ToonApproximation : surface.ShadingMode);

                items.Add(new Scene3DRenderItem
                {
                    Index = items.Count,
                    MeshIndex = uniqueIdx,
                    TextureIndex = texIdx,
                    NormalTextureIndex = normalTexIdx,
                    NormalScale = float.IsFinite(surface.NormalScale) ? Math.Clamp(surface.NormalScale, 0f, 4f) : 1f,
                    MaskTextureIndex = maskTexIdx,
                    MaskPackingKind = maskTexIdx >= 0 ? surface.MaskPackingKind : 0,
                    EmissionTextureIndex = emissionTexIdx,
                    Name = string.IsNullOrWhiteSpace(rec.Name) ? stringPool.Intern(meta.Name) : rec.Name,
                    HierarchyPath = rec.HierarchyPath,
                    Layer = rec.Layer,
                    LayerName = layerName,
                    IsActive = itemActive,
                    IsCollider = false,
                    PreserveAlpha = surface.PreserveAlpha,
                    Metallic = surface.Metallic,
                    Roughness = surface.Roughness,
                    AlphaCutoff = surface.AlphaCutoff,
                    AlphaMode = surface.AlphaMode,
                    IsUnlit = surface.IsUnlit,
                    IsDoubleSided = surface.IsDoubleSided,
                    IsToon = surface.IsToon,
                    ShadingMode = shadingMode,
                    EmissionColor = surface.EmissionColor,
                    MaterialName = effectiveMaterialName,
                    ShaderName = surfStrings.ShaderName,
                    MaterialSourceFileName = effectiveMaterialSourceFileName,
                    MaterialAssetId = effectiveMaterialAssetId,
                    MaterialPathId = effectiveMaterialPathId,
                    MeshSourceFileName = uMesh.MeshSourceFileName,
                    MeshPathId = uMesh.MeshPathId,
                    SourceMesh = null,
                    WorldMatrix = rec.WorldMatrix,
                    WorldMin = wMin,
                    WorldMax = wMax,
                    Tint = tint,
                    UvScaleOffset = surface.UvScaleOffset,
                    CastShadows = rec.CastShadows,
                    ReceiveShadows = rec.ReceiveShadows,
                    LightmapIndex = rec.LightmapIndex,
                    LightmapScaleOffset = rec.LightmapScaleOffset,
                    DynamicLightmapIndex = rec.DynamicLightmapIndex,
                    DynamicLightmapScaleOffset = rec.DynamicLightmapScaleOffset,
                    ReflectionProbeUsage = rec.ReflectionProbeUsage,
                    LightProbeUsage = rec.LightProbeUsage,
                    RenderingLayerMask = rec.RenderingLayerMask,
                    IsVertexColorMaterial = surface.IsVertexColorMaterial,
                    GameObjectPathId = rec.GameObjectPathId,
                    SourceFileName = rec.SourceFileName
                });
                if (!isShadowsOnly)
                {
                    Scene3DSceneBuilder.ExpandSceneBounds(wMin, wMax, ref sceneMin, ref sceneMax, ref hasBounds);
                }
                layerCounts[rec.Layer]++;
                rendererCount++;
                rendererCounted = true;
            }
        }

        if (terrains.Count > 0)
        {
            using var assets = new Scene3DShaderAssetSession(mainAssetsManager, resolveDiskPathByFileName);
            var terrainGeometry = new Scene3DTerrainGeometry();
            foreach (var tile in terrains)
            {
                var data = assets.ReadTerrainData(tile.Data.FileName, tile.Data.OriginalPath, tile.Data.PathId, cancellationToken);
                var surface = tile.Material.IsValid ? resolvedSurfaces.GetValueOrDefault(tile.Material) : null;
                int added = terrainGeometry.Append(tile, data, surface, false, uniqueMeshes, items, uniqueTextures,
                    (id, alpha, _, secondary, normal) => InternTexture(id, alpha, secondary, normal),
                    ref sceneMin, ref sceneMax, ref hasBounds, cancellationToken);
                layerCounts[tile.Layer] += added;
                rendererCount += added;
            }
        }

        // Primitive colliders
        for (int i = 0; i < pendingPrimitiveColliders.Count; i++)
        {
            var col = pendingPrimitiveColliders[i];
            Scene3DSceneBuilder.ComputeLocalBoundsFromPoints(col.Geometry.Positions, out var clMin, out var clMax);
            int colMeshIdx = uniqueMeshes.Count;
            uniqueMeshes.Add(new Scene3DUniqueMesh
            {
                MeshIndex = colMeshIdx,
                Name = $"{col.Name}_{col.Geometry.ColliderKind}",
                ColliderGeometry = col.Geometry,
                LocalMin = clMin,
                LocalMax = clMax
            });

            Scene3DSceneBuilder.TransformAabb(clMin, clMax, col.WorldMatrix, out var cMin, out var cMax);
            var colTint = col.Geometry.IsTrigger
                ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f)
                : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f);

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = colMeshIdx,
                Name = $"{(string.IsNullOrWhiteSpace(col.Name) ? "Collider" : col.Name)} [{col.Geometry.ColliderKind}]",
                HierarchyPath = col.HierarchyPath,
                Layer = col.Layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(col.Layer),
                IsActive = col.EffectiveActive,
                IsCollider = true,
                ColliderKind = col.Geometry.ColliderKind,
                IsTrigger = col.Geometry.IsTrigger,
                ColliderGeometry = col.Geometry,
                WorldMatrix = col.WorldMatrix,
                WorldMin = cMin,
                WorldMax = cMax,
                Tint = colTint,
                GameObjectPathId = col.GameObjectPathId,
                SourceFileName = col.SourceFileName
            });
            Scene3DSceneBuilder.ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
            layerCounts[col.Layer]++;
            colliderCount++;
        }

        // Mesh colliders (deduplicated per collider mesh!)
        var meshColliderUniqueIdx = new Dictionary<AssetRefKey, int>(AssetRefKeyComparer.Instance);
        for (int i = 0; i < pendingMeshColliders.Count; i++)
        {
            var mc = pendingMeshColliders[i];
            if (!meshColliderGeomByKey.TryGetValue(mc.MeshRef, out var baseGeom)) continue;

            if (!meshColliderUniqueIdx.TryGetValue(mc.MeshRef, out int colMeshIdx))
            {
                Scene3DSceneBuilder.ComputeLocalBoundsFromPoints(baseGeom.Positions, out var clMin, out var clMax);
                colMeshIdx = uniqueMeshes.Count;
                uniqueMeshes.Add(new Scene3DUniqueMesh
                {
                    MeshIndex = colMeshIdx,
                    Name = $"{mc.Name}_{ColliderKind.Mesh}",
                    ColliderGeometry = baseGeom,
                    LocalMin = clMin,
                    LocalMax = clMax
                });
                meshColliderUniqueIdx[mc.MeshRef] = colMeshIdx;
            }

            var uMesh = uniqueMeshes[colMeshIdx];
            Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, mc.WorldMatrix, out var cMin, out var cMax);
            var colTint = mc.IsTrigger
                ? new System.Numerics.Vector4(1.0f, 0.68f, 0.15f, 0.42f)
                : new System.Numerics.Vector4(0.18f, 0.92f, 0.35f, 0.42f);

            items.Add(new Scene3DRenderItem
            {
                Index = items.Count,
                MeshIndex = colMeshIdx,
                Name = $"{(string.IsNullOrWhiteSpace(mc.Name) ? "Collider" : mc.Name)} [Mesh]",
                HierarchyPath = mc.HierarchyPath,
                Layer = mc.Layer,
                LayerName = Scene3DSceneBuilder.GetUnityLayerName(mc.Layer),
                IsActive = mc.EffectiveActive,
                IsCollider = true,
                ColliderKind = ColliderKind.Mesh,
                IsTrigger = mc.IsTrigger,
                ColliderGeometry = baseGeom,
                WorldMatrix = mc.WorldMatrix,
                WorldMin = cMin,
                WorldMax = cMax,
                Tint = colTint,
                GameObjectPathId = mc.GameObjectPathId,
                SourceFileName = mc.SourceFileName
            });
            Scene3DSceneBuilder.ExpandSceneBounds(cMin, cMax, ref sceneMin, ref sceneMax, ref hasBounds);
            layerCounts[mc.Layer]++;
            colliderCount++;
        }

        if (!hasBounds)
        {
            sceneMin = new System.Numerics.Vector3(-1f, -1f, -1f);
            sceneMax = new System.Numerics.Vector3(1f, 1f, 1f);
        }

        Scene3DSceneBuilder.ComputeRobustFocusBounds(items, sceneMin, sceneMax, out var focusMin, out var focusMax);

        var layers = new List<SceneLayerSummary>();
        for (int l = 0; l < 32; l++)
        {
            if (layerCounts[l] > 0)
            {
                layers.Add(new SceneLayerSummary(l, Scene3DSceneBuilder.GetUnityLayerName(l), layerCounts[l]));
            }
        }

        return new Scene3DPreviewSnapshot
        {
            SceneTitle = string.IsNullOrWhiteSpace(sceneTitle) ? "Scene 3D Preview" : sceneTitle,
            UniqueMeshes = uniqueMeshes,
            UniqueTextures = uniqueTextures,
            DirectTexturesByIndex = null,
            Items = items,
            Layers = layers,
            SceneLights = Scene3DSceneBuilder.FinalizeSceneLights(collectedLights, environment),
            Environment = environment,
            Lightmaps = lightmaps,
            ReflectionProbes = collectedProbes,
            BoundsMin = sceneMin,
            BoundsMax = sceneMax,
            FocusBoundsMin = focusMin,
            FocusBoundsMax = focusMax,
            RendererItemCount = rendererCount,
            ColliderItemCount = colliderCount,
            SkippedLodRendererCount = skippedLodCount,
            UnassignedMeshRendererCount = unassignedMeshRenderers,
            SkippedAuxiliaryRendererCount = skippedAuxCount
        };
    }

    private static AssetRefKey ResolveRendererMeshRefCached(
        GameObject go,
        Renderer renderer,
        Func<SerializedFile?, int, long, ClassIDType, AssetRefKey> resolvePPtr)
    {
        if (renderer is SkinnedMeshRenderer smr && smr.m_Mesh != null && !smr.m_Mesh.IsNull)
        {
            return resolvePPtr(smr.assetsFile, smr.m_Mesh.m_FileID, smr.m_Mesh.m_PathID, ClassIDType.Mesh);
        }

        if (go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh != null && !go.m_MeshFilter.m_Mesh.IsNull)
        {
            return resolvePPtr(go.m_MeshFilter.assetsFile, go.m_MeshFilter.m_Mesh.m_FileID, go.m_MeshFilter.m_Mesh.m_PathID, ClassIDType.Mesh);
        }

        if (go.m_Components != null)
        {
            for (int c = 0; c < go.m_Components.Length; c++)
            {
                if (go.m_Components[c].TryGet(out var comp) && comp is MeshFilter mf && mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                {
                    return resolvePPtr(mf.assetsFile, mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID, ClassIDType.Mesh);
                }
            }
        }

        return default;
    }

    private static AssetRefKey[] ResolveRendererMaterialRefsCached(
        Renderer renderer,
        Func<SerializedFile?, int, long, ClassIDType, AssetRefKey> resolvePPtr,
        Dictionary<AssetRefKey, AssetRefKey[]> singleMaterialArrayCache)
    {
        var mats = renderer.m_Materials;
        if (mats == null || mats.Length == 0)
        {
            return Array.Empty<AssetRefKey>();
        }

        if (mats.Length == 1)
        {
            var ptr = mats[0];
            if (ptr == null || ptr.IsNull)
            {
                return Array.Empty<AssetRefKey>();
            }

            var resolved = resolvePPtr(renderer.assetsFile, ptr.m_FileID, ptr.m_PathID, ClassIDType.Material);
            if (!resolved.IsValid)
            {
                return Array.Empty<AssetRefKey>();
            }

            if (!singleMaterialArrayCache.TryGetValue(resolved, out var singleArray))
            {
                singleArray = new[] { resolved };
                singleMaterialArrayCache[resolved] = singleArray;
            }
            return singleArray;
        }

        var result = new AssetRefKey[mats.Length];
        for (int i = 0; i < mats.Length; i++)
        {
            var ptr = mats[i];
            if (ptr != null && !ptr.IsNull)
            {
                result[i] = resolvePPtr(renderer.assetsFile, ptr.m_FileID, ptr.m_PathID, ClassIDType.Material);
            }
        }
        return result;
    }

    internal static AssetRefKey ResolvePPtrRef(
        SerializedFile? ownerSf,
        int fileId,
        long pathId,
        AssetsManager mainAssetsManager,
        ClassIDType expectedType)
    {
        if (ownerSf == null || pathId == 0)
        {
            return default;
        }

        if (fileId == 0)
        {
            var normalizedOwner = AssetIndexArena.NormalizeSerializedFileName(ownerSf.fileName);
            return new AssetRefKey(string.IsNullOrWhiteSpace(normalizedOwner) ? ownerSf.fileName : normalizedOwner,
                pathId, ownerSf.GetStandaloneSiblingPath(ownerSf.fileName));
        }

        if (fileId > 0 && ownerSf.m_Externals != null && fileId - 1 < ownerSf.m_Externals.Count)
        {
            var ext = ownerSf.m_Externals[fileId - 1];
            if (ext == null) return default;

            if (ownerSf.GetStandaloneExternalPath(ext) is { } sibling)
                return new AssetRefKey(Path.GetFileName(sibling), pathId, sibling);

            var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(ext.fileName);
            if (!string.IsNullOrWhiteSpace(normalizedFileName)
                && mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(normalizedFileName, pathId, out _, out var type1, out _, out var origin1)
                && (expectedType == ClassIDType.UnknownType || type1 == expectedType))
            {
                return new AssetRefKey(origin1.SerializedFileName, pathId);
            }

            var normalizedPathFileName = AssetIndexArena.NormalizeSerializedFileName(ext.pathName);
            if (!string.IsNullOrWhiteSpace(normalizedPathFileName)
                && !string.Equals(normalizedPathFileName, normalizedFileName, StringComparison.OrdinalIgnoreCase)
                && mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(normalizedPathFileName, pathId, out _, out var type2, out _, out var origin2)
                && (expectedType == ClassIDType.UnknownType || type2 == expectedType))
            {
                return new AssetRefKey(origin2.SerializedFileName, pathId);
            }

            var resolvedName = !string.IsNullOrWhiteSpace(normalizedFileName)
                ? normalizedFileName
                : normalizedPathFileName;
            if (!string.IsNullOrWhiteSpace(resolvedName))
            {
                return new AssetRefKey(resolvedName, pathId);
            }
        }

        return default;
    }

    internal static string ResolveTextureUniqueId(
        SerializedFile? ownerSf,
        int fileId,
        long pathId,
        AssetsManager mainAssetsManager)
    {
        if (ownerSf == null || pathId == 0) return string.Empty;
        if (fileId == 0)
            return AssetHandle.BuildUniqueID(ownerSf, pathId);

        var texRef = ResolvePPtrRef(ownerSf, fileId, pathId, mainAssetsManager, ClassIDType.UnknownType);
        if (!texRef.IsValid) return string.Empty;
        if (texRef.OriginalPath != null)
            return AssetHandle.BuildUniqueID(texRef.FileName, texRef.OriginalPath, pathId);

        var normalizedFileName = AssetIndexArena.NormalizeSerializedFileName(texRef.FileName);
        var effectiveFileName = !string.IsNullOrWhiteSpace(normalizedFileName) ? normalizedFileName : texRef.FileName;
        if (mainAssetsManager.TryFindIndexedAssetByFileNameAndPathId(effectiveFileName, texRef.PathId, out _, out _, out var uniqueId, out _)
            && !string.IsNullOrWhiteSpace(uniqueId))
        {
            return uniqueId;
        }

        return $"{effectiveFileName}#{texRef.PathId}";
    }

    internal static List<SerializedFile> SelectTargetSceneFiles(
        IReadOnlyList<SerializedFile> scopeFiles,
        SerializedFile? preferredSf)
    {
        if (scopeFiles == null || scopeFiles.Count == 0)
        {
            return preferredSf != null ? new List<SerializedFile> { preferredSf } : new List<SerializedFile>();
        }

        if (preferredSf != null)
        {
            bool preferredIsSharedCompanion = ProjectLoadingService.IsSharedAssetsCompanionName(preferredSf.fileName);
            bool preferredHasGameObjects = SerializedFileContainsGameObjects(preferredSf);

            if (!preferredIsSharedCompanion && preferredHasGameObjects)
            {
                return new List<SerializedFile> { preferredSf };
            }

            var eligibleSiblings = new List<SerializedFile>();
            for (int i = 0; i < scopeFiles.Count; i++)
            {
                var candidate = scopeFiles[i];
                if (candidate == null
                    || ReferenceEquals(candidate, preferredSf)
                    || IsNonSceneLibraryOrSharedFileName(candidate.fileName)
                    || IsLevelSceneFileName(candidate.fileName))
                {
                    continue;
                }

                eligibleSiblings.Add(candidate);
            }

            var rsGoSiblings = new List<SerializedFile>();
            var rsSiblings = new List<SerializedFile>();
            var goSiblings = new List<SerializedFile>();
            for (int i = 0; i < eligibleSiblings.Count; i++)
            {
                var sibling = eligibleSiblings[i];
                bool hasRs = SerializedFileContainsRenderSettings(sibling);
                bool hasGo = SerializedFileContainsGameObjects(sibling);
                if (hasRs && hasGo)
                {
                    rsGoSiblings.Add(sibling);
                }

                if (hasRs)
                {
                    rsSiblings.Add(sibling);
                }

                if (hasGo)
                {
                    goSiblings.Add(sibling);
                }
            }

            List<SerializedFile> companions;
            if (rsGoSiblings.Count > 0)
            {
                companions = rsGoSiblings;
            }
            else if (goSiblings.Count > 0)
            {
                companions = new List<SerializedFile>(rsSiblings.Count + goSiblings.Count);
                for (int i = 0; i < rsSiblings.Count; i++)
                {
                    companions.Add(rsSiblings[i]);
                }

                for (int i = 0; i < goSiblings.Count; i++)
                {
                    if (!companions.Contains(goSiblings[i]))
                    {
                        companions.Add(goSiblings[i]);
                    }
                }
            }
            else
            {
                companions = rsSiblings;
            }

            if (companions.Count > 0)
            {
                if (preferredIsSharedCompanion)
                {
                    return companions;
                }

                var combined = new List<SerializedFile>(1 + companions.Count) { preferredSf };
                for (int i = 0; i < companions.Count; i++)
                {
                    combined.Add(companions[i]);
                }

                return combined;
            }

            return new List<SerializedFile> { preferredSf };
        }

        var nonLibrary = new List<SerializedFile>(scopeFiles.Count);
        for (int i = 0; i < scopeFiles.Count; i++)
        {
            var sf = scopeFiles[i];
            if (sf != null && !IsNonSceneLibraryOrSharedFileName(sf.fileName))
            {
                nonLibrary.Add(sf);
            }
        }

        var withRs = new List<SerializedFile>();
        var withGo = new List<SerializedFile>();
        for (int i = 0; i < nonLibrary.Count; i++)
        {
            var sf = nonLibrary[i];
            if (SerializedFileContainsRenderSettings(sf))
            {
                withRs.Add(sf);
            }

            if (SerializedFileContainsGameObjects(sf))
            {
                withGo.Add(sf);
            }
        }

        if (withRs.Count > 0)
        {
            return withRs;
        }

        if (withGo.Count > 0)
        {
            return withGo;
        }

        var fallback = new List<SerializedFile>(scopeFiles.Count);
        for (int i = 0; i < scopeFiles.Count; i++)
        {
            if (scopeFiles[i] != null)
            {
                fallback.Add(scopeFiles[i]);
            }
        }

        return fallback;
    }

    internal static bool IsNonSceneLibraryOrSharedFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = fileName.Trim();
        if (ProjectLoadingService.IsSharedAssetsCompanionName(name))
        {
            return true;
        }

        return string.Equals(name, "resources.assets", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity_builtin_extra", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "unity default resources", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLevelSceneFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var name = fileName.Trim();
        if (!name.StartsWith("level", StringComparison.OrdinalIgnoreCase) || name.Length <= 5)
        {
            return false;
        }

        for (int i = 5; i < name.Length; i++)
        {
            if (!char.IsAsciiDigit(name[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SerializedFileContainsGameObjects(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.GameObject)
                {
                    return true;
                }
            }
        }

        return sf.Objects != null && sf.Objects.Any(static o => o is GameObject);
    }

    private static bool SerializedFileContainsRenderSettings(SerializedFile? sf)
    {
        if (sf == null)
        {
            return false;
        }

        if (sf.m_Objects != null)
        {
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.RenderSettings)
                {
                    return true;
                }
            }
        }

        return sf.Objects != null && sf.Objects.Any(static o => o is RenderSettings);
    }

    private static string? ResolveExistingDiskPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }
}
