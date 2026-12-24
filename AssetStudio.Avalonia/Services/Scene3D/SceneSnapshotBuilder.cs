#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

internal sealed class SceneSnapshotBuilder(ISceneSnapshotHost _host)
{
    public static void PrebuildColliderMeshesOffUiThread(Scene3DPreviewSnapshot snapshot, CancellationToken token)
    {
        var uniqueMeshes = snapshot.UniqueMeshes;
        for (int i = 0; i < uniqueMeshes.Count; i++)
        {
            if ((i & 63) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            var um = uniqueMeshes[i];
            if (um.PreparedGeometry is { IsValid: true } || um.ColliderGeometry == null)
            {
                continue;
            }

            var colPayload = Scene3DMeshGeometryBuilder.BuildFromCollider(um.ColliderGeometry);
            if (colPayload.IsValid)
            {
                um.PreparedGeometry = colPayload;
            }
        }
    }

    public static bool TryParseSceneAssetUniqueId(string uniqueId, out string serializedFileName, out long pathId)
    {
        serializedFileName = string.Empty;
        pathId = 0;
        if (string.IsNullOrWhiteSpace(uniqueId))
        {
            return false;
        }

        int sep = uniqueId.LastIndexOf('#');
        if (sep <= 0 || sep >= uniqueId.Length - 1)
        {
            return false;
        }

        serializedFileName = uniqueId.Substring(0, sep);
        return long.TryParse(uniqueId.AsSpan(sep + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out pathId)
            && pathId != 0;
    }

    public static List<GameObject> CollectRootGameObjectsForPreview(GameObjectNode node)
    {
        var roots = SceneGlbExportService.CollectRootGameObjectsFromSceneNode(node);
        if (roots.Count > 0)
        {
            return roots;
        }

        var seen = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<GameObjectNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur.IsPlaceholder) continue;
            if (cur.GameObject != null)
            {
                if (seen.Add(cur.GameObject)) roots.Add(cur.GameObject);
                continue;
            }
            var children = cur.Children;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
        return roots;
    }

    public static string BuildEmptySceneDetailMessage(
        string title,
        bool entireScene,
        int reportedRenderers,
        Scene3DPreviewSnapshot snapshot) =>
        entireScene && reportedRenderers > snapshot.UnassignedMeshRendererCount
            ? $"Could not load renderable geometry for '{title}'. The scene reports {reportedRenderers:N0} renderer(s), {snapshot.UnassignedMeshRendererCount:N0} with no mesh assigned."
            : $"No renderable meshes or colliders were found in '{title}'.";

    public static string FormatSceneLoadedStatus(
        string title,
        string cacheSuffix,
        Scene3DPreviewSnapshot snapshot,
        bool isShaderViewEnabled,
        bool useStreamingGpuUpload)
    {
        if (snapshot.Items.Count == 0 && snapshot.UnassignedMeshRendererCount > 0)
        {
            return $"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.UnassignedMeshRendererCount:N0} renderer(s) with no mesh assigned, {snapshot.Environment?.Cameras.Length ?? 0:N0} camera(s).";
        }

        var streamPart = isShaderViewEnabled
            ? $", {snapshot.UniqueMeshCount:N0} unique mesh(es)"
            : useStreamingGpuUpload
                ? $", streaming {snapshot.UniqueMeshCount:N0} mesh(es)"
                : $" ({snapshot.UniqueMeshCount:N0} unique GPU mesh(es)";
        var texPart = snapshot.UniqueTextureCount > 0
            ? $", {snapshot.UniqueTextureCount:N0} texture(s)..."
            : (useStreamingGpuUpload ? "..." : ")");
        return $"3D Scene Preview '{title}'{cacheSuffix}: {snapshot.RendererItemCount:N0} instance(s){streamPart}{texPart} {snapshot.ColliderItemCount:N0} collider(s), {snapshot.Layers.Count} layer(s). WASD/QE + drag (F/R reset).";
    }

    public async Task<Scene3DSnapshotBuildResult> BuildSceneSnapshotAsync(
        Scene3DSnapshotBuildRequest req,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        string? cacheSignature = null;

        if (req.CanUseFullScene3DCache)
        {
            var (cachedSnapshot, resolvedSig) = await TryLoadCachedScene3DSnapshotAsync(req, reportProgress, token);
            cacheSignature = resolvedSig;
            if (cachedSnapshot != null)
            {
                return new Scene3DSnapshotBuildResult(cachedSnapshot, LoadedFromCache: true, UseStreamingGpuUpload: true, CacheSignature: cacheSignature);
            }
        }

        if (_host.AssetsManager.LazyLoading && (req.Descriptor != null || req.PreviewTargetNode != null))
        {
            var (lazySnapshot, resolvedSig, usedStreaming) = await TryBuildLazyScene3DSnapshotAsync(req, cacheSignature, reportProgress, token);
            cacheSignature = resolvedSig;
            if (lazySnapshot != null)
            {
                return new Scene3DSnapshotBuildResult(lazySnapshot, LoadedFromCache: false, UseStreamingGpuUpload: usedStreaming, CacheSignature: cacheSignature);
            }
        }

        var (eagerSnapshot, eagerSig) = await BuildEagerScene3DSnapshotAsync(req, cacheSignature, reportProgress, token);
        return new Scene3DSnapshotBuildResult(eagerSnapshot, LoadedFromCache: false, UseStreamingGpuUpload: false, CacheSignature: eagerSig);
    }

    private Task<(Scene3DPreviewSnapshot? Snapshot, string? CacheSignature)> TryLoadCachedScene3DSnapshotAsync(
        Scene3DSnapshotBuildRequest req,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string? sig = _host.SqliteCache.GetFolderSignature(req.ScanResultForCache!);
            if (string.IsNullOrWhiteSpace(sig)
                || !_host.SqliteCache.TryLoadCachedScene3DLayout(req.CacheFolder!, sig, req.SceneCacheKey!, out var cachedLayout)
                || cachedLayout == null)
            {
                return ((Scene3DPreviewSnapshot?)null, sig);
            }

            reportProgress(50, $"Loaded cached 3D layout: {cachedLayout.Items.Count:N0} instances, {cachedLayout.UniqueMeshes.Count:N0} unique meshes...");
            var metadataSnapshot = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(cachedLayout, token);
            if (!metadataSnapshot.CanPreview(req.EntireScene, req.ReportedRenderers))
            {
                return ((Scene3DPreviewSnapshot?)null, sig);
            }

            _ = Scene3DCullingAccelerator.GetOrCreate(metadataSnapshot);
            PrebuildColliderMeshesOffUiThread(metadataSnapshot, token);
            return ((Scene3DPreviewSnapshot?)metadataSnapshot, (string?)sig);
        }, token);
    }

    private Task<(Scene3DPreviewSnapshot? Snapshot, string? CacheSignature, bool UsedStreaming)> TryBuildLazyScene3DSnapshotAsync(
        Scene3DSnapshotBuildRequest req,
        string? existingSignature,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string? sig = existingSignature;
            if (sig == null && req.ScanResultForCache != null && req.HasCacheFolder)
            {
                sig = _host.SqliteCache.GetFolderSignature(req.ScanResultForCache);
            }

            List<GameObject>? alreadyLoadedRoots = null;
            if (req.PreviewTargetNode != null && (!req.EntireScene || req.Descriptor == null))
            {
                var collected = CollectRootGameObjectsForPreview(req.PreviewTargetNode);
                if (collected.Count > 0)
                {
                    alreadyLoadedRoots = collected;
                }
            }

            if (req.Descriptor == null && alreadyLoadedRoots == null)
            {
                return ((Scene3DPreviewSnapshot?)null, sig, false);
            }

            long targetSubtreePathId = !req.EntireScene && req.PreviewTargetNode != null
                ? (req.PreviewTargetNode.GameObject?.m_PathID ?? req.PreviewTargetNode.CachedGameObjectPathId)
                : 0L;

            var lazyBuilt = Scene3DStreamingSceneAssembler.BuildLazySceneMetadataSnapshot(
                mainAssetsManager: _host.AssetsManager,
                descriptor: req.Descriptor,
                alreadyLoadedRoots: alreadyLoadedRoots,
                sceneTitle: req.Title,
                entireScene: req.EntireScene,
                targetSubtreeGameObjectPathId: targetSubtreePathId,
                resolveDiskPathByFileName: _host.ResolveDiskPath,
                shouldPreserveMaterialTextureAlpha: (mat, sh) => _host.ShouldPreserveMaterialTextureAlpha(mat, sh),
                sqliteCache: _host.SqliteCache,
                cacheFolder: req.CacheFolder,
                cacheSignature: sig,
                cancellationToken: token,
                progressCallback: (pct, _, msg) => reportProgress(pct, msg));

            if (lazyBuilt == null)
            {
                throw new InvalidDataException($"Could not read the scene graph for '{req.Title}'.");
            }

            if (lazyBuilt.CanPreview(req.EntireScene, req.ReportedRenderers))
            {
                _ = Scene3DCullingAccelerator.GetOrCreate(lazyBuilt);
                PrebuildColliderMeshesOffUiThread(lazyBuilt, token);
            }
            return (lazyBuilt, sig, true);
        }, token);
    }

    private async Task<(Scene3DPreviewSnapshot? Snapshot, string? CacheSignature)> BuildEagerScene3DSnapshotAsync(
        Scene3DSnapshotBuildRequest req,
        string? existingSignature,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        if (!_host.AssetsManager.LazyLoading && req.SceneRoot != null && req.SceneRoot.IsLazySceneRoot && !req.SceneRoot.IsSceneLoaded)
        {
            reportProgress(5, $"Loading scene hierarchy '{req.SceneRoot.Name}'{req.InitialCountHint}...");
            req.SceneRoot.IsExpanded = true;
            await _host.ExpandLazySceneNodeAsync(req.SceneRoot);
            if (_host.IsClosingOrClosed || token.IsCancellationRequested)
            {
                return (null, existingSignature);
            }
        }

        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            string? sig = existingSignature;
            if (sig == null && req.ScanResultForCache != null && req.HasCacheFolder)
            {
                sig = _host.SqliteCache.GetFolderSignature(req.ScanResultForCache);
            }

            using var lruSuspension = _host.AssetsManager.LazyLoading ? _host.AssetsManager.LruCache.SuspendEviction() : null;
            var surfaceResolver = new EagerSceneSurfaceResolver(_host, req.CacheFolder, sig);

            if (req.PreviewTargetNode != null)
            {
                var builtFromNode = TryBuildEagerSnapshotFromNode(req, sig, surfaceResolver, reportProgress, token);
                if (builtFromNode != null)
                {
                    return (builtFromNode, sig);
                }
            }

            reportProgress(40, $"Scanning {req.LoadedFilesSnapshot.Count} loaded file(s)...");
            var scannedBuilt = Scene3DSceneBuilder.BuildFromSerializedFiles(req.LoadedFilesSnapshot, req.Title);
            if (scannedBuilt.CanPreview(req.EntireScene, req.ReportedRenderers))
            {
                _ = Scene3DCullingAccelerator.GetOrCreate(scannedBuilt);
                PrebuildColliderMeshesOffUiThread(scannedBuilt, token);
            }
            return (scannedBuilt, sig);
        }, token);
    }

    private Scene3DPreviewSnapshot? TryBuildEagerSnapshotFromNode(
        Scene3DSnapshotBuildRequest req,
        string? cacheSignature,
        EagerSceneSurfaceResolver surfaceResolver,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        var roots = CollectRootGameObjectsForPreview(req.PreviewTargetNode!);
        if (roots.Count == 0 && req.Descriptor != null)
        {
            var fallbackSnapshot = HydrateRootsFromCachedScene(req, roots, reportProgress, token);
            if (fallbackSnapshot != null)
            {
                return fallbackSnapshot;
            }
        }

        if (roots.Count == 0)
        {
            return null;
        }

        MaterializeEagerSceneDependencies(roots, req, cacheSignature, reportProgress, token);
        var meshResolver = _host.CreateSceneMeshResolver();
        var built = Scene3DSceneBuilder.BuildFromRootGameObjects(
            roots,
            req.Title,
            meshResolver: meshResolver,
            materialResolver: null,
            colliderMeshResolver: ResolveColliderMesh,
            cancellationToken: token,
            progressCallback: (pct, _, msg) => reportProgress(35 + (int)(pct * 0.60), msg),
            surfaceResolver: surfaceResolver.ResolveForRendererSlot);

        if (built.CanPreview(req.EntireScene, req.ReportedRenderers))
        {
            _ = Scene3DCullingAccelerator.GetOrCreate(built);
            PrebuildColliderMeshesOffUiThread(built, token);
        }
        return built;
    }

    private Scene3DPreviewSnapshot? HydrateRootsFromCachedScene(
        Scene3DSnapshotBuildRequest req,
        List<GameObject> roots,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        reportProgress(12, $"Hydrating scene objects for '{req.Title}'...");
        var materializedFiles = SceneHierarchyBuilderService.EnsureSceneFilesMaterializedFor3D(
            _host.AssetsManager,
            req.Descriptor!,
            resolveSourcePathByFileName: _host.ResolveDiskPath,
            beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
            cancellationToken: token);

        if (!req.EntireScene && req.PreviewTargetNode!.CachedGameObjectPathId != 0)
        {
            var targetGo = SceneHierarchyBuilderService.TryHydrateCachedGameObjectNode(
                _host.AssetsManager,
                req.PreviewTargetNode,
                resolveSourcePathByFileName: _host.ResolveDiskPath,
                beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
                cancellationToken: token);
            if (targetGo != null)
            {
                roots.Add(targetGo);
            }
        }

        if (roots.Count == 0)
        {
            foreach (var sf in materializedFiles)
            {
                roots.AddRange(SceneGlbExportService.CollectRootGameObjectsFromSerializedFile(sf, includeInactive: true));
            }
            if (roots.Count == 0 && req.EntireScene)
            {
                if (materializedFiles.Count == 0)
                {
                    throw new InvalidDataException($"Could not load the scene file for '{req.Title}'.");
                }
                return Scene3DSceneBuilder.BuildFromSerializedFiles(materializedFiles, req.Title);
            }
        }

        return null;
    }

    private void MaterializeEagerSceneDependencies(
        List<GameObject> roots,
        Scene3DSnapshotBuildRequest req,
        string? cacheSignature,
        Action<int, string> reportProgress,
        CancellationToken token)
    {
        var sceneFiles = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < roots.Count; i++)
        {
            if (roots[i].assetsFile != null) sceneFiles.Add(roots[i].assetsFile!);
        }

        if (sceneFiles.Count == 0)
        {
            return;
        }

        reportProgress(18, $"Resolving external mesh & material dependencies for '{req.Title}'...");
        var closure = SceneGlbExportService.ResolveAndLoadSceneDependencies(
            assetsManager: _host.AssetsManager,
            seedFiles: sceneFiles.ToList(),
            sqliteCache: _host.SqliteCache,
            cacheFolderPath: req.CacheFolder,
            cacheSignature: cacheSignature,
            projectRoot: req.ProjectRoot,
            resolveSourcePathByFileName: _host.ResolveDiskPath,
            beforeLoadFile: _host.RemovePendingFileFromProgressiveQueue,
            maxDepth: 4,
            maxAdditionalFiles: int.MaxValue,
            cancellationToken: token);

        if (!_host.AssetsManager.LazyLoading)
        {
            return;
        }

        reportProgress(32, $"Materializing meshes, materials & shaders across {closure.AllLoadedFiles.Count} file(s)...");
        var previewTypes = new HashSet<ClassIDType>
        {
            ClassIDType.Mesh, ClassIDType.SpriteRenderer, ClassIDType.Material, ClassIDType.Shader,
            ClassIDType.LODGroup, ClassIDType.Light, ClassIDType.RenderSettings, ClassIDType.LightmapSettings,
            ClassIDType.ReflectionProbe, ClassIDType.BoxCollider, ClassIDType.SphereCollider,
            ClassIDType.CapsuleCollider, ClassIDType.MeshCollider, ClassIDType.TerrainCollider
        };
        for (int fi = 0; fi < closure.AllLoadedFiles.Count; fi++)
        {
            token.ThrowIfCancellationRequested();
            SceneHierarchyBuilderService.MaterializeSceneHierarchyObjectsFast(
                _host.AssetsManager, closure.AllLoadedFiles[fi], previewTypes, token);
        }
    }

    private Mesh? ResolveColliderMesh(PPtr<Mesh> meshPtr)
    {
        if (meshPtr == null || meshPtr.IsNull) return null;
        if (meshPtr.TryGet(out var direct)) return direct;
        if (!_host.AssetsManager.LazyLoading) return null;
        if (meshPtr.TryGetAssetsFile(out var sf))
        {
            var handle = _host.AssetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sf, meshPtr.m_PathID));
            if (handle != null && handle.Type == ClassIDType.Mesh)
            {
                return _host.ResolveSemanticRelationHandleForPreview(handle) as Mesh;
            }
        }
        return null;
    }
}
